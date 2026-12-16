using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MiniMcp.Tools;

internal sealed class ToolCallLogging(Guid runId, RuntimeLogWriter write,
    McpRequestHandler<CallToolRequestParams, CallToolResult> next)
{
    internal async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken token)
    {
        var tool = request.Params?.Name;
        if (tool is not ("read_file" or "bash" or "apply_patch" or "list_projects" or "open_session" or "close_session"))
            return await next(request, token);

        var started = Stopwatch.GetTimestamp();
        CallToolResult? result = null;
        var cancelled = false;
        try
        {
            result = await next(request, token);
            return result;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            try
            {
                var (level, outcome) = cancelled ? (LogLevel.Information, "已取消") : Describe(tool, result);
                write(runId, level, $"{tool} · {elapsed.TotalMilliseconds:F0} ms · {outcome}{Target(result)}");
            }
            catch (Exception)
            {
                // Diagnostics must never turn a completed patch into a failed tool response.
            }
        }
    }

    private static string Target(CallToolResult? result)
    {
        // Only echo identifiers returned by a successful, validated operation. Never log raw arguments or session IDs.
        if (result?.StructuredContent is not { } output || !output.TryGetProperty("project_id", out var project))
            return "";
        var target = $" · {project.GetString()}/{output.GetProperty("workspace_id").GetString()}";
        return output.TryGetProperty("callId", out var id) ? $"{target} · callId={id.GetGuid():D}" : target;
    }

    private static (LogLevel Level, string Outcome) Describe(string tool, CallToolResult? result)
    {
        if (result is null || result.IsError is true)
        {
            var outcome = result?.Meta?["minimcp/outcome"]?.GetValue<string>();
            var diagnostic = outcome == "Cancelled" ? "已取消" : outcome is null ? "失败" : $"失败 · {outcome}";
            if (result?.Meta?["minimcp/patch"]?["changeId"] is { } id)
                diagnostic += $" · changeId={id}";
            return (outcome == "Cancelled" ? LogLevel.Information : LogLevel.Error, diagnostic);
        }
        if (result.StructuredContent is { } output && output.TryGetProperty("data", out var data))
        {
            if (tool == "bash")
            {
                if (data.GetProperty("timedOut").GetBoolean())
                    return (LogLevel.Error, "超时");
                return (LogLevel.Information, $"退出码 {data.GetProperty("exitCode").GetInt32()}");
            }
            if (tool == "apply_patch")
            {
                var count = data.GetProperty("changes").GetArrayLength();
                if (data.GetProperty("dryRun").GetBoolean())
                    return (LogLevel.Information, $"预演 · {count} 个文件");
                var commit = data.GetProperty("commit");
                var outcome = commit.GetProperty("cleanupIncomplete").GetBoolean() ? "已提交，清理未完成" : "已提交";
                return (LogLevel.Information, $"{outcome} · {count} 个文件 · changeId={commit.GetProperty("changeId").GetGuid():D}");
            }
        }
        return (LogLevel.Information, "成功");
    }
}
