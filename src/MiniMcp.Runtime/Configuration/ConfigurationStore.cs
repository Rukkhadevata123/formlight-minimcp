using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Configuration;

/// <summary>Reports an invalid or unreadable local configuration.</summary>
/// <param name="message">The reason configuration loading failed.</param>
/// <param name="innerException">The underlying failure, when available.</param>
public class ConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed record WorkspaceLocation(string SettingsFile, string ProjectRoot, string RecoveryDirectory);

/// <summary>Resolved settings for one local MCP listener.</summary>
public sealed class RuntimeConfiguration
{
    internal RuntimeConfiguration(WorkspaceLocation workspace, int port,
        string bashPath, LocalCredential? credential, AccessApplication? access, ManagedTunnelSettings? tunnel)
    {
        Workspace = workspace;
        Port = port;
        BashPath = bashPath;
        Credential = credential;
        Access = access;
        Tunnel = tunnel;
    }

    /// <summary>The absolute path of the settings file used to load this configuration.</summary>
    public string SettingsFile => Workspace.SettingsFile;

    /// <summary>The absolute path of the validated project directory.</summary>
    public string ProjectRoot => Workspace.ProjectRoot;

    /// <summary>The configured TCP port for the loopback listener.</summary>
    public int Port { get; }

    /// <summary>The absolute path reserved for recovery records.</summary>
    public string RecoveryDirectory => Workspace.RecoveryDirectory;

    /// <summary>The resolved executable used for each Bash call.</summary>
    public string BashPath { get; }

    /// <summary>The authentication mode used for this run.</summary>
    public string AuthenticationMode => Access is null ? "Local" : "CloudflareAccess";

    /// <summary>The configured public MCP endpoint.</summary>
    public Uri? PublicEndpoint => Access is null ? null : new Uri(Access.Origin, "/mcp");

    /// <summary>Whether this configuration starts a managed connector.</summary>
    public bool ManagedTunnelEnabled => Tunnel is not null;

    internal LocalCredential? Credential { get; }
    internal WorkspaceLocation Workspace { get; }
    internal AccessApplication? Access { get; }
    internal ManagedTunnelSettings? Tunnel { get; }
}

/// <summary>Loads and validates v2 settings and the local client credential.</summary>
public sealed partial class ConfigurationStore
{
    private const int MaxConfigurationBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ConfigurationPaths _paths;

    /// <summary>Uses the default settings and recovery locations for the current user.</summary>
    public ConfigurationStore() : this(ConfigurationPaths.ForCurrentUser()) { }

    internal ConfigurationStore(ConfigurationPaths paths)
    {
        _paths = paths;
    }

    /// <summary>Loads settings for a local listener and checks that client authentication is ready.</summary>
    /// <param name="path">The settings file path, or <see langword="null"/> to use the default.</param>
    /// <param name="workingDirectory">The absolute base directory for a relative settings path.</param>
    /// <param name="cancellationToken">Cancels configuration loading.</param>
    /// <returns>The validated configuration used to start the listener.</returns>
    public async Task<RuntimeConfiguration> LoadAsync(string? path, string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var document = await ReadSettingsAsync(path, workingDirectory, cancellationToken);
        return await ValidateDraftAsync(document, cancellationToken);
    }

    /// <summary>Checks the draft and its local dependencies without writing the settings file.</summary>
    public async Task<RuntimeConfiguration> ValidateDraftAsync(SettingsDocument document, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settingsFile = document.FilePath;
        var settings = document.Settings;
        var (workspace, bash, access, tunnel) = ResolveSettings(settings, settingsFile);
        var credentialFile = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        var credential = access is null ? await LocalCredential.LoadAsync(credentialFile, cancellationToken) : null;
        return new RuntimeConfiguration(workspace, settings.Port, bash, credential, access, tunnel);
    }

    private (WorkspaceLocation Workspace, string Bash, AccessApplication? Access, ManagedTunnelSettings? Tunnel)
        ResolveSettings(McpSettings settings, string settingsFile)
    {
        var (workspace, tokenFile) = ResolveWorkspace(settings, settingsFile);
        var configuredBash = string.IsNullOrEmpty(settings.BashPath) ? null
            : ResolveRelativeTo(settings.BashPath, settingsFile, "bashPath");
        var access = AccessApplication.From(settings.Authentication);
        var tunnel = ResolveTunnel(settings.Tunnel, access, settingsFile, tokenFile);
        return (workspace, BashExecutable.Find(configuredBash), access, tunnel);
    }

    internal (WorkspaceLocation Location, string? TunnelCredential) ResolveWorkspace(McpSettings settings, string settingsFile)
    {
        ValidateSettings(settings);
        if (!Path.IsPathFullyQualified(settingsFile))
            throw new ConfigurationException("The settings draft requires an absolute file path.");
        var projectPath = ResolveRelativeTo(settings.ProjectRoot, settingsFile, "projectRoot");

        string root;
        try
        {
            root = ProjectWorkspace.ValidateRoot(projectPath);
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Cannot use the project directory '{projectPath}': {error.Message}", error);
        }

        var recovery = settings.RecoveryDirectory.Length == 0 ? _paths.RecoveryDirectory
            : ResolveRelativeTo(settings.RecoveryDirectory, settingsFile, "recoveryDirectory");
        if (ProjectWorkspace.ContainsPath(root, recovery) || ProjectWorkspace.ContainsPath(recovery, root))
            throw new ConfigurationException("The project and recovery directories must be separate.");
        try
        {
            ProjectWorkspace.RejectLinksInPath(recovery);
            if (File.Exists(recovery))
                throw new ConfigurationException("recoveryDirectory must name a directory.");
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Cannot use the recovery directory '{recovery}': {error.Message}", error);
        }

        var credentialFile = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        if (ProjectWorkspace.SamePath(credentialFile, settingsFile) || ProjectWorkspace.ContainsPath(recovery, settingsFile))
            throw new ConfigurationException("Keep settings separate from the credential and recovery storage.");
        if (ProjectWorkspace.ContainsPath(root, credentialFile))
            throw new ConfigurationException("Keep the settings and local credential files outside the project root.");

        var workspace = new WorkspaceLocation(settingsFile, root, recovery);
        var tokenFile = settings.Tunnel.Enabled ? ResolveTunnelCredentialLocation(settings.Tunnel, workspace) : null;
        return (workspace, tokenFile);
    }

    /// <summary>Reads editable settings and the revision required to save them.</summary>
    public async Task<SettingsDocument> ReadSettingsAsync(string? path, string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var file = ResolveSettingsPath(path, workingDirectory);
        try
        {
            ProjectWorkspace.RejectLinksInPath(file);
            var bytes = await ReadOnlyFile.ReadAsync(file, MaxConfigurationBytes, cancellationToken);
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            var settings = JsonSerializer.Deserialize<McpSettings>(bytes.AsSpan(offset), JsonOptions)
                ?? throw new JsonException("Configuration must be a JSON object.");
            return settings.SchemaVersion == 2
                ? new SettingsDocument(file, settings, Convert.ToHexString(SHA256.HashData(bytes)))
                : throw new ConfigurationException("settings.json requires an explicit schemaVersion of 2.");
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ConfigurationException($"Cannot load '{file}': {error.Message}", error);
        }
    }

    /// <summary>Resolves the selected file for both opening and creating drafts.</summary>
    public string ResolveSettingsPath(string? path, string workingDirectory)
    {
        return path is null ? _paths.SettingsFile : Resolve(path, workingDirectory, "--config");
    }

    private static void ValidateSettings(McpSettings settings)
    {
        if (settings.SchemaVersion != 2)
            throw new ConfigurationException("settings.json requires an explicit schemaVersion of 2.");
        if (settings.Port is < 1 or > 65535)
            throw new ConfigurationException("port must be between 1 and 65535.");
    }

    private static string ResolveRelativeTo(string? path, string configFile, string field)
    {
        return Resolve(path, Path.GetDirectoryName(configFile)!, field);
    }

    private static string Resolve(string? path, string directory, string field)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw new ConfigurationException($"{field} requires a relative path or a fully qualified absolute path.");
        try
        {
            return Path.GetFullPath(path, directory);
        }
        catch (ArgumentException error)
        {
            throw new ConfigurationException($"Invalid {field} path: {error.Message}", error);
        }
    }
}
