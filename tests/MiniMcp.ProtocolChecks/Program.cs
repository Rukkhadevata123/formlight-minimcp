using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MiniMcp;
using MiniMcp.Configuration;
using ModelContextProtocol.Protocol;
using static Check;

const string testName = "read_file";
const string protocolVersion = ProtocolVersion;
const string sampleName = "样例.txt";
const string secondLine = "第二行\r\n";
const string sample = "first\n" + secondLine + "third";

if (args is ["tunnel", "--no-autoupdate", "run", "--token-file", var marker])
    return await AccessChecks.RunConnectorFixtureAsync(marker);
if (args is ["--cleanup-fixture", .. var webArgs])
    return await ManagementChecks.RunBrowserHostAsync(webArgs);
if (args is ["--ownership-fixture", var file, var scenario])
    return await OwnershipHost.RunAsync(file, scenario);

string[] groups = [testName, "sessions", "execution", "workspace_patches", "ownership", "mcp_sessions", "bash", "configuration",
    "apply_patch", "patch_faults", "access", "tunnel", "management", "settings_recovery"];
if (args is ["--filter", var group] && groups.Contains(group))
{
    groups = [group];
}
else if (args.Length != 0)
{
    Console.Error.WriteLine($"Usage: MiniMcp.ProtocolChecks [--filter {string.Join('|', groups)}]");
    return 2;
}

var fixture = Directory.CreateTempSubdirectory("minimcp-protocol-");
var exitCode = 0;
try
{
    foreach (var name in groups)
    {
        Console.WriteLine($"RUN {name}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await CheckGroupAsync(fixture.CreateSubdirectory(name), name, deadline.Token);
        Console.WriteLine(name is "read_file" or "mcp_sessions" or "bash" or "apply_patch" or "access" or "tunnel"
            ? $"PASS {name} (Streamable HTTP {protocolVersion})" : $"PASS {name}");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: {error}");
    exitCode = 1;
}
finally
{
    try
    {
        fixture.Delete(recursive: true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot remove the temporary protocol fixture '{fixture.FullName}': {error.Message}");
        exitCode = 1;
    }
}
return exitCode;

static async Task CheckGroupAsync(DirectoryInfo fixture, string group, CancellationToken cancellationToken)
{
    if (group == "sessions")
    {
        await SessionChecks.RunAsync(fixture, cancellationToken);
        return;
    }
    if (group == "execution")
    {
        await ExecutionChecks.RunAsync(fixture, cancellationToken);
        return;
    }
    if (group == "workspace_patches")
    {
        await WorkspacePatchChecks.RunAsync(fixture, cancellationToken);
        return;
    }
    if (group == "ownership")
    {
        await OwnershipChecks.RunAsync(fixture, cancellationToken);
        return;
    }
    var project = fixture.CreateSubdirectory("project").FullName;
    var config = fixture.CreateSubdirectory("config").FullName;
    var paths = new ConfigurationPaths(config, Path.Combine(fixture.FullName, "state"));
    var settings = Path.Combine(config, "local.json");
    if (group is "access" or "tunnel")
    {
        await AccessChecks.RunAsync(new ConfigurationStore(paths), settings, project, group == "tunnel", cancellationToken);
        return;
    }
    var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var credentialFile = Path.Combine(config, LocalCredential.FileName);
    var sampleFile = Path.Combine(project, sampleName);
    await File.WriteAllTextAsync(sampleFile, sample, cancellationToken);
    await File.WriteAllTextAsync(Path.Combine(project, ".env"), "fixture", cancellationToken);
    await File.WriteAllTextAsync(credentialFile, credential, cancellationToken);
    if (OperatingSystem.IsLinux())
        File.SetUnixFileMode(credentialFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    await File.WriteAllTextAsync(settings, """
        {
          "schemaVersion": 3,
          "projects": [{"id":"default","workspaces":[{"id":"main","root":"../project"}]}],
          "port": 8000,
          "authentication": { "mode": "Local" }
        }
        """, cancellationToken);

    var store = new ConfigurationStore(paths);
    var configuration = await store.LoadAsync("local.json", config, cancellationToken: cancellationToken);
    Assert(configuration.RecoveryDirectory == paths.RecoveryDirectory, "Recovery defaults to the user's state directory.");
    if (group == "mcp_sessions")
    {
        await McpWorkspaceChecks.RunAsync(fixture.CreateSubdirectory("local"), store,
            await store.ReadSettingsAsync(settings, config, cancellationToken), cancellationToken,
            http => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential));
        await AccessChecks.CheckSessionsAsync(fixture.CreateSubdirectory("access"), store,
            Path.Combine(config, "access.json"), cancellationToken);
        return;
    }
    if (group == "configuration")
    {
        await ConfigurationChecks.RunAsync(paths, settings, fixture, cancellationToken);
        return;
    }
    if (group == "management")
    {
        await ManagementChecks.RunAsync(store, settings, cancellationToken);
        await ManagementChecks.CheckActivityAsync(store, settings, credential, cancellationToken);
        return;
    }
    if (group == "settings_recovery")
    {
        await ManagementChecks.CheckSettingsRecoveryAsync(new ConfigurationStore(paths), settings, fixture, cancellationToken);
        return;
    }
    if (group == "patch_faults")
    {
        await PatchFaultChecks.RunAsync(configuration.Catalog.Resolve(new("default", "main")).Location, cancellationToken);
        await RecoveryStorageChecks.RunAsync(configuration, fixture.CreateSubdirectory("storage-checks"), cancellationToken);
        return;
    }
    // Kestrel reserves the ephemeral port itself, so no test port probe can race a bind.
    var runId = Guid.CreateVersion7();
    await using var runtime = await McpRuntime.StartAsync(configuration, port: 0, cancellationToken, runId);
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    using var health = await http.GetAsync(new Uri(runtime.Address, "/healthz"), cancellationToken);
    Assert(health.IsSuccessStatusCode, "The loopback /healthz endpoint is available.");

    var endpoint = new Uri(runtime.Address, "/mcp");
    if (group == testName)
        await CheckAuthenticationAsync(http, endpoint, credential, cancellationToken);
    if (group == "apply_patch")
    {
        using var request = CreateToolRequest(endpoint, "tools/call", "apply_patch",
            new { patch = "*** Begin Patch\n*** Add File: nested/denied\n+denied\n*** End Patch" });
        using var denied = await http.SendAsync(request, cancellationToken);
        Assert(denied.StatusCode == HttpStatusCode.Unauthorized, "Direct patch calls require authentication.");
        Assert(!Directory.Exists(paths.RecoveryDirectory) && !Directory.Exists(Path.Combine(project, "nested")),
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
        await CheckHostStopAsync(runtime, await McpSession.OpenAsync(client, cancellationToken), project, http, cancellationToken);
        return;
    }
    var read = await session.CallAsync(testName, new Dictionary<string, object?>
    {
        ["path"] = sampleName,
        ["start_line"] = 2,
        ["end_line"] = 2
    }, cancellationToken);
    var lines = McpSession.Data(read);
    Assert(lines.GetProperty("path").GetString() == sampleName, "The result preserves the relative Unicode path.");
    Assert(lines.GetProperty("content").GetString() == secondLine, "Line two preserves its text and CRLF ending.");
    Assert(lines.GetProperty("startLine").GetInt32() == 2, "The returned start line is 2.");
    Assert(lines.GetProperty("endLine").GetInt32() == 2, "The returned end line is 2.");
    Assert(lines.GetProperty("totalLines").GetInt32() == 3, "The file contains three lines.");
    Assert(!lines.GetProperty("truncated").GetBoolean(), "This range fits within the output budget.");

    await ExpectReadErrorAsync(session, ".env", "private", cancellationToken);
    await ExpectReadErrorAsync(session, "missing.txt", "does not exist", cancellationToken);

    var reread = await session.CallAsync(testName, new() { ["path"] = sampleName }, cancellationToken);
    Assert(McpSession.Data(reread).GetProperty("content").GetString() == sample, "The same client reads after a tool error.");
    Assert(await File.ReadAllTextAsync(sampleFile, cancellationToken) == sample, "Reading leaves the file intact.");
    Assert(!Directory.Exists(paths.RecoveryDirectory), "Reads do not create recovery storage.");
}

static async Task CheckAuthenticationAsync(HttpClient http, Uri endpoint, string credential,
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

static async Task CheckHostStopAsync(McpRuntime runtime, McpSession session, string project, HttpClient http, CancellationToken token)
{
    using var request = CreateToolRequest(new Uri(runtime.Address, "/mcp"), "tools/call", "bash",
        session.Bind(new() { ["command"] = BashChecks.ChildCommand("stop") + "\nwait" }));
    Task<HttpResponseMessage> pending;
    await using (runtime)
    {
        // Keep the HTTP client connected while the owner stops this listener.
        pending = http.SendAsync(request, token);
        await BashChecks.WaitForMarkerAsync(project, "stop", token);
    }
    using var response = await pending;
    Assert(runtime.BashActivity.GetCalls().Count == 0, "Stopping the listener clears its live Bash command.");
    var body = await response.Content.ReadAsStringAsync(token);
    Assert(!body.Contains("\"exitCode\":0", StringComparison.Ordinal), "Host stop interrupted the command.");
    await Task.Delay(TimeSpan.FromSeconds(4), token);
    Assert(!File.Exists(Path.Combine(project, "stop.late")), "Host stop cleaned up the live child.");
}


static async Task ExpectReadErrorAsync(McpSession session, string path, string message, CancellationToken cancellationToken)
{
    var result = await session.CallAsync(testName, new() { ["path"] = path }, cancellationToken);
    Assert(result.IsError == true, $"{path} returns a tool error.");
    Assert(result.StructuredContent is null, $"{path} returns no structured content.");
    Assert(result.Content.OfType<TextContentBlock>().Any(block => block.Text.Contains(message, StringComparison.Ordinal)),
        $"{path} error contains '{message}'.");
}

internal static class Check
{
    internal const string ProtocolVersion = "2026-07-28";

    internal static HttpRequestMessage CreateToolRequest(Uri endpoint, string method, string tool = "read_file", object? arguments = null)
    {
        var parameters = new Dictionary<string, object>
        {
            ["_meta"] = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = ProtocolVersion,
                ["io.modelcontextprotocol/clientInfo"] = new { name = "MiniMcp.ProtocolChecks", version = "1.0" },
                ["io.modelcontextprotocol/clientCapabilities"] = new { }
            }
        };
        var callingTool = method == "tools/call";
        if (callingTool)
        {
            parameters["name"] = tool;
            parameters["arguments"] = arguments ?? new { path = "样例.txt" };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method,
                @params = parameters
            })
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (callingTool)
            request.Headers.Add("Mcp-Name", tool);
        return request;
    }

    internal static JsonElement Structured(CallToolResult result)
    {
        Assert(result.IsError != true, "The tool returned an error: "
            + string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text)));
        Assert(result.StructuredContent is not null, "The tool result includes structured content.");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    internal static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
