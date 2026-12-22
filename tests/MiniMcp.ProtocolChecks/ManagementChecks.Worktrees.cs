using MiniMcp;
using MiniMcp.Configuration;
using Formlight.Execution;
using MiniMcp.Services.Workspace;
using MiniMcp.Web;
using static Check;
using static WorkspaceFixture;

internal static partial class ManagementChecks
{
    internal static async Task CheckWorktreesAsync(ConfigurationStore store, string settings, DirectoryInfo fixture, CancellationToken token)
    {
        using var roots = new WorkspaceFixture(fixture.CreateSubdirectory("worktrees"));
        _ = await roots.CreateCatalogAsync(token);
        var draft = await store.ReadSettingsAsync(settings, fixture.FullName, token);
        var project = new ProjectSettings("repo", [new("first", roots.FirstRoot), new("second", roots.SecondRoot)]);
        await store.SaveSettingsAsync(draft with { Settings = draft.Settings with { Projects = [project] } }, token);
        await using var controller = new RuntimeController(store, settings, fixture.FullName, new HostLifetime(token),
            (config, ct, id, log) => McpRuntime.StartAsync(config, 0, ct, id, writeLog: log));
        var source = new WorkspaceKey("repo", "first");
        var key = new WorkspaceKey("repo", "docs");
        var path = Path.Combine(fixture.FullName, "新 worktree");
        var initial = await controller.WorktreesAsync(token);
        var other = await controller.ReviewWorktreeAsync(initial, new("repo", "second"), token);
        Assert(other.Blocker is not null, "A manually registered worktree cannot be removed by MiniMcp.");
        await RefuseAsync(() => controller.RemoveWorktreeAsync(initial, other, token));
        await RefuseAsync(() => PreviewAsync("first", "new", path));
        await RefuseAsync(() => PreviewAsync("docs", "-b", path));
        await RefuseAsync(() => PreviewAsync("docs", "task-a", path));
        await RefuseAsync(() => PreviewAsync("docs", "topic/docs", Path.Combine(roots.FirstRoot, "inside")));
        await RefuseAsync(() => PreviewAsync("docs", "topic/docs", Path.Combine(initial.Document.FilePath, "inside")));
        var plan = await PreviewAsync("docs", "topic/docs", path);
        Assert(!Directory.Exists(path) && plan.Commit == await GitAsync(roots.FirstRoot, token, "rev-parse", "HEAD"),
            "Preview pins a commit without creating the directory.");
        Directory.CreateDirectory(path);
        await RefuseAsync(() => controller.CreateWorktreeAsync(initial, plan, token));
        Assert(Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any(), "A pre-existing empty directory survives.");
        Directory.Delete(path);
        await GitAsync(roots.FirstRoot, token, "switch", "-q", "-c", "different");
        await RefuseAsync(() => controller.CreateWorktreeAsync(initial, plan, token));
        await GitAsync(roots.FirstRoot, token, "switch", "-q", "task-a");
        await controller.StartRunAsync(null);
        Assert(controller.Snapshot.Status == RuntimeStatus.Running, "Start the source workspaces.");
        await controller.CreateWorktreeAsync(initial, plan, token);
        var created = await controller.WorktreesAsync(token);
        Assert(created.Targets.Single(t => t.Key == key).Head == "refs/heads/topic/docs"
            && File.Exists(Path.Combine(path, "target.txt")) && !File.Exists(Path.Combine(path, "README.md"))
            && controller.Snapshot.Target!.Workspaces.Length == 2 && !controller.Snapshot.PendingChanges.IsEmpty,
            "Creation checks out only committed files. The running catalog stays pinned.");
        await RefuseAsync(() => controller.CreateWorktreeAsync(initial, plan, token));
        await controller.RestartAsync(controller.Snapshot.RunId, created.Version);
        Assert(controller.Snapshot.Target!.Workspaces.Any(t => t.Key == key), "Restart applies the new worktree.");
        var clean = await InspectAsync();
        Assert(clean.Blocker is null && clean.Unmerged == 0, $"The saved receipt survives a reload: {clean.Blocker}");
        await RefuseAsync(() => controller.RemoveWorktreeAsync(created, clean, token));
        await RefuseAsync(() => store.RemoveWorktreeAsync(created.Document, clean, token));
        await controller.StopRunAsync(controller.Snapshot.RunId);

        var target = Path.Combine(path, "target.txt");
        await File.AppendAllTextAsync(target, "new line\n", token);
        var dirty = await InspectAsync();
        Assert(dirty.Blocker is not null && dirty.Diff.Contains("+new line"), "Review shows changes and prevents removal.");
        await RejectStaleRemovalAsync();
        await GitAsync(path, token, "add", "target.txt");
        await RejectStaleRemovalAsync();
        await GitAsync(path, token, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "keep");
        await RejectStaleRemovalAsync();
        clean = await InspectAsync();
        Assert(clean.Unmerged == 1 && clean.Blocker is null && clean.Diff.Contains("+new line"),
            "An unmerged commit is visible and the branch must survive cleanup.");
        var file = Path.Combine(path, "notes.txt");
        await File.WriteAllTextAsync(file, "important", token);
        await RejectStaleRemovalAsync();
        await File.AppendAllTextAsync(Path.Combine(roots.MainRoot, ".git", "info", "exclude"), "\nnotes.txt\n", token);
        Assert((await InspectAsync()).Blocker?.Contains("忽略") == true, "Ignored data is identified separately.");
        await RejectStaleRemovalAsync();
        Assert(await File.ReadAllTextAsync(file, token) == "important", "Untracked and ignored files survive.");
        File.Delete(file);
        await GitAsync(path, token, "update-index", "--assume-unchanged", "target.txt");
        await File.AppendAllTextAsync(target, "hidden\n", token);
        await RejectStaleRemovalAsync();
        await GitAsync(path, token, "update-index", "--no-assume-unchanged", "target.txt");
        await GitAsync(path, token, "restore", "--", "target.txt");
        await GitAsync(roots.MainRoot, token, "worktree", "lock", path);
        await RejectStaleRemovalAsync();
        await GitAsync(roots.MainRoot, token, "worktree", "unlock", path);
        var moved = path + "-original";
        Directory.Move(path, moved);
        Directory.CreateDirectory(path);
        File.Copy(Path.Combine(moved, ".git"), Path.Combine(path, ".git"));
        Assert((await InspectAsync()).Receipt is null, "A copied Git file does not transfer directory ownership.");
        await RejectStaleRemovalAsync();
        File.Delete(Path.Combine(path, ".git"));
        Directory.Delete(path);
        Directory.Move(moved, path);
        var owner = Directory.GetFiles(Path.GetDirectoryName(settings)!, ".minimcp-worktree-*.json").Single();
        File.Move(owner, owner + ".offline");
        await RejectStaleRemovalAsync();
        File.Move(owner + ".offline", owner);
        await File.AppendAllTextAsync(settings, "\n", token);
        await RejectStaleRemovalAsync();
        created = await controller.WorktreesAsync(token);
        clean = await InspectAsync();
        var removed = await controller.RemoveWorktreeAsync(created, clean, token);
        Assert(removed.Removed && !Directory.Exists(path) && !File.Exists(owner)
            && (await controller.WorktreesAsync(token)).Targets.Length == 2
            && await GitAsync(roots.MainRoot, token, "rev-parse", "refs/heads/topic/docs") == clean.Commit
            && File.Exists(Path.Combine(roots.FirstRoot, "README.md")), $"Only the managed checkout was removed. {removed.Message}");
        await CheckRegistrationConflictAsync(controller, roots, fixture, settings, source, token);

        Task<WorktreeCreation> PreviewAsync(string id, string branch, string root)
        {
            return controller.PreviewWorktreeAsync(initial, source, id, branch, root, token);
        }

        Task<WorktreeReview> InspectAsync()
        {
            return controller.ReviewWorktreeAsync(created, key, token);
        }

        async Task RejectStaleRemovalAsync()
        {
            await RefuseAsync(() => controller.RemoveWorktreeAsync(created, clean, token));
            Assert(Directory.Exists(path), "A stale or unsafe removal preserves the directory.");
        }
    }

    private static async Task CheckRegistrationConflictAsync(RuntimeController controller, WorkspaceFixture roots,
        DirectoryInfo fixture, string settings, WorkspaceKey source, CancellationToken token)
    {
        // A real post-checkout hook simulates another editor saving between Git and the config write.
        var hooks = fixture.CreateSubdirectory("hooks").FullName;
        var hook = Path.Combine(hooks, "post-checkout");
        var relative = Path.GetRelativePath(fixture.FullName, settings).Replace('\\', '/');
        await File.WriteAllTextAsync(hook, $"#!/bin/sh\nprintf '\\n' >> '../{relative}'\n", token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await GitAsync(roots.MainRoot, token, "config", "core.hooksPath", hooks);
        var context = await controller.WorktreesAsync(token);
        var path = Path.Combine(fixture.FullName, "pending");
        var preview = await controller.PreviewWorktreeAsync(context, source, "pending", "topic/pending", path, token);
        try
        {
            await controller.CreateWorktreeAsync(context, preview, token);
            throw new InvalidOperationException("Registration overwrote another editor's revision.");
        }
        catch (WorkspaceException error) when (error.Message.Contains(path) && error.Message.Contains("topic/pending")) { }
        Assert(File.Exists(Path.Combine(path, "target.txt"))
            && await GitAsync(path, token, "branch", "--show-current") == "topic/pending"
            && (await controller.WorktreesAsync(token)).Targets.Length == 2,
            "Failed registration reports the surviving checkout and preserves the saved configuration.");
    }

    private static async Task RefuseAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error) when (error is WorkspaceException or ConfigurationConflictException) { return; }
        throw new InvalidOperationException("Unsafe worktree action was accepted.");
    }
}
