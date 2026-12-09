using System.Text;
using System.Text.Json;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Configuration;

/// <summary>Reports an invalid or unreadable local configuration.</summary>
/// <param name="message">The reason configuration loading failed.</param>
/// <param name="innerException">The underlying failure, when available.</param>
public sealed class ConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>Resolved settings for one local MCP listener.</summary>
public sealed class RuntimeConfiguration
{
    internal RuntimeConfiguration(string settingsFile, string projectRoot, int port, string recoveryDirectory,
        LocalCredential credential)
    {
        SettingsFile = settingsFile;
        ProjectRoot = projectRoot;
        Port = port;
        RecoveryDirectory = recoveryDirectory;
        Credential = credential;
    }

    /// <summary>The absolute path of the settings file used to load this configuration.</summary>
    public string SettingsFile { get; }

    /// <summary>The absolute path of the validated project directory.</summary>
    public string ProjectRoot { get; }

    /// <summary>The configured TCP port for the loopback listener.</summary>
    public int Port { get; }

    /// <summary>The absolute path reserved for recovery records.</summary>
    public string RecoveryDirectory { get; }

    internal LocalCredential Credential { get; }
}

/// <summary>Loads and validates v2 settings and the local client credential.</summary>
public sealed class ConfigurationStore
{
    private const int MaxConfigurationBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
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
        var settingsFile = path is null ? _paths.SettingsFile : Resolve(path, workingDirectory, "--config");
        var settings = await ReadSettingsAsync(settingsFile, cancellationToken);
        ValidateSettings(settings);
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
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Cannot use the recovery directory '{recovery}': {error.Message}", error);
        }

        var credentialFile = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        if (ProjectWorkspace.ContainsPath(root, credentialFile))
            throw new ConfigurationException("Keep the settings and local credential files outside the project root.");

        var credential = await LocalCredential.LoadAsync(credentialFile, cancellationToken);
        return new RuntimeConfiguration(settingsFile, root, settings.Port, recovery, credential);
    }

    private static async Task<Settings> ReadSettingsAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            ProjectWorkspace.RejectLinksInPath(file);
            var bytes = await ReadOnlyFile.ReadAsync(file, MaxConfigurationBytes, cancellationToken);
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            return JsonSerializer.Deserialize<Settings>(bytes.AsSpan(offset), JsonOptions)
                ?? throw new JsonException("Configuration must be a JSON object.");
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ConfigurationException($"Cannot load '{file}': {error.Message}", error);
        }
    }

    private static void ValidateSettings(Settings settings)
    {
        if (settings.SchemaVersion != 2)
            throw new ConfigurationException("settings.json requires an explicit schemaVersion of 2.");
        if (settings.Port is < 1 or > 65535)
            throw new ConfigurationException("port must be between 1 and 65535.");
        if (settings.Authentication?.Mode == "CloudflareAccess")
            throw new ConfigurationException("Cloudflare Access is not supported by this build.");
        if (settings.Authentication?.Mode != "Local")
            throw new ConfigurationException("Set authentication.mode to Local.");
        if (settings.Tunnel.Enabled)
            throw new ConfigurationException("The tunnel is not supported by this build. Set tunnel.enabled to false.");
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

    private sealed record Settings
    {
        public int SchemaVersion { get; init; }
        public string ProjectRoot { get; init; } = "";
        public int Port { get; init; } = 8000;
        public string? BashPath { get; init; }
        public string? RgPath { get; init; }
        public string? GitPath { get; init; }
        public Authentication? Authentication { get; init; }
        public Tunnel Tunnel { get; init; } = new();
        public string RecoveryDirectory { get; init; } = "";
    }

    private sealed record Authentication
    {
        public string? Mode { get; init; }
        public string? PublicOrigin { get; init; }
        public string? Team { get; init; }
        public string? Audience { get; init; }
    }

    private sealed record Tunnel
    {
        public bool Enabled { get; init; }
        public string? ExecutablePath { get; init; }
        public string? TokenFilePath { get; init; }
    }
}
