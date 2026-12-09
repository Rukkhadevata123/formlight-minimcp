using System.Globalization;
using MiniMcp.Configuration;

namespace MiniMcp.Web.Components.Pages;

// Browser inputs stay editable even while the port is blank or otherwise invalid.
internal sealed record SettingsFields
{
    internal string Project { get; set; } = "";
    internal string Port { get; set; } = "";
    internal string Mode { get; set; } = "Local";
    internal string? Origin { get; set; }
    internal string? Team { get; set; }
    internal string? Audience { get; set; }
    internal string? Bash { get; set; }
    internal string Recovery { get; set; } = "";
    internal bool Tunnel { get; set; }
    internal string? Executable { get; set; }
    internal string? TokenPath { get; set; }

    internal static SettingsFields From(McpSettings settings)
    {
        return new()
        {
            Project = settings.ProjectRoot,
            Port = settings.Port.ToString(CultureInfo.InvariantCulture),
            Mode = settings.Authentication.Mode,
            Origin = settings.Authentication.PublicOrigin,
            Team = settings.Authentication.Team,
            Audience = settings.Authentication.Audience,
            Bash = settings.BashPath,
            Recovery = settings.RecoveryDirectory,
            Tunnel = settings.Tunnel.Enabled,
            Executable = settings.Tunnel.ExecutablePath,
            TokenPath = settings.Tunnel.TokenFilePath
        };
    }

    internal McpSettings ToSettings()
    {
        var port = int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 65535
            ? parsed : throw new ConfigurationException("端口必须是 1 到 65535 之间的整数。");
        return new(2, Project, new(Mode, Origin, Team, Audience), port, Bash, Recovery)
        {
            Tunnel = new(Mode == "CloudflareAccess" && Tunnel, Executable, TokenPath)
        };
    }
}
