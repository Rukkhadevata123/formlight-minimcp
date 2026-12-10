using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MiniMcp.Tools;

/// <summary>Receives one local, content-free completion message for a tool invocation.</summary>
public delegate void ToolCallLogger(Guid runId, LogLevel level, string message);

internal sealed class ToolCallLogging(Guid runId, ToolCallLogger write,
    McpRequestHandler<CallToolRequestParams, CallToolResult> next)
{
    internal async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken token)
    {
        var tool = request.Params?.Name;
        if (tool is not ("read_file" or "bash" or "apply_patch"))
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
                write(runId, level, $"{tool} · {elapsed.TotalMilliseconds:F0} ms · {outcome}");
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
            return (LogLevel.Error, "失败");
        if (result.StructuredContent is { } data)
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
