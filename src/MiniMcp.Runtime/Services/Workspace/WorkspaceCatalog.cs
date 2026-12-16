using System.Collections.Immutable;
using MiniMcp.Configuration;
using MiniMcp.Recovery;

namespace MiniMcp.Services.Workspace;

internal readonly record struct ProjectId(string Value);
internal readonly record struct WorkspaceId(string Value);
internal sealed record ProjectDefinition(ProjectId Id, ImmutableArray<WorkspaceDefinition> Workspaces);
internal sealed record WorkspaceDefinition(WorkspaceId Id, string Root);
internal sealed record WorkspaceSummary(ProjectId Project, WorkspaceId Workspace, bool Available, string? Head);

internal sealed record WorkspaceExecution(WorkspaceRevision Target, CallProgress Progress);

// Captured when the host grants write access. Recheck under the mutation lock after any wait.
internal sealed record WorkspaceRevision(RecoveryFileIdentity Identity, string? Head)
{
    internal async Task VerifyAsync(ProjectWorkspace workspace, CancellationToken token)
    {
        if (workspace.Identity != Identity)
            throw new WorkspaceConflictException("This record belongs to another workspace directory.");
        var current = await workspace.CaptureRevisionAsync(token);
        if (current.Head != Head)
            throw new WorkspaceConflictException("The Git worktree HEAD changed. Open a new session.");
    }
}

// One validated snapshot per run. Sessions targeting the same directory share its workspace.
internal sealed class WorkspaceCatalog
{
    private readonly Dictionary<(ProjectId, WorkspaceId), ProjectWorkspace> _workspaces = [];

    private readonly string _settingsFile;
    private readonly string _recoveryDirectory;

    private WorkspaceCatalog(string settingsFile, string recoveryDirectory)
    {
        _settingsFile = settingsFile;
        _recoveryDirectory = recoveryDirectory;
    }

    internal IEnumerable<(ProjectWorkspace Workspace, WorkspaceLocation Location)> Workspaces =>
        _workspaces.Values.Select(workspace => (workspace, new WorkspaceLocation(_settingsFile, workspace.Root, _recoveryDirectory)));

    internal async Task<IReadOnlyList<WorkspaceSummary>> ListAsync(CancellationToken token)
    {
        var entries = new List<WorkspaceSummary>(_workspaces.Count);
        foreach (var ((project, id), workspace) in _workspaces)
        {
            try
            {
                var revision = await workspace.CaptureRevisionAsync(token);
                entries.Add(new(project, id, true, revision.Head));
            }
            catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
            {
                // One missing worktree must not hide other projects or expose the local path.
                entries.Add(new(project, id, false, null));
            }
        }
        return entries;
    }

    internal ProjectWorkspace Resolve(ProjectId project, WorkspaceId workspace)
    {
        if (!_workspaces.TryGetValue((project, workspace), out var target))
            throw new WorkspaceException("Unknown project or workspace.");

        // A worktree can be moved and its old path reused during the same run.
        target.VerifyIdentity();
        return target;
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

        var catalog = new WorkspaceCatalog(settingsFile, recoveryDirectory);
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
                var workspace = new ProjectWorkspace(root, settingsFile);
                if (catalog._workspaces.Values.Any(other => workspace.Identity == other.Identity || Overlaps(root, other.Root)))
                    throw new WorkspaceException("Workspace roots must be distinct and must not contain one another.");

                if (project.Workspaces.Length > 1 && Path.Exists(Path.Combine(root, ".git")))
                {
                    var common = await GitWorktree.CommonDirectoryAsync(root, token);
                    if (repository is not null && !ProjectWorkspace.SamePath(common, repository))
                        throw new WorkspaceException("Worktrees of a project must belong to the same repository.");
                    repository = common;
                }
                catalog._workspaces.Add(key, workspace);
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
