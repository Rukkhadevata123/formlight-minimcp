using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using MiniMcp.Configuration;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Services.Processes;

internal sealed record BashResult([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ExitCode,
    string Stdout, string Stderr, bool TimedOut, bool OutputTruncated);

internal sealed class BashRunner(ProjectWorkspace workspace, string bashPath, CancellationToken stopping)
{
    private const int OutputLimit = 16_000;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly HashSet<string> ShellEnvironment =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "PATH", "LANG", "HOME", "USER", "LOGNAME", "TMP", "TEMP", "TMPDIR", "SystemRoot", "WINDIR",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "COMSPEC", "PATHEXT", "HOMEDRIVE", "HOMEPATH",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"
    ];

    internal async Task<BashResult> RunAsync(string command, string workdir, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || Utf8.GetByteCount(command) > 65536)
            throw new WorkspaceException("command must contain 1..65536 UTF-8 bytes and no NUL characters.");
        if (timeoutSeconds is < 1 or > 600)
            throw new WorkspaceException("timeout_seconds must be between 1 and 600.");

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        await workspace.Mutations.WaitAsync(call.Token);
        try
        {
            var start = CreateStartInfo(workspace.ResolveDirectory(workdir));
            return await ExecuteAsync(start, command, timeoutSeconds, call.Token);
        }
        finally
        {
            workspace.Mutations.Release();
        }
    }

    private static async Task<BashResult> ExecuteAsync(ProcessStartInfo start, string command, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var process = Process.Start(start) ?? throw new IOException("Could not start Bash.");
        SafeFileHandle? job = null;
        using var drain = new CancellationTokenSource();
        var stdout = CaptureAsync(process.StandardOutput, drain.Token);
        var stderr = CaptureAsync(process.StandardError, drain.Token);
        int? exitCode = null;
        try
        {
            if (OperatingSystem.IsWindows())
                job = ProcessGroup.AttachWindowsJob(process);
            // Only the bootstrap has started. One NUL-terminated frame releases the actual command.
            await process.StandardInput.BaseStream.WriteAsync(Utf8.GetBytes(command + '\0'), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Preserve partial output on timeout. Caller and host cancellation propagate after cleanup.
        }
        finally
        {
            ProcessGroup.Terminate(process, job);
            var cleanupLimit = TimeSpan.FromSeconds(5);
            drain.CancelAfter(cleanupLimit);
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(cleanupLimit);
            }
            catch (OperationCanceledException) when (drain.IsCancellationRequested)
            {
                throw new TimeoutException("Bash output pipes did not close after process cleanup.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (output, outputTruncated) = await stdout;
        var (error, errorTruncated) = await stderr;
        return new BashResult(exitCode, output, error, exitCode is null, outputTruncated || errorTruncated);
    }

    private ProcessStartInfo CreateStartInfo(string directory)
    {
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? bashPath : BashExecutable.Setsid,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        if (OperatingSystem.IsLinux())
        {
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(bashPath);
        }
        start.ArgumentList.Add("--noprofile");
        start.ArgumentList.Add("--norc");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""IFS= read -r -d '' script || exit 125; exec "$BASH" --noprofile --norc -c "$script" </dev/null""");

        foreach (var key in start.Environment.Keys.ToArray())
        {
            if (!ShellEnvironment.Contains(key) && !key.StartsWith("LC_", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(key);
        }
        if (OperatingSystem.IsWindows())
        {
            // Starting the real MSYS Bash keeps it in our job. Supply the PATH normally set by Git's launcher.
            var bin = new FileInfo(bashPath).Directory!;
            start.Environment.TryGetValue("PATH", out var path);
            if (bin.Parent?.Name.Equals("usr", StringComparison.OrdinalIgnoreCase) == true && bin.Parent.Parent is { } root)
                path = Path.Combine(root.FullName, "cmd") + Path.PathSeparator + path;
            start.Environment["PATH"] = bin.FullName + Path.PathSeparator + path;
        }
        return start;
    }

    private static async Task<(string Text, bool Truncated)> CaptureAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            var keep = Math.Min(count, OutputLimit - text.Length);
            text.Append(buffer, 0, keep);
            truncated |= keep < count;
        }
        if (truncated && text.Length > 0 && char.IsHighSurrogate(text[^1]))
            text.Length--;
        return (text.ToString(), truncated);
    }
}
