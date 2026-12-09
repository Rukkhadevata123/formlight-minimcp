using System.ComponentModel;
using System.Text.Json;
using MiniMcp.Recovery;
using MiniMcp.Services.Patching;
using MiniMcp.Services.Processes;
using MiniMcp.Services.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MiniMcp.Tools;

[McpServerToolType]
internal sealed class WorkspaceTools(ProjectWorkspace workspace, BashRunner bash, PatchService patches)
{
    [McpServerTool(Name = "apply_patch", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Apply a *** Begin Patch / *** End Patch batch with Add File, Update File, Move to or Delete File headers. "
        + "Use relative project paths and exact @@ context. dry_run=true returns the full review diff without writing. "
        + "Actual writes save backups first and return a recovery change ID. Oversized diffs are rejected.")]
    public async Task<PatchApplyResult> ApplyPatch(string patch, CancellationToken cancellationToken, bool dry_run = false)
    {
        try
        {
            return await patches.ApplyAsync(patch, dry_run, cancellationToken);
        }
        catch (Exception error) when (error is WorkspaceException or RecordedPatchExecutionException or RecoveryFinalizationException)
        {
            throw new McpException(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new McpException("Could not validate project files or recovery storage. Check local storage and permissions.");
        }
    }

    [McpServerTool(Name = "bash", ReadOnly = false, Destructive = true, OpenWorld = true, UseStructuredContent = true)]
    [Description("Run one noninteractive Bash command with the service account's file and network access. "
        + "workdir is relative to the project root. Each call has closed stdin and a fresh shell. "
        + "timeout_seconds is 1..600 (default 30). Returns exitCode (null on timeout), stdout, stderr, "
        + "timedOut and outputTruncated. Each stream retains up to 16000 characters.")]
    public async Task<BashResult> Bash(string command, CancellationToken cancellationToken, string workdir = ".",
        int timeout_seconds = 30)
    {
        try
        {
            return await bash.RunAsync(command, workdir, timeout_seconds, cancellationToken);
        }
        catch (WorkspaceException error)
        {
            throw new McpException(error.Message);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or TimeoutException)
        {
            throw new McpException("Could not run or clean up Bash. Check the executable and service account permissions.");
        }
    }

    [McpServerTool(Name = "read_file", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read up to 256 KiB of UTF-8 text from a relative project path. Line ranges are 1-based and inclusive. Returns raw content and line metadata, with content capped at 16000 characters.")]
    public async Task<ReadResult> ReadFile(string path, CancellationToken cancellationToken, int start_line = 1,
        int? end_line = null)
    {
        try
        {
            return await workspace.ReadFileAsync(path, start_line, end_line, cancellationToken);
        }
        catch (WorkspaceException error)
        {
            throw new McpException(error.Message);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException("File does not exist.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new McpException("Access denied by the operating system.");
        }
        catch (ArgumentException)
        {
            throw new McpException("Invalid project path.");
        }
        catch (IOException)
        {
            throw new McpException("Cannot read a regular file at that project path.");
        }
    }
}
