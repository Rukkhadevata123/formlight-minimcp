using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MiniMcp.Services.Workspace;

internal static class GitWorktree
{
    internal static async Task<string> CommonDirectoryAsync(string root, CancellationToken token)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-C", root, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir" }
        };
        // A host launched by Git may inherit a repository unrelated to the selected directory.
        start.Environment.Remove("GIT_DIR");
        start.Environment.Remove("GIT_WORK_TREE");
        start.Environment.Remove("GIT_COMMON_DIR");

        token.ThrowIfCancellationRequested();
        using var git = new Process { StartInfo = start };
        try
        {
            git.Start();
        }
        catch (Win32Exception)
        {
            throw new WorkspaceException("Git is required to verify linked worktrees.");
        }

        var output = git.StandardOutput.ReadToEndAsync();
        var errors = git.StandardError.ReadToEndAsync();
        try
        {
            await git.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (!git.HasExited)
                git.Kill(entireProcessTree: true);
            await git.WaitForExitAsync();
            throw;
        }
        finally
        {
            await Task.WhenAll(output, errors);
        }

        var lines = (await output).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        return git.ExitCode == 0 && lines.Length == 2 && Path.IsPathFullyQualified(lines[0])
            && ProjectWorkspace.SamePath(Path.GetFullPath(lines[0]), root) && Path.IsPathFullyQualified(lines[1])
            ? Path.GetFullPath(lines[1]) : throw new WorkspaceException("Expected a Git worktree root.");
    }
}
