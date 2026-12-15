using System.ComponentModel;
using MiniMcp.Services.Processes;

namespace MiniMcp.Services.Workspace;

internal enum SessionAccess { ReadOnly, Bash }
internal enum CallPhase { Checking, Queued, Starting, Running, CleaningUp, Finished }
internal enum CallOutcome { Completed, Rejected, Conflict, Cancelled, TimedOut, StartFailed, Failed, Uncertain }
internal enum ProcessCleanup { NotStarted, Unconfirmed, Complete }
internal readonly record struct CallKey(Guid RunId, Guid CallId);
internal sealed record ExecutionResult<T>(CallOutcome Outcome, T? Value, ProcessCleanup Cleanup, string? Error = null);

internal sealed class CallProgress(CallKey key)
{
    internal CallKey Key { get; } = key;
    internal volatile CallPhase Phase = CallPhase.Checking;
    internal ProcessCleanup Cleanup { get; set; }
}

internal sealed class ExecutionCall<T>(CallProgress progress, Task<ExecutionResult<T>> completion)
{
    internal CallKey Key => progress.Key;
    internal CallPhase Phase => progress.Phase;
    internal Task<ExecutionResult<T>> Completion { get; } = completion;
}

// The trusted host owns the run. A script gets only a session bound to its caller and target.
internal sealed class ExecutionRuntime : IAsyncDisposable
{
    private readonly WorkspaceCatalog _catalog;
    private readonly WorkspaceSessions _sessions;
    private readonly Dictionary<ProjectWorkspace, BashRunner> _runners;

    internal Guid RunId { get; } = Guid.CreateVersion7();
    internal BashActivity Activity { get; } = new();

    internal ExecutionRuntime(WorkspaceCatalog catalog, string bashPath, int capacity, TimeSpan idleTimeout)
    {
        _catalog = catalog;
        _sessions = new WorkspaceSessions(catalog, capacity, idleTimeout);
        _runners = catalog.Workspaces.ToDictionary(workspace => workspace,
            workspace => new BashRunner(workspace, bashPath, Activity, CancellationToken.None));
    }

    internal async Task<ExecutionSession> OpenAsync(ProjectId project, WorkspaceId workspace, SessionCaller caller,
        SessionAccess access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        caller.Validate();
        var target = access == SessionAccess.Bash ? await _catalog.CaptureAsync(project, workspace, token) : null;
        token.ThrowIfCancellationRequested();
        return new ExecutionSession(this, _sessions.Open(project, workspace, caller, target), caller);
    }

    internal sealed class ExecutionSession(ExecutionRuntime runtime, SessionHandle handle, SessionCaller caller)
    {
        internal SessionHandle Handle => handle;

        internal ExecutionCall<SessionReadResult> ReadFile(string path, int startLine = 1, int? endLine = null,
            CancellationToken token = default)
        {
            return runtime.Start(progress => runtime._sessions.ReadFileAsync(handle, caller, path, startLine, endLine,
                token, progress));
        }

        internal ExecutionCall<BashResult> Bash(string command, string workdir = ".", int timeoutSeconds = 30,
            CancellationToken token = default)
        {
            return runtime.Start(progress => runtime._sessions.RunCommandAsync(handle, caller, progress.Key,
                (workspace, target, cancellation) => runtime._runners[workspace].RunAsync(command, workdir, timeoutSeconds,
                    cancellation, new BashExecution(target, progress)), token));
        }

        internal Task CloseAsync()
        {
            return runtime._sessions.CloseAsync(handle.Id, caller);
        }
    }

    internal Task<bool> CancelAsync(CallKey key)
    {
        return _sessions.CancelAsync(key);
    }

    public ValueTask DisposeAsync()
    {
        return _sessions.DisposeAsync();
    }

    private ExecutionCall<T> Start<T>(Func<CallProgress, Task<T>> execute)
    {
        var progress = new CallProgress(new CallKey(RunId, Guid.NewGuid()));
        return new ExecutionCall<T>(progress, ExecuteAsync(progress, execute));
    }

    private static async Task<ExecutionResult<T>> ExecuteAsync<T>(CallProgress progress, Func<CallProgress, Task<T>> execute)
    {
        try
        {
            var value = await execute(progress);
            var outcome = value is BashResult { TimedOut: true } ? CallOutcome.TimedOut : CallOutcome.Completed;
            return new(outcome, value, progress.Cleanup);
        }
        catch (OperationCanceledException)
        {
            return new(CallOutcome.Cancelled, default, progress.Cleanup);
        }
        catch (WorkspaceException error)
        {
            var outcome = error is WorkspaceConflictException ? CallOutcome.Conflict : CallOutcome.Rejected;
            return new(outcome, default, progress.Cleanup, error.Message);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
            or TimeoutException or ArgumentException)
        {
            var outcome = progress.Phase switch
            {
                CallPhase.Starting => CallOutcome.StartFailed,
                _ when progress.Cleanup != ProcessCleanup.NotStarted => CallOutcome.Uncertain,
                _ => CallOutcome.Failed
            };
            return new(outcome, default, progress.Cleanup, "Could not complete the workspace operation.");
        }
        finally
        {
            progress.Phase = CallPhase.Finished;
        }
    }
}
