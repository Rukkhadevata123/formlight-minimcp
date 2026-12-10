using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Recovery;
using MiniMcp.Web;
using static Check;

internal static partial class ManagementChecks
{
    internal static async Task CheckSettingsRecoveryAsync(ConfigurationStore store, string file, DirectoryInfo fixture, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(file)!;
        await using var controller = new RuntimeController(store, file, directory, new HostLifetime(token),
            (config, ct, id, logToolCall) => McpRuntime.StartAsync(config, 0, ct, id, logToolCall: logToolCall));
        var original = await controller.OpenDraftAsync(file, token);
        var secondProject = fixture.CreateSubdirectory("project B").FullName;
        var otherFile = Path.Combine(directory, "another.json");
        var fresh = await controller.OpenDraftAsync(otherFile, token);
        Assert(fresh.Revision is null && !File.Exists(otherFile) && controller.SelectedFile == file,
            "Opening a missing draft neither creates it nor changes the selected file.");

        var draft = fresh with { Settings = original.Settings with { ProjectRoot = secondProject } };
        var preview = await controller.CheckDraftAsync(draft, token);
        Assert(preview.ProjectRoot == secondProject && !File.Exists(otherFile), "Checking a draft has no disk side effect.");
        await controller.StartRunAsync(null);
        var active = controller.Snapshot;
        var live = await SessionAsync(RecoveryScope.From(active));
        Assert(live.ProjectRoot == active.Target!.ProjectRoot, "History uses the live runtime's project.");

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
        var maintenance = await SessionAsync(stopped);
        Assert(maintenance.ProjectRoot == secondProject && ReferenceEquals(maintenance, await SessionAsync(stopped)),
            "Stopped tabs share one maintenance session for the saved project.");
        await File.AppendAllTextAsync(otherFile, "\n", token);
        Assert(!ReferenceEquals(maintenance, await SessionAsync(stopped)), "An external revision invalidates offline preparations.");

        var invalidBash = draft.Settings with { BashPath = "../missing-bash" };
        await File.WriteAllBytesAsync(otherFile, ConfigurationStore.ExportSettings(invalidBash), token);
        Assert((await SessionAsync(stopped)).ProjectRoot == secondProject, "Offline history works without the listener's shell.");
        await File.WriteAllBytesAsync(otherFile, ConfigurationStore.ExportSettings(draft.Settings), token);
        await controller.StartRunAsync(active.RunId);
        Assert(controller.Snapshot.RunId != active.RunId && controller.Snapshot.Target!.ProjectRoot == secondProject
            && controller.Snapshot.PendingChanges.IsEmpty, "The new run applies the selected file.");
        try
        {
            await SessionAsync(stopped);
            throw new IOException("An obsolete offline scope was accepted after start.");
        }
        catch (InvalidOperationException) { }

        Task<LocalRecoverySession> SessionAsync(RecoveryScope scope)
        {
            return controller.WithRecoveryAsync(scope, (session, _) => Task.FromResult(session), token);
        }
    }
}
