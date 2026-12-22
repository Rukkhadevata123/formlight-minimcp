using MiniMcp;
using MiniMcp.Configuration;
using Formlight.Execution.Recovery;
using Formlight.Execution.Processes;
using Formlight.Execution;
using MiniMcp.Web;
using static Check;

internal static partial class ManagementChecks
{
    internal static async Task CheckSettingsRecoveryAsync(ConfigurationStore store, string file, DirectoryInfo fixture, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(file)!;
        await using var controller = new RuntimeController(store, file, directory, new HostLifetime(token),
            (config, ct, id, writeLog) => McpRuntime.StartAsync(config, 0, ct, id, writeLog: writeLog));
        var original = await controller.OpenDraftAsync(file, token);
        var secondProject = fixture.CreateSubdirectory("project B").FullName;
        var otherFile = Path.Combine(directory, "another.json");
        var fresh = await controller.OpenDraftAsync(otherFile, token);
        Assert(fresh.Revision is null && !File.Exists(otherFile) && controller.SelectedFile == file,
            "Opening a missing draft neither creates it nor changes the selected file.");

        var draft = fresh with { Settings = original.Settings with { Projects = [new("default", [new("main", secondProject)])] } };
        var preview = await controller.CheckDraftAsync(draft, token);
        Assert(preview.Workspaces.Single().Root == secondProject && !File.Exists(otherFile), "Checking a draft has no disk side effect.");
        await controller.StartRunAsync(null);
        var active = controller.Snapshot;
        var live = await SessionAsync(RecoveryScope.From(active));
        Assert(live.ProjectRoot == active.Target!.Workspaces.Single().Root, "History uses the live runtime's project.");

        await controller.SaveDraftAsync(draft, active.SettingsVersion, token);
        var pending = controller.Snapshot;
        Assert(pending.RunId == active.RunId && pending.Target == active.Target && pending.PendingChanges.Length == 2,
            "Selecting a new file and project broadcasts both differences without changing the run.");
        Assert(ReferenceEquals(live, await SessionAsync(RecoveryScope.From(pending))), "A save does not replace live recovery.");
        try
        {
            await controller.SaveDraftAsync(original, active.SettingsVersion, token);
            throw new InvalidOperationException("A stale tab changed the selected file.");
        }
        catch (ConfigurationConflictException) { }
        await controller.RestartAsync(active.RunId, active.SettingsVersion);
        Assert(controller.Snapshot == pending, "A restart request for an older settings version is ignored.");

        await controller.StopRunAsync(active.RunId);
        var stopped = RecoveryScope.From(controller.Snapshot);
        var key = new WorkspaceKey("default", "main");
        var catalog = await store.ResolveWorkspacesAsync(draft, token);
        Guid changeId;
        await using (var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null), 1, TimeSpan.FromMinutes(1)))
        {
            var session = await runtime.OpenAsync(new("default"), new("main"), new("owner"), SessionAccess.Patch, token);
            var written = await session.ApplyPatch("*** Begin Patch\n*** Add File: review.txt\n+original\n*** End Patch", false, token).Completion;
            changeId = written.Value!.Commit!.ChangeId;
        }
        var maintenance = await SessionAsync(stopped);
        Assert(maintenance.ProjectRoot == secondProject && ReferenceEquals(maintenance, await SessionAsync(stopped)),
            "Stopped tabs share one maintenance session for the saved project.");
        var review = await maintenance.PrepareAsync(changeId, token);
        await File.AppendAllTextAsync(otherFile, "\n", token);
        Assert(!ReferenceEquals(maintenance, await SessionAsync(stopped)), "An external revision invalidates offline preparations.");
        try
        {
            await controller.WithRecoveryAsync(stopped, key, (session, ct) => session.RestoreAsync(review, ct), token);
            throw new IOException("A review survived a change of the saved revision.");
        }
        catch (InvalidOperationException) { }
        Assert(await File.ReadAllTextAsync(Path.Combine(secondProject, "review.txt"), token) == "original\n",
            "A stale offline confirmation leaves the disk unchanged.");

        var invalidBash = draft.Settings with { BashPath = "../missing-bash" };
        await File.WriteAllBytesAsync(otherFile, ConfigurationStore.ExportSettings(invalidBash), token);
        Assert((await SessionAsync(stopped)).ProjectRoot == secondProject, "Offline history works without the listener's shell.");
        await File.WriteAllBytesAsync(otherFile, ConfigurationStore.ExportSettings(draft.Settings), token);
        var beforeStart = await (await SessionAsync(stopped)).PrepareAsync(changeId, token);
        await controller.StartRunAsync(active.RunId);
        Assert(controller.Snapshot.RunId != active.RunId && controller.Snapshot.Target!.Workspaces.Single().Root == secondProject
            && controller.Snapshot.PendingChanges.IsEmpty, "The new run applies the selected file.");
        try
        {
            await SessionAsync(stopped);
            throw new IOException("An obsolete offline scope was accepted after start.");
        }
        catch (InvalidOperationException) { }
        try
        {
            await controller.WithRecoveryAsync(RecoveryScope.From(controller.Snapshot), key,
                (session, ct) => session.RestoreAsync(beforeStart, ct), token);
            throw new IOException("The new runtime accepted a confirmation from offline maintenance.");
        }
        catch (InvalidOperationException) { }
        Assert(File.Exists(Path.Combine(secondProject, "review.txt")), "Restart invalidated the confirmation without writing.");

        Task<LocalRecoverySession> SessionAsync(RecoveryScope scope)
        {
            return controller.WithRecoveryAsync(scope, new("default", "main"), (session, _) => Task.FromResult(session), token);
        }
    }
}
