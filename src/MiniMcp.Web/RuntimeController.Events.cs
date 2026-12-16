using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MiniMcp.Services.Processes;

namespace MiniMcp.Web;

internal sealed partial class RuntimeController
{
    internal const int LogCapacity = 100;
    private readonly HashSet<ChannelWriter<RuntimeSnapshot>> _subscribers = [];
    private long _sequence;

    internal async IAsyncEnumerable<RuntimeSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A slow tab needs only the latest snapshot, which contains the entire retained history.
        var updates = Channel.CreateBounded<RuntimeSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (_updates)
        {
            _subscribers.Add(updates.Writer);
            updates.Writer.TryWrite(_snapshot);
        }

        try
        {
            await foreach (var snapshot in updates.Reader.ReadAllAsync(cancellationToken))
                yield return snapshot;
        }
        finally
        {
            lock (_updates)
                _subscribers.Remove(updates.Writer);
        }
    }

    internal void ClearLogs()
    {
        lock (_updates)
            Broadcast(_snapshot with { Logs = [] });
    }

    private void PublishFault(RuntimeStatus status, string reason)
    {
        Publish(_snapshot with { Status = status, Error = reason, Tunnel = null }, reason, LogLevel.Error);
    }

    private void RefreshBashActivity(Guid runId)
    {
        lock (_updates)
        {
            if (_snapshot.RunId == runId && _snapshot.BashActivity is not null)
                Broadcast(_snapshot);
        }
    }

    private void PublishRuntimeLog(Guid runId, LogLevel level, string message, LogTarget? target)
    {
        lock (_updates)
        {
            if (_snapshot.RunId == runId)
                Publish(_snapshot, message, level, target);
        }
    }

    private void PublishTunnel(Guid runId, TunnelSnapshot tunnel)
    {
        lock (_updates)
        {
            if (_snapshot.RunId != runId || _snapshot.Status != RuntimeStatus.Running)
                return;
            var message = tunnel.Error ?? (tunnel.State == TunnelState.Running ? "隧道进程已启动。" : "隧道进程已停止。");
            Publish(_snapshot with { Tunnel = tunnel }, message, tunnel.State == TunnelState.Faulted ? LogLevel.Error : LogLevel.Information);
        }
    }

    private void Publish(RuntimeSnapshot next, string message, LogLevel level = LogLevel.Information, LogTarget? target = null)
    {
        lock (_updates)
        {
            var logs = _snapshot.Logs;
            if (logs.Length == LogCapacity)
                logs = logs.RemoveAt(0);
            var entry = new RuntimeLogEntry(++_sequence, next.RunId!.Value, DateTimeOffset.Now, level, message, target);
            Broadcast(next with { Logs = logs.Add(entry), SettingsVersion = _snapshot.SettingsVersion });
        }
    }

    private void Broadcast(RuntimeSnapshot next)
    {
        _snapshot = next;
        foreach (var subscriber in _subscribers)
            subscriber.TryWrite(next);
    }
}
