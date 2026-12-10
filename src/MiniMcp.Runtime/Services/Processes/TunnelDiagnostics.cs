using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MiniMcp.Services.Processes;

internal sealed class TunnelDiagnostics(Guid runId, RuntimeLogWriter write)
{
    private const int MaxLineLength = 8192;
    private readonly Lock _gate = new();
    private readonly HashSet<(LogLevel Level, string Summary)> _recent = [];
    private long _windowStart = Stopwatch.GetTimestamp();

    internal async Task DrainAsync(TextReader reader)
    {
        // Start both pumps even when the first pipe already has a full buffer.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var buffer = new char[2048];
        var line = new char[MaxLineLength];
        var length = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] is '\n' or '\r')
                {
                    if (length is > 0 and <= MaxLineLength)
                        ProcessLine(line.AsMemory(0, length));
                    length = 0;
                }
                else if (length < MaxLineLength)
                {
                    line[length++] = buffer[i];
                }
                else
                {
                    length = MaxLineLength + 1; // Discard the entire oversized record through its delimiter.
                }
            }
        }
        if (length is > 0 and <= MaxLineLength)
            ProcessLine(line.AsMemory(0, length));
    }

    private void ProcessLine(ReadOnlyMemory<char> line)
    {
        if (line.Span.Trim().SequenceEqual("Provided Tunnel token is not valid."))
        {
            Publish(LogLevel.Error, "隧道凭据无效");
            return;
        }
        if (!line.Span.TrimStart().StartsWith("{", StringComparison.Ordinal))
            return;

        try
        {
            using var json = JsonDocument.Parse(line);
            var entry = json.RootElement;
            var level = Text(entry, "level") switch
            {
                "info" => LogLevel.Information,
                "warn" or "warning" => LogLevel.Warning,
                "error" or "fatal" or "panic" => LogLevel.Error,
                _ => LogLevel.None
            };
            if (level == LogLevel.None)
                return;

            // Output only our vocabulary, a bounded numeric index, and known protocol names.
            // cloudflared can put headers, URLs, credentials or origin details in any text field.
            var message = Text(entry, "message");
            var summary = message switch
            {
                "Registered tunnel connection" => "已连接 Cloudflare 边缘节点",
                "Unregistered tunnel connection" or "Connection terminated" => "隧道连接已断开",
                _ when message.StartsWith("Retrying connection", StringComparison.Ordinal) => "正在重试隧道连接",
                "Failed to dial a quic connection" or "Unable to establish connection."
                    or "Unable to establish connection with Cloudflare edge" => "无法连接 Cloudflare 边缘节点",
                "Serve tunnel error" or "Failed to serve tunnel connection" => "隧道连接出错",
                "Request failed" => "请求转发失败",
                _ when level >= LogLevel.Warning => "连接器报告异常",
                _ => null
            };
            if (summary is null)
                return;

            var reason = FailureReason(Text(entry, "error")) ?? FailureReason(message);
            if (reason is not null)
                summary += $" · {reason}";
            if (entry.TryGetProperty("connIndex", out var index) && index.ValueKind == JsonValueKind.Number
                && index.TryGetByte(out var connection))
            {
                summary += $" · 连接 #{connection}";
            }
            var protocol = Text(entry, "protocol");
            if (protocol is "quic" or "http2")
                summary += $" · {protocol}";
            Publish(level, summary);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // A malformed record or an invalid Unicode escape must not stop either pipe.
        }
    }

    private static string Text(JsonElement entry, string key)
    {
        return entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : string.Empty;
    }

    private static string? FailureReason(string detail)
    {
        bool Has(string text)
        {
            return detail.Contains(text, StringComparison.OrdinalIgnoreCase);
        }
        return detail switch
        {
            _ when Has("no such host") || Has("DNS lookup") => "DNS 解析失败",
            _ when Has("connection refused") || Has("actively refused") => "连接被拒绝",
            _ when Has("x509:") || Has("certificate verify failed") => "证书验证失败",
            _ when Has("timeout") || Has("timed out") || Has("deadline exceeded") => "连接超时",
            _ when Has("unauthorized") || Has("invalid tunnel secret") => "隧道认证失败",
            _ when Has("unable to reach the origin service") => "源站不可达",
            _ => null
        };
    }

    private void Publish(LogLevel level, string summary)
    {
        lock (_gate)
        {
            if (Stopwatch.GetElapsedTime(_windowStart) >= TimeSpan.FromSeconds(10))
            {
                _windowStart = Stopwatch.GetTimestamp();
                _recent.Clear();
            }
            if (_recent.Count(item => item.Level == level) >= 8 || !_recent.Add((level, summary)))
                return;
        }

        try
        {
            write(runId, level, $"cloudflared · {summary}");
        }
        catch (Exception)
        {
            // A closed console or local observer must not stop draining the connector pipes.
        }
    }
}
