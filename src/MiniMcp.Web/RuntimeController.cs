using System.Collections.Immutable;
using MiniMcp.Configuration;
using MiniMcp.Services.Processes;
using Formlight.Execution;

namespace MiniMcp.Web;

internal sealed partial class RuntimeController(ConfigurationStore store, string? settingsPath, string workingDirectory,
    IHostApplicationLifetime lifetime, Func<RuntimeConfiguration, CancellationToken, Guid?, RuntimeLogWriter, Task<McpRuntime>> startRuntime)
    : IAsyncDisposable
{
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Lock _updates = new();
    private volatile RuntimeSnapshot _snapshot = new();
    private CancellationTokenSource? _startup;
    private IAsyncDisposable? _resources;

    internal RuntimeSnapshot Snapshot => _snapshot;
    private ManagedTunnel? Tunnel => (_resources as McpRuntime)?.Tunnel;

    private McpRuntime? Running(Guid runId)
    {
        lock (_updates)
            return _snapshot.Status == RuntimeStatus.Running && _snapshot.RunId == runId ? _resources as McpRuntime : null;
    }

    internal ImmutableArray<SessionSnapshot> InspectSessions(Guid runId)
    {
        return Running(runId)?.InspectSessions() ?? [];
    }

    internal Task<ImmutableArray<WorkspaceTarget>> InspectWorkspacesAsync(Guid runId, CancellationToken token)
    {
        return Running(runId)?.InspectWorkspacesAsync(token) ?? Task.FromResult(ImmutableArray<WorkspaceTarget>.Empty);
    }

    internal Task<bool> CancelCallAsync(CallKey key)
    {
        // Do not wait behind recovery or stop. The runtime rechecks both IDs under its session lock.
        return Running(key.RunId)?.CancelAsync(key) ?? Task.FromResult(false);
    }

    internal async Task<RunTarget> LoadSavedTargetAsync(CancellationToken token)
    {
        var configuration = await store.LoadAsync(SelectedFile, workingDirectory, token);
        return RunTarget.From(configuration);
    }

    internal async Task StartRunAsync(Guid? displayedRunId)
    {
        await _commands.WaitAsync();
        try
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested || !_snapshot.CanStart || _snapshot.RunId != displayedRunId)
                return;
            await StartUnderLockAsync();
        }
        finally
        {
            _commands.Release();
        }
    }

    private async Task StartUnderLockAsync()
    {
        _maintenance = null;
        var runId = Guid.CreateVersion7();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        lock (_updates)
        {
            _startup = startup;
            Publish(new(RuntimeStatus.Starting, runId), "正在加载 MCP 配置。");
        }
        try
        {
            var document = await store.ReadSettingsAsync(SelectedFile, workingDirectory, startup.Token);
            var configuration = await store.ValidateDraftAsync(document, startup.Token);
            var target = RunTarget.From(configuration);
            Publish(_snapshot with { Target = target }, $"正在绑定 127.0.0.1:{configuration.Port}。");
            var runtime = await startRuntime(configuration, startup.Token, runId, PublishRuntimeLog);
            _resources = runtime;
            _activeDocument = document;
            lock (_updates)
            {
                startup.Token.ThrowIfCancellationRequested();
                if (runtime.Tunnel is { } tunnel)
                    tunnel.Changed += state => PublishTunnel(runId, state);
                runtime.BashActivity.Changed += () => RefreshBashActivity(runId);
                target = target with { Endpoint = new Uri(runtime.Address, "/mcp") };
                var running = _snapshot with
                {
                    Status = RuntimeStatus.Running,
                    Target = target,
                    StartedAt = DateTimeOffset.Now,
                    Tunnel = runtime.Tunnel?.Snapshot,
                    BashActivity = runtime.BashActivity
                };
                Publish(running, $"MCP 已启动，正在监听 {target.Endpoint}。");
                if (runtime.Tunnel?.Snapshot is { State: TunnelState.Faulted } fault)
                    PublishTunnel(runId, fault);
            }
        }
        catch (RuntimeCleanupException error)
        {
            _resources = error.Resources;
            var reason = RuntimeSnapshot.DescribeStartError(error.InnerExceptions[0], _snapshot.Target);
            PublishFault(RuntimeStatus.CleanupRequired, $"{reason} 启动资源清理未完成。");
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            await ReleaseRunAsync("已取消启动。");
        }
        catch (Exception error)
        {
            var status = _resources is null ? RuntimeStatus.StartFailed : RuntimeStatus.CleanupRequired;
            PublishFault(status, RuntimeSnapshot.DescribeStartError(error, _snapshot.Target));
        }
        finally
        {
            lock (_updates)
                _startup = null;
        }
    }

    internal Task CancelStartupAsync(Guid? runId)
    {
        // Startup holds the command semaphore. Cancel only the attempt shown in this tab.
        lock (_updates)
        {
            return _snapshot.Status == RuntimeStatus.Starting && _snapshot.RunId == runId && _startup is not null
                ? _startup.CancelAsync() : Task.CompletedTask;
        }
    }

    internal async Task RestartAsync(Guid? runId, long settingsVersion)
    {
        await _commands.WaitAsync(lifetime.ApplicationStopping);
        try
        {
            if (_snapshot.Status != RuntimeStatus.Running || _snapshot.RunId != runId
                || _snapshot.SettingsVersion != settingsVersion || _snapshot.PendingChanges.IsEmpty)
            {
                return;
            }

            await StopUnderLockAsync("正在停止 MCP 以应用已保存配置。");
            if (_snapshot.Status == RuntimeStatus.Stopped && !lifetime.ApplicationStopping.IsCancellationRequested)
                await StartUnderLockAsync();
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task SetTunnelRunningAsync(Guid? runId, bool running)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested || !await _commands.WaitAsync(0))
            return;
        try
        {
            if (_snapshot.Status != RuntimeStatus.Running || _snapshot.RunId != runId || Tunnel is not { } tunnel)
                return;
            if (running)
                await tunnel.StartAsync(lifetime.ApplicationStopping);
            else
                await tunnel.StopAsync(lifetime.ApplicationStopping);
        }
        catch (IOException) when (Tunnel?.Snapshot.State == TunnelState.Faulted)
        {
            // The snapshot already contains the process cleanup error and allows a retry.
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task StopRunAsync(Guid? runId)
    {
        await _commands.WaitAsync();
        try
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested || _resources is null || !_snapshot.CanStop || _snapshot.RunId != runId)
                return;
            await StopUnderLockAsync("正在停止 MCP 并清理本次运行。");
        }
        finally
        {
            _commands.Release();
        }
    }

    private Task StopUnderLockAsync(string message)
    {
        Publish(_snapshot with { Status = RuntimeStatus.Stopping }, message);
        return ReleaseRunAsync("MCP 已停止。");
    }

    // A failed disposal must leave the same resource owner available for cleanup retry.
    private async ValueTask DisposeResourcesAsync()
    {
        if (_resources is not null)
            await _resources.DisposeAsync();
        _resources = null;
    }

    private async Task ReleaseRunAsync(string message)
    {
        try
        {
            await DisposeResourcesAsync();
            _activeDocument = null;
            Publish(new(RuntimeStatus.Stopped, _snapshot.RunId), message);
        }
        catch (Exception)
        {
            PublishFault(RuntimeStatus.CleanupRequired, "本次运行的资源尚未完成清理，请重试清理。");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _commands.WaitAsync();
        try
        {
            await DisposeResourcesAsync();
        }
        finally
        {
            _commands.Release();
        }
    }
}
