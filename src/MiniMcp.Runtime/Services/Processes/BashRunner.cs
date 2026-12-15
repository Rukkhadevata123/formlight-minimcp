using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using MiniMcp.Configuration;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Services.Processes;

internal sealed record BashResult([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ExitCode,
    string Stdout, string Stderr, bool TimedOut, bool OutputTruncated);

internal sealed record BashExecution(WorkspaceRevision Target, CallProgress Progress);

internal sealed class BashRunner(ProjectWorkspace workspace, string bashPath, BashActivity activity, CancellationToken stopping)
{
    private const int OutputLimit = 16_000;
    private static readonly UTF8Encoding Utf8 = new(false);

    internal async Task<BashResult> RunAsync(string command, string workdir, int timeoutSeconds,
        CancellationToken cancellationToken, BashExecution? execution = null)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || Utf8.GetByteCount(command) > 65536)
            throw new WorkspaceException("command must contain 1..65536 UTF-8 bytes and no NUL characters.");
        if (timeoutSeconds is < 1 or > 600)
            throw new WorkspaceException("timeout_seconds must be between 1 and 600.");

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        var progress = execution?.Progress;
        var invocation = new BashInvocation(progress?.Key.CallId ?? Guid.NewGuid(), workdir, command, false, Stopwatch.GetTimestamp());
        var ownsWorkspace = false;
        var startedAt = invocation.Since;
        var executed = false;
        BashResult? result = null;
        var cancelled = false;
        var failed = false;
        try
        {
            progress?.Phase = CallPhase.Queued;
            activity.Update(invocation);
            await workspace.Mutations.WaitAsync(call.Token);
            ownsWorkspace = true;
            progress?.Phase = CallPhase.Checking;
            if (execution is not null)
                await execution.Target.VerifyAsync(workspace, call.Token);
            var start = ProcessGroup.CreateShell(bashPath, workspace.ResolveDirectory(workdir),
                """IFS= read -r -d '' script || exit 125; exec "$BASH" --noprofile --norc -c "$script" </dev/null""");
            startedAt = Stopwatch.GetTimestamp();
            executed = true;
            progress?.Phase = CallPhase.Starting;
            // On Linux setsid itself can launch successfully even if Bash has disappeared.
            if (execution is not null && !BashExecutable.CanExecute(bashPath))
                throw new IOException("Bash is no longer executable.");
            result = await ExecuteAsync(start, invocation with { Since = startedAt }, timeoutSeconds, call.Token, progress);
            return result;
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested)
        {
            cancelled = true;
            throw;
        }
        catch (Exception)
        {
            failed = true;
            throw;
        }
        finally
        {
            if (executed || cancelled)
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt);
                activity.Complete(invocation.Id, new BashCompletion(
                    invocation.Id, workdir, command, elapsed,
                    result?.ExitCode, result?.TimedOut ?? false, cancelled, failed, DateTimeOffset.Now));
            }
            else
            {
                activity.Remove(invocation.Id);
            }
            if (ownsWorkspace)
                workspace.Mutations.Release();
        }
    }

    private async Task<BashResult> ExecuteAsync(ProcessStartInfo start, BashInvocation invocation, int timeoutSeconds,
        CancellationToken cancellationToken, CallProgress? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var process = Process.Start(start) ?? throw new IOException("Could not start Bash.");
        progress?.Cleanup = ProcessCleanup.Unconfirmed;
        SafeFileHandle? job = null;
        using var drain = new CancellationTokenSource();
        var stdout = CaptureAsync(process.StandardOutput, drain.Token);
        var stderr = CaptureAsync(process.StandardError, drain.Token);
        int? exitCode = null;
        try
        {
            if (OperatingSystem.IsWindows())
                job = ProcessGroup.AttachWindowsJob(process);
            progress?.Phase = CallPhase.Running;
            activity.Update(invocation with { Running = true, Since = Stopwatch.GetTimestamp() });
            // Only the bootstrap has started. One NUL-terminated frame releases the actual command.
            await process.StandardInput.BaseStream.WriteAsync(Utf8.GetBytes(invocation.Command + '\0'), deadline.Token);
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
            progress?.Phase = CallPhase.CleaningUp;
            ProcessGroup.Terminate(process, job);
            var cleanupLimit = TimeSpan.FromSeconds(5);
            drain.CancelAfter(cleanupLimit);
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(cleanupLimit);
                progress?.Cleanup = ProcessCleanup.Complete;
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
