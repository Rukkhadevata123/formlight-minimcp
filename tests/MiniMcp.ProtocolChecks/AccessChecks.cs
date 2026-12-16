using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Security;
using MiniMcp.Services.Processes;
using static Check;

internal static class AccessChecks
{
    private const string Issuer = "https://fixture.cloudflareaccess.com";
    private const string Origin = "https://mcp.example.test";
    private const string Audience = "fixture-app";
    private const string TokenName = "connector-fixture.token";

    internal static async Task CheckSessionsAsync(DirectoryInfo fixture, ConfigurationStore store, string file, CancellationToken token)
    {
        var settings = new McpSettings(2, "../project", new("CloudflareAccess", Origin, "fixture", Audience),
            RecoveryDirectory: Path.Combine(fixture.FullName, "history"));
        var document = await store.SaveSettingsAsync(new(file, settings, null), token);
        var configuration = await store.ValidateDraftAsync(document, token);
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        await McpWorkspaceChecks.RunAsync(fixture, configuration, token,
            http => Authenticate(http, "private-user"), new TestKeys(rsa.ExportParameters(false)),
            http => Authenticate(http, "private-other"));

        void Authenticate(HttpClient http, string subject)
        {
            http.DefaultRequestHeaders.Host = new Uri(Origin).Host;
            http.DefaultRequestHeaders.Add("Origin", Origin);
            http.DefaultRequestHeaders.Add(CloudflareAccess.AssertionHeader, Sign(key, subject: subject));
        }
    }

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
            await CheckLogBurstAsync();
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
        var events = new ConcurrentQueue<(Guid Run, LogLevel Level, string Message)>();
        var runtime = await McpRuntime.StartAsync(configuration, 0, token, runId, keys,
            (run, level, message) => events.Enqueue((run, level, message)));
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
            await using var client = await McpSession.ConnectAsync(endpoint, http, token);
            await McpSession.CheckToolsAsync(client, token);
            var session = await McpSession.OpenAsync(client, token);
            await ReadMarkerAsync(session, token);
            if (managed)
            {
                lastPid = await CheckConnectorAsync(runtime.Tunnel!, marker, session, token);
            }
            else
            {
                var shell = McpSession.Data(await session.CallAsync("bash", new() { ["command"] = "printf access-ok" }, token));
                Assert(shell.GetProperty("stdout").GetString() == "access-ok", "Authorized Bash call.");
                var patch = McpSession.Data(await session.CallAsync("apply_patch", new Dictionary<string, object?>
                {
                    ["patch"] = "*** Begin Patch\n*** Add File: result.txt\n+accepted\n*** End Patch"
                }, token));
                Assert(patch.GetProperty("commit").GetProperty("runId").GetGuid() == runId, "Authorized patch belongs to this run.");
                Assert(await File.ReadAllTextAsync(Path.Combine(project, "result.txt"), token) == "accepted\n", "Authorized patch reached disk.");
            }
            Assert(keys.Requests > 0, "The origin validated against the configured team's public key set.");
        }
        if (lastPid is int pid)
        {
            AssertExited(pid);
            var connector = events.Where(e => e.Message.StartsWith("cloudflared · ", StringComparison.Ordinal)).ToArray();
            Assert(connector.All(e => e.Run == runId && !e.Message.Contains("private", StringComparison.OrdinalIgnoreCase)),
                "Connector logs stay within the run and omit raw text and fields.");
            Assert(connector.Count(e => e is { Level: LogLevel.Information, Message: "cloudflared · 已连接 Cloudflare 边缘节点 · 连接 #0 · quic" }) == 3,
                "Each child reports registration once even when stderr repeats it.");
            Assert(connector.Count(e => e is { Level: LogLevel.Warning, Message: "cloudflared · 隧道连接已断开 · 连接超时" }) == 3,
                "The connector's warning level survives stdout and unknown protocol values are omitted.");
            Assert(connector.Count(e => e is { Level: LogLevel.Error, Message: "cloudflared · 请求转发失败 · 连接被拒绝" }) == 3,
                "A useful failure category survives redaction.");
            Assert(connector.Length == 9, "Debug, malformed and oversized records are omitted, including any valid-looking suffix.");
        }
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
            ("not yet valid", Sign(key, offset: 120)), ("missing subject", Sign(key, subject: null))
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

    private static async Task ReadMarkerAsync(McpSession client, CancellationToken token)
    {
        var result = McpSession.Data(await client.CallAsync("read_file", new() { ["path"] = "marker.txt" }, token));
        Assert(result.GetProperty("content").GetString() == "local fixture", "Authenticated reader reaches the original workspace.");
    }

    private static string Sign(SecurityKey key, string issuer = Issuer, string audience = Audience, int offset = 0,
        string? subject = "fixture-user")
    {
        var now = DateTime.UtcNow.AddMinutes(offset);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = subject is null ? null : new Dictionary<string, object> { ["sub"] = subject },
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

    private static async Task CheckLogBurstAsync()
    {
        var lines = Enumerable.Range(0, 20).Select(index =>
            JsonSerializer.Serialize(new { level = "info", message = "Retrying connection in up to 1s", connIndex = index }));
        var input = string.Join('\n', lines.Append("""{"level":"error","message":"\uD800"}""")
            .Append("Provided Tunnel token is not valid."));
        var messages = new List<(LogLevel Level, string Summary)>();
        var diagnostics = new TunnelDiagnostics(Guid.NewGuid(), (_, level, summary) => messages.Add((level, summary)));
        using var reader = new StringReader(input);
        await diagnostics.DrainAsync(reader);
        Assert(messages.Count == 9 && messages.Take(8).All(e => e.Level == LogLevel.Information && e.Summary.Contains("重试"))
            && messages[^1] == (LogLevel.Error, "cloudflared · 隧道凭据无效"),
            "A reconnect burst is bounded while a subsequent credential error is delivered at end of stream.");
    }

    internal static async Task<int> RunConnectorFixtureAsync(string marker)
    {
        if (Path.GetFileName(marker) != TokenName || await File.ReadAllTextAsync(marker) != "offline-fixture")
            return 2;
        if (Environment.GetEnvironmentVariable("TUNNEL_TOKEN") is not null || Environment.GetEnvironmentVariable("TUNNEL_LOG_OUTPUT") != "json")
            return 3;
        const string registered = """{"level":"info","message":"Registered tunnel connection","connIndex":0,"protocol":"quic","ip":"private-address"}""";
        await Console.Out.WriteLineAsync(new string('x', 131072) + registered);
        await Console.Error.WriteLineAsync(new string('y', 131072));
        for (var i = 0; i < 16; i++)
            await Console.Error.WriteLineAsync(registered);
        await Console.Out.WriteLineAsync("""{"level":"warn","message":"Connection terminated","error":"i/o timeout: private-url","protocol":"private-protocol"}""");
        await Console.Error.WriteLineAsync("""{"level":"error","message":"Request failed","error":"private-host: connection refused","Authorization":"Bearer private-token"}""");
        await Console.Error.WriteLineAsync("""{"level":"debug","message":"private-request"}""");
        await Console.Out.WriteLineAsync("{private-not-json");
        await File.WriteAllTextAsync(marker + ".pid.new", Environment.ProcessId.ToString());
        File.Move(marker + ".pid.new", marker + ".pid", overwrite: true);
        while (!File.Exists(marker + ".exit"))
            await Task.Delay(20);
        return 17;
    }

    private static async Task<int> CheckConnectorAsync(ManagedTunnel tunnel, string marker, McpSession client, CancellationToken token)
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
