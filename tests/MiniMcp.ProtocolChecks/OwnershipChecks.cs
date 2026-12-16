using System.Diagnostics;
using System.Globalization;
using MiniMcp.Configuration;
using MiniMcp.Recovery;
using MiniMcp.Services.Patching;
using MiniMcp.Services.Processes;
using MiniMcp.Services.Workspace;
using static Check;
using static WorkspaceFixture;

internal static class OwnershipChecks
{
    private static readonly SessionCaller Caller = new("local");
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private const string Patch = "*** Begin Patch\n*** Add File: offline.txt\n+local\n*** End Patch";

    internal static async Task RunAsync(DirectoryInfo fixture, CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture);
        _ = await roots.CreateCatalogAsync(token);

        var store = new ConfigurationStore();
        var remote = await SaveAsync("host-a", roots.FirstRoot);
        var local = await SaveAsync("host-b", roots.FirstRoot);
        var catalog = await CatalogAsync(local);
        var history = LocalRecoverySession.Open(store, local);
        await using (var initial = Writer(catalog))
        {
            var session = await initial.OpenAsync(Plain, First, Caller, SessionAccess.Patch, token);
            var result = await session.ApplyPatch(Patch, false, token).Completion;
            Assert(result.Patch is { RecordVerified: true }, "Seed an independent offline record.");
        }
        var id = (await history.ListAsync(token)).Single().ChangeId;
        var preview = await history.PrepareAsync(id, token);

        await using (var host = new OwnershipHost(remote.FilePath, "shell"))
        {
            await host.ExpectAsync("running", token);
            await ExpectBusyAsync(catalog);
            await CheckReadOnlyAsync(catalog, token);
            await CheckStandaloneAsync(store, local, history, preview, token);
            await CheckRollbackAsync(roots, local, token);
            await host.StopRuntimeAsync(token);
            var restored = await history.RestoreAsync(preview, token);
            Assert(restored.SourceChangeId == id && !File.Exists(Path.Combine(roots.FirstRoot, "offline.txt")),
                "Offline confirmation can acquire ownership after the runtime stops in a still-live host.");
            await using var successor = Writer(catalog);
            await ExpectBusyAsync(catalog);
        }

        await CheckPatchExitAsync(remote, catalog, store, token);
        var crash = await SaveAsync("host-crash", roots.PlainRoot);
        await CheckShellExitAsync(crash, await CatalogAsync(crash), token);
        await CheckRenameAsync(roots, token);

        Task<SettingsDocument> SaveAsync(string name, string root)
        {
            var settings = new McpSettings(2, root, new AuthenticationSettings("Local"),
                RecoveryDirectory: Path.Combine(fixture.FullName, name, "history"));
            return store.SaveSettingsAsync(new SettingsDocument(Path.Combine(fixture.FullName, name, "settings.json"),
                settings, null), token);
        }

        Task<WorkspaceCatalog> CatalogAsync(SettingsDocument document)
        {
            return WorkspaceCatalog.CreateAsync([new(Plain, [new(First, document.Settings.ProjectRoot)])],
                document.FilePath, document.Settings.RecoveryDirectory, token);
        }
    }

    private static ExecutionRuntime Writer(WorkspaceCatalog catalog)
    {
        return new ExecutionRuntime(catalog, BashExecutable.Find(null), 2, Idle);
    }

    private static async Task ExpectBusyAsync(WorkspaceCatalog catalog)
    {
        try
        {
            await using var unexpected = Writer(catalog);
        }
        catch (WorkspaceBusyException)
        {
            return;
        }
        throw new InvalidOperationException("Another writer acquired an occupied workspace.");
    }

    private static async Task CheckReadOnlyAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        await using var reader = new ExecutionRuntime(catalog, BashExecutable.Find(null), 2, Idle, readOnly: true);
        var session = await reader.OpenAsync(Plain, First, Caller, SessionAccess.ReadOnly, token);
        Assert((await session.ReadFile("target.txt", token: token).Completion).Value?.File.Content == "header\nbase\n",
            "An explicitly read-only host can inspect a busy workspace.");
        Assert((await session.Bash(": > rejected", token: token).Completion).Outcome == CallOutcome.Rejected
            && (await session.ApplyPatch(Patch, false, token).Completion).Outcome == CallOutcome.Rejected,
            "A read-only session cannot mutate the workspace.");
        foreach (var access in new[] { SessionAccess.Bash, SessionAccess.Patch })
        {
            try
            {
                await reader.OpenAsync(Plain, First, Caller, access, token);
                throw new InvalidOperationException("Read-only host granted write access.");
            }
            catch (WorkspaceException) { }
        }
        try
        {
            _ = reader.Recovery(Plain, First);
            throw new InvalidOperationException("Read-only host exposed a recovery writer.");
        }
        catch (WorkspaceException) { }
    }

    private static async Task CheckStandaloneAsync(ConfigurationStore store, SettingsDocument local,
        LocalRecoverySession history, LocalRecoveryPreparation preview, CancellationToken token)
    {
        var location = store.ResolveWorkspace(local.Settings, local.FilePath).Location;
        var workspace = new ProjectWorkspace(location.ProjectRoot, location.SettingsFile);
        var bash = new BashRunner(workspace, BashExecutable.Find(null), new BashActivity(), CancellationToken.None);
        var patches = new PatchService(workspace, new RecoveryStore(Guid.CreateVersion7(), location), CancellationToken.None);
        await DeniedAsync(() => bash.RunAsync(": > rejected", ".", 10, token));
        await DeniedAsync(() => patches.ApplyAsync("*** Begin Patch\n*** Add File: rejected\n+wrong\n*** End Patch", false, token));
        await DeniedAsync(() => history.RestoreAsync(preview, token));
        Assert(!File.Exists(Path.Combine(location.ProjectRoot, "rejected"))
            && await File.ReadAllTextAsync(Path.Combine(location.ProjectRoot, "offline.txt"), token) == "local\n"
            && (await history.ListAsync(token)).Length == 1, "Denied writes produced no files or records.");

        static async Task DeniedAsync(Func<Task> action)
        {
            try
            {
                await action();
                throw new InvalidOperationException("A standalone mutation bypassed workspace ownership.");
            }
            catch (WorkspaceBusyException) { }
        }
    }

    private static async Task CheckRollbackAsync(WorkspaceFixture roots, SettingsDocument local, CancellationToken token)
    {
        // Acquire the free worktree first to exercise partial startup rollback.
        var both = await WorkspaceCatalog.CreateAsync([new(Repo, [new(Second, roots.SecondRoot), new(First, roots.FirstRoot)])],
            local.FilePath, local.Settings.RecoveryDirectory, token);
        await ExpectBusyAsync(both);
        var other = await WorkspaceCatalog.CreateAsync([new(Repo, [new(Second, roots.SecondRoot)])],
            local.FilePath, local.Settings.RecoveryDirectory, token);
        await using var parallel = Writer(other);
        var session = await parallel.OpenAsync(Repo, Second, Caller, SessionAccess.Bash | SessionAccess.Patch, token);
        Assert((await session.ApplyPatch(Patch, false, token).Completion).Patch is { RecordVerified: true }
            && (await session.Bash("cat offline.txt", token: token).Completion).Value?.Stdout == "local\n",
            "The free worktree runs independently after startup rollback.");
    }

    private static async Task CheckPatchExitAsync(SettingsDocument owner, WorkspaceCatalog contender,
        ConfigurationStore store, CancellationToken token)
    {
        var history = LocalRecoverySession.Open(store, owner);
        var installed = Path.Combine(owner.Settings.ProjectRoot, "installing.txt");
        await using (var host = new OwnershipHost(owner.FilePath, "patch"))
        {
            await host.ExpectAsync("draining", token);
            await ExpectBusyAsync(contender);
            await host.StopRuntimeAsync(token);
            var row = (await history.ListAsync(token)).Single();
            Assert(row.State == "Committed", "Shutdown retained ownership until the final record was verified.");
            await history.RestoreAsync(await history.PrepareAsync(row.ChangeId, token), token);
        }
        Assert(!File.Exists(installed), "The clean restore resets the interrupted patch fixture.");
        await using (var host = new OwnershipHost(owner.FilePath, "patch"))
        {
            await host.ExpectAsync("draining", token);
            await host.CrashAsync(token);
        }
        var interrupted = (await history.ListAsync(token)).Single(row => row.State == "Applying");
        var review = await history.ReviewAsync(interrupted.ChangeId, token);
        Assert(review.Preparation is null && review.Preview.Blockers.Contains("RecordNotCommitted")
            && await File.ReadAllTextAsync(installed, token) == "installed\n",
            "A crashed install can leave changed bytes and a non-restorable pending record.");
        await using var next = Writer(contender);
        Assert(await File.ReadAllTextAsync(installed, token) == "installed\n",
            "Acquiring a released lease does not undo or replay interrupted work.");
    }

    private static async Task CheckShellExitAsync(SettingsDocument config, WorkspaceCatalog catalog, CancellationToken token)
    {
        var root = config.Settings.ProjectRoot;
        await using var host = new OwnershipHost(config.FilePath, "shell");
        await host.ExpectAsync("running", token);
        var pid = await File.ReadAllTextAsync(Path.Combine(root, "owner.pid"), token);
        using var child = Process.GetProcessById(int.Parse(pid, CultureInfo.InvariantCulture));
        Assert(!child.HasExited, "The child is alive before the crash.");
        await host.CrashAsync(token);
        try
        {
            if (OperatingSystem.IsLinux())
            {
                Assert(!child.HasExited, "A surviving descendant still owns its inherited directory handle.");
                await ExpectBusyAsync(catalog);
            }
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(root, "owner.go"), "", CancellationToken.None);
        }
        await child.WaitForExitAsync(token);
        Assert(File.Exists(Path.Combine(root, "owner.done")) == OperatingSystem.IsLinux(),
            "The Linux child ran to the release barrier. The Windows job terminated its child.");
        await using var next = Writer(catalog);
        var session = await next.OpenAsync(Plain, First, Caller, SessionAccess.Bash, token);
        Assert((await session.Bash("printf reclaimed", token: token).Completion).Value?.Stdout == "reclaimed",
            "The workspace is writable again after the owner and child exit.");
    }

    private static async Task CheckRenameAsync(WorkspaceFixture roots, CancellationToken token)
    {
        var original = await WorkspaceCatalog.CreateAsync([new(Repo, [new(First, roots.PlainRoot)])],
            roots.Settings, roots.Recovery, token);
        await using var run = Writer(original);
        var moved = roots.PlainRoot + "-moved";
        Directory.Move(roots.PlainRoot, moved);
        var renamed = await WorkspaceCatalog.CreateAsync([new(Plain, [new(Second, moved)])], roots.Settings, roots.Recovery, token);
        await ExpectBusyAsync(renamed);
    }
}
