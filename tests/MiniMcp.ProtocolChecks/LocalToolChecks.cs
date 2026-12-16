using System.Net;
using System.Net.Http.Headers;
using MiniMcp;
using MiniMcp.Configuration;
using static Check;

internal static class LocalToolChecks
{
    internal static async Task RunAsync(string group, ProtocolFixture files, RuntimeConfiguration configuration,
        string credential, CancellationToken cancellationToken)
    {
        var project = files.Project;
        // Kestrel reserves the ephemeral port itself, so no test port probe can race a bind.
        var runId = Guid.CreateVersion7();
        await using var runtime = await McpRuntime.StartAsync(configuration, port: 0, cancellationToken, runId);
        using var http = CreateLoopbackClient();
        using var health = await http.GetAsync(new Uri(runtime.Address, "/healthz"), cancellationToken);
        Assert(health.IsSuccessStatusCode, "The loopback /healthz endpoint is available.");

        var endpoint = new Uri(runtime.Address, "/mcp");
        if (group == "read_file")
            await CheckAuthenticationAsync(http, endpoint, credential, cancellationToken);
        if (group == "apply_patch")
        {
            using var request = CreateToolRequest(endpoint, "tools/call", "apply_patch",
                new { patch = "*** Begin Patch\n*** Add File: nested/denied\n+denied\n*** End Patch" });
            using var denied = await http.SendAsync(request, cancellationToken);
            Assert(denied.StatusCode == HttpStatusCode.Unauthorized, "Direct patch calls require authentication.");
            Assert(!Directory.Exists(files.Paths.RecoveryDirectory) && !Directory.Exists(Path.Combine(project, "nested")),
                "Denied patch created neither files nor records.");
        }
        if (group == "bash")
        {
            using var request = CreateToolRequest(endpoint, "tools/call", "bash", new { command = "printf ran > unauthorized.txt" });
            using var denied = await http.SendAsync(request, cancellationToken);
            Assert(denied.StatusCode == HttpStatusCode.Unauthorized, "Direct Bash calls require the credential.");
            Assert(!File.Exists(Path.Combine(project, "unauthorized.txt")), "An unauthenticated command never ran.");
        }
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        await using var client = await McpSession.ConnectAsync(endpoint, http, cancellationToken);

        await McpSession.CheckToolsAsync(client, cancellationToken);
        var session = await McpSession.OpenAsync(client, cancellationToken);
        if (group == "apply_patch")
        {
            await PatchChecks.RunAsync(session, runtime, configuration, runId, cancellationToken);
            return;
        }
        if (group == "bash")
        {
            await BashChecks.RunAsync(session, project, runtime.BashActivity, cancellationToken);
            await BashChecks.CheckHostStopAsync(runtime, await McpSession.OpenAsync(client, cancellationToken), project, http, cancellationToken);
            return;
        }
        await ReadFileChecks.RunAsync(session, files, cancellationToken);
    }

    private static async Task CheckAuthenticationAsync(HttpClient http, Uri endpoint, string credential,
        CancellationToken cancellationToken)
    {
        var wrongToken = (credential[0] == 'A' ? 'B' : 'A') + credential[1..];
        foreach (var method in new[] { "tools/list", "tools/call" })
        {
            foreach (var token in new[] { null, wrongToken })
            {
                var scenario = token is null ? "missing token" : "wrong token";
                using var request = CreateToolRequest(endpoint, method);
                if (token is not null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var response = await http.SendAsync(request, cancellationToken);
                Assert(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} rejects a {scenario} with HTTP 401.");
                Assert(response.Headers.WwwAuthenticate.Any(header => header.Scheme == "Bearer"),
                    $"{method} responds to a {scenario} with a Bearer challenge.");
            }

            using var authenticated = CreateToolRequest(endpoint, method, "list_projects", new { });
            authenticated.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var accepted = await http.SendAsync(authenticated, cancellationToken);
            var body = await accepted.Content.ReadAsStringAsync(cancellationToken);
            Assert(accepted.IsSuccessStatusCode, $"{method} accepts the valid token. HTTP {(int)accepted.StatusCode}: {body}");
            Assert(body.Contains("\"result\":", StringComparison.Ordinal), $"{method} returns a JSON-RPC result.");
        }

        using var foreignOrigin = CreateToolRequest(endpoint, "tools/list");
        foreignOrigin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        foreignOrigin.Headers.Add("Origin", "https://example.test");
        using var forbidden = await http.SendAsync(foreignOrigin, cancellationToken);
        Assert(forbidden.StatusCode == HttpStatusCode.Forbidden, "A valid token still requires an allowed Origin when supplied.");

        using var foreignHost = CreateToolRequest(endpoint, "tools/list");
        foreignHost.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        foreignHost.Headers.Host = "example.test";
        using var badRequest = await http.SendAsync(foreignHost, cancellationToken);
        Assert(badRequest.StatusCode == HttpStatusCode.BadRequest, "A valid token still requires an allowed Host.");
    }
}
