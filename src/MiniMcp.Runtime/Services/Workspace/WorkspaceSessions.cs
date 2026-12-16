namespace MiniMcp.Services.Workspace;

internal readonly record struct SessionId(Guid Value);
internal readonly record struct SessionHandle(ProjectId Project, WorkspaceId Workspace, SessionId Id);
internal readonly record struct SessionCaller(string Subject, string? Conversation = null)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Subject) || Conversation is not null && string.IsNullOrWhiteSpace(Conversation))
            throw new WorkspaceException("Caller and conversation identifiers must not be blank.");
    }
}
internal sealed record SessionReadResult(ProjectId Project, WorkspaceId Workspace, ReadResult File);
internal sealed record SessionGrant(SessionAccess Access, WorkspaceRevision Target);

// This table belongs to one run. No transport state or caller-supplied paths select the workspace.
internal sealed class WorkspaceSessions : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, Session> _sessions = [];
    private readonly Dictionary<CallKey, CancellationTokenSource> _calls = [];
    private readonly WorkspaceCatalog _catalog;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _idleTimeout;
    private readonly int _capacity;
    private bool _stopped;

    internal WorkspaceSessions(WorkspaceCatalog catalog, int capacity, TimeSpan idleTimeout, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleTimeout, TimeSpan.Zero);
        _catalog = catalog;
        _capacity = capacity;
        _idleTimeout = idleTimeout;
        _clock = clock ?? TimeProvider.System;
    }

    internal SessionHandle Open(ProjectId project, WorkspaceId workspace, SessionCaller caller,
        SessionGrant? grant = null)
    {
        caller.Validate();
        _ = _catalog.Resolve(project, workspace);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            var now = _clock.GetTimestamp();
            // Reclaim idle slots on demand, without a background timer per run.
            foreach (var entry in _sessions.Values)
            {
                if (Expired(entry, now))
                    Remove(entry);
            }
            if (_sessions.Count >= _capacity)
                throw new WorkspaceException("The session limit has been reached. Close an idle session or retry later.");

            var handle = new SessionHandle(project, workspace, new SessionId(Guid.NewGuid()));
            _sessions.Add(handle.Id, new Session(handle, caller, grant, now));
            return handle;
        }
    }

    internal Task<SessionReadResult> ReadFileAsync(SessionHandle handle, SessionCaller caller, string path,
        int startLine, int? endLine, CancellationToken token, CallProgress? progress = null)
    {
        return RunAsync(handle, caller, async (workspace, cancellation) =>
        {
            progress?.Phase = CallPhase.Running;
            var file = await workspace.ReadFileAsync(path, startLine, endLine, cancellation);
            return new SessionReadResult(handle.Project, handle.Workspace, file);
        }, token, progress?.Key);
    }

    internal Task<T> RunAsync<T>(SessionHandle handle, SessionCaller caller,
        Func<ProjectWorkspace, CancellationToken, Task<T>> operation, CancellationToken token, CallKey? key = null)
    {
        return RunPinnedAsync(handle, caller, (_, cancellation) =>
            operation(_catalog.Resolve(handle.Project, handle.Workspace), cancellation), token, key);
    }

    internal Task<T> RunMutationAsync<T>(SessionHandle handle, SessionCaller caller, SessionAccess required,
        CallProgress progress, Func<ProjectWorkspace, WorkspaceExecution, CancellationToken, Task<T>> operation,
        CancellationToken token)
    {
        return RunPinnedAsync(handle, caller, (entry, cancellation) =>
        {
            if (entry.Grant is not { } grant || !grant.Access.HasFlag(required))
                throw new WorkspaceException("This session does not allow the requested operation.");
            var workspace = _catalog.Resolve(handle.Project, handle.Workspace);
            return operation(workspace, new WorkspaceExecution(grant.Target, progress), cancellation);
        }, token, progress.Key);
    }

    // Pin the session while work is queued or running. Never hold the table lock over I/O.
    private async Task<T> RunPinnedAsync<T>(SessionHandle handle, SessionCaller caller,
        Func<Session, CancellationToken, Task<T>> operation, CancellationToken token, CallKey? key)
    {
        token.ThrowIfCancellationRequested();
        Session entry;
        CancellationTokenSource call;
        lock (_gate)
        {
            entry = Resolve(handle.Id, caller);
            if (entry.Handle != handle)
                throw new WorkspaceException("The session does not match this project and workspace.");
            call = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Stop.Token);
            if (key.HasValue)
                _calls.Add(key.Value, call);
            entry.Active++;
        }
        try
        {
            call.Token.ThrowIfCancellationRequested();
            return await operation(entry, call.Token);
        }
        finally
        {
            lock (_gate)
            {
                if (key.HasValue)
                    _calls.Remove(key.Value);
                if (--entry.Active == 0)
                {
                    entry.IdleSince = _clock.GetTimestamp();
                    entry.Drained?.SetResult();
                }
            }
            call.Dispose();
        }
    }

    internal async Task<bool> CancelAsync(CallKey key)
    {
        Task cancel;
        lock (_gate)
        {
            if (!_calls.TryGetValue(key, out var source))
                return false;
            cancel = source.CancelAsync();
        }
        await cancel;
        return true;
    }

    internal Task CloseAsync(SessionId id, SessionCaller caller)
    {
        lock (_gate)
            return Close(Resolve(id, caller));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            return new ValueTask(Task.WhenAll(_sessions.Values.ToArray().Select(Close)));
        }
    }

    private Task Close(Session entry)
    {
        if (entry.Closing is not null)
            return entry.Closing;
        if (entry.Active == 0)
        {
            Remove(entry);
            return Task.CompletedTask;
        }

        entry.Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return entry.Closing = CancelAndDrainAsync(entry, entry.Drained.Task);
    }

    private async Task CancelAndDrainAsync(Session entry, Task drained)
    {
        try
        {
            // Cancellation callbacks can finish before the operations have released their resources.
            await Task.WhenAll(entry.Stop.CancelAsync(), drained).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                Remove(entry);
        }
    }

    private void Remove(Session entry)
    {
        _sessions.Remove(entry.Handle.Id);
        entry.Stop.Dispose();
    }

    private Session Resolve(SessionId id, SessionCaller caller)
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        return _sessions.TryGetValue(id, out var entry) && entry.Closing is null
            && entry.Caller.Subject == caller.Subject
            && (entry.Caller.Conversation is null || entry.Caller.Conversation == caller.Conversation)
            && !Expired(entry, _clock.GetTimestamp())
            ? entry : throw new WorkspaceException("The session is unavailable. Open a new session.");
    }

    private bool Expired(Session entry, long now)
    {
        return entry.Closing is null && entry.Active == 0 && _clock.GetElapsedTime(entry.IdleSince, now) >= _idleTimeout;
    }

    private sealed class Session(SessionHandle handle, SessionCaller caller, SessionGrant? grant, long now)
    {
        internal SessionHandle Handle { get; } = handle;
        internal SessionCaller Caller { get; } = caller;
        internal SessionGrant? Grant { get; } = grant;
        internal long IdleSince { get; set; } = now;
        internal int Active { get; set; }
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource? Drained { get; set; }
        internal Task? Closing { get; set; }
    }
}
