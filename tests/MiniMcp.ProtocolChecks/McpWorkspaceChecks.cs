using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Protocols;
using MiniMcp;
using MiniMcp.Configuration;
using Formlight.Execution;
using Formlight.Execution.Processes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Check;
using static ExecutionScript;
using static WorkspaceFixture;

internal static class McpWorkspaceChecks
{
    private const string Chat = "private-conversation";
    private const string RejectedPatch = "*** Begin Patch\n*** Add File: rejected.txt\n+private-body\n*** End Patch";

    internal static async Task RunAsync(DirectoryInfo fixture, ConfigurationStore store, SettingsDocument original, CancellationToken token,
        Action<HttpClient> authenticate, IDocumentRetriever? keys = null, Action<HttpClient>? otherUser = null)
    {
        using var roots = new WorkspaceFixture(fixture.CreateSubdirectory("http"));
        _ = await roots.CreateCatalogAsync(token);
        await roots.SeedScriptAsync(token);
        var directory = Path.GetDirectoryName(original.FilePath)!;
        var projects = roots.Projects.Select(p => new ProjectSettings(p.Id.Value,
            [.. p.Workspaces.Select(w => new WorkspaceSettings(w.Id.Value, Path.GetRelativePath(directory, w.Root)))]));
        var saved = await store.SaveSettingsAsync(original with { Settings = original.Settings with { Projects = [.. projects] } }, token);
        var config = await store.LoadAsync(saved.FilePath, fixture.FullName, token);
        var logs = new ConcurrentQueue<string>();
        var run = Guid.CreateVersion7();
        await using var runtime = await McpRuntime.StartAsync(config, 0, token, run, keys, (id, _, text, _) =>
        {
            logs.Enqueue($"{id:D} {text}");
            if (text.StartsWith("apply_patch", StringComparison.Ordinal))
                throw new InvalidOperationException("Diagnostic observer failed.");
        });
        McpSession first;
        McpSession second;
        McpSession plain;
        await using (var client = await ConnectAsync(runtime, authenticate, token))
        {
            await McpSession.CheckToolsAsync(client, token);
            await CheckListAsync(client, roots, token);
            first = await McpSession.OpenAsync(client, token, "repo", "first", Chat);
            second = await McpSession.OpenAsync(client, token, "repo", "second", "private-second");
            plain = await McpSession.OpenAsync(client, token, "plain", "first");
            Assert(first.Id != second.Id && first.Id != plain.Id, "Independent sessions share a single client.");
            await using var peer = await ConnectAsync(runtime, authenticate, token);
            var peerSession = await McpSession.OpenAsync(peer, token, "plain", "first", "private-peer");
            var reads = await Task.WhenAll(ReadAsync(first, "README.md", token, 2, 2), ReadAsync(peerSession, "README.md", token, 2, 2));
            Assert(reads[0].Content == "甲\r\n" && reads[1].Content == "丙\r\n", "Two SDK clients read different projects on the same endpoint.");
            await CheckReadsAsync(first, second, peerSession, token);
            await CheckImagesAsync(first, roots.FirstRoot, token);
            await CheckSkillsAsync(first, second, roots.FirstRoot, token);
            _ = Structured(await peerSession.CloseAsync(token));
            await CheckDenialsAsync(runtime, roots, first, plain, config, token, otherUser);
            await CheckParallelAsync(runtime, roots, first, second, plain, token);
        }

        // Destroy the transport and the HTTP client, then resume using only explicit handles.
        await using var reconnected = await ConnectAsync(runtime, authenticate, token);
        first = first with { Client = reconnected };
        second = second with { Client = reconnected };
        plain = plain with { Client = reconnected };
        await CheckReadsAsync(first, second, plain, token);
        await CheckParityAsync(fixture, roots, first, second, run, runtime, token);
        Assert(Structured(await second.CloseAsync(token)).GetProperty("closed").GetBoolean(), "The original caller can close after reconnect.");
        Rejected(await second.CallAsync("apply_patch", new() { ["patch"] = RejectedPatch }, token));
        Assert((await ReadAsync(plain, "README.md", token)).Content == "title\n丙\r\nend", "Closing one session leaves another intact.");
        await CheckAvailabilityAsync(roots, reconnected, token);

        var replacement = fixture.CreateSubdirectory("replacement");
        await File.WriteAllTextAsync(Path.Combine(replacement.FullName, "README.md"), "replacement\n", token);
        var changed = saved.Settings.Projects.SetItem(1, new ProjectSettings("plain", [new("first", replacement.FullName)]));
        await store.SaveSettingsAsync(saved with { Settings = saved.Settings with { Projects = changed } }, token);
        Assert((await ReadAsync(plain, "README.md", token, 2, 2)).Content == "丙\r\n", "Saving a new root never retargets a live session.");
        var pending = plain.CallAsync("bash", new() { ["command"] = ": > stop.ready; sleep 60" }, token);
        await BashChecks.WaitForMarkerAsync(roots.PlainRoot, "stop", token);
        await runtime.DisposeAsync();
        var interrupted = await pending;
        Assert(Outcome(interrupted) == "Cancelled" && runtime.BashActivity.GetCalls().Count == 0,
            "Listener shutdown cancelled the active command and drained the workspace.");
        var log = string.Join('\n', logs);
        Assert(logs.All(line => line.StartsWith(run.ToString("D"), StringComparison.Ordinal))
            && log.Contains("open_session") && log.Contains("close_session") && log.Contains("list_projects")
            && log.Contains("list_skills") && log.Contains("read_skill")
            && log.Contains("find_files") && log.Contains("search_text") && log.Contains("read_image")
            && log.Contains("repo/first") && log.Contains("changeId=") && log.Contains("callId=")
            && !log.Contains("private-") && !log.Contains("target.txt") && !log.Contains("printf")
            && !log.Contains("iVBORw0KGgo") && !log.Contains("private-shot.png")
            && !log.Contains(roots.FirstRoot) && !log.Contains(first.Id.ToString()) && !log.Contains(second.Id.ToString()),
            "Tool summaries identify the run and successful targets without logging handles, credentials or payloads.");

        await using var restarted = await McpRuntime.StartAsync(await store.LoadAsync(saved.FilePath, fixture.FullName, token), 0, token, signingKeys: keys);
        await using var fresh = await ConnectAsync(restarted, authenticate, token);
        Rejected(await (plain with { Client = fresh }).CallAsync("bash", new() { ["command"] = ": > rejected.txt" }, token));
        var reopened = await McpSession.OpenAsync(fresh, token, "plain", "first");
        Assert(!File.Exists(Path.Combine(roots.PlainRoot, "rejected.txt")) && !File.Exists(Path.Combine(replacement.FullName, "rejected.txt"))
            && reopened.Id != plain.Id && (await ReadAsync(reopened, "README.md", token)).Content == "replacement\n",
            "A new listener rejects old handles and only freshly opened sessions can access the replacement.");
    }

    private static async Task<McpClient> ConnectAsync(McpRuntime runtime, Action<HttpClient> authenticate, CancellationToken token)
    {
        var http = CreateLoopbackClient();
        authenticate(http);
        return await McpSession.ConnectAsync(new Uri(runtime.Address, "/mcp"), http, token, ownsHttpClient: true);
    }

    private static async Task CheckListAsync(McpClient client, WorkspaceFixture roots, CancellationToken token)
    {
        var listing = Structured(await client.CallToolAsync("list_projects", cancellationToken: token));
        var projects = listing.GetProperty("projects").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetString()!);
        var repo = projects["repo"].GetProperty("workspaces").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetString()!);
        Assert(projects.Count == 2 && repo.Count == 2 && repo["first"].GetProperty("branch").GetString() == "task-a"
            && repo["second"].GetProperty("branch").GetString() == "task-b"
            && projects["plain"].GetProperty("workspaces")[0].GetProperty("id").GetString() == "first"
            && !listing.GetRawText().Contains(JsonSerializer.Serialize(roots.FirstRoot))
            && repo.Values.All(item => item.GetProperty("available").GetBoolean() && !item.TryGetProperty("root", out _)),
            "Discovery lists only registered worktrees, branch names and the plain workspace without paths.");
        var unknown = await client.CallToolAsync("open_session", new Dictionary<string, object?>
        {
            ["project_id"] = "repo",
            ["workspace_id"] = "main"
        }, cancellationToken: token);
        Rejected(unknown);
    }

    private static async Task CheckAvailabilityAsync(WorkspaceFixture roots, McpClient client, CancellationToken token)
    {
        await GitAsync(roots.SecondRoot, token, "switch", "-q", "--detach");
        var commit = await GitAsync(roots.SecondRoot, token, "rev-parse", "HEAD");
        Directory.Move(roots.FirstRoot, roots.FirstRoot + "-removed");
        var listing = Structured(await client.CallToolAsync("list_projects", cancellationToken: token));
        var repo = listing.GetProperty("projects").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "repo");
        var workspaces = repo.GetProperty("workspaces").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetString()!);
        Assert(!workspaces["first"].GetProperty("available").GetBoolean()
            && workspaces["second"].GetProperty("commit").GetString() == commit, "A missing worktree does not hide a detached sibling.");
        Directory.Move(roots.FirstRoot + "-removed", roots.FirstRoot);
    }

    private static async Task CheckDenialsAsync(McpRuntime runtime, WorkspaceFixture roots, McpSession first,
        McpSession plain, RuntimeConfiguration config, CancellationToken token, Action<HttpClient>? otherUser)
    {
        var patch = new Dictionary<string, object?> { ["patch"] = RejectedPatch };
        foreach (var wrong in new[] { first with { Conversation = null }, first with { Conversation = "private-other" },
            first with { Workspace = "second" }, first with { Project = "plain" }, first with { Id = Guid.NewGuid() } })
        {
            Rejected(await wrong.CallAsync("apply_patch", patch, token));
        }
        Rejected(await (first with { Conversation = null }).CloseAsync(token));
        Rejected(await (first with { Conversation = "private-other" }).CloseAsync(token));
        var invalid = new RequestOptions { Meta = new JsonObject { ["openai/session"] = 1 } };
        Rejected(await plain.Client.CallToolAsync("apply_patch", plain.Bind(patch), options: invalid, cancellationToken: token));
        var malformed = plain.Bind(patch);
        malformed["session_id"] = "invalid";
        Rejected(await plain.Client.CallToolAsync("apply_patch", malformed, cancellationToken: token));
        Assert((await ReadAsync(plain with { Conversation = "later" }, "README.md", token)).TotalLines == 3,
            "An unbound conversation can reconnect with optional metadata.");
        foreach (var name in new[] { "find_files", "search_text", "read_file", "read_image", "list_skills", "read_skill", "bash", "apply_patch" })
        {
            var args = name switch
            {
                "read_file" or "read_image" => new Dictionary<string, object?> { ["path"] = "README.md" },
                "find_files" or "list_skills" => [],
                "search_text" => new Dictionary<string, object?> { ["query"] = "private-query" },
                "read_skill" => new Dictionary<string, object?> { ["name"] = "private-build" },
                "bash" => new Dictionary<string, object?> { ["command"] = ": > rejected.txt" },
                _ => patch
            };
            foreach (var field in new[] { "project_id", "workspace_id", "session_id", "all" })
            {
                var incomplete = field == "all" ? args : plain.Bind(args);
                incomplete.Remove(field);
                var denied = await plain.Client.CallToolAsync(name, incomplete, cancellationToken: token);
                Assert(denied.IsError == true, $"A {name} request missing {field} must not use a default.");
            }
        }
        if (otherUser is not null)
        {
            await using var client = await ConnectAsync(runtime, otherUser, token);
            var stranger = first with { Client = client };
            Rejected(await stranger.CallAsync("apply_patch", patch, token));
            Rejected(await stranger.CloseAsync(token));
        }
        using var unauthenticated = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var request = CreateToolRequest(new Uri(runtime.Address, "/mcp"), "tools/call", "apply_patch", plain.Bind(patch));
        using var response = await unauthenticated.SendAsync(request, token);
        Assert(response.StatusCode == HttpStatusCode.Unauthorized && !Directory.Exists(config.RecoveryDirectory)
            && runtime.BashActivity.LastCompleted is null
            && new[] { roots.FirstRoot, roots.SecondRoot, roots.PlainRoot }.All(root => !File.Exists(Path.Combine(root, "rejected.txt"))),
            "Missing authentication, bad bindings and legacy calls cannot execute a command or create a patch record.");
    }

    private static void Rejected(CallToolResult result)
    {
        Assert(Outcome(result) == "Rejected" && result.StructuredContent is null, "Expected a rejected tool call.");
    }

    private static string Outcome(CallToolResult result)
    {
        return result.IsError == true ? result.Meta!["minimcp/outcome"]!.GetValue<string>()
            : Structured(result).GetProperty("outcome").GetString()!;
    }

    private static async Task<ReadResult> ReadAsync(McpSession session, string path, CancellationToken token,
        int start = 1, int? end = null)
    {
        var result = await session.CallAsync("read_file", new() { ["path"] = path, ["start_line"] = start, ["end_line"] = end }, token);
        return McpSession.Data(result).Deserialize<ReadResult>(JsonSerializerOptions.Web)!;
    }

    private static async Task CheckReadsAsync(McpSession a, McpSession b, McpSession plain, CancellationToken token)
    {
        foreach (var (session, expected) in new[] { (a, "甲"), (plain, "丙"), (b, "乙"), (a, "甲") })
        {
            var read = await ReadAsync(session, "README.md", token, 2, 2);
            Assert(read == new ReadResult("README.md", 2, 2, 3, false, expected + "\r\n"), "Interleaved reads stay bound.");
        }
    }

    private static async Task CheckImagesAsync(McpSession first, string root, CancellationToken token)
    {
        const string pngBase64 =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var png = Convert.FromBase64String(pngBase64);
        var path = Path.Combine(root, "private-shot.png");
        await File.WriteAllBytesAsync(path, png, token);
        try
        {
            var reply = await first.CallAsync("read_image", new() { ["path"] = "private-shot.png" }, token);
            Assert(reply.IsError != true, "Valid PNG image read succeeds over MCP.");
            var text = reply.Content.OfType<TextContentBlock>().Single().Text;
            var image = reply.Content.OfType<ImageContentBlock>().Single();
            var data = McpSession.Data(reply).Deserialize<ImageMetadata>(JsonSerializerOptions.Web)!;
            Assert(image.MimeType == "image/png" && image.DecodedData.Span.SequenceEqual(png)
                && data is { Path: "private-shot.png", MediaType: "image/png", Width: 1, Height: 1 }
                && data.ByteCount == png.Length && data.Sha256.Length == 64
                && !text.Contains(pngBase64, StringComparison.Ordinal)
                && !reply.StructuredContent!.Value.GetRawText().Contains(pngBase64, StringComparison.Ordinal),
                "MCP read_image returns ImageContentBlock alongside metadata without duplicating base64.");
            Rejected(await first.CallAsync("read_image", new() { ["path"] = "README.md" }, token));
            var missing = await first.CallAsync("read_image", new() { ["path"] = "missing.png" }, token);
            Assert(missing.IsError == true && Outcome(missing) == "Failed", "Missing image returns a structured failure.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task CheckSkillsAsync(McpSession first, McpSession second, string root, CancellationToken token)
    {
        const string skill = "private-build";
        const string body = "---\nname: private-build\ndescription: private-description\n---\nprivate-body";
        const string reference = "references/说明.txt";
        var folder = Directory.CreateDirectory(Path.Combine(root, ".agents", "skills", skill));
        folder.CreateSubdirectory("references");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "SKILL.md"), body, token);
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, reference), "private-guide", token);
        var doc = new Dictionary<string, object?> { ["name"] = skill, ["file"] = reference };
        Rejected(await first.CallAsync("read_file", new() { ["path"] = $".agents/skills/{skill}/SKILL.md" }, token));
        Rejected(await (first with { Conversation = null }).CallAsync("list_skills", [], token));
        var index = McpSession.Data(await first.CallAsync("list_skills", [], token));
        Assert(JsonElement.DeepEquals(index, JsonSerializer.SerializeToElement(new
        {
            skills = new[] { new { name = skill, description = "private-description" } },
            invalid = 0,
            tooMany = false
        })), "Discovery returns only project metadata.");
        Assert(McpSession.Data(await second.CallAsync("list_skills", [], token)).GetProperty("skills").GetArrayLength() == 0,
            "The sibling worktree has its own index.");
        Rejected(await first.CallAsync("read_skill", doc, token));
        var main = McpSession.Data(await first.CallAsync("read_skill", new() { ["name"] = skill }, token));
        var guide = McpSession.Data(await first.CallAsync("read_skill", doc, token));
        Assert(main.Deserialize<SkillFile>(JsonSerializerOptions.Web) == new SkillFile(skill, "private-description", "SKILL.md", body)
            && guide.Deserialize<SkillFile>(JsonSerializerOptions.Web) == new SkillFile(skill, "private-description", reference, "private-guide"),
            "The client sees the default document and an explicitly requested reference.");
        Rejected(await (first with { Conversation = null }).CallAsync("read_skill", doc, token));
        Rejected(await first.CallAsync("read_skill", new() { ["name"] = skill, ["file"] = "../outside.md" }, token));
        await first.CallAsync("list_skills", [], token);
        Rejected(await first.CallAsync("read_skill", doc, token));
    }

    private static async Task CheckParallelAsync(McpRuntime runtime, WorkspaceFixture roots, McpSession a, McpSession b,
        McpSession plain, CancellationToken token)
    {
        await CheckReadsAsync(a, b, plain, token);
        var first = RunCommandAsync(a, new ToolCallId("tool-2"));
        var directory = Path.Combine(roots.FirstRoot, "checks");
        await BashChecks.WaitForMarkerAsync(directory, "first", token);
        var active = runtime.BashActivity.GetCalls().Single();
        var shared = await McpSession.OpenAsync(a.Client, token, "repo", "first", "private-shared");
        var queued = shared.CallAsync("bash", new() { ["command"] = ": > queued" }, token);
        while (runtime.BashActivity.GetCalls().Count != 2)
            await Task.Delay(20, token);
        var (secondId, secondCall, secondOutput) = await RunCommandAsync(b, new ToolCallId("tool-1"));
        var other = await plain.CallAsync("bash", new() { ["command"] = "cat README.md" }, token);
        Assert(!first.IsCompleted && !queued.IsCompleted && secondId == new ToolCallId("tool-1")
            && secondOutput == "second/checks/title\n乙\r\nend"
            && McpSession.Data(other).GetProperty("stdout").GetString() == "title\n丙\r\nend",
            "The other worktree and project finish first on the same client.");
        Assert(Structured(await shared.CloseAsync(token)).GetProperty("closed").GetBoolean()
            && Outcome(await queued) == "Cancelled", "Closing a waiting session cancels just its own command.");
        await File.WriteAllTextAsync(Path.Combine(directory, "first.go"), "", token);
        var (firstId, firstCall, firstOutput) = await first;
        Assert(firstId == new ToolCallId("tool-2") && firstCall == active.Id && firstCall != secondCall
            && firstOutput == "first/checks/title\n甲\r\nend" && !File.Exists(Path.Combine(roots.FirstRoot, "queued")),
            "Out-of-order replies and activity IDs match their original calls without late writes.");

        async Task<(ToolCallId Id, Guid Call, string Output)> RunCommandAsync(McpSession session, ToolCallId id)
        {
            var registry = await ReadAsync(session, Registry, token, 1, 1);
            var assertion = await ReadAsync(session, registry.Content.TrimEnd(), token, 2, 2);
            var result = await session.CallAsync("bash", new() { ["command"] = SelectCommand(assertion.Content), ["workdir"] = "checks" }, token);
            Assert(Outcome(result) == "Completed" && McpSession.Data(result).GetProperty("exitCode").GetInt32() == 0,
                "The selected script completed.");
            return (id, Structured(result).GetProperty("callId").GetGuid(), McpSession.Data(result).GetProperty("stdout").GetString()!);
        }
    }

    private static async Task CheckSearchAsync(ExecutionRuntime.ExecutionSession local, McpSession remote, McpSession sibling,
        string root, string expectedRoot, CancellationToken token)
    {
        const string folder = "资料 A";
        const string path = folder + "/private-note.txt";
        const string query = "^private-query [0-9]$";
        foreach (var directory in new[] { root, expectedRoot })
        {
            Directory.CreateDirectory(Path.Combine(directory, folder));
            await File.WriteAllTextAsync(Path.Combine(directory, path), "title\nprivate-Query 1\nend\nprivate-Query 2", token);
        }

        var paths = McpSession.Data(await remote.CallAsync("find_files", new()
        {
            ["directory"] = folder,
            ["name"] = "NOTE",
            ["glob"] = "*.txt",
            ["max_depth"] = 0
        }, token));
        var found = await local.FindFiles(new(folder, "NOTE", "*.txt", 0), token).Completion;
        Assert(found.Value?.Paths is [path]
            && JsonElement.DeepEquals(paths, JsonSerializer.SerializeToElement(found.Value, JsonSerializerOptions.Web)),
            "Both clients find the same workspace-relative path under a Unicode directory.");

        var hits = McpSession.Data(await remote.CallAsync("search_text", new()
        {
            ["query"] = query,
            ["directory"] = folder,
            ["glob"] = "*.txt",
            ["regex"] = true,
            ["case_sensitive"] = false,
            ["context_lines"] = 1,
            ["limit"] = 1
        }, token));
        var search = await local.SearchText(new(query, folder, "*.txt", Regex: true, CaseSensitive: false,
            ContextLines: 1, Limit: 1), token).Completion;
        Assert(search.Value is { Matches: [{ Path: path, Line: 2, StartLine: 1 }], Truncated: true }
            && JsonElement.DeepEquals(hits, JsonSerializer.SerializeToElement(search.Value, JsonSerializerOptions.Web)),
            "The wire result preserves matching line, context and the output limit.");
        var hit = hits.GetProperty("matches")[0];
        var line = hit.GetProperty("line").GetInt32();
        Assert((await ReadAsync(remote, hit.GetProperty("path").GetString()!, token, line, line)).Content == "private-Query 1\n",
            "The client can preview the exact matching line using the same session.");
        var other = McpSession.Data(await sibling.CallAsync("search_text", new() { ["query"] = "private-Query" }, token));
        Assert(other.GetProperty("matches").GetArrayLength() == 0, "A sibling worktree cannot find this session's file.");
        Rejected(await (remote with { Workspace = sibling.Workspace }).CallAsync("find_files", [], token));
        Rejected(await remote.CallAsync("search_text", new() { ["query"] = "(", ["regex"] = true }, token));
        Rejected(await remote.CallAsync("find_files", new() { ["directory"] = ".." }, token));
    }

    private static async Task CheckParityAsync(DirectoryInfo fixture, WorkspaceFixture roots, McpSession a, McpSession b,
        Guid run, McpRuntime runtime, CancellationToken token)
    {
        using var reference = new WorkspaceFixture(fixture.CreateSubdirectory("direct"));
        var catalog = await reference.CreateCatalogAsync(token);
        await using var direct = new ExecutionRuntime(catalog, BashExecutable.Find(null), 4, TimeSpan.FromMinutes(1));
        foreach (var (session, workspace, root, expectedRoot, patch) in new[]
        {
            (a, First, roots.FirstRoot, reference.FirstRoot, EditFirst),
            (b, Second, roots.SecondRoot, reference.SecondRoot, EditSecond)
        })
        {
            var local = await direct.OpenAsync(Repo, workspace, new("script"), SessionAccess.Bash | SessionAccess.Patch, token);
            if (workspace == First)
                await CheckSearchAsync(local, session, b, root, expectedRoot, token);
            var input = await local.ReadFile("target.txt", token: token).Completion;
            Assert(input.Value!.File == await ReadAsync(session, "target.txt", token), "Both clients read identical input.");
            var preview = await local.ApplyPatch(patch, true, token).Completion;
            var remotePreview = await session.CallAsync("apply_patch", new() { ["patch"] = patch, ["dry_run"] = true }, token);
            var revision = McpSession.Data(remotePreview).GetProperty("revision").GetString();
            Assert(revision is { Length: 64 } && preview.Value?.Revision is { Length: 64 } localRevision &&
                revision != localRevision && JsonElement.DeepEquals(McpSession.Data(remotePreview),
                    JsonSerializer.SerializeToElement(preview.Value with { Revision = revision }, JsonSerializerOptions.Web)),
                "Both clients review identical changes under separate session revisions.");
            var receipt = await EditAndTestAsync(local, workspace == First, token);
            var applied = await session.CallAsync("apply_patch", new() { ["patch"] = patch, ["expected_revision"] = revision }, token);
            var commit = McpSession.Data(applied).GetProperty("commit");
            var history = await runtime.RecoveryFor(new(Repo.Value, workspace.Value)).ListAsync(token);
            Assert(history.Single().ChangeId == commit.GetProperty("changeId").GetGuid(),
                "Only the matching workspace's local recovery history contains this commit.");
            Assert(commit.GetProperty("runId").GetGuid() == run && commit.GetProperty("changeId").GetGuid() != receipt.ChangeId
                && commit.GetProperty("state").GetString() == receipt.VerifiedState.ToString()
                && McpSession.Data(applied).GetProperty("diff").GetString() == preview.Value!.Diff, "The adapter reports its own verified record.");
            var test = await session.CallAsync("bash", new() { ["command"] = TestCommand }, token);
            Assert(McpSession.Data(test).GetProperty("exitCode").GetInt32() == 0, "The MCP script ran its test.");
            foreach (var file in new[] { "target.txt", "build/result" })
            {
                var expected = await File.ReadAllBytesAsync(Path.Combine(expectedRoot, file), token);
                Assert((await File.ReadAllBytesAsync(Path.Combine(root, file), token)).SequenceEqual(expected),
                    "C# and MCP produce identical workspace bytes.");
            }
            var conflict = await local.ApplyPatch(patch, false, token).Completion;
            var remoteConflict = await session.CallAsync("apply_patch", new() { ["patch"] = patch }, token);
            Assert(conflict.Outcome == CallOutcome.Conflict && Outcome(remoteConflict) == conflict.Outcome.ToString(),
                "Both interfaces identify an obsolete patch context.");
            if (workspace == First)
            {
                const string block = ": > cancel.ready; sleep 60";
                var running = local.Bash(block, token: token);
                var remote = session.CallAsync("bash", new() { ["command"] = block }, token);
                await Task.WhenAll(BashChecks.WaitForMarkerAsync(root, "cancel", token),
                    BashChecks.WaitForMarkerAsync(expectedRoot, "cancel", token));
                await local.CloseAsync();
                _ = Structured(await session.CloseAsync(token));
                var cancelled = await running.Completion;
                var stopped = await remote;
                Assert(cancelled.Outcome == CallOutcome.Cancelled && Outcome(stopped) == cancelled.Outcome.ToString()
                    && stopped.Meta!["minimcp/cleanup"]!.GetValue<string>() == cancelled.Cleanup.ToString()
                    && runtime.BashActivity.GetCalls().Count == 0, "Session close waits for Bash cleanup through either path.");
            }
        }
        Assert(await GitAsync(roots.MainRoot, token, "status", "--porcelain") == "", "The unregistered worktree stays clean.");
    }
}
