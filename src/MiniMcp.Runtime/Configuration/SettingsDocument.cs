namespace MiniMcp.Configuration;

/// <summary>Editable v2 settings. Paths retain their spelling relative to the selected file.</summary>
/// <param name="SchemaVersion">The explicit configuration schema version.</param>
/// <param name="ProjectRoot">The project directory.</param>
/// <param name="Authentication">Client authentication for the MCP listener.</param>
/// <param name="Port">The MCP listener port.</param>
/// <param name="BashPath">An optional path to Bash; an empty value selects automatic discovery.</param>
/// <param name="RecoveryDirectory">An override for the user's default recovery directory.</param>
public sealed record McpSettings(int SchemaVersion, string ProjectRoot, AuthenticationSettings Authentication,
    int Port = 8000, string? BashPath = null, string RecoveryDirectory = "")
{
    /// <summary>Managed tunnel settings, disabled by default.</summary>
    public TunnelSettings Tunnel { get; init; } = new();
}

/// <summary>Client authentication settings.</summary>
/// <param name="Mode">Local or CloudflareAccess.</param>
/// <param name="PublicOrigin">Public origin of the Access application.</param>
/// <param name="Team">Cloudflare Access team.</param>
/// <param name="Audience">Access application audience.</param>
public sealed record AuthenticationSettings(string Mode, string? PublicOrigin = null, string? Team = null,
    string? Audience = null);

/// <summary>Managed tunnel settings.</summary>
/// <param name="Enabled">Whether to launch a managed tunnel.</param>
/// <param name="ExecutablePath">The tunnel program path.</param>
/// <param name="TokenFilePath">The file containing the tunnel credential.</param>
public sealed record TunnelSettings(bool Enabled = false, string? ExecutablePath = null, string? TokenFilePath = null);

/// <summary>A settings draft and the disk revision on which it is based.</summary>
/// <param name="FilePath">Absolute path of the settings file.</param>
/// <param name="Settings">Editable values.</param>
/// <param name="Revision">SHA-256 of the original bytes, or null when creating a new file.</param>
public sealed record SettingsDocument(string FilePath, McpSettings Settings, string? Revision);

/// <summary>The target file changed after the draft was read.</summary>
public sealed class ConfigurationConflictException() : ConfigurationException("Settings changed on disk. Reload the draft before saving.");
