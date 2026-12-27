using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Formlight.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MiniMcp.Tools;

internal sealed class ToolCallLogging(Guid runId, RuntimeLogWriter write,
    McpRequestHandler<CallToolRequestParams, CallToolResult> next)
{
    private const string TargetKey = "MiniMcp.LogTarget";

    // Only the session table can supply a display identity. Never derive one from wire arguments.
    internal static void Bind(RequestContext<CallToolRequestParams> request, SessionDisplay? session,
        Guid? callId = null, Guid? changeId = null)
    {
        if (session is not null)
            request.Items[TargetKey] = new LogTarget(session, callId, changeId);
    }

    internal async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken token)
    {
        var tool = request.Params?.Name;
        if (tool is not ("list_projects" or "open_session" or "close_session" or "list_skills" or "read_skill" or
            "find_files" or "search_text" or "read_file" or "read_image" or "bash" or "apply_patch"))
        {
            return await next(request, token);
        }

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
                var target = request.Items.TryGetValue(TargetKey, out var value) ? value as LogTarget : null;
                var summary = $"{tool} · {elapsed.TotalMilliseconds:F0} ms · {outcome}";
                if (target is not null)
                    summary += $" · {target.Session.Workspace} · 会话 #{target.Session.Number}";
                if (target?.CallId is { } id)
                    summary += $" · callId={id:D}";
                write(runId, level, summary, target);
            }
            catch (Exception)
            {
                // Diagnostics must never turn a completed patch into a failed tool response.
            }
        }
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
            if (tool == "read_image")
            {
                return (LogLevel.Information,
                    $"{data.GetProperty("width").GetInt32()}×{data.GetProperty("height").GetInt32()} · {data.GetProperty("mediaType").GetString()}");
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
