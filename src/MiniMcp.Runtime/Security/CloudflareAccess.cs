using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MiniMcp.Configuration;

namespace MiniMcp.Security;

internal static class CloudflareAccess
{
    internal const string AssertionHeader = "Cf-Access-Jwt-Assertion";

    internal static void Register(IServiceCollection services, AccessApplication access, IDocumentRetriever? documents)
    {
        services.AddAuthorization();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddHttpClient("MiniMcp.AccessKeys", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 256 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<IHttpClientFactory>((options, clients) =>
        {
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.SaveToken = false;
            options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                access.Issuer + "/cdn-cgi/access/certs", new SigningKeys(access.Issuer),
                documents ?? new HttpDocumentRetriever(clients.CreateClient("MiniMcp.AccessKeys")) { RequireHttps = true })
            {
                AutomaticRefreshInterval = TimeSpan.FromHours(6),
                RefreshInterval = TimeSpan.FromMinutes(5)
            };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = access.Issuer,
                ValidateAudience = true,
                ValidAudience = access.Audience,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromSeconds(30)
            };
            options.Events.OnMessageReceived = context =>
            {
                var assertion = context.Request.Headers[AssertionHeader];
                if (assertion.Count == 1 && !string.IsNullOrWhiteSpace(assertion[0]))
                    context.Token = assertion[0];
                else
                    context.NoResult(); // Only the edge assertion authenticates a request at the origin.
                return Task.CompletedTask;
            };
            options.Events.OnTokenValidated = context =>
            {
                var subjects = context.Principal?.FindAll("sub").ToArray();
                if (subjects is not [var subject] || string.IsNullOrWhiteSpace(subject.Value))
                    context.Fail("A unique Access subject is required for workspace sessions.");
                return Task.CompletedTask;
            };
        });
    }

    private sealed class SigningKeys(string issuer) : IConfigurationRetriever<OpenIdConnectConfiguration>
    {
        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string address, IDocumentRetriever retriever,
            CancellationToken cancel)
        {
            var document = await retriever.GetDocumentAsync(address, cancel);
            var configuration = new OpenIdConnectConfiguration { Issuer = issuer };
            foreach (var key in new JsonWebKeySet(document).GetSigningKeys())
                configuration.SigningKeys.Add(key);
            return configuration.SigningKeys.Count > 0 ? configuration
                : throw new InvalidDataException("Cloudflare Access returned no usable signing keys.");
        }
    }
}
