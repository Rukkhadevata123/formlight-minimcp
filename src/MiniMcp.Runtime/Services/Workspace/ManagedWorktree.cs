using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiniMcp.Recovery;

namespace MiniMcp.Services.Workspace;

/// <summary>Creation preview pinned to the selected checkout, configuration and starting commit.</summary>
public sealed record WorktreeCreation(WorkspaceKey Source, string SourceRoot, string? SourceHead, string Commit,
    WorkspaceKey Key, string Branch, string Root)
{
    [JsonInclude] internal RecoveryFileIdentity SourceIdentity { get; init; }
    [JsonInclude] internal RecoveryFileIdentity ParentIdentity { get; init; }
    [JsonInclude] internal RecoveryFileIdentity RepositoryIdentity { get; init; }
}

/// <summary>Local review of a registered checkout. Only a clean, owned checkout can be removed.</summary>
public sealed record WorktreeReview(WorkspaceKey Key, string Root, string? Head, string Commit,
    string Changes, string Diff, string? BaseReference, int? Unmerged, string? Blocker)
{
    internal WorktreeReceipt? Receipt { get; init; }
    internal string? ReceiptFile { get; init; }
    internal string? SourceRoot { get; init; }
}

// The local receipt is outside all checkouts. Its random identifier lives only in the linked Git admin
// directory, which Git retires on removal. A copied checkout or re-used path cannot inherit ownership.
internal sealed record WorktreeReceipt(WorktreeCreation Creation, RecoveryFileIdentity Directory,
    RecoveryFileIdentity Admin, Guid Id);

internal static class ManagedWorktree
{
    private const string Marker = "minimcp-worktree-id";

    internal static async Task<string> GitAsync(string root, CancellationToken token, params string[] args)
    {
        var result = await GitWorktree.QueryAsync(root, token, args);
        return result.ExitStatus.ExitCode == 0 ? result.StandardOutput.TrimEnd('\r', '\n')
            : throw new WorkspaceException($"Git {args[0]} 未完成。请核对仓库状态、权限和 git worktree list。");
    }

    internal static Task<string> CommitAsync(string root, CancellationToken token)
    {
        return GitAsync(root, token, "rev-parse", "--verify", "HEAD^{commit}");
    }

    internal static async Task<bool> BranchExistsAsync(string root, string branch, CancellationToken token)
    {
        var result = await GitWorktree.QueryAsync(root, token, "show-ref", "--verify", "--quiet", "refs/heads/" + branch);
        return result.ExitStatus.ExitCode switch
        {
            0 => true,
            1 => false,
            _ => throw new WorkspaceException("无法检查目标分支。")
        };
    }

    internal static async Task<WorktreeReview> InspectAsync(WorkspaceCatalog catalog, WorkspaceKey key, CancellationToken token)
    {
        var workspace = catalog.Resolve(key).Workspace;
        var root = workspace.Root;
        var revision = await workspace.CaptureRevisionAsync(token);
        if (revision.Head is null)
            throw new WorkspaceException("请选择 Git 工作区。");
        var target = new WorkspaceTarget(key, root, revision.Head);
        var commit = await CommitAsync(root, token);
        var ownership = await ReadReceiptAsync(catalog, target, token);
        var creation = ownership?.Receipt.Creation;
        var baseline = creation?.Commit ?? commit;
        var diff = await GitWorktree.ReportAsync(root, token, "-c", "core.quotePath=false", "diff", "--no-ext-diff",
            "--no-textconv", "--no-color", "--stat=100,60,50", "--patch", baseline, "--");
        var changes = await GitWorktree.ReportAsync(root, token, "-c", "core.quotePath=false", "status", "--porcelain=v1",
            "--untracked-files=all", "--ignored=matching", "--ignore-submodules=none");
        var review = new WorktreeReview(key, root, revision.Head, commit, changes, diff,
            null, null, "仅可移除本管理端创建并能核实归属的关联工作区。");
        if (creation is null)
            return review;

        var source = catalog.Targets.FirstOrDefault(t => t.Key == creation.Source);
        if (source is null || !ProjectWorkspace.SamePath(source.Root, creation.SourceRoot)
            || source.Key.ProjectId != key.ProjectId || source.Key == key
            || catalog.Resolve(creation.Source).Workspace.Identity != creation.SourceIdentity
            || RecoveryFileSystem.DirectoryIdentity(await GitWorktree.CommonDirectoryAsync(source.Root, token)) != creation.RepositoryIdentity)
        {
            return review with { Blocker = "原工作区已移除或切换仓库。请先核对来源。" };
        }
        if (revision.Head != "refs/heads/" + creation.Branch)
            return review with { Blocker = $"请先切回创建时的分支 {creation.Branch}。" };

        const string prefix = "refs/heads/";
        var reference = creation.SourceHead?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? creation.SourceHead : creation.Commit;
        var count = await GitAsync(root, token, "rev-list", "--count", $"{reference}..{commit}", "--");
        if (!int.TryParse(count, out var unmerged))
            throw new WorkspaceException("无法核对未合并提交。");
        var (_, admin) = await LinkedAsync(root, token);
        string? blocker = null;
        if (changes.Split('\n').Any(line => line.StartsWith("!! ", StringComparison.Ordinal)))
            blocker = "存在被忽略的文件或目录，移除可能造成数据丢失。请先移出需要保留的内容并重新检查。";
        else if (changes.Length != 0)
            blocker = "存在未提交修改或未跟踪文件，请先处理并重新检查。";
        else if (HasSpecialEntries(await GitAsync(root, token, "ls-files", "-v", "-z")))
            blocker = "索引包含跳过检查或特殊状态的文件，无法确认工作区干净。";
        else if (File.Exists(Path.Combine(admin, "locked")))
            blocker = "此工作区已由 Git 锁定，请先核对锁定原因。";

        workspace.VerifyIdentity();
        return review with
        {
            Receipt = ownership?.Receipt,
            ReceiptFile = ownership?.Path,
            SourceRoot = source.Root,
            BaseReference = reference,
            Unmerged = unmerged,
            Blocker = blocker
        };
    }

    private static bool HasSpecialEntries(string files)
    {
        foreach (var entry in files.AsSpan().Split('\0'))
        {
            if (entry.Start.Value < files.Length && files[entry.Start.Value] != 'H')
                return true;
        }
        return false;
    }

    private static string ReceiptFile(string settings, Guid id)
    {
        return Path.Combine(Path.GetDirectoryName(settings)!, $".minimcp-worktree-{id:N}.json");
    }

    private static async Task<(string Common, string Admin)> LinkedAsync(string root, CancellationToken token)
    {
        var directories = await GitWorktree.DirectoriesAsync(root, token);
        ProjectWorkspace.RejectLinksInPath(directories.Common);
        ProjectWorkspace.RejectLinksInPath(directories.Admin);
        return ProjectWorkspace.SamePath(Path.Combine(directories.Common, "worktrees"), Path.GetDirectoryName(directories.Admin))
            ? directories : throw new WorkspaceException("只能管理 Git 登记的关联工作区。");
    }

    internal static async Task RecordAsync(WorktreeCreation plan, string settings, RecoveryFileIdentity created,
        CancellationToken token)
    {
        var (common, admin) = await LinkedAsync(plan.Root, token);
        if (RecoveryFileSystem.DirectoryIdentity(common) != plan.RepositoryIdentity
            || RecoveryFileSystem.DirectoryIdentity(plan.Root) != created
            || await GitWorktree.HeadAsync(plan.Root, token) != "refs/heads/" + plan.Branch
            || await CommitAsync(plan.Root, token) != plan.Commit)
        {
            throw new WorkspaceException("创建后目录、分支或提交与预览不一致。");
        }

        var id = Guid.NewGuid();
        var receipt = new WorktreeReceipt(plan, created, RecoveryFileSystem.DirectoryIdentity(admin), id);
        await using (var output = RecoveryFileSystem.OpenFile(ReceiptFile(settings, id), FileMode.CreateNew))
            await output.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(receipt), token);
        await using var marker = RecoveryFileSystem.OpenFile(Path.Combine(admin, Marker), FileMode.CreateNew);
        await marker.WriteAsync(Encoding.ASCII.GetBytes(id.ToString("N")), token);
    }

    private static async Task<(WorktreeReceipt Receipt, string Path)?> ReadReceiptAsync(WorkspaceCatalog catalog,
        WorkspaceTarget target, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(target.Root, ".git")))
            return null;
        var (common, admin) = await LinkedAsync(target.Root, token);
        var marker = Path.Combine(admin, Marker);
        if (!File.Exists(marker))
            return null;
        ProjectWorkspace.RejectLinksInPath(marker);
        var bytes = await ReadOnlyFile.ReadAsync(marker, 32, token);
        if (!Guid.TryParseExact(Encoding.ASCII.GetString(bytes), "N", out var id))
            return null;
        var file = ReceiptFile(catalog.SettingsFile, id);
        if (!File.Exists(file))
            return null;
        ProjectWorkspace.RejectLinksInPath(file);
        var receipt = JsonSerializer.Deserialize<WorktreeReceipt>(await ReadOnlyFile.ReadAsync(file, 64 * 1024, token));
        return receipt?.Creation is { Commit.Length: 40 or 64 } plan && plan.Commit.All(char.IsAsciiHexDigit)
            && receipt.Id == id && plan.Key == target.Key
            && ProjectWorkspace.SamePath(plan.Root, target.Root)
            && receipt.Directory == RecoveryFileSystem.DirectoryIdentity(target.Root)
            && receipt.Admin == RecoveryFileSystem.DirectoryIdentity(admin)
            && plan.RepositoryIdentity == RecoveryFileSystem.DirectoryIdentity(common)
            ? (receipt, file) : null;
    }
}
