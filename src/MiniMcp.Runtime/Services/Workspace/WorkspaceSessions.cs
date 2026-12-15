namespace MiniMcp.Services.Workspace;

internal readonly record struct SessionId(Guid Value);
internal readonly record struct SessionHandle(ProjectId Project, WorkspaceId Workspace, SessionId Id);
internal readonly record struct SessionCaller(string Subject, string? Conversation = null);
internal sealed record SessionReadResult(ProjectId Project, WorkspaceId Workspace, ReadResult File);

// This table belongs to one run. No transport state or caller-supplied paths select the workspace.
internal sealed class WorkspaceSessions : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, Session> _sessions = [];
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

    internal SessionHandle Open(ProjectId project, WorkspaceId workspace, SessionCaller caller)
    {
        if (string.IsNullOrWhiteSpace(caller.Subject) ||
            caller.Conversation is not null && string.IsNullOrWhiteSpace(caller.Conversation))
        {
            throw new WorkspaceException("Caller and conversation identifiers must not be blank.");
        }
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
            _sessions.Add(handle.Id, new Session(handle, caller, now));
            return handle;
        }
    }

    internal Task<SessionReadResult> ReadFileAsync(SessionHandle handle, SessionCaller caller, string path,
        int startLine, int? endLine, CancellationToken token)
    {
        return RunAsync(handle, caller, async (workspace, cancellation) =>
        {
            var file = await workspace.ReadFileAsync(path, startLine, endLine, cancellation);
            return new SessionReadResult(handle.Project, handle.Workspace, file);
        }, token);
    }

    // Pin the session while work is queued or running. Never hold the table lock over I/O.
    internal async Task<T> RunAsync<T>(SessionHandle handle, SessionCaller caller,
        Func<ProjectWorkspace, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Session entry;
        lock (_gate)
        {
            entry = Resolve(handle.Id, caller);
            if (entry.Handle != handle)
                throw new WorkspaceException("The session does not match this project and workspace.");
            entry.Active++;
        }
        try
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(token, entry.Stop.Token);
            call.Token.ThrowIfCancellationRequested();
            var workspace = _catalog.Resolve(handle.Project, handle.Workspace);
            return await operation(workspace, call.Token);
        }
        finally
        {
            lock (_gate)
            {
                if (--entry.Active == 0)
                {
                    entry.IdleSince = _clock.GetTimestamp();
                    entry.Drained?.SetResult();
                }
            }
        }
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

    private sealed class Session(SessionHandle handle, SessionCaller caller, long now)
    {
        internal SessionHandle Handle { get; } = handle;
        internal SessionCaller Caller { get; } = caller;
        internal long IdleSince { get; set; } = now;
        internal int Active { get; set; }
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource? Drained { get; set; }
        internal Task? Closing { get; set; }
    }
}
