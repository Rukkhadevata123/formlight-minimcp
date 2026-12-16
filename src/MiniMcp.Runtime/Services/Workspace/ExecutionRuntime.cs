using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json;
using MiniMcp.Recovery;
using MiniMcp.Services.Patching;
using MiniMcp.Services.Processes;

namespace MiniMcp.Services.Workspace;

[Flags]
internal enum SessionAccess { ReadOnly = 0, Bash = 1, Patch = 2 }
internal enum ProcessCleanup { NotStarted, Unconfirmed, Complete }
internal sealed record ExecutionResult<T>(CallOutcome Outcome, T? Value, ProcessCleanup Cleanup, string? Error = null,
    PatchReceipt? Patch = null);

internal sealed class ExecutionCall<T>(CallProgress progress, Task<ExecutionResult<T>> completion)
{
    internal CallKey Key => progress.Key;
    internal SessionDisplay? Session => progress.Session;
    internal CallPhase Phase => progress.Phase;
    internal Task<ExecutionResult<T>> Completion { get; } = completion;
}

// The trusted host owns the run. A script gets only a session bound to its caller and target.
internal sealed class ExecutionRuntime : IAsyncDisposable
{
    private readonly WorkspaceCatalog _catalog;
    private readonly WorkspaceSessions _sessions;
    private sealed record Services(BashRunner Bash, PatchService Patches, LocalRecoverySession Recovery);
    private readonly Dictionary<ProjectWorkspace, Services> _services;
    private readonly List<WorkspaceWriter> _writers = [];
    private readonly bool _readOnly;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lazy<Task> _shutdown;

    internal Guid RunId { get; }
    internal BashActivity Activity { get; } = new();
    internal event Action<CallKey, CallOutcome>? Completed;

    internal ExecutionRuntime(WorkspaceCatalog catalog, string bashPath, int capacity, TimeSpan idleTimeout,
        Func<PatchCommitStage, int, Task>? patchCheckpoint = null,
        Func<RecoveryManifestReplacementStage, string, Task>? replacementCheckpoint = null, bool readOnly = false,
        Guid? runId = null)
    {
        RunId = runId ?? Guid.CreateVersion7();
        _catalog = catalog;
        _sessions = new WorkspaceSessions(catalog, capacity, idleTimeout);
        _shutdown = new Lazy<Task>(StopAsync);
        _services = [];
        _readOnly = readOnly;
        if (readOnly)
            return;

        try
        {
            foreach (var target in catalog.Targets)
            {
                var (workspace, location) = catalog.Resolve(target.Key);
                var writer = WorkspaceWriter.Acquire(workspace, target.Key);
                _writers.Add(writer);
                var store = new RecoveryStore(RunId, location, replacementCheckpoint: replacementCheckpoint);
                var patches = new PatchService(workspace, store, _stopping.Token, patchCheckpoint) { Writer = writer };
                var recovery = new LocalRecoverySession(workspace, patches, store, _stopping.Token);
                var bash = new BashRunner(workspace, bashPath, Activity, _stopping.Token, writer);
                _services.Add(workspace, new Services(bash, patches, recovery));
            }
        }
        catch
        {
            ReleaseWriters();
            throw;
        }
    }

    private void RequireWriter()
    {
        if (_readOnly)
            throw new WorkspaceException("This execution runtime is read-only.");
    }

    internal Task<ImmutableArray<WorkspaceTarget>> ListAsync(CancellationToken token)
    {
        return _catalog.ListAsync(token);
    }

    internal ImmutableArray<SessionSnapshot> InspectSessions()
    {
        return _sessions.Inspect();
    }

    internal Task<SessionDisplay> CloseAsync(SessionId id, SessionCaller caller)
    {
        return _sessions.CloseAsync(id, caller);
    }

    // Only the local host receives a recovery coordinator. Sessions cannot approve an inverse patch.
    internal LocalRecoverySession Recovery(ProjectId project, WorkspaceId workspace)
    {
        ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
        RequireWriter();
        return _services[_catalog.Resolve(project, workspace)].Recovery;
    }

    internal async Task<ExecutionSession> OpenAsync(ProjectId project, WorkspaceId workspace, SessionCaller caller,
        SessionAccess access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        caller.Validate();
        if (access != SessionAccess.ReadOnly)
            RequireWriter();
        var grant = access == SessionAccess.ReadOnly ? null
            : new SessionGrant(access, await _catalog.Resolve(project, workspace).CaptureRevisionAsync(token));
        token.ThrowIfCancellationRequested();
        var (handle, display) = _sessions.Open(project, workspace, caller, grant);
        return new ExecutionSession(this, handle, caller) { Display = display };
    }

    internal sealed class ExecutionSession(ExecutionRuntime runtime, SessionHandle handle, SessionCaller caller)
    {
        internal SessionHandle Handle => handle;
        internal SessionDisplay? Display { get; init; }

        internal ExecutionCall<SessionReadResult> ReadFile(string path, int startLine = 1, int? endLine = null,
            CancellationToken token = default)
        {
            return runtime.Start(handle.Id, "read_file", progress =>
                runtime._sessions.ReadFileAsync(handle, caller, path, startLine, endLine, token, progress));
        }

        internal ExecutionCall<BashResult> Bash(string command, string workdir = ".", int timeoutSeconds = 30,
            CancellationToken token = default)
        {
            return runtime.Start(handle.Id, "bash", progress =>
                runtime._sessions.RunMutationAsync(handle, caller, SessionAccess.Bash, progress,
                    (workspace, execution, cancellation) => runtime._services[workspace].Bash.RunAsync(command, workdir,
                        timeoutSeconds, cancellation, execution), token));
        }

        internal ExecutionCall<PatchApplyResult> ApplyPatch(string patch, bool dryRun, CancellationToken token = default)
        {
            return runtime.Start(handle.Id, dryRun ? "apply_patch (dry run)" : "apply_patch", progress =>
                runtime._sessions.RunMutationAsync(handle, caller, SessionAccess.Patch, progress,
                    (workspace, execution, cancellation) => runtime._services[workspace].Patches.ApplyAsync(patch,
                        dryRun, cancellation, execution), token));
        }

        internal Task CloseAsync()
        {
            return runtime.CloseAsync(handle.Id, caller);
        }
    }

    internal Task<bool> CancelAsync(CallKey key)
    {
        return _sessions.CancelAsync(key);
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(_shutdown.Value);
    }

    private async Task StopAsync()
    {
        try
        {
            await Task.WhenAll(_sessions.DisposeAsync().AsTask(), _stopping.CancelAsync());
        }
        finally
        {
            // A local restore can be finishing installation after all work sessions have drained.
            foreach (var workspace in _services.Keys)
            {
                using var lease = await workspace.Mutations.EnterAsync();
            }
            ReleaseWriters();
        }
    }

    private void ReleaseWriters()
    {
        foreach (var writer in _writers)
            writer.Dispose();
        _stopping.Dispose();
    }

    private ExecutionCall<T> Start<T>(SessionId id, string tool, Func<CallProgress, Task<T>> execute)
    {
        var progress = new CallProgress(new CallKey(RunId, Guid.NewGuid()), tool);
        return new ExecutionCall<T>(progress, ExecuteAsync(id, progress, execute));
    }

    private async Task<ExecutionResult<T>> ExecuteAsync<T>(SessionId id, CallProgress progress, Func<CallProgress, Task<T>> execute)
    {
        ExecutionResult<T> result;
        try
        {
            result = await RunAsync(progress, execute);
        }
        finally
        {
            progress.Phase = CallPhase.Finished;
        }
        try
        {
            _sessions.Complete(id, progress, result.Outcome, (result.Value as BashResult)?.ExitCode);
            Completed?.Invoke(progress.Key, result.Outcome);
        }
        catch (Exception)
        {
            // A diagnostic subscriber must never turn a committed patch into an apparent failure.
        }
        return result;
    }

    private static async Task<ExecutionResult<T>> RunAsync<T>(CallProgress progress, Func<CallProgress, Task<T>> execute)
    {
        try
        {
            var value = await execute(progress);
            var outcome = value is BashResult { TimedOut: true } ? CallOutcome.TimedOut : CallOutcome.Completed;
            return new(outcome, value, progress.Cleanup, Patch: progress.Patch);
        }
        catch (RecordedPatchExecutionException error)
        {
            var facts = error.Commit.Outcome;
            var outcome = facts.VerifiedState == PatchCommitState.Incomplete ? CallOutcome.PartialFailure
                : facts.Installation.Failure switch
                {
                    OperationCanceledException => CallOutcome.Cancelled,
                    WorkspaceConflictException => CallOutcome.Conflict,
                    _ => CallOutcome.Failed
                };
            return new(outcome, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (RecoveryFinalizationException error)
        {
            return new(CallOutcome.Uncertain, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (OperationCanceledException)
        {
            return new(CallOutcome.Cancelled, default, progress.Cleanup, Patch: progress.Patch);
        }
        catch (WorkspaceException error)
        {
            var outcome = error is WorkspaceConflictException ? CallOutcome.Conflict : CallOutcome.Rejected;
            return new(outcome, default, progress.Cleanup, error.Message, progress.Patch);
        }
        catch (Exception error) when (typeof(T) == typeof(SessionReadResult)
            && error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var message = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => "File does not exist.",
                UnauthorizedAccessException => "Access denied by the operating system.",
                ArgumentException => "Invalid project path.",
                _ => "Cannot read a regular file at that project path."
            };
            return new(CallOutcome.Failed, default, progress.Cleanup, message);
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
            or TimeoutException or ArgumentException or JsonException or InvalidDataException)
        {
            var outcome = progress.Phase switch
            {
                CallPhase.Starting => CallOutcome.StartFailed,
                _ when progress.Cleanup != ProcessCleanup.NotStarted => CallOutcome.Uncertain,
                _ => CallOutcome.Failed
            };
            return new(outcome, default, progress.Cleanup, "Could not complete the workspace operation.", progress.Patch);
        }
    }
}
