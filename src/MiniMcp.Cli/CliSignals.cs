using System.Runtime.InteropServices;

namespace MiniMcp.Cli;

internal sealed class CliSignals : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PosixSignalRegistration? _terminate;
    private Task _cancelling = Task.CompletedTask;
    private bool _disposed;

    internal CliSignals()
    {
        if (OperatingSystem.IsLinux())
            _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
        Console.CancelKeyPress += OnCancelKeyPress;
    }

    internal CancellationToken Token => _shutdown.Token;

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        RequestStop();
    }

    private void OnTerminate(PosixSignalContext context)
    {
        context.Cancel = true;
        RequestStop();
    }

    private void RequestStop()
    {
        lock (_gate)
        {
            if (!_disposed && !_shutdown.IsCancellationRequested)
                _cancelling = _shutdown.CancelAsync();
        }
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        _terminate?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            if (_cancelling.IsCompleted)
            {
                _ = _cancelling.Exception;
                _shutdown.Dispose();
            }
            else
            {
                _ = _cancelling.ContinueWith(task =>
                {
                    _ = task.Exception;
                    _shutdown.Dispose();
                }, TaskScheduler.Default);
            }
        }
    }
}
