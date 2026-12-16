using MiniMcp.Configuration;
using MiniMcp.Services.Processes;

namespace MiniMcp.Cli;

internal static class CliApplication
{
    private const int Failure = 1;
    private const int InvalidInput = 2;
    private const int Cancelled = 130;

    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args is ["--help"] or ["-h"] or ["run" or "check", "--help" or "-h"])
        {
            Console.WriteLine("""
                minimcp check [--config <path>]
                minimcp run [--config <path>]
                """);
            return 0;
        }

        string? settings = null;
        if (args[0] is not ("run" or "check"))
            return Report(InvalidInput, "Expected run or check. Use --help for usage.");

        if (args.Length != 1)
        {
            if (args is not [_, "--config", var value] || string.IsNullOrWhiteSpace(value) || value == "-h"
                || value.StartsWith("--", StringComparison.Ordinal))
            {
                return Report(InvalidInput, "Expected --config <path>. Use --help for usage.");
            }

            settings = value;
        }

        RuntimeConfiguration configuration;
        try
        {
            configuration = await new ConfigurationStore().LoadAsync(settings, Environment.CurrentDirectory,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Cancelled;
        }
        catch (Exception error) when (error is ConfigurationException or PlatformNotSupportedException)
        {
            return Report(InvalidInput, error.Message);
        }
        catch (Exception error)
        {
            return Report(Failure, error.Message);
        }

        if (args[0] == "check")
        {
            PrintConfiguration(configuration);
            return 0;
        }

        return await RunListenerAsync(configuration, cancellationToken);
    }

    private static async Task<int> RunListenerAsync(RuntimeConfiguration configuration, CancellationToken cancellationToken)
    {
        var started = false;
        try
        {
            await using var runtime = await McpRuntime.StartAsync(configuration, cancellationToken, runId: null,
                static (runId, level, message, _) => Console.WriteLine($"{DateTimeOffset.Now:O} [{level}] {runId:D} {message}"));
            started = true;
            Console.WriteLine($"MCP {new Uri(runtime.Address, "/mcp")} | {configuration.AuthenticationMode}");
            PrintWorkspaces(configuration);
            if (runtime.Tunnel is { } tunnel)
            {
                tunnel.Changed += ReportTunnel;
                ReportTunnel(tunnel.Snapshot);
            }
            await WaitForStopAsync(cancellationToken);
            return 0;
        }
        catch (OperationCanceledException) when (!started && cancellationToken.IsCancellationRequested)
        {
            return Cancelled;
        }
        catch (RuntimeCleanupException error)
        {
            try
            {
                await error.Resources.DisposeAsync();
            }
            catch (Exception cleanupError)
            {
                return Report(Failure, $"MCP cleanup failed again. {cleanupError.Message}");
            }
            return Report(Failure, error.InnerExceptions[0].Message);
        }
        catch (Exception error)
        {
            return Report(Failure, error.Message);
        }
    }

    private static void PrintConfiguration(RuntimeConfiguration configuration)
    {
        Console.WriteLine($"Configuration OK ({configuration.SettingsFile})");
        var authentication = configuration.PublicEndpoint is null ? "Local credential ready" : configuration.AuthenticationMode;
        Console.WriteLine($"{authentication} | 127.0.0.1:{configuration.Port}");
        PrintWorkspaces(configuration);
        if (configuration.PublicEndpoint is { } endpoint)
            Console.WriteLine($"Configured public endpoint {endpoint}");
        Console.WriteLine($"Recovery directory {configuration.RecoveryDirectory}");
        Console.WriteLine($"Bash {configuration.BashPath} | service account {Environment.UserName}");
    }

    private static void PrintWorkspaces(RuntimeConfiguration configuration)
    {
        foreach (var target in configuration.Catalog.Targets)
            Console.WriteLine($"{target.Key} | {target.Root} | {target.Head ?? "no Git"}");
    }

    private static void ReportTunnel(TunnelSnapshot snapshot)
    {
        Console.WriteLine($"Tunnel {snapshot.State} {snapshot.Error}".TrimEnd());
    }

    private static async Task WaitForStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A signal after startup requests a normal shutdown.
        }
    }

    private static int Report(int code, string message)
    {
        Console.Error.WriteLine(message);
        return code;
    }
}
