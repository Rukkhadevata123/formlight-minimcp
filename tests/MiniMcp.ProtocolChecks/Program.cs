using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MiniMcp;
using MiniMcp.Configuration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

const string testName = "read_file";
const string protocolVersion = "2026-07-28";
const string sampleName = "样例.txt";
const string secondLine = "第二行\r\n";
const string sample = "first\n" + secondLine + "third";

if (args.Length != 0 && args is not ["--filter", testName])
{
    Console.Error.WriteLine($"Usage: MiniMcp.ProtocolChecks [--filter {testName}]");
    return 2;
}

var fixture = Directory.CreateTempSubdirectory("minimcp-protocol-");
var exitCode = 0;
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await CheckReadFileAsync(fixture, deadline.Token);
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL {testName}: {error}");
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
if (exitCode == 0)
    Console.WriteLine($"PASS {testName} (Streamable HTTP {protocolVersion})");
return exitCode;

static async Task CheckReadFileAsync(DirectoryInfo fixture, CancellationToken cancellationToken)
{
    var project = fixture.CreateSubdirectory("project").FullName;
    var config = fixture.CreateSubdirectory("config").FullName;
    var paths = new ConfigurationPaths(config, Path.Combine(fixture.FullName, "state"));
    var settings = Path.Combine(config, "local.json");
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
          "schemaVersion": 2,
          "projectRoot": "../project",
          "port": 8000,
          "authentication": { "mode": "Local" }
        }
        """, cancellationToken);

    var configuration = await new ConfigurationStore(paths)
        .LoadAsync("local.json", config, cancellationToken: cancellationToken);
    Assert(configuration.RecoveryDirectory == paths.RecoveryDirectory, "Recovery defaults to the user's state directory.");
    // Kestrel reserves the ephemeral port itself, so no test port probe can race a bind.
    await using var runtime = await McpRuntime.StartAsync(configuration, port: 0, cancellationToken);
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    using var health = await http.GetAsync(new Uri(runtime.Address, "/healthz"), cancellationToken);
    Assert(health.IsSuccessStatusCode, "The loopback /healthz endpoint is available.");

    var endpoint = new Uri(runtime.Address, "/mcp");
    await CheckAuthenticationAsync(http, endpoint, credential, cancellationToken);
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    var transport = new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = endpoint,
        TransportMode = HttpTransportMode.StreamableHttp,
        EnableStandaloneGetStream = false,
        ConnectionTimeout = TimeSpan.FromSeconds(5)
    }, http, loggerFactory: null, ownsHttpClient: false);
    await using var client = await McpClient.CreateAsync(transport,
        new McpClientOptions { ProtocolVersion = protocolVersion }, cancellationToken: cancellationToken);

    var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
    Assert(tools.Select(tool => tool.Name).SequenceEqual([testName]), "The tool catalog contains only read_file.");
    var read = await client.CallToolAsync(testName, new Dictionary<string, object?>
    {
        ["path"] = sampleName,
        ["start_line"] = 2,
        ["end_line"] = 2
    }, cancellationToken: cancellationToken);
    var lines = Structured(read);
    Assert(lines.GetProperty("path").GetString() == sampleName, "The result preserves the relative Unicode path.");
    Assert(lines.GetProperty("content").GetString() == secondLine, "Line two preserves its text and CRLF ending.");
    Assert(lines.GetProperty("startLine").GetInt32() == 2, "The returned start line is 2.");
    Assert(lines.GetProperty("endLine").GetInt32() == 2, "The returned end line is 2.");
    Assert(lines.GetProperty("totalLines").GetInt32() == 3, "The file contains three lines.");
    Assert(!lines.GetProperty("truncated").GetBoolean(), "This range fits within the output budget.");

    await ExpectReadErrorAsync(client, ".env", "private", cancellationToken);
    await ExpectReadErrorAsync(client, "missing.txt", "does not exist", cancellationToken);

    var reread = await client.CallToolAsync(testName, new Dictionary<string, object?> { ["path"] = sampleName },
        cancellationToken: cancellationToken);
    Assert(Structured(reread).GetProperty("content").GetString() == sample, "The same client reads after a tool error.");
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

        using var authenticated = CreateToolRequest(endpoint, method);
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

static HttpRequestMessage CreateToolRequest(Uri endpoint, string method)
{
    var parameters = new Dictionary<string, object>
    {
        ["_meta"] = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = protocolVersion,
            ["io.modelcontextprotocol/clientInfo"] = new { name = "MiniMcp.ProtocolChecks", version = "1.0" },
            ["io.modelcontextprotocol/clientCapabilities"] = new { }
        }
    };
    var callingTool = method == "tools/call";
    if (callingTool)
    {
        parameters["name"] = testName;
        parameters["arguments"] = new { path = sampleName };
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
    request.Headers.Add("MCP-Protocol-Version", protocolVersion);
    request.Headers.Add("Mcp-Method", method);
    if (callingTool)
        request.Headers.Add("Mcp-Name", testName);
    return request;
}

static async Task ExpectReadErrorAsync(McpClient client, string path, string message, CancellationToken cancellationToken)
{
    var result = await client.CallToolAsync(testName, new Dictionary<string, object?> { ["path"] = path },
        cancellationToken: cancellationToken);
    Assert(result.IsError == true, $"{path} returns a tool error.");
    Assert(result.StructuredContent is null, $"{path} returns no structured content.");
    Assert(result.Content.OfType<TextContentBlock>().Any(block => block.Text.Contains(message, StringComparison.Ordinal)),
        $"{path} error contains '{message}'.");
}

static JsonElement Structured(CallToolResult result)
{
    Assert(result.IsError != true, "The tool returned an error: "
        + string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text)));
    Assert(result.StructuredContent is not null, "The tool result includes structured content.");
    return JsonSerializer.SerializeToElement(result.StructuredContent);
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
