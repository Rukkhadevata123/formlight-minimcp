using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MiniMcp.Configuration;

namespace MiniMcp.Web;

internal enum RuntimeStatus
{
    Stopped,
    Starting,
    Running,
    Stopping,
    StartFailed,
    StopFailed
}

internal sealed record RuntimeLogEntry(long Sequence, Guid RunId, DateTimeOffset At, string Message);

internal sealed record RuntimeSnapshot(
    RuntimeStatus Status, Guid? RunId, Uri? Address, string? ProjectRoot, ImmutableArray<RuntimeLogEntry> Logs)
{
    internal bool CanStart => Status is RuntimeStatus.Stopped or RuntimeStatus.StartFailed;
    internal bool CanStop => Status is RuntimeStatus.Running or RuntimeStatus.StopFailed;
}

internal sealed class RuntimeController(
    ConfigurationStore store, string? settingsPath, string workingDirectory, IHostApplicationLifetime lifetime)
    : IAsyncDisposable
{
    private const int LogCapacity = 100;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Lock _subscriptions = new();
    private readonly HashSet<ChannelWriter<RuntimeSnapshot>> _subscribers = [];

    private RuntimeSnapshot _snapshot = new(RuntimeStatus.Stopped, null, null, null, []);
    private McpRuntime? _runtime;
    private long _sequence;

    internal async Task StartRunAsync()
    {
        var cancellationToken = lifetime.ApplicationStopping;
        if (cancellationToken.IsCancellationRequested || !await _commands.WaitAsync(0))
            return;

        try
        {
            if (!_snapshot.CanStart)
                return;

            var runId = Guid.CreateVersion7();
            Publish(RuntimeStatus.Starting, runId, null, null, "正在加载 MCP 配置。");
            try
            {
                var configuration = await store.LoadAsync(settingsPath, workingDirectory, cancellationToken);
                Publish(RuntimeStatus.Starting, runId, null, configuration.ProjectRoot,
                    $"正在绑定 127.0.0.1:{configuration.Port}。");
                _runtime = await McpRuntime.StartAsync(configuration, cancellationToken, runId);
                var address = new Uri(_runtime.Address, "/mcp");
                Publish(RuntimeStatus.Running, runId, address, configuration.ProjectRoot, $"MCP 已启动，正在监听 {address}。");
            }
            catch (Exception error)
            {
                Publish(RuntimeStatus.StartFailed, runId, null, _snapshot.ProjectRoot, $"MCP 启动失败。{error.Message}");
            }
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task StopRunAsync(Guid? runId)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested || !await _commands.WaitAsync(0))
            return;

        try
        {
            var current = _snapshot;
            // A queued click must only apply to the run displayed when the button was rendered.
            if (_runtime is null || runId is not Guid expected || current.RunId != expected || !current.CanStop)
                return;

            Publish(RuntimeStatus.Stopping, expected, current.Address, current.ProjectRoot, "正在停止 MCP。");
            try
            {
                await _runtime.DisposeAsync();
                _runtime = null;
                Publish(RuntimeStatus.Stopped, expected, null, current.ProjectRoot, "MCP 已停止。");
            }
            catch (Exception error)
            {
                Publish(RuntimeStatus.StopFailed, expected, current.Address, current.ProjectRoot, $"MCP 停止失败。{error.Message}");
            }
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async IAsyncEnumerable<RuntimeSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Each snapshot includes the retained logs, so slow pages can skip intermediate snapshots.
        var updates = Channel.CreateBounded<RuntimeSnapshot>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (_subscriptions)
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
            lock (_subscriptions)
            {
                _subscribers.Remove(updates.Writer);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _commands.WaitAsync();
        try
        {
            if (_runtime is not null)
            {
                await _runtime.DisposeAsync();
                _runtime = null;
            }
        }
        finally
        {
            _commands.Release();
        }
    }

    private void Publish(RuntimeStatus status, Guid runId, Uri? address, string? root, string message)
    {
        lock (_subscriptions)
        {
            var logs = _snapshot.Logs;
            if (logs.Length == LogCapacity)
                logs = logs.RemoveAt(0);

            var entry = new RuntimeLogEntry(++_sequence, runId, DateTimeOffset.Now, message);
            _snapshot = new RuntimeSnapshot(status, runId, address, root, logs.Add(entry));
            foreach (var subscriber in _subscribers)
                subscriber.TryWrite(_snapshot);
        }
    }
}
