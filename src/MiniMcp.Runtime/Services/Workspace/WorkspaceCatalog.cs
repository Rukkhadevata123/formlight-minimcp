using System.Collections.Immutable;
using MiniMcp.Configuration;
using MiniMcp.Recovery;

namespace MiniMcp.Services.Workspace;

internal readonly record struct ProjectId(string Value);
internal readonly record struct WorkspaceId(string Value);
internal sealed record ProjectDefinition(ProjectId Id, ImmutableArray<WorkspaceDefinition> Workspaces);
internal sealed record WorkspaceDefinition(WorkspaceId Id, string Root);

// Captured when the host grants command access. Recheck under the mutation lock after any wait.
internal sealed record WorkspaceRevision(RecoveryFileIdentity Identity, string? Head)
{
    internal async Task VerifyAsync(ProjectWorkspace workspace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        workspace.VerifyIdentity(Identity);
        if (await GitWorktree.HeadAsync(workspace.Root, token) != Head)
            throw new WorkspaceConflictException("The Git worktree HEAD changed. Open a new session.");
        workspace.VerifyIdentity(Identity);
        token.ThrowIfCancellationRequested();
    }
}

// One validated snapshot per run. Sessions targeting the same directory share its workspace.
internal sealed class WorkspaceCatalog
{
    private sealed record Registration(ProjectWorkspace Workspace, RecoveryFileIdentity Identity);
    private readonly Dictionary<(ProjectId, WorkspaceId), Registration> _workspaces = [];

    private WorkspaceCatalog() { }

    internal IEnumerable<ProjectWorkspace> Workspaces => _workspaces.Values.Select(entry => entry.Workspace);

    internal async Task<WorkspaceRevision> CaptureAsync(ProjectId project, WorkspaceId workspace, CancellationToken token)
    {
        var target = Resolve(project, workspace);
        var head = await GitWorktree.HeadAsync(target.Root, token);
        return new WorkspaceRevision(_workspaces[(project, workspace)].Identity, head);
    }

    internal ProjectWorkspace Resolve(ProjectId project, WorkspaceId workspace)
    {
        if (!_workspaces.TryGetValue((project, workspace), out var target))
            throw new WorkspaceException("Unknown project or workspace.");

        // A worktree can be moved and its old path reused during the same run.
        target.Workspace.VerifyIdentity(target.Identity);
        return target.Workspace;
    }

    internal static async Task<WorkspaceCatalog> CreateAsync(IEnumerable<ProjectDefinition> projects,
        string settingsFile, string recoveryDirectory, CancellationToken token, string? tunnelTokenFile = null)
    {
        token.ThrowIfCancellationRequested();
        settingsFile = AbsolutePath(settingsFile);
        recoveryDirectory = AbsolutePath(recoveryDirectory);
        var credential = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        if (tunnelTokenFile is not null)
            tunnelTokenFile = AbsolutePath(tunnelTokenFile);

        var catalog = new WorkspaceCatalog();
        var ids = new HashSet<ProjectId>();
        foreach (var project in projects)
        {
            if (!ValidId(project.Id.Value) || !ids.Add(project.Id) || project.Workspaces.IsDefaultOrEmpty)
                throw new WorkspaceException("Each project needs a unique lowercase ID and at least one workspace.");

            string? repository = null;
            foreach (var definition in project.Workspaces)
            {
                token.ThrowIfCancellationRequested();
                var key = (project.Id, definition.Id);
                if (!ValidId(definition.Id.Value) || catalog._workspaces.ContainsKey(key))
                    throw new WorkspaceException("Each workspace needs a unique lowercase ID within its project.");

                var root = ProjectWorkspace.ValidateRoot(AbsolutePath(definition.Root));
                if (ProjectWorkspace.ContainsPath(root, settingsFile) || ProjectWorkspace.ContainsPath(root, credential)
                    || (tunnelTokenFile is not null && ProjectWorkspace.ContainsPath(root, tunnelTokenFile))
                    || Overlaps(root, recoveryDirectory))
                {
                    throw new WorkspaceException("Keep settings, credentials and recovery storage outside all workspaces.");
                }
                var identity = RecoveryFileSystem.DirectoryIdentity(root);
                if (catalog._workspaces.Values.Any(other => identity == other.Identity || Overlaps(root, other.Workspace.Root)))
                    throw new WorkspaceException("Workspace roots must be distinct and must not contain one another.");

                if (project.Workspaces.Length > 1 && Path.Exists(Path.Combine(root, ".git")))
                {
                    var common = await GitWorktree.CommonDirectoryAsync(root, token);
                    if (repository is not null && !ProjectWorkspace.SamePath(common, repository))
                        throw new WorkspaceException("Worktrees of a project must belong to the same repository.");
                    repository = common;
                }
                catalog._workspaces.Add(key, new Registration(new ProjectWorkspace(root, settingsFile), identity));
            }
        }
        return ids.Count > 0 ? catalog : throw new WorkspaceException("At least one project is required.");
    }

    private static bool ValidId(string? id)
    {
        return id is { Length: > 0 and <= 64 } && id[0] is not ('-' or '_')
            && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');
    }

    private static string AbsolutePath(string path)
    {
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
            : throw new WorkspaceException("The workspace catalog requires fully qualified paths.");
    }

    private static bool Overlaps(string left, string right)
    {
        return ProjectWorkspace.ContainsPath(left, right) || ProjectWorkspace.ContainsPath(right, left);
    }
}
