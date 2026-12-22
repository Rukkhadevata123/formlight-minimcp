using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Web;
using static Check;

internal static partial class ManagementChecks
{
    private static RuntimeController CreateController(ConfigurationStore store, string file, string workingDirectory,
        CancellationToken token)
    {
        return new RuntimeController(store, file, workingDirectory, new HostLifetime(token),
            (config, ct, id, log) => McpRuntime.StartAsync(config, 0, ct, id, writeLog: log));
    }

    // Only the browser fixture uses the configured port. The protocol suite uses OS-assigned ports.
    internal static Task<int> RunBrowserHostAsync(string[] args)
    {
        var first = true;
        return ManagementHost.RunAsync(args, (configuration, token, runId, writeLog) =>
        {
            if (!first)
                return McpRuntime.StartAsync(configuration, token, runId, writeLog);
            first = false;
            return InterruptStartupAsync(configuration.Port);
        });
    }

    internal static async Task RunAsync(ConfigurationStore store, string settings, CancellationToken token)
    {
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, CancellationToken startup, Guid? runId, RuntimeLogWriter writeLog)
        {
            switch (++calls)
            {
                case 1:
                    return await InterruptStartupAsync(0);
                case 2:
                    entered.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, startup);
                    throw new InvalidOperationException("Cancellation fixture resumed unexpectedly.");
                default:
                    throw new IOException("fixture-private-diagnostic");
            }
        }

        await using var controller = new RuntimeController(store, settings, Path.GetDirectoryName(settings)!,
            new HostLifetime(token), StartAsync);
        await controller.StartRunAsync(null);
        var failed = controller.Snapshot;
        Assert(failed.Status == RuntimeStatus.CleanupRequired && !failed.CanStart && failed.CanStop,
            "An incomplete rollback must retain the handle and offer cleanup.");
        Assert(failed.Logs.Length == 3 && failed.Logs[^1].Level == LogLevel.Error,
            "A failed run retains its configuration, bind attempt and error in order.");
        await controller.StartRunAsync(failed.RunId);
        await controller.StopRunAsync(Guid.NewGuid());
        Assert(controller.Snapshot == failed && calls == 1, "Neither a fresh start nor a stale stop may claim the retained resources.");
        await controller.StopRunAsync(failed.RunId);
        Assert(controller.Snapshot.Status == RuntimeStatus.Stopped, "Retry released the acquired listener.");

        var starting = controller.StartRunAsync(failed.RunId);
        await entered.Task.WaitAsync(token);
        var attempt = controller.Snapshot;
        await controller.CancelStartupAsync(failed.RunId);
        Assert(!starting.IsCompleted && attempt.RunId != failed.RunId, "A stale tab cannot cancel a later attempt.");
        await controller.CancelStartupAsync(attempt.RunId);
        await starting.WaitAsync(token);
        Assert(controller.Snapshot.Status == RuntimeStatus.Stopped && controller.Snapshot.Error is null,
            "Owner cancellation completes without a startup fault.");

        while (controller.Snapshot.Logs[^1].Sequence < RuntimeController.LogCapacity + 5)
        {
            token.ThrowIfCancellationRequested();
            await controller.StartRunAsync(controller.Snapshot.RunId);
        }
        var retained = controller.Snapshot.Logs;
        Assert(retained.Length == RuntimeController.LogCapacity && retained[^1].Sequence - retained[0].Sequence == retained.Length - 1,
            "The host retains the last 100 events in order.");
        Assert(retained.All(log => log.RunId != failed.RunId && !log.ExportLine.Contains("fixture-private-diagnostic")),
            "Old runs are evicted and raw exception values never enter exported logs.");
        var last = controller.Snapshot;
        controller.ClearLogs();
        Assert(controller.Snapshot.Logs.IsEmpty && controller.Snapshot.Error == last.Error && controller.Snapshot.RunId == last.RunId,
            "Clearing shared history preserves the outstanding fault and run identity.");
    }

    private static async Task<McpRuntime> InterruptStartupAsync(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        await McpRuntime.RollbackStartupAsync(new DelayedCleanup(listener), new IOException("fixture-private-diagnostic"));
        throw new InvalidOperationException("Expected first cleanup to fail.");
    }

    private sealed class DelayedCleanup(TcpListener listener) : IAsyncDisposable
    {
        private bool _attempted;
        public ValueTask DisposeAsync()
        {
            if (!_attempted)
            {
                _attempted = true;
                throw new IOException("The fixture listener is still owned.");
            }
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HostLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication()
        {
            throw new NotSupportedException();
        }
    }
}
