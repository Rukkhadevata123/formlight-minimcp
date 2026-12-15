using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MiniMcp.Services.Workspace;

internal static class GitWorktree
{
    internal static async Task<string> CommonDirectoryAsync(string root, CancellationToken token)
    {
        var result = await QueryAsync(root, token, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir");
        var lines = result.StandardOutput.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        return result.ExitStatus.ExitCode == 0 && lines.Length == 2 && Path.IsPathFullyQualified(lines[0])
            && ProjectWorkspace.SamePath(Path.GetFullPath(lines[0]), root) && Path.IsPathFullyQualified(lines[1])
            ? Path.GetFullPath(lines[1]) : throw new WorkspaceException("Expected a Git worktree root.");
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
