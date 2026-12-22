using System.Text;
using System.Text.Json;
using MiniMcp;
using MiniMcp.Configuration;
using Formlight.Execution.Recovery;
using Formlight.Execution;
using ModelContextProtocol.Protocol;
using static Check;

internal static class PatchChecks
{
    private const string Batch = """
        *** Begin Patch
        *** Add File: nested/新增.md
        +new
        *** Update File: source.md
        @@
        -original
        +edited
        *** Update File: rename.md
        *** Move to: nested/moved.md
        *** Delete File: empty.md
        *** End Patch
        """;

    internal static async Task RunAsync(McpSession client, McpRuntime runtime, RuntimeConfiguration configuration,
        Guid runId, CancellationToken token)
    {
        var session = runtime.RecoveryFor(new("default", "main"));
        var root = configuration.Catalog.Targets.Single().Root;
        var source = Path.Combine(root, "source.md");
        var empty = Path.Combine(root, "empty.md");
        var rename = Path.Combine(root, "rename.md");
        var moved = Path.Combine(root, "nested/moved.md");
        var added = Path.Combine(root, "nested/新增.md");
        byte[] original = [.. Encoding.UTF8.Preamble, .. "original\r\n"u8];
        byte[] edited = [.. Encoding.UTF8.Preamble, .. "edited\r\n"u8];
        await File.WriteAllBytesAsync(source, original, token);
        await File.WriteAllBytesAsync(empty, [], token);
        await File.WriteAllTextAsync(rename, "no final newline", token);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(rename, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        foreach (var invalid in new[] { "../outside", ".env", "missing.md" })
        {
            var batch = Batch.Replace("*** End Patch", $"*** Delete File: {invalid}\n*** End Patch", StringComparison.Ordinal);
            var failure = await CallAsync(batch);
            Assert(failure.IsError == true, $"Rejected batch ending in {invalid}.");
            Assert((await File.ReadAllBytesAsync(source, token)).SequenceEqual(original), "Late preflight error leaves earlier files intact.");
            Assert(!File.Exists(added) && !Directory.Exists(configuration.RecoveryDirectory), "Preflight has no side effects.");
        }

        var preview = McpSession.Data(await CallAsync(Batch, dryRun: true));
        var forward = preview.GetProperty("diff").GetString()!;
        Assert(preview.GetProperty("dryRun").GetBoolean() && preview.GetProperty("commit").ValueKind == JsonValueKind.Null,
            "Dry run returns review data without a record.");
        Assert(forward.Contains("original", StringComparison.Ordinal) && forward.Contains("edited", StringComparison.Ordinal)
            && forward.Contains("CRLF", StringComparison.Ordinal), "Complete diff contains original and edited lines and endings.");
        Assert(preview.GetProperty("changes").GetArrayLength() == 4, "All four operations are visible.");
        Assert(!preview.TryGetProperty("risk", out _) && !preview.TryGetProperty("decision", out _), "Preview does not imply approval.");
        Assert(!File.Exists(added) && File.Exists(empty) && File.Exists(rename), "Dry run preserves project entries.");
        Assert((await session.ListAsync(token)).IsEmpty && !Directory.Exists(configuration.RecoveryDirectory), "Preview does not create history.");

        var revision = preview.GetProperty("revision").GetString()!;
        var other = await McpSession.OpenAsync(client.Client, token);
        var crossed = await other.CallAsync("apply_patch", new() { ["patch"] = Batch, ["expected_revision"] = revision }, token);
        Assert(IsConflict(crossed), "A different session cannot commit this preview.");
        _ = await other.CloseAsync(token);
        Assert((await CallAsync(Batch, dryRun: true, expected: revision)).IsError == true,
            "A preview cannot carry a write precondition.");
        await File.WriteAllTextAsync(empty, "changed since preview", token);
        var staleWrite = await CallAsync(Batch, expected: revision);
        Assert(IsConflict(staleWrite) &&
            await File.ReadAllTextAsync(empty, token) == "changed since preview" && !File.Exists(added) &&
            !Directory.Exists(configuration.RecoveryDirectory), "A stale deletion must reject the whole batch before recording.");
        await File.WriteAllBytesAsync(empty, [], token);
        var reviewed = McpSession.Data(await CallAsync(Batch, dryRun: true));
        await CheckQueuedCancellationAsync(client, runtime, root, token);
        var applied = McpSession.Data(await CallAsync(Batch, expected: reviewed.GetProperty("revision").GetString()));
        Assert(!File.Exists(Path.Combine(root, "queued.txt")) && (await session.ListAsync(token)).Length == 1,
            "Cancelling a patch queued behind Bash created neither a file nor a record.");
        var commit = applied.GetProperty("commit");
        var changeId = commit.GetProperty("changeId").GetGuid();
        Assert(commit.GetProperty("runId").GetGuid() == runId && commit.GetProperty("state").GetString() == "Committed",
            "Successful write returns the host run and its finalized record.");
        Assert(applied.GetProperty("diff").GetString() == forward, "Unchanged inputs produce the reviewed diff.");
        Assert((await File.ReadAllBytesAsync(source, token)).SequenceEqual(edited), "Update preserves BOM and CRLF.");
        Assert(File.Exists(moved) && !File.Exists(rename) && !File.Exists(empty) && File.Exists(added), "All four changes landed.");
        var details = await session.ReadAsync(changeId, token);
        Assert(details.Preview.Blockers.IsEmpty && details.Preview.Diff!.Contains("original", StringComparison.Ordinal),
            "Local history provides a complete inverse diff.");
        var stale = await session.PrepareAsync(changeId, token);
        await File.WriteAllTextAsync(source, "owner's later edit", token);
        try
        {
            await session.RestoreAsync(stale, token);
            throw new InvalidOperationException("Restore overwrote a newer edit.");
        }
        catch (WorkspaceException) { }
        var conflict = await session.ReadAsync(changeId, token);
        Assert(conflict.Preview.Conflicts.Any(item => item.Path == "source.md" && item.Reason == "ContentChanged"),
            "Local inspection identifies the conflicting path.");
        Assert(await File.ReadAllTextAsync(source, token) == "owner's later edit" && (await session.ListAsync(token)).Length == 1,
            "Stale confirmation preserves external content and creates no new record.");

        await File.WriteAllBytesAsync(source, edited, token);
        var confirmation = await session.PrepareAsync(changeId, token);
        Assert(confirmation.Preview.Diff == details.Preview.Diff, "Confirmation is bound to the full inverse diff.");
        var restored = await session.RestoreAsync(confirmation, token);
        Assert(restored.SourceChangeId == changeId && restored.ChangeId != changeId && restored.State == "Committed",
            "Restoration creates a distinct committed record.");
        Assert((await File.ReadAllBytesAsync(source, token)).SequenceEqual(original), "Restore reproduces original bytes.");
        Assert(File.Exists(empty) && new FileInfo(empty).Length == 0, "Restoration distinguishes empty and absent.");
        Assert(!File.Exists(added) && !File.Exists(moved) && await File.ReadAllTextAsync(rename, token) == "no final newline",
            "Restore undoes add and move.");
        if (OperatingSystem.IsLinux())
            Assert(File.GetUnixFileMode(rename).HasFlag(UnixFileMode.UserExecute), "Restore preserves execute permission.");

        try
        {
            await session.RestoreAsync(confirmation, token);
            throw new IOException("Replayed confirmation succeeded.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("already been used", StringComparison.Ordinal)) { }

        await runtime.DisposeAsync();
        var maintenance = LocalRecoverySession.Open(configuration.Catalog, new("default", "main"));
        Assert((await maintenance.ListAsync(token)).Length == 2, "A standalone maintenance session reads persistent history.");
        var redo = await maintenance.PrepareAsync(restored.ChangeId, token);
        var backup = Directory.EnumerateFiles(Path.Combine(configuration.RecoveryDirectory, restored.ChangeId.ToString("N")),
            "before-*.bin").First();
        await File.WriteAllTextAsync(backup, "corrupt fixture backup", token);
        try
        {
            await maintenance.RestoreAsync(redo, token);
            throw new InvalidOperationException("A changed source backup was accepted after review.");
        }
        catch (InvalidDataException) { }
        Assert((await File.ReadAllBytesAsync(source, token)).SequenceEqual(original) && !File.Exists(added),
            "A changed source record prevents restoration before the workspace is touched.");
        File.Delete(backup);
        var catalog = await maintenance.ListAsync(token);
        Assert(catalog.Single(row => row.ChangeId == restored.ChangeId).State == "Unavailable"
            && catalog.Single(row => row.ChangeId == changeId).State == "Committed",
            "One incomplete record can be listed alongside healthy records.");

        static bool IsConflict(CallToolResult result)
        {
            return result.IsError == true && result.Meta?["minimcp/outcome"]?.GetValue<string>() == "Conflict";
        }

        Task<CallToolResult> CallAsync(string patch, bool dryRun = false, string? expected = null)
        {
            var args = new Dictionary<string, object?>
            {
                ["patch"] = patch,
                ["dry_run"] = dryRun
            };
            if (expected is not null)
                args["expected_revision"] = expected;
            return client.CallAsync("apply_patch", args, token);
        }
    }

    private static async Task CheckQueuedCancellationAsync(McpSession client, McpRuntime runtime, string root, CancellationToken token)
    {
        var active = client.CallAsync("bash", new Dictionary<string, object?>
        {
            ["command"] = "printf ready > gate.ready; while [ ! -f release ]; do sleep 0.02; done",
            ["timeout_seconds"] = 10
        }, token);
        try
        {
            await BashChecks.WaitForMarkerAsync(root, "gate", token);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
            var queued = client.CallAsync("apply_patch", new Dictionary<string, object?>
            {
                ["patch"] = "*** Begin Patch\n*** Add File: queued.txt\n+queued\n*** End Patch"
            }, cancelled.Token);
            // A pending HTTP request may still be in transit. Wait until it reaches the workspace lock.
            while (!queued.IsCompleted && !runtime.InspectSessions().Single().Calls
                .Any(call => call is { Tool: "apply_patch", Phase: CallPhase.Queued }))
            {
                await Task.Delay(20, token);
            }
            Assert(!queued.IsCompleted, "Active Bash holds the shared workspace lock.");
            await cancelled.CancelAsync();
            try
            {
                await queued;
                throw new InvalidOperationException("Queued patch ignored cancellation.");
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(root, "release"), "", CancellationToken.None);
            var completed = McpSession.Data(await active);
            Assert(completed.GetProperty("exitCode").GetInt32() == 0, "Cancelling the queued patch leaves the active Bash call intact.");
        }
    }
}
