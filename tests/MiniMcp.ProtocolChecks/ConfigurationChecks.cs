using System.Security.Cryptography;
using System.Text;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Services.Workspace;
using static Check;

internal static class ConfigurationChecks
{
    private static bool SameDraft(SettingsDocument actual, SettingsDocument expected)
    {
        return actual.FilePath == expected.FilePath && actual.Revision == expected.Revision
            && ConfigurationStore.ExportSettings(actual.Settings).SequenceEqual(ConfigurationStore.ExportSettings(expected.Settings));
    }

    internal static async Task RunAsync(ConfigurationPaths paths, string file, DirectoryInfo fixture, CancellationToken token)
    {
        var store = new ConfigurationStore(paths);
        var original = await store.ReadSettingsAsync(file, fixture.FullName, token);
        var first = await store.LoadAsync(file, fixture.FullName, token);
        var other = fixture.CreateSubdirectory("第二个项目");
        var otherFile = Path.Combine(Path.GetDirectoryName(file)!, "other.json");
        var values = original.Settings with
        {
            Projects = [new("default", [new("main", "../第二个项目")])],
            BashPath = Path.GetRelativePath(Path.GetDirectoryName(file)!, first.BashPath),
            RecoveryDirectory = "../other-history"
        };
        var created = await store.SaveSettingsAsync(new SettingsDocument(otherFile, values, null), token);
        var bytes = await File.ReadAllBytesAsync(otherFile, token);
        Assert(created.Revision == Convert.ToHexString(SHA256.HashData(bytes)), "Revision matches actual UTF-8 bytes.");
        Assert(SameDraft(await store.ReadSettingsAsync(otherFile, fixture.FullName, token), created), "Relative draft paths round trip.");
        var second = await store.LoadAsync(otherFile, fixture.FullName, token);
        Assert(first.Catalog.Targets.Single().Root == Path.Combine(fixture.FullName, "project"), "First configuration selects the original project.");
        Assert(second.Catalog.Targets.Single().Root == other.FullName, "Second configuration selects the other project.");
        Assert(first.RecoveryDirectory == paths.RecoveryDirectory, "First configuration keeps default recovery.");
        Assert(second.RecoveryDirectory == Path.Combine(fixture.FullName, "other-history"), "Recovery override is relative to settings.");
        Assert(second.BashPath == first.BashPath, "Configured Bash resolves to the detected executable.");
        if (OperatingSystem.IsLinux())
            Assert(File.GetUnixFileMode(otherFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "New settings are private.");

        async Task<bool> TrySaveAsync(int port)
        {
            var draft = created with { Settings = values with { Port = port } };
            try
            {
                await new ConfigurationStore(paths).SaveSettingsAsync(draft, token);
                return true;
            }
            catch (ConfigurationConflictException)
            {
                return false;
            }
        }
        var winners = await Task.WhenAll(TrySaveAsync(8123), TrySaveAsync(8124));
        Assert(winners.Count(success => success) == 1, "Only one writer can commit the same base revision.");
        var updated = await store.ReadSettingsAsync(otherFile, fixture.FullName, token);
        Assert(updated.Settings.Port == (winners[0] ? 8123 : 8124), "The winning edit is on disk.");
        Assert(second.Port == 8000, "The previously loaded runtime retains its own settings.");
        foreach (var invalid in new[] { values with { BashPath = "../missing-bash" }, values with { RecoveryDirectory = values.Projects.Single().Workspaces.Single().Root } })
        {
            try
            {
                await store.SaveSettingsAsync(updated with { Settings = invalid }, token);
                throw new InvalidOperationException("Invalid paths must fail before replacing the file.");
            }
            catch (ConfigurationException) { }
            Assert(SameDraft(await store.ReadSettingsAsync(otherFile, fixture.FullName, token), updated), "Failed save preserves settings.");
        }

        await File.AppendAllTextAsync(otherFile, "\n", Encoding.UTF8, token);
        try
        {
            await store.SaveSettingsAsync(updated, token);
            throw new InvalidOperationException("An external byte change must invalidate a draft.");
        }
        catch (ConfigurationConflictException) { }
        Assert(!Directory.EnumerateFiles(fixture.FullName, ".minimcp-*.tmp", SearchOption.AllDirectories).Any(),
            "Saves and conflicts clean up staged files.");
        await CheckProjectsAsync(store, original, fixture, token);
    }

    private static async Task CheckProjectsAsync(ConfigurationStore store, SettingsDocument original, DirectoryInfo fixture,
        CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture.CreateSubdirectory("worktrees"));
        _ = await roots.CreateCatalogAsync(token);
        var settings = original.Settings;
        var first = new WorkspaceSettings("first", roots.FirstRoot);
        var second = new WorkspaceSettings("second", roots.SecondRoot);
        var plain = new ProjectSettings("plain", [new("first", roots.PlainRoot)]);
        var repo = new ProjectSettings("repo", [first, second]);
        var valid = settings with { Projects = [repo, plain] };
        var preview = await store.ValidateDraftAsync(original with { Settings = valid }, token);
        Assert(preview.Catalog.Targets.Select(target => target.Head).SequenceEqual(["refs/heads/task-a", "refs/heads/task-b", null]),
            "The validated list includes only the two registered branches and the ordinary directory.");
        var bytes = await File.ReadAllBytesAsync(original.FilePath, token);
        await InvalidAsync(settings with { Projects = [] }, "projects");
        await InvalidAsync(settings with { Projects = [new("repo", [])] }, "projects[0].workspaces");
        await InvalidAsync(settings with { Projects = [repo, repo] }, "projects[1].id");
        await InvalidAsync(settings with { Projects = [new("bad name", [first])] }, "projects[0].id");
        await InvalidAsync(settings with { Projects = [new("repo", [first, first])] }, "workspaces[1].id");
        var nested = Directory.CreateDirectory(Path.Combine(roots.FirstRoot, "nested"));
        foreach (var path in new[] { roots.FirstRoot, nested.FullName, Path.Combine(roots.FirstRoot, ".git"),
            Path.GetDirectoryName(original.FilePath)!, fixture.CreateSubdirectory(".ssh").FullName })
        {
            await InvalidAsync(settings with { Projects = [repo, new("other", [new("x", path)])] }, "projects[1].workspaces[0].root");
        }
        await InvalidAsync(valid with { RecoveryDirectory = Path.Combine(roots.SecondRoot, "recovery") }, "workspaces[1].root");
        await InvalidAsync(valid with
        {
            Authentication = new("CloudflareAccess", "https://mcp.example.test", "fixture", "audience"),
            Tunnel = new(true, null, Path.Combine(roots.PlainRoot, "secret"))
        }, "projects[1].workspaces[0].root");
        var unrelated = fixture.CreateSubdirectory("unrelated").FullName;
        await WorkspaceFixture.GitAsync(unrelated, token, "init", "-q");
        await InvalidAsync(settings with { Projects = [new("repo", [first, second with { Root = unrelated }])] }, "workspaces[1].root");
        var broken = fixture.CreateSubdirectory("broken").FullName;
        await File.WriteAllTextAsync(Path.Combine(broken, ".git"), "gitdir: ../missing", token);
        await InvalidAsync(settings with { Projects = [new("repo", [first with { Root = broken }])] }, "workspaces[0].root");
        File.Copy(Path.Combine(roots.FirstRoot, ".git"), Path.Combine(broken, ".git"), overwrite: true);
        await InvalidAsync(settings with { Projects = [new("repo", [first with { Root = broken }])] }, "workspaces[0].root");

        var oldFile = Path.Combine(fixture.FullName, "v2.json");
        const string old = """{"schemaVersion":2,"projectRoot":"./project","authentication":{"mode":"Local"}}""";
        await File.WriteAllTextAsync(oldFile, old, token);
        try
        {
            await store.ReadSettingsAsync(oldFile, fixture.FullName, token);
            throw new InvalidOperationException("An old configuration must require explicit conversion.");
        }
        catch (ConfigurationException error) when (error.Message.Contains("projects[].workspaces[].root", StringComparison.Ordinal)) { }
        Assert(await File.ReadAllTextAsync(oldFile, token) == old, "Reading v2 preserves the original settings.");
        var invalidFile = Path.Combine(fixture.FullName, "invalid.json");
        foreach (var json in new[]
        {
            """{"schemaVersion":3,"projects":[null],"authentication":{"mode":"Local"}}""",
            """{"schemaVersion":3,"projects":[{"id":"x","workspaces":[null]}],"authentication":{"mode":"Local"}}""",
            """{"schemaVersion":3,"projectRoot":"./project","projects":[],"authentication":{"mode":"Local"}}""",
            """{"schemaVersion":3,"projects":[],"projects":[],"authentication":{"mode":"Local"}}"""
        })
        {
            await File.WriteAllTextAsync(invalidFile, json, token);
            try
            {
                await store.ReadSettingsAsync(invalidFile, fixture.FullName, token);
                throw new InvalidOperationException("Malformed v3 settings were accepted as an editable document.");
            }
            catch (ConfigurationException) { }
        }
        await CheckPortConflictAsync(store, original, fixture, token);

        async Task InvalidAsync(McpSettings invalid, string field)
        {
            try
            {
                await store.SaveSettingsAsync(original with { Settings = invalid }, token);
                throw new InvalidOperationException($"Invalid {field} was saved.");
            }
            catch (ConfigurationException error) when (error.Message.Contains(field, StringComparison.Ordinal)) { }
            Assert((await File.ReadAllBytesAsync(original.FilePath, token)).SequenceEqual(bytes),
                $"Rejecting {field} left the previous configuration intact.");
        }
    }

    private static async Task CheckPortConflictAsync(ConfigurationStore store, SettingsDocument original, DirectoryInfo fixture,
        CancellationToken token)
    {
        var first = await store.ValidateDraftAsync(original, token);
        await using var active = await McpRuntime.StartAsync(first, 0, token);
        var otherFile = Path.Combine(Path.GetDirectoryName(original.FilePath)!, "contender.json");
        var second = original.Settings with
        {
            Port = active.Address.Port == 8100 ? 8101 : 8100,
            RecoveryDirectory = "../alternate-history"
        };
        await store.SaveSettingsAsync(new(otherFile, second, null), token);
        var contender = await store.LoadAsync(otherFile, fixture.FullName, token);
        try
        {
            await using var rejected = await McpRuntime.StartAsync(contender, token);
            throw new InvalidOperationException("Changing port and history directory bypassed workspace ownership.");
        }
        catch (WorkspaceBusyException error) when (error.Key == new WorkspaceKey("default", "main")) { }
        await active.DisposeAsync();
        await using var successor = await McpRuntime.StartAsync(contender, 0, token);
        Assert(successor.Address.Port > 0, "After shutdown the second configuration can acquire the workspace.");
    }
}
