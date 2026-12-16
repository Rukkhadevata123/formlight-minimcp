using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MiniMcp.Services.Workspace;

internal static class GitWorktree
{
    internal static async Task<string> CommonDirectoryAsync(string root, CancellationToken token)
    {
        var result = await QueryAsync(root, token, "rev-parse", "--path-format=absolute", "--show-toplevel",
            "--git-common-dir", "--absolute-git-dir");
        var lines = result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        if (result.ExitStatus.ExitCode != 0 || lines.Length != 3 || !lines.All(Path.IsPathFullyQualified)
            || !ProjectWorkspace.SamePath(Path.GetFullPath(lines[0]), root))
        {
            throw new WorkspaceException("Expected a Git worktree root.");
        }

        var common = Path.GetFullPath(lines[1]);
        var admin = Path.GetFullPath(lines[2]);
        if (!ProjectWorkspace.SamePath(common, admin))
        {
            // A copied .git file can make --show-toplevel report a directory that shares another worktree's index.
            var bytes = await ReadOnlyFile.ReadAsync(Path.Combine(admin, "gitdir"), 64 * 1024, token);
            var backlink = ProjectWorkspace.Utf8.GetString(bytes).TrimEnd('\r', '\n');
            if (!ProjectWorkspace.SamePath(Path.GetFullPath(backlink, admin), Path.Combine(root, ".git")))
                throw new WorkspaceException("The linked worktree belongs to another directory. Check git worktree list.");
        }
        return common;
    }

    internal static async Task<string?> HeadAsync(string root, CancellationToken token)
    {
        if (!Path.Exists(Path.Combine(root, ".git")))
            return null;

        // An unborn branch still has a symbolic HEAD. Only a detached HEAD is pinned to a commit.
        var result = await QueryAsync(root, token, "symbolic-ref", "--quiet", "HEAD");
        if (result.ExitStatus.ExitCode == 1)
            result = await QueryAsync(root, token, "rev-parse", "--verify", "HEAD");
        var head = result.StandardOutput.TrimEnd('\r', '\n');
        return result.ExitStatus.ExitCode == 0 && head.Length > 0
            ? head : throw new WorkspaceException("Could not verify the Git worktree HEAD.");
    }

    private static async Task<ProcessTextOutput> QueryAsync(string root, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-C", root }
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        // A host launched by Git may inherit a repository unrelated to the selected directory.
        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");
        start.Environment.Remove("GIT_COMMON_DIR");

        token.ThrowIfCancellationRequested();
        try
        {
            var result = await Process.RunAndCaptureTextAsync(start, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Win32Exception)
        {
            throw new WorkspaceException("Git is required to verify the worktree.");
        }
    }
}
