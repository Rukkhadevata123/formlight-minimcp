using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using MiniMcp.Configuration;
using Formlight.Execution.Recovery;
using MiniMcp.Security;
using Formlight.Execution.Processes;
using MiniMcp.Services.Processes;
using Formlight.Execution;
using MiniMcp.Tools;
using ModelContextProtocol.AspNetCore;

namespace MiniMcp;

/// <summary>Validated session and operation identifiers for local filtering and recovery links.</summary>
public sealed record LogTarget(SessionDisplay Session, Guid? CallId, Guid? ChangeId);

/// <summary>Receives a sanitized tool or connector diagnostic for one local run.</summary>
public delegate void RuntimeLogWriter(Guid runId, LogLevel level, string message, LogTarget? target = null);

/// <summary>Owns a running loopback MCP listener until its caller disposes it.</summary>
public sealed class McpRuntime : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly ExecutionRuntime _execution;
    private readonly SemaphoreSlim _shutdown = new(1, 1);
    private bool _listenerStarted;
    private bool _hostDisposed;

    private McpRuntime(WebApplication application, Uri address, ExecutionRuntime execution, ManagedTunnel? tunnel)
    {
        _application = application;
        Address = address;
        _execution = execution;
        Tunnel = tunnel;
    }

    /// <summary>Local history access sharing the workspace and mutation lock with the running tools.</summary>
    public LocalRecoverySession RecoveryFor(WorkspaceKey key)
    {
        return _execution.Recovery(new(key.ProjectId), new(key.WorkspaceId));
    }

    /// <summary>The base address of the running loopback listener.</summary>
    public Uri Address { get; private set; }

    /// <summary>The optional managed connector bound to this run.</summary>
    public ManagedTunnel? Tunnel { get; }

    /// <summary>Live Bash calls for this listener.</summary>
    public BashActivity BashActivity => _execution.Activity;

    /// <summary>Returns open sessions without caller credentials or request bodies.</summary>
    public ImmutableArray<SessionSnapshot> InspectSessions()
    {
        return _execution.InspectSessions();
    }

    /// <summary>Reads current worktree references independently of command execution.</summary>
    public Task<ImmutableArray<WorkspaceTarget>> InspectWorkspacesAsync(CancellationToken token)
    {
        return _execution.ListAsync(token);
    }

    /// <summary>Requests cancellation only while the exact run and call are still active.</summary>
    public Task<bool> CancelAsync(CallKey key)
    {
        return _execution.CancelAsync(key);
    }

    /// <summary>Starts a loopback listener at the configured port.</summary>
    /// <param name="configuration">The validated project and listener settings.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <param name="runId">The run identifier supplied by the management host, or null to create one.</param>
    /// <returns>The running listener, which the caller owns and must dispose.</returns>
    public static Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, CancellationToken cancellationToken = default,
        Guid? runId = null)
    {
        return StartAsync(configuration, configuration.Port, cancellationToken, runId);
    }

    /// <summary>Starts a loopback listener that reports tool and connector diagnostics to the local host.</summary>
    public static Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, CancellationToken cancellationToken,
        Guid? runId, RuntimeLogWriter writeLog)
    {
        return StartAsync(configuration, configuration.Port, cancellationToken, runId, writeLog: writeLog);
    }

    internal static async Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, int port,
        CancellationToken cancellationToken, Guid? runId = null, IDocumentRetriever? signingKeys = null,
        RuntimeLogWriter? writeLog = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(McpRuntime).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
        });
        builder.Services.AddRouting();
        // The CLI or management host owns signal handling and the runtime lifetime.
        builder.Services.AddSingleton<IHostLifetime>(new CallerControlledLifetime());
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
        var currentRunId = runId ?? Guid.CreateVersion7();
        builder.Services.AddSingleton(configuration);
        var access = configuration.Access;
        if (access is not null)
            CloudflareAccess.Register(builder.Services, access, signingKeys);
        builder.Services.AddHostFiltering(options =>
        {
            options.AllowedHosts = ["localhost", "127.0.0.1"];
            if (access is not null)
                options.AllowedHosts.Add(HostString.FromUriComponent(access.Origin).Host);
            options.AllowEmptyHosts = false;
            options.IncludeFailureMessage = false;
        });
        var mcpServer = builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<WorkspaceTools>();
        if (writeLog is not null)
        {
            mcpServer.WithRequestFilters(filters => filters.AddCallToolFilter(next =>
                new ToolCallLogging(currentRunId, writeLog, next).InvokeAsync));
        }

        var tunnel = configuration.Tunnel is { } settings
            ? new ManagedTunnel(settings, configuration.BashPath, currentRunId, writeLog) : null;
        var execution = new ExecutionRuntime(configuration.Catalog, configuration.BashPath, capacity: 128,
            idleTimeout: TimeSpan.FromMinutes(30), runId: currentRunId);
        WebApplication application;
        try
        {
            // Register an instance so that only McpRuntime owns its shutdown and disposal.
            builder.Services.AddSingleton(execution);
            application = builder.Build();
        }
        catch (Exception startupError)
        {
            await RollbackStartupAsync(execution, startupError);
            throw;
        }
        var runtime = new McpRuntime(application, new Uri($"http://127.0.0.1:{port}"), execution, tunnel);
        try
        {
            application.UseHostFiltering();
            application.Use(async (context, next) =>
            {
                if (!context.Request.Path.StartsWithSegments("/mcp"))
                {
                    await next(context);
                    return;
                }

                if (context.Request.Headers.TryGetValue("Origin", out var origin)
                    && (origin.Count != 1 || !IsAllowedOrigin(origin[0], context.Request, access)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                if (access is null)
                {
                    var authorization = context.Request.Headers.Authorization;
                    if (authorization.Count != 1 || !AuthenticationHeaderValue.TryParse(authorization[0], out var header)
                        || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                        || configuration.Credential?.Matches(header.Parameter) != true)
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = "Bearer";
                        return;
                    }
                }

                await next(context);
            });
            application.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
            var mcp = application.MapMcp("/mcp");
            if (access is not null)
            {
                application.UseAuthentication();
                application.UseAuthorization();
                mcp.RequireAuthorization();
            }

            await application.StartAsync(cancellationToken);
            runtime._listenerStarted = true;
            runtime.Address = new Uri(application.Urls.Single());
            if (tunnel is not null)
                await tunnel.StartAsync(cancellationToken);
            return runtime;
        }
        catch (Exception startupError)
        {
            await RollbackStartupAsync(runtime, startupError);
            throw;
        }
    }

    internal static async Task RollbackStartupAsync(IAsyncDisposable resources, Exception startupError)
    {
        try
        {
            await resources.DisposeAsync();
        }
        catch (Exception disposalError)
        {
            throw new RuntimeCleanupException(resources, startupError, disposalError);
        }
    }

    private static bool IsAllowedOrigin(string? origin, HttpRequest request, AccessApplication? access)
    {
        if (access is not null && string.Equals(origin, access.Origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            return true;
        var host = request.Host.Host;
        return (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1")
            && string.Equals(origin, $"{request.Scheme}://{request.Host.ToUriComponent()}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Stops the listener and releases the resources owned by its host.</summary>
    public async ValueTask DisposeAsync()
    {
        using var shutdown = await _shutdown.EnterAsync();
        try
        {
            if (Tunnel is not null)
                await Tunnel.CloseAsync();
        }
        finally
        {
            if (!_hostDisposed)
            {
                try
                {
                    // Cancel sessions while Kestrel drains connected clients, including long-running Bash.
                    var stopped = _listenerStarted ? _application.StopAsync() : Task.CompletedTask;
                    await Task.WhenAll(stopped, _execution.DisposeAsync().AsTask());
                }
                finally
                {
                    // Finish any active installation and close the listener even if tunnel cleanup needs a retry.
                    await _application.DisposeAsync();
                    _hostDisposed = true;
                }
            }
        }
    }

    private sealed class CallerControlledLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
