using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Check;

internal sealed record McpSession(McpClient Client, string Project, string Workspace, Guid Id, string? Conversation)
{
    internal static async Task<McpClient> ConnectAsync(Uri endpoint, HttpClient http, CancellationToken token,
        bool ownsHttpClient = false)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            ConnectionTimeout = TimeSpan.FromSeconds(5)
        }, http, ownsHttpClient: ownsHttpClient);
        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = ProtocolVersion }, cancellationToken: token);
    }

    internal static async Task CheckToolsAsync(McpClient client, CancellationToken token)
    {
        var tools = await client.ListToolsAsync(cancellationToken: token);
        Assert(tools.Select(tool => tool.Name).Order().SequenceEqual(
            ["apply_patch", "bash", "close_session", "find_files", "list_projects", "list_skills", "open_session",
                "read_file", "read_image", "read_skill", "search_text"]),
            "The catalog contains the session, search, image, execution and project skill tools.");
        foreach (var tool in tools)
        {
            var schema = tool.ProtocolTool.InputSchema;
            var required = schema.TryGetProperty("required", out var array)
                ? array.EnumerateArray().Select(element => element.GetString()).Order().ToArray() : [];
            string[] expected = tool.Name switch
            {
                "list_projects" => [],
                "open_session" => ["project_id", "workspace_id"],
                "close_session" => ["session_id"],
                "find_files" or "list_skills" => ["project_id", "session_id", "workspace_id"],
                "search_text" => ["project_id", "query", "session_id", "workspace_id"],
                "read_skill" => ["name", "project_id", "session_id", "workspace_id"],
                "read_file" or "read_image" => ["path", "project_id", "session_id", "workspace_id"],
                "bash" => ["command", "project_id", "session_id", "workspace_id"],
                _ => ["patch", "project_id", "session_id", "workspace_id"]
            };
            string[] optional = tool.Name switch
            {
                "find_files" => ["directory", "name", "glob", "max_depth", "limit"],
                "search_text" => ["directory", "glob", "regex", "case_sensitive", "context_lines", "limit"],
                "read_file" => ["start_line", "end_line"],
                "read_skill" => ["file"],
                "bash" => ["workdir", "timeout_seconds"],
                "apply_patch" => ["dry_run", "expected_revision"],
                _ => []
            };
            var properties = schema.TryGetProperty("properties", out var fields)
                ? fields.EnumerateObject().Select(property => property.Name).Order().ToArray() : [];
            Assert(required.SequenceEqual(expected) && properties.SequenceEqual(expected.Concat(optional).Order())
                && tool.ProtocolTool.OutputSchema is not null,
                $"Unexpected schema for {tool.Name}: {schema}");
            if (tool.Name is "find_files" or "search_text" or "read_image")
            {
                Assert(tool.ProtocolTool.Annotations is { ReadOnlyHint: true, DestructiveHint: false, OpenWorldHint: false },
                    "Workspace searches and image reads are read-only and confined to the registered workspace.");
            }
        }
    }

    internal static async Task<McpSession> OpenAsync(McpClient client, CancellationToken token,
        string project = "default", string workspace = "main", string? conversation = null)
    {
        var result = Structured(await client.CallToolAsync("open_session", new Dictionary<string, object?>
        {
            ["project_id"] = project,
            ["workspace_id"] = workspace
        }, options: Options(conversation), cancellationToken: token));
        var id = result.GetProperty("session_id").GetGuid();
        Assert(id != Guid.Empty && result.GetProperty("project_id").GetString() == project
            && result.GetProperty("workspace_id").GetString() == workspace, "Open returns a bound handle.");
        return new McpSession(client, project, workspace, id, conversation);
    }

    internal Dictionary<string, object?> Bind(Dictionary<string, object?> args)
    {
        return new Dictionary<string, object?>(args)
        {
            ["project_id"] = Project,
            ["workspace_id"] = Workspace,
            ["session_id"] = Id
        };
    }

    internal async Task<CallToolResult> CallAsync(string name, Dictionary<string, object?> args, CancellationToken token)
    {
        var result = await Client.CallToolAsync(name, Bind(args), options: Options(Conversation), cancellationToken: token);
        if (result.IsError != true)
        {
            var output = Structured(result);
            Assert(output.GetProperty("project_id").GetString() == Project
                && output.GetProperty("workspace_id").GetString() == Workspace
                && output.GetProperty("callId").GetGuid() != Guid.Empty, "Execution preserves the target and call ID.");
        }
        return result;
    }

    internal async Task<CallToolResult> CloseAsync(CancellationToken token)
    {
        return await Client.CallToolAsync("close_session", new Dictionary<string, object?> { ["session_id"] = Id },
            options: Options(Conversation), cancellationToken: token);
    }

    private static RequestOptions? Options(string? conversation)
    {
        return conversation is null ? null : new RequestOptions { Meta = new JsonObject { ["openai/session"] = conversation } };
    }

    internal static JsonElement Data(CallToolResult result)
    {
        return Structured(result).GetProperty("data");
    }
}
