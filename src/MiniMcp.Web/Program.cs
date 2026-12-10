using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Web;
using MiniMcp.Web.Components;

return await ManagementHost.RunAsync(args, McpRuntime.StartAsync);

internal static class ManagementHost
{
    internal static async Task<int> RunAsync(string[] args,
        Func<RuntimeConfiguration, CancellationToken, Guid?, RuntimeLogWriter, Task<McpRuntime>> startRuntime)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(App).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        var port = builder.Configuration.GetValue("port", 8765);
        if (port is < 1 or > 65535)
        {
            Console.Error.WriteLine("The management port must be between 1 and 65535.");
            return 2;
        }

        var origin = $"http://127.0.0.1:{port}";
        var accessCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var accessCodeBytes = Encoding.ASCII.GetBytes(accessCode);
        var antiforgeryCookiePrefix = $"MiniMcp.Antiforgery.{port}.";
        var antiforgeryCookieName = $"{antiforgeryCookiePrefix}{Guid.NewGuid():N}";
        var settingsPath = builder.Configuration["config"];
        var workingDirectory = Directory.GetCurrentDirectory();

        // Load the static asset manifest when the local host runs directly from build output.
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(options =>
        {
            // The management host accepts only its explicit loopback endpoint.
            options.Configure(new ConfigurationBuilder().Build());
            options.Listen(IPAddress.Loopback, port);
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddHostFiltering(options =>
        {
            options.AllowedHosts = ["127.0.0.1"];
            options.AllowEmptyHosts = false;
            options.IncludeFailureMessage = false;
        });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        // Cookie matching ignores ports, and the protection key only lives for this startup.
        builder.Services.AddAntiforgery(options => options.Cookie.Name = antiforgeryCookieName);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.LoginPath = "/sign-in";
            options.Cookie.Name = $"MiniMcp.Management.{port}";
            options.Cookie.SameSite = SameSiteMode.Strict;
        });
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddSingleton<ConfigurationStore>();
        builder.Services.AddSingleton(services => new RuntimeController(
            services.GetRequiredService<ConfigurationStore>(), settingsPath, workingDirectory,
            services.GetRequiredService<IHostApplicationLifetime>(), startRuntime));

        var app = builder.Build();
        app.UseHostFiltering();
        app.Use(async (context, next) =>
        {
            // Even an edge route that rewrites Host to loopback must not serve the management UI.
            if (context.Request.Headers.ContainsKey("CF-Ray") || context.Request.Headers.ContainsKey("CF-Connecting-IP")
                || context.Request.Headers.ContainsKey("Cf-Access-Jwt-Assertion"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (context.Request.Headers.TryGetValue("Origin", out var values)
                && (values.Count != 1 || !string.Equals(values[0], origin, StringComparison.OrdinalIgnoreCase)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.Headers.XFrameOptions = "DENY";

            if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/sign-in")
            {
                foreach (var name in context.Request.Cookies.Keys)
                {
                    if (name.StartsWith(antiforgeryCookiePrefix, StringComparison.Ordinal) && name != antiforgeryCookieName)
                    {
                        context.Response.Cookies.Delete(name);
                    }
                }
            }

            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapStaticAssets().AllowAnonymous();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        app.MapPost("/sign-in", async (HttpContext context, [FromForm] string? code, [FromForm] string? returnUrl) =>
        {
            var supplied = code?.Trim();
            if (supplied?.Length != accessCode.Length
                || !CryptographicOperations.FixedTimeEquals(accessCodeBytes, Encoding.ASCII.GetBytes(supplied)))
            {
                var query = QueryString.Create("invalid", "true").Add("returnUrl", returnUrl ?? "/");
                return Results.LocalRedirect("/sign-in" + query);
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "MiniMcp owner")],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(new ClaimsPrincipal(identity));
            return Results.LocalRedirect(RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl : "/");
        }).AllowAnonymous();

        using var started = app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine($"MiniMcp management {origin}");
            Console.WriteLine($"Management access code: {accessCode}");
        });

        await app.RunAsync();
        return 0;
    }
}
