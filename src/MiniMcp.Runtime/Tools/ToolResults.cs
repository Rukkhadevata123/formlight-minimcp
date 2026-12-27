using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Formlight.Execution.Patching;
using Formlight.Execution;
using ModelContextProtocol.Protocol;

namespace MiniMcp.Tools;

internal sealed record ProjectList(ProjectInfo[] Projects);
internal sealed record ProjectInfo(string Id, WorkspaceInfo[] Workspaces);
internal sealed record WorkspaceInfo(string Id, bool Available, string? Branch, string? Commit)
{
    internal static WorkspaceInfo From(WorkspaceTarget entry)
    {
        const string prefix = "refs/heads/";
        return entry.Head?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? new(entry.Key.WorkspaceId, entry.Available, entry.Head[prefix.Length..], null)
            : new(entry.Key.WorkspaceId, entry.Available, null, entry.Head);
    }
}

internal sealed record SessionInfo([property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("workspace_id")] string WorkspaceId, [property: JsonPropertyName("session_id")] Guid SessionId);
internal sealed record SessionClosed(bool Closed);
internal sealed record ToolOutput<T>([property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("workspace_id")] string WorkspaceId, Guid CallId, string Outcome, string Cleanup, T Data);

internal static class ToolResults
{
    internal static CallToolResult FromExecution<T>(SessionHandle handle, CallKey key, ExecutionResult<T> result)
    {
        if (result.Value is null)
            return Failure(result.Outcome, result.Error ?? "The call did not complete.", key, result.Cleanup, result.Patch);

        if (result.Value is SessionImageReadResult imageRead)
        {
            var image = imageRead.Image;
            var output = new ToolOutput<ImageMetadata>(handle.Project.Value, handle.Workspace.Value, key.CallId,
                result.Outcome.ToString(), result.Cleanup.ToString(), image.Metadata);
            var json = JsonSerializer.SerializeToElement(output, JsonSerializerOptions.Web);
            var summary = $"{image.Path} · {image.Width} × {image.Height} · {image.MediaType} · {(image.ByteCount + 1023) / 1024} KiB";
            return new CallToolResult
            {
                StructuredContent = json,
                Content =
                [
                    new TextContentBlock { Text = summary },
                    ImageContentBlock.FromBytes(image.Bytes, image.MediaType)
                ]
            };
        }

        var data = result.Value is SessionReadResult read ? (object)read.File : result.Value;
        return Success(new ToolOutput<object>(handle.Project.Value, handle.Workspace.Value, key.CallId,
            result.Outcome.ToString(), result.Cleanup.ToString(), data));
    }

    internal static CallToolResult Success<T>(T value)
    {
        var json = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
        return new CallToolResult { StructuredContent = json, Content = [new TextContentBlock { Text = json.GetRawText() }] };
    }

    internal static CallToolResult Failure(CallOutcome outcome, string message, CallKey? key = null,
        ProcessCleanup cleanup = ProcessCleanup.NotStarted, PatchReceipt? patch = null)
    {
        // Errors do not conform to a tool's success schema. Preserve machine-readable facts in result metadata.
        var meta = new JsonObject { ["minimcp/outcome"] = outcome.ToString(), ["minimcp/cleanup"] = cleanup.ToString() };
        if (key is { } call)
            meta["minimcp/callId"] = call.CallId;
        if (patch is not null)
        {
            meta["minimcp/patch"] = JsonSerializer.SerializeToNode(new
            {
                patch.RunId,
                patch.ChangeId,
                verifiedState = patch.VerifiedState?.ToString(),
                patch.RecordVerified,
                patch.CleanupIncomplete
            }, JsonSerializerOptions.Web);
        }
        return new CallToolResult
        {
            IsError = true,
            Meta = meta,
            Content = [new TextContentBlock { Text = $"[{outcome}] {message}" }]
        };
    }
}
