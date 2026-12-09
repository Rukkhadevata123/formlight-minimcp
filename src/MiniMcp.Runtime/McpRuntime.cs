using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniMcp.Configuration;
using MiniMcp.Services.Processes;
using MiniMcp.Services.Workspace;
using MiniMcp.Tools;
using ModelContextProtocol.AspNetCore;

namespace MiniMcp;

/// <summary>Owns a running loopback MCP listener until its caller disposes it.</summary>
public sealed class McpRuntime : IAsyncDisposable
{
    private readonly WebApplication _application;

    private McpRuntime(WebApplication application, Uri address)
    {
        _application = application;
        Address = address;
    }

    /// <summary>The base address of the running loopback listener.</summary>
    public Uri Address { get; }

    /// <summary>Starts a loopback listener at the configured port.</summary>
    /// <param name="configuration">The validated project and listener settings.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>The running listener, which the caller owns and must dispose.</returns>
    public static Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, CancellationToken cancellationToken = default)
    {
        return StartAsync(configuration, configuration.Port, cancellationToken);
    }

    internal static async Task<McpRuntime> StartAsync(RuntimeConfiguration configuration, int port,
        CancellationToken cancellationToken)
    {
        var workspace = new ProjectWorkspace(ProjectWorkspace.ValidateRoot(configuration.ProjectRoot),
            configuration.SettingsFile);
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
        builder.Services.AddSingleton(workspace);
        builder.Services.AddSingleton(services => new BashRunner(workspace, configuration.BashPath,
            services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        builder.Services.AddHostFiltering(options =>
        {
            options.AllowedHosts = ["localhost", "127.0.0.1"];
            options.AllowEmptyHosts = false;
            options.IncludeFailureMessage = false;
        });
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<WorkspaceTools>();

        var application = builder.Build();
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
                    && (origin.Count != 1 || !string.Equals(origin[0],
                        $"{context.Request.Scheme}://{context.Request.Host.ToUriComponent()}", StringComparison.OrdinalIgnoreCase)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                var authorization = context.Request.Headers.Authorization;
                if (authorization.Count != 1 || !AuthenticationHeaderValue.TryParse(authorization[0], out var header)
                    || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                    || !configuration.Credential.Matches(header.Parameter))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    return;
                }

                await next(context);
            });
            application.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
            application.MapMcp("/mcp");

            await application.StartAsync(cancellationToken);
            return new McpRuntime(application, new Uri(application.Urls.Single()));
        }
        catch (Exception startupError)
        {
            try
            {
                await application.DisposeAsync();
            }
            catch (Exception disposalError)
            {
                throw new AggregateException("MCP startup and cleanup both failed.", startupError, disposalError);
            }
            throw;
        }
    }

    /// <summary>Stops the listener and releases the resources owned by its host.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _application.StopAsync();
        }
        finally
        {
            await _application.DisposeAsync();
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
