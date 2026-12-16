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
    internal RuntimeConfiguration(WorkspaceCatalog catalog, int port,
        string bashPath, LocalCredential? credential, AccessApplication? access, ManagedTunnelSettings? tunnel)
    {
        Catalog = catalog;
        Port = port;
        BashPath = bashPath;
        Credential = credential;
        Access = access;
        Tunnel = tunnel;
    }

    /// <summary>The absolute path of the settings file used to load this configuration.</summary>
    public string SettingsFile => Catalog.SettingsFile;

    /// <summary>All explicitly registered workspaces, resolved against the settings file.</summary>
    public WorkspaceCatalog Catalog { get; }

    /// <summary>The configured TCP port for the loopback listener.</summary>
    public int Port { get; }

    /// <summary>The absolute path reserved for recovery records.</summary>
    public string RecoveryDirectory => Catalog.RecoveryDirectory;

    /// <summary>The resolved executable used for each Bash call.</summary>
    public string BashPath { get; }

    /// <summary>The authentication mode used for this run.</summary>
    public string AuthenticationMode => Access is null ? "Local" : "CloudflareAccess";

    /// <summary>The configured public MCP endpoint.</summary>
    public Uri? PublicEndpoint => Access is null ? null : new Uri(Access.Origin, "/mcp");

    /// <summary>Whether this configuration starts a managed connector.</summary>
    public bool ManagedTunnelEnabled => Tunnel is not null;

    internal LocalCredential? Credential { get; }
    internal AccessApplication? Access { get; }
    internal ManagedTunnelSettings? Tunnel { get; }
}

/// <summary>Loads and validates v3 settings and the local client credential.</summary>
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
        var (catalog, bash, access, tunnel) = await ResolveSettingsAsync(document, cancellationToken);
        var credentialFile = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        var credential = access is null ? await LocalCredential.LoadAsync(credentialFile, cancellationToken) : null;
        return new RuntimeConfiguration(catalog, settings.Port, bash, credential, access, tunnel);
    }

    private async Task<(WorkspaceCatalog Catalog, string Bash, AccessApplication? Access, ManagedTunnelSettings? Tunnel)>
        ResolveSettingsAsync(SettingsDocument document, CancellationToken token)
    {
        var (catalog, tokenFile) = await ResolveCatalogAsync(document, token);
        var settings = document.Settings;
        var configuredBash = string.IsNullOrEmpty(settings.BashPath) ? null
            : ResolveRelativeTo(settings.BashPath, document.FilePath, "bashPath");
        var access = AccessApplication.From(settings.Authentication);
        var tunnel = ResolveTunnel(settings.Tunnel, access, document.FilePath, tokenFile);
        return (catalog, BashExecutable.Find(configuredBash), access, tunnel);
    }

    /// <summary>Validates the saved workspace list for offline recovery without requiring listener credentials or Bash.</summary>
    public async Task<WorkspaceCatalog> ResolveWorkspacesAsync(SettingsDocument document, CancellationToken token = default)
    {
        return (await ResolveCatalogAsync(document, token)).Catalog;
    }

    private async Task<(WorkspaceCatalog Catalog, string? TokenFile)> ResolveCatalogAsync(SettingsDocument document,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var settingsFile = document.FilePath;
        var settings = document.Settings;
        ValidateSettings(settings);
        if (!Path.IsPathFullyQualified(settingsFile))
            throw new ConfigurationException("The settings draft requires an absolute file path.");

        var recovery = settings.RecoveryDirectory.Length == 0 ? _paths.RecoveryDirectory
            : ResolveRelativeTo(settings.RecoveryDirectory, settingsFile, "recoveryDirectory");
        var credential = Path.Combine(Path.GetDirectoryName(settingsFile)!, LocalCredential.FileName);
        if (ProjectWorkspace.SamePath(credential, settingsFile) || ProjectWorkspace.ContainsPath(recovery, settingsFile))
            throw new ConfigurationException("Keep settings separate from the credential and recovery storage.");
        var tokenFile = settings.Tunnel.Enabled ? ResolveTunnelCredentialLocation(settings.Tunnel, settingsFile, recovery) : null;
        try
        {
            ProjectWorkspace.RejectLinksInPath(recovery);
            if (File.Exists(recovery))
                throw new ConfigurationException("recoveryDirectory must name a directory.");
            var projects = settings.Projects.Select((project, i) => new ProjectDefinition(new(project.Id),
                [.. project.Workspaces.Select((workspace, j) => new WorkspaceDefinition(new(workspace.Id),
                    ResolveRelativeTo(workspace.Root, settingsFile, $"projects[{i}].workspaces[{j}].root")))]));
            var catalog = await WorkspaceCatalog.CreateAsync(projects, settingsFile, recovery, token, tokenFile);
            return (catalog, tokenFile);
        }
        catch (WorkspaceException error)
        {
            throw new ConfigurationException(error.Message, error);
        }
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
            using var json = JsonDocument.Parse(bytes.AsMemory(offset));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 3)
            {
                throw new ConfigurationException(VersionError);
            }
            var settings = root.Deserialize<McpSettings>(JsonOptions) ?? throw new JsonException("Configuration must be a JSON object.");
            ValidateStructure(settings);
            return new SettingsDocument(file, settings, Convert.ToHexString(SHA256.HashData(bytes)));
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

    private const string VersionError =
        "settings.json requires schemaVersion 3. Replace v2 projectRoot with projects[].workspaces[].root. The original file is unchanged.";

    private static void ValidateStructure(McpSettings settings)
    {
        if (settings.SchemaVersion != 3)
            throw new ConfigurationException(VersionError);
        if (settings.Projects.IsDefault)
            throw new ConfigurationException("projects is required.");
        for (var i = 0; i < settings.Projects.Length; i++)
        {
            var project = settings.Projects[i];
            if (project is null || project.Workspaces.IsDefault)
                throw new ConfigurationException($"projects[{i}].workspaces is required.");
            for (var j = 0; j < project.Workspaces.Length; j++)
            {
                if (project.Workspaces[j] is null)
                    throw new ConfigurationException($"projects[{i}].workspaces[{j}] must be a workspace.");
            }
        }
    }

    private static void ValidateSettings(McpSettings settings)
    {
        ValidateStructure(settings);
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
