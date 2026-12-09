using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Security;
using MiniMcp.Services.Processes;
using ModelContextProtocol.Client;
using static Check;

internal static class AccessChecks
{
    private const string Issuer = "https://fixture.cloudflareaccess.com";
    private const string Origin = "https://mcp.example.test";
    private const string Audience = "fixture-app";
    private const string TokenName = "connector-fixture.token";

    internal static async Task RunAsync(ConfigurationStore store, string file, string project, bool managed, CancellationToken token)
    {
        var auth = new AuthenticationSettings("CloudflareAccess", Origin, "fixture", Audience);
        var settings = new McpSettings(2, "../project", auth);
        var directory = Path.GetDirectoryName(file)!;
        var marker = Path.Combine(directory, TokenName);
        if (!managed)
        {
            foreach (var invalid in new[]
            {
                settings with { Authentication = auth with { Team = "bad/team" } },
                settings with { Authentication = auth with { Audience = "" } },
                settings with { Authentication = auth with { PublicOrigin = Origin + "/mcp" } },
                settings with { Authentication = auth with { PublicOrigin = "http://mcp.example.test" } },
                settings with { Authentication = new("Local"), Tunnel = new(true) }
            })
            {
                try
                {
                    await store.SaveSettingsAsync(new(file, invalid, null), token);
                    throw new InvalidOperationException("An invalid Access or tunnel draft was saved.");
                }
                catch (ConfigurationException) { }
            }
            Assert(!File.Exists(file), "Rejected drafts preserve the settings directory.");
        }
        if (managed)
        {
            await File.WriteAllTextAsync(marker, "offline-fixture", token);
            var executable = Path.Combine(AppContext.BaseDirectory, "MiniMcp.ProtocolChecks.exe");
            if (OperatingSystem.IsLinux())
            {
                // The SDK may be installed for this user only. Launch the fixture with its actual host.
                var dotnet = Path.GetFullPath("../../../dotnet", System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
                var assembly = typeof(AccessChecks).Assembly.Location;
                executable = Path.Combine(directory, "fixture-connector");
                await File.WriteAllTextAsync(executable, $"#!/bin/sh\nexec {Quote(dotnet)} {Quote(assembly)} \"$@\"\n", token);
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            settings = settings with { Tunnel = new(true, executable, TokenName) };
        }
        await store.SaveSettingsAsync(new(file, settings, null), token);
        var configuration = await store.LoadAsync(file, directory, token);
        Assert(configuration.PublicEndpoint == new Uri(Origin + "/mcp"), "Configured public MCP endpoint.");
        await File.WriteAllTextAsync(Path.Combine(project, "marker.txt"), "local fixture", token);
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var keys = new TestKeys(rsa.ExportParameters(false));
        var runId = Guid.CreateVersion7();
        var runtime = await McpRuntime.StartAsync(configuration, 0, token, runId, keys);
        int? lastPid = null;
        await using (runtime)
        {
            var endpoint = new Uri(runtime.Address, "/mcp");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            var valid = Sign(key);
            if (!managed)
            {
                await CheckDeniedAsync(http, endpoint, project, key, valid, token);
                using var management = await http.GetAsync(new Uri(runtime.Address, "/sign-in"), token);
                Assert(management.StatusCode == HttpStatusCode.NotFound, "Management routes stay off the MCP listener.");
                Assert(runtime.Tunnel is null, "External tunnel management does not launch a process.");
            }
            http.DefaultRequestHeaders.Host = new Uri(Origin).Host;
            http.DefaultRequestHeaders.Add("Origin", Origin);
            http.DefaultRequestHeaders.Add(CloudflareAccess.AssertionHeader, valid);
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false
            }, http, ownsHttpClient: false);
            await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = ProtocolVersion },
                cancellationToken: token);
            var tools = await client.ListToolsAsync(cancellationToken: token);
            Assert(tools.Select(tool => tool.Name).Order().SequenceEqual(["apply_patch", "bash", "read_file"]), "Access catalog.");
            await ReadMarkerAsync(client, token);
            if (managed)
            {
                lastPid = await CheckConnectorAsync(runtime.Tunnel!, marker, client, token);
            }
            else
            {
                var shell = Structured(await client.CallToolAsync("bash", new Dictionary<string, object?> { ["command"] = "printf access-ok" },
                    cancellationToken: token));
                Assert(shell.GetProperty("stdout").GetString() == "access-ok", "Authorized Bash call.");
                var patch = Structured(await client.CallToolAsync("apply_patch", new Dictionary<string, object?>
                {
                    ["patch"] = "*** Begin Patch\n*** Add File: result.txt\n+accepted\n*** End Patch"
                }, cancellationToken: token));
                Assert(patch.GetProperty("commit").GetProperty("runId").GetGuid() == runId, "Authorized patch belongs to this run.");
                Assert(await File.ReadAllTextAsync(Path.Combine(project, "result.txt"), token) == "accepted\n", "Authorized patch reached disk.");
            }
            Assert(keys.Requests > 0, "The origin validated against the configured team's public key set.");
        }
        if (lastPid is int pid)
            AssertExited(pid);
        if (!managed)
        {
            await using var unavailable = await McpRuntime.StartAsync(configuration, 0, token, signingKeys: new MissingKeys());
            using var offline = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var request = CreateToolRequest(new Uri(unavailable.Address, "/mcp"), "tools/list");
            request.Headers.Add(CloudflareAccess.AssertionHeader, Sign(key));
            using var response = await offline.SendAsync(request, token);
            Assert(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.ServiceUnavailable,
                "An unavailable key set prevents access without an unhandled HTTP error.");
        }
    }

    private static string Quote(string value)
    {
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static async Task CheckDeniedAsync(HttpClient http, Uri endpoint, string project, SecurityKey key, string valid,
        CancellationToken token)
    {
        using var otherRsa = RSA.Create(2048);
        var other = new RsaSecurityKey(otherRsa) { KeyId = key.KeyId };
        var cases = new (string Name, string? Assertion)[]
        {
            ("missing", null), ("malformed", "invalid"), ("wrong signature", Sign(other)), ("wrong issuer", Sign(key, issuer: Origin)),
            ("wrong audience", Sign(key, audience: "another-app")), ("expired", Sign(key, offset: -120)),
            ("not yet valid", Sign(key, offset: 120))
        };
        foreach (var (name, assertion) in cases)
        {
            foreach (var method in new[] { "tools/list", "tools/call" })
            {
                using var request = CreateToolRequest(endpoint, method, "apply_patch",
                    new { patch = "*** Begin Patch\n*** Add File: rejected.txt\n+unexpected\n*** End Patch" });
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", valid);
                if (assertion is not null)
                    request.Headers.Add(CloudflareAccess.AssertionHeader, assertion);
                using var response = await http.SendAsync(request, token);
                Assert(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} rejected {name} assertion.");
            }
        }
        Assert(!File.Exists(Path.Combine(project, "rejected.txt")), "Rejected requests caused no workspace write.");
        using var wrongOrigin = CreateToolRequest(endpoint, "tools/list");
        wrongOrigin.Headers.Add(CloudflareAccess.AssertionHeader, valid);
        wrongOrigin.Headers.Add("Origin", "https://other.example.test");
        using var forbidden = await http.SendAsync(wrongOrigin, token);
        Assert(forbidden.StatusCode == HttpStatusCode.Forbidden, "Origin validation still applies to signed requests.");
        using var duplicate = CreateToolRequest(endpoint, "tools/list");
        duplicate.Headers.Add(CloudflareAccess.AssertionHeader, [valid, valid]);
        using var ambiguous = await http.SendAsync(duplicate, token);
        Assert(ambiguous.StatusCode == HttpStatusCode.Unauthorized, "Ambiguous assertion headers are rejected.");
    }

    private static async Task ReadMarkerAsync(McpClient client, CancellationToken token)
    {
        var result = Structured(await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["path"] = "marker.txt" },
            cancellationToken: token));
        Assert(result.GetProperty("content").GetString() == "local fixture", "Authenticated reader reaches the original workspace.");
    }

    private static string Sign(SecurityKey key, string issuer = Issuer, string audience = Audience, int offset = 0)
    {
        var now = DateTime.UtcNow.AddMinutes(offset);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddMinutes(2),
            IssuedAt = now,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });
    }

    private sealed class MissingKeys : IDocumentRetriever
    {
        public Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            throw new HttpRequestException("Offline signing-key fixture.");
        }
    }

    private sealed class TestKeys(RSAParameters key) : IDocumentRetriever
    {
        internal int Requests => _requests;
        private int _requests;

        public Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            Assert(address == Issuer + "/cdn-cgi/access/certs", "Only the configured team's JWKS endpoint is requested.");
            Interlocked.Increment(ref _requests);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                keys = new[] { new { kty = "RSA", alg = "RS256", kid = "fixture",
                    n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) } }
            }));
        }
    }

    internal static async Task<int> RunConnectorFixtureAsync(string marker)
    {
        if (Path.GetFileName(marker) != TokenName || await File.ReadAllTextAsync(marker) != "offline-fixture")
            return 2;
        if (Environment.GetEnvironmentVariable("TUNNEL_TOKEN") is not null)
            return 3;
        await Console.Out.WriteLineAsync(new string('x', 131072));
        await Console.Error.WriteLineAsync(new string('y', 131072));
        await File.WriteAllTextAsync(marker + ".pid.new", Environment.ProcessId.ToString());
        File.Move(marker + ".pid.new", marker + ".pid", overwrite: true);
        while (!File.Exists(marker + ".exit"))
            await Task.Delay(20);
        return 17;
    }

    private static async Task<int> CheckConnectorAsync(ManagedTunnel tunnel, string marker, McpClient client, CancellationToken token)
    {
        var first = await ReadPidAsync();
        Assert(tunnel.Snapshot.State == TunnelState.Running, "The managed connector started with the listener.");
        await tunnel.StopAsync(token);
        AssertExited(first);
        Assert(tunnel.Snapshot.State == TunnelState.Stopped, "Manual stop reaps the connector.");
        await ReadMarkerAsync(client, token);

        File.Delete(marker);
        await tunnel.StartAsync(token);
        Assert(tunnel.Snapshot.State == TunnelState.Faulted, "A removed credential prevents a manual connector restart.");
        await ReadMarkerAsync(client, token);
        await File.WriteAllTextAsync(marker, "offline-fixture", token);
        File.Delete(marker + ".pid");
        await tunnel.StartAsync(token);
        var second = await ReadPidAsync();
        await File.WriteAllTextAsync(marker + ".exit", "", token);
        while (tunnel.Snapshot.State != TunnelState.Faulted)
            await Task.Delay(20, token);
        Assert(tunnel.Snapshot.ExitCode == 17, "An unexpected exit is reported independently of MCP.");
        AssertExited(second);
        await ReadMarkerAsync(client, token);

        File.Delete(marker + ".pid");
        File.Delete(marker + ".exit");
        await tunnel.StartAsync(token);
        return await ReadPidAsync();

        async Task<int> ReadPidAsync()
        {
            while (!File.Exists(marker + ".pid"))
            {
                Assert(tunnel.Snapshot.State != TunnelState.Faulted, tunnel.Snapshot.Error ?? "Connector startup failed.");
                await Task.Delay(20, token);
            }
            return int.Parse(await File.ReadAllTextAsync(marker + ".pid", token), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static void AssertExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert(process.HasExited, "Owned connector process exited.");
        }
        catch (ArgumentException) { }
    }
}
