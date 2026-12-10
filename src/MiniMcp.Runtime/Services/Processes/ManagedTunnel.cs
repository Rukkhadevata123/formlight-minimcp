using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using MiniMcp.Configuration;

namespace MiniMcp.Services.Processes;

/// <summary>The local state of the managed cloudflared process.</summary>
public enum TunnelState
{
    /// <summary>No process is running.</summary>
    Stopped,
    /// <summary>The process has started.</summary>
    Running,
    /// <summary>Startup, execution or cleanup failed.</summary>
    Faulted
}

/// <summary>A local process observation. Public connectivity is verified by the external client.</summary>
public sealed record TunnelSnapshot(TunnelState State, int? ExitCode = null, string? Error = null);

/// <summary>Owns the connector for one MCP listener. Start and stop are serialized with exit observation.</summary>
public sealed class ManagedTunnel
{
    private readonly ManagedTunnelSettings _settings;
    private readonly string _bash;
    private readonly Guid _runId;
    private readonly RuntimeLogWriter? _writeLog;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private TunnelSnapshot _snapshot = new(TunnelState.Stopped);
    private Child? _child;
    private bool _closed;

    internal ManagedTunnel(ManagedTunnelSettings settings, string bash, Guid runId, RuntimeLogWriter? writeLog)
    {
        _settings = settings;
        _bash = bash;
        _runId = runId;
        _writeLog = writeLog;
    }

    /// <summary>The most recent process state.</summary>
    public TunnelSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Raised when the managed process starts, stops or fails.</summary>
    public event Action<TunnelSnapshot>? Changed;

    /// <summary>Starts or retries the connector for this listener.</summary>
    public async Task StartAsync(CancellationToken token = default)
    {
        using var lease = await _commands.EnterAsync(token);
        ObjectDisposedException.ThrowIf(_closed, this);
        if (Snapshot.State == TunnelState.Running && _child is { Exit.IsCompleted: false })
            return;

        await StopChildAsync();
        token.ThrowIfCancellationRequested();
        var start = ProcessGroup.CreateShell(_bash, AppContext.BaseDirectory,
            """IFS= read -r ready || exit 125; exec "$@" </dev/null""");
        start.Environment["TUNNEL_LOG_OUTPUT"] = "json";
        start.ArgumentList.Add("minimcp-tunnel");
        start.ArgumentList.Add(_settings.Executable.Replace(Path.DirectorySeparatorChar, '/'));
        foreach (var argument in new[] { "tunnel", "--no-autoupdate", "run", "--token-file", _settings.TokenFile })
            start.ArgumentList.Add(argument);
        if (OperatingSystem.IsWindows())
            start.Environment["MSYS2_ARG_CONV_EXCL"] = "*";
        foreach (var key in new[] { "SSL_CERT_FILE", "SSL_CERT_DIR" })
        {
            if (Environment.GetEnvironmentVariable(key) is { } certificatePath)
                start.Environment[key] = certificatePath;
        }

        try
        {
            _settings.CheckCredential();
            var process = Process.Start(start) ?? throw new IOException("Could not start the tunnel process.");
            var child = new Child(process);
            _child = child;
            child.DrainOutput(_runId, _writeLog);
            if (OperatingSystem.IsWindows())
                child.Job = ProcessGroup.AttachWindowsJob(process);
            // Release the fixed executable and arguments only after its process group is ready.
            await process.StandardInput.WriteLineAsync("start".AsMemory(), token);
            process.StandardInput.Close();
            Publish(new(TunnelState.Running));
            _ = ObserveExitAsync(child);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await StopChildAsync();
            Publish(new(TunnelState.Stopped));
            throw;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException
            or ConfigurationException)
        {
            await StopChildAsync();
            var reason = error is ConfigurationException ? error.Message : "无法启动隧道进程，请检查程序和执行权限。";
            Publish(new(TunnelState.Faulted, Error: reason));
        }
    }

    /// <summary>Stops the connector independently of its MCP listener.</summary>
    public async Task StopAsync(CancellationToken token = default)
    {
        using var lease = await _commands.EnterAsync(token);
        await StopChildAsync();
        Publish(new(TunnelState.Stopped));
    }

    internal async Task CloseAsync()
    {
        using var lease = await _commands.EnterAsync();
        if (_closed && _child is null)
            return;
        _closed = true;
        await StopChildAsync();
        Publish(new(TunnelState.Stopped));
    }

    private async Task ObserveExitAsync(Child child)
    {
        await child.Exit.ConfigureAwait(false);
        using var lease = await _commands.EnterAsync();
        if (!ReferenceEquals(_child, child))
            return;
        var code = child.Process.ExitCode;
        try
        {
            await StopChildAsync();
        }
        catch (IOException)
        {
            // StopChildAsync has published the cleanup failure and retained ownership for retry.
            return;
        }
        Publish(new(TunnelState.Faulted, code, $"隧道进程已退出，退出码 {code}。"));
    }

    private async Task StopChildAsync()
    {
        if (_child is not { } child)
            return;
        try
        {
            if (!child.TerminationRequested)
            {
                ProcessGroup.Terminate(child.Process, child.Job);
                child.TerminationRequested = true;
            }
            var exit = child.Exit;
            try
            {
                await Task.WhenAll(exit, child.Output, child.Error).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (IOException) when (exit.IsCompletedSuccessfully && child.Output.IsCompleted && child.Error.IsCompleted)
            {
                // A closed output pipe can fail its read after termination. No process or pending read remains.
            }
        }
        catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException)
        {
            const string message = "隧道进程或输出管道尚未完成清理。";
            Publish(new(TunnelState.Faulted, Error: message));
            throw new IOException(message, error);
        }
        child.Process.Dispose();
        _child = null;
    }

    private void Publish(TunnelSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        Changed?.Invoke(snapshot);
    }

    private sealed class Child(Process process)
    {
        internal Process Process { get; } = process;
        internal Task Exit => field ??= Process.WaitForExitAsync();
        internal Task Output { get; private set; } = Task.CompletedTask;
        internal Task Error { get; private set; } = Task.CompletedTask;
        internal SafeFileHandle? Job { get; set; }
        internal bool TerminationRequested { get; set; }

        internal void DrainOutput(Guid runId, RuntimeLogWriter? writeLog)
        {
            if (writeLog is null)
            {
                Output = Process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                Error = Process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                return;
            }
            var diagnostics = new TunnelDiagnostics(runId, writeLog);
            Output = diagnostics.DrainAsync(Process.StandardOutput);
            Error = diagnostics.DrainAsync(Process.StandardError);
        }
    }
}
