using System.Text.Json;
using ModelContextProtocol.Protocol;

internal static class Check
{
    internal const string ProtocolVersion = "2026-07-28";

    internal static HttpClient CreateLoopbackClient()
    {
        return new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    }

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
            parameters["arguments"] = arguments ?? new { path = ProtocolFixture.SampleName };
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
