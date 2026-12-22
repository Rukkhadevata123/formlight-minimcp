using System.Collections.Immutable;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using MiniMcp.Configuration;
using Formlight.Execution.Processes;
using MiniMcp.Services.Processes;
using Formlight.Execution;

namespace MiniMcp.Web;

internal enum RuntimeStatus { Stopped, Starting, Running, Stopping, StartFailed, CleanupRequired }

internal sealed record RunTarget(WorkspaceCatalog Catalog, Uri Endpoint, string AuthenticationMode, Uri? PublicEndpoint,
    string BashPath, string RecoveryDirectory, bool ManagedTunnelEnabled)
{
    internal ImmutableArray<WorkspaceTarget> Workspaces => Catalog.Targets;

    internal static RunTarget From(RuntimeConfiguration configuration)
    {
        return new(configuration.Catalog, new Uri($"http://127.0.0.1:{configuration.Port}/mcp"), configuration.AuthenticationMode,
            configuration.PublicEndpoint, configuration.BashPath, configuration.RecoveryDirectory, configuration.ManagedTunnelEnabled);
    }
}

/// <summary>A retained management event with its sequence in the current host.</summary>
public sealed record RuntimeLogEntry(long Sequence, Guid RunId, DateTimeOffset At, LogLevel Level, string Message,
    LogTarget? Target)
{
    internal string ExportLine => $"{At:O} [{Level}] {RunId:D} {Message}";
}

internal sealed record RuntimeSnapshot(RuntimeStatus Status = RuntimeStatus.Stopped, Guid? RunId = null,
    RunTarget? Target = null, DateTimeOffset? StartedAt = null, TunnelSnapshot? Tunnel = null, string? Error = null)
{
    internal ImmutableArray<RuntimeLogEntry> Logs { get; init; } = [];
    internal BashActivity? BashActivity { get; init; }
    internal long SettingsVersion { get; init; }
    internal ImmutableArray<string> PendingChanges { get; init; } = [];
    internal bool CanStart => Status is RuntimeStatus.Stopped or RuntimeStatus.StartFailed;
    internal bool CanStop => Status is RuntimeStatus.Running or RuntimeStatus.CleanupRequired;
    internal string StatusText => Status switch
    {
        RuntimeStatus.Stopped when RunId is null => "尚未启动",
        RuntimeStatus.Starting => "启动中",
        RuntimeStatus.Running => "运行中",
        RuntimeStatus.Stopping => "正在清理",
        RuntimeStatus.StartFailed => "启动失败",
        RuntimeStatus.CleanupRequired => "清理未完成",
        _ => "已停止"
    };

    internal static string DescribeStartError(Exception error, RunTarget? target)
    {
        // JSON and OS exception messages may echo arbitrary input. Only emit known diagnostic text.
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is WorkspaceBusyException busy)
                return $"工作区 {busy.Key} 已被其他写入者占用。请检查其他实例及残留子进程。";
            if (cause is AddressInUseException or SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
                return $"本机端口 {target?.Endpoint.Port} 已被占用。释放端口或修改配置后可重试启动。";
            if (cause is JsonException)
                return "settings.json 的格式或字段无效，请检查 v3 配置。";
        }

        if (error is not ConfigurationException)
            return "MCP 启动失败，请检查本机监听地址、项目目录和执行权限。";

        var message = error.Message;
        bool Starts(string prefix)
        {
            return message.StartsWith(prefix, StringComparison.Ordinal);
        }

        return message switch
        {
            _ when Starts("projects") => message,
            _ when Starts("bashPath") || Starts("Cannot locate Bash") => "未找到可执行的 Bash，请检查 bashPath。",
            _ when Starts("Cannot load") => "无法读取 settings.json，请检查文件路径和权限。",
            _ when Starts("Cannot locate cloudflared") => "未找到可执行的 cloudflared，请检查 tunnel.executablePath。",
            _ when Starts("authentication.") => "请检查 authentication 中的认证方式、HTTPS 公网地址、团队名称与 AUD。",
            _ when message.Contains("credential", StringComparison.OrdinalIgnoreCase) || message.Contains("token", StringComparison.OrdinalIgnoreCase)
                => "认证凭据无效，请检查所选接入方式的凭据文件、内容和权限。",
            "port must be between 1 and 65535." => "port 必须在 1 到 65535 之间。",
            _ when Starts("settings.json requires schemaVersion") => "请使用 schemaVersion 3，将旧版 projectRoot 改写为 projects[].workspaces[].root。原文件已保留。",
            _ => "运行配置校验失败，请使用 minimcp check 检查已保存的 v3 配置。"
        };
    }
}
