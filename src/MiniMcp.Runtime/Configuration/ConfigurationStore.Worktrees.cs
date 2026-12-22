using Formlight.Execution;
using MiniMcp.Services.Workspace;
using static MiniMcp.Services.Workspace.ManagedWorktree;

namespace MiniMcp.Configuration;

/// <summary>The saved configuration and the exact outcome of the separate Git removal.</summary>
public sealed record WorktreeRemoval(SettingsDocument Document, bool Removed, string Message);

public sealed partial class ConfigurationStore
{
    // Previews never authorize unsaved rows. A different tab or host may have replaced the file.
    private async Task<(SettingsDocument Document, WorkspaceCatalog Catalog)> WorktreeCatalogAsync(
        SettingsDocument expected, CancellationToken token)
    {
        var current = await ReadSettingsAsync(expected.FilePath, Path.GetDirectoryName(expected.FilePath)!, token);
        return current.Revision == expected.Revision ? (current, await ResolveWorkspacesAsync(current, token))
            : throw new ConfigurationConflictException();
    }

    /// <summary>Checks an unused directory and branch, and pins the selected checkout's exact HEAD.</summary>
    public async Task<WorktreeCreation> PreviewWorktreeAsync(SettingsDocument expected, WorkspaceKey source,
        string workspaceId, string branch, string path, CancellationToken token)
    {
        var (current, catalog) = await WorktreeCatalogAsync(expected, token);
        return await PlanCreationAsync(catalog, current.FilePath, source, workspaceId, branch, path, token);
    }

    private static async Task<WorktreeCreation> PlanCreationAsync(WorkspaceCatalog catalog, string settings, WorkspaceKey source,
        string workspaceId, string branch, string path, CancellationToken token)
    {
        var original = catalog.GetWorkspace(source);
        var key = new WorkspaceKey(source.ProjectId, workspaceId);
        if (!WorkspaceCatalog.ValidId(workspaceId) || catalog.Targets.Any(t => t.Key == key))
            throw new WorkspaceException("请使用本项目内尚未登记的有效工作区 ID。");
        var root = Path.TrimEndingDirectorySeparator(ResolveRelativeTo(path, settings, "worktree"));
        ProjectWorkspace.ValidateRootPath(root);
        catalog.CheckLocation(root);
        if (Path.Exists(root) || Path.GetDirectoryName(root) is not { } parent || !Directory.Exists(parent))
            throw new WorkspaceException("目标目录必须尚不存在，且父目录已存在。");
        var head = await original.CurrentHeadAsync(token)
            ?? throw new WorkspaceException("起点必须是 Git 工作区。");
        var common = await GitWorktree.CommonDirectoryAsync(original.Root, token);
        ProjectWorkspace.RejectLinksInPath(common);
        if (ProjectWorkspace.ContainsPath(common, root) || ProjectWorkspace.ContainsPath(root, common))
            throw new WorkspaceException("目标目录不能与 Git 管理目录重叠。");
        if (string.IsNullOrWhiteSpace(branch) || branch.StartsWith('-') || branch.StartsWith("refs/", StringComparison.Ordinal)
            || branch.Contains('\0') || branch.Contains("@{", StringComparison.Ordinal))
        {
            throw new WorkspaceException("请输入新的 Git 分支短名。");
        }
        var valid = await GitWorktree.QueryAsync(original.Root, token, "check-ref-format", "--branch", branch);
        if (valid.ExitStatus.ExitCode != 0 || valid.StandardOutput.TrimEnd('\r', '\n') != branch)
            throw new WorkspaceException("Git 分支名无效。");
        if (await BranchExistsAsync(original.Root, branch, token))
            throw new WorkspaceException("分支已存在。请换一个新分支名。");
        var commit = await CommitAsync(original.Root, token);
        return new WorktreeCreation(source, original.Root, head, commit, key, branch, root)
        {
            SourceIdentity = original.Identity,
            RepositoryIdentity = WorkspaceStorage.DirectoryIdentity(common),
            ParentIdentity = WorkspaceStorage.DirectoryIdentity(parent)
        };
    }

    /// <summary>Creates the confirmed branch and checkout, then saves the validated registration.</summary>
    public async Task<SettingsDocument> CreateWorktreeAsync(SettingsDocument expected, WorktreeCreation preview,
        CancellationToken token)
    {
        var (document, catalog) = await WorktreeCatalogAsync(expected, token);
        var plan = await PlanCreationAsync(catalog, document.FilePath, preview.Source, preview.Key.WorkspaceId,
            preview.Branch, preview.Root, token);
        if (plan != preview)
            throw new WorkspaceException("仓库、目录身份、分支或起点提交已改变。请重新预览。");
        var project = document.Settings.Projects.Single(p => p.Id == plan.Key.ProjectId);
        var next = ReplaceProject(document, project, project with
        {
            Workspaces = project.Workspaces.Add(new(plan.Key.WorkspaceId, plan.Root))
        });
        _ = ExportSettings(next.Settings);
        catalog.GetWorkspace(plan.Source).VerifyIdentity();
        if (WorkspaceStorage.DirectoryIdentity(Path.GetDirectoryName(plan.Root)!) != plan.ParentIdentity)
            throw new WorkspaceException("目标父目录已被替换。请重新预览。");
        token.ThrowIfCancellationRequested();
        // Git also accepts existing empty directories. Reserve this new path exclusively first.
        if (!WorkspaceStorage.CreateDirectory(plan.Root))
            throw new WorkspaceException("目标目录已被占用。");
        try
        {
            var created = WorkspaceStorage.DirectoryIdentity(plan.Root);
            await GitAsync(plan.SourceRoot, token, "worktree", "add", "--quiet", "--no-track", "-b", plan.Branch,
                "--", plan.Root, plan.Commit);
            await RecordAsync(plan, document.FilePath, created, token);
            return await SaveSettingsAsync(next, token);
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException
            or ConfigurationException or OperationCanceledException or ArgumentException)
        {
            var directory = Path.Exists(plan.Root) ? "存在" : "不存在";
            var branch = "待核对";
            try
            {
                branch = await BranchExistsAsync(plan.SourceRoot, plan.Branch, CancellationToken.None) ? "存在" : "不存在";
            }
            catch (WorkspaceException) { }
            throw new WorkspaceException($"创建或登记未完成。目录 {plan.Root} {directory}，分支 {plan.Branch} {branch}。"
                + $"请核对 git worktree list 和已保存配置，已有文件不会自动删除。{error.Message}");
        }
    }

    /// <summary>Inspects a saved workspace without taking a writer lease or changing its index.</summary>
    public async Task<WorktreeReview> ReviewWorktreeAsync(SettingsDocument expected, WorkspaceKey key, CancellationToken token)
    {
        var (document, catalog) = await WorktreeCatalogAsync(expected, token);
        return await InspectAsync(catalog, document.FilePath, key, token);
    }

    /// <summary>Rechecks ownership and cleanliness, unregisters, then asks Git to remove only the checkout.</summary>
    public async Task<WorktreeRemoval> RemoveWorktreeAsync(SettingsDocument expected, WorktreeReview preview, CancellationToken token)
    {
        var (document, catalog) = await WorktreeCatalogAsync(expected, token);
        var workspace = catalog.GetWorkspace(preview.Key);
        // A running listener owns its directories for the entire run, including session admission and drain.
        using var writer = catalog.ReserveForMaintenance(preview.Key);
        var review = await InspectAsync(catalog, document.FilePath, preview.Key, token);
        if (review.Blocker is not null)
            throw new WorkspaceException(review.Blocker);
        if (review != preview || review.SourceRoot is null || review.ReceiptFile is null)
            throw new WorkspaceException("工作区与确认时不一致，请重新检查。");

        var project = document.Settings.Projects.Single(p => p.Id == review.Key.ProjectId);
        var next = ReplaceProject(document, project, project with
        {
            Workspaces = project.Workspaces.RemoveAll(w => w.Id == review.Key.WorkspaceId)
        });
        // Refuse to remove a directory if its registration cannot be saved. From here on, report
        // the published revision even if Git refuses the operation. Never revert over a newer draft.
        var saved = await SaveSettingsAsync(next, token);
        try
        {
            var current = await ReadSettingsAsync(saved.FilePath, Path.GetDirectoryName(saved.FilePath)!, CancellationToken.None);
            if (current.Revision != saved.Revision || await InspectAsync(catalog, document.FilePath, review.Key, CancellationToken.None) != review)
                throw new WorkspaceException("配置、工作区或文件状态已变化。");
            workspace.VerifyIdentity();
            await GitAsync(review.SourceRoot, CancellationToken.None, "worktree", "remove", "--", review.Root);
            if (Path.Exists(review.Root))
                throw new WorkspaceException("目标路径仍存在。");
            File.Delete(review.ReceiptFile);
            return new(saved, true, $"已解除登记并移除 {review.Root}。分支和恢复记录已保留。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException
            or ArgumentException or ConfigurationException or System.Text.Json.JsonException)
        {
            var state = Path.Exists(review.Root) ? "仍存在" : "已不存在";
            return new(saved, false, $"已解除登记，清理未全部完成。目录 {review.Root} {state}。"
                + $"请核对 git worktree list、分支和恢复记录。{error.Message}");
        }
    }

    private static SettingsDocument ReplaceProject(SettingsDocument document, ProjectSettings previous, ProjectSettings next)
    {
        return document with { Settings = document.Settings with { Projects = document.Settings.Projects.Replace(previous, next) } };
    }
}
