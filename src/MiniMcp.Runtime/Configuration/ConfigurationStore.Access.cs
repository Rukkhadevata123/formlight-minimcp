using MiniMcp.Services.Workspace;

namespace MiniMcp.Configuration;

internal sealed record AccessApplication(Uri Origin, string Issuer, string Audience)
{
    internal static AccessApplication? From(AuthenticationSettings settings)
    {
        if (settings.Mode == "Local")
            return null;
        if (settings.Mode != "CloudflareAccess")
            throw new ConfigurationException("authentication.mode must be Local or CloudflareAccess.");

        var team = settings.Team;
        if (team is not { Length: >= 1 and <= 63 } || !char.IsAsciiLetterOrDigit(team[0])
            || !char.IsAsciiLetterOrDigit(team[^1]) || team.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            throw new ConfigurationException("authentication.team must be the Cloudflare team name.");
        }
        if (string.IsNullOrWhiteSpace(settings.Audience) || settings.Audience.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new ConfigurationException("authentication.audience requires the application's AUD tag.");
        var origin = ParseOrigin(settings.PublicOrigin);
        return new(origin, $"https://{team.ToLowerInvariant()}.cloudflareaccess.com", settings.Audience);
    }

    private static Uri ParseOrigin(string? value)
    {
        var valid = Uri.TryCreate(value, UriKind.Absolute, out var origin) && origin.Scheme == Uri.UriSchemeHttps
            && origin.Port > 0 && origin.IsWellFormedOriginalString()
            && origin.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
            && origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0
            && !value.Contains('@') && value.AsSpan("https://".Length).TrimEnd('/').IndexOf('/') < 0 && origin.AbsolutePath == "/";
        return valid ? origin!
            : throw new ConfigurationException("authentication.publicOrigin requires an HTTPS hostname with no path, credentials, query or fragment.");
    }
}

internal sealed record ManagedTunnelSettings(string Executable, string TokenFile)
{
    internal void CheckCredential()
    {
        try
        {
            ProjectWorkspace.RejectLinksInPath(TokenFile);
            using var stream = ReadOnlyFile.OpenRead(TokenFile);
            if (stream.Length == 0)
                throw new ConfigurationException("The tunnel credential file is empty.");
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException("Cannot read the configured tunnel credential file.", error);
        }
    }
}

public sealed partial class ConfigurationStore
{
    private static ManagedTunnelSettings? ResolveTunnel(TunnelSettings settings, AccessApplication? access, string file, string? tokenFile)
    {
        if (tokenFile is null)
            return null;
        if (access is null)
            throw new ConfigurationException("A managed tunnel requires CloudflareAccess.");

        var executable = string.IsNullOrEmpty(settings.ExecutablePath) ? FindCloudflared()
            : ResolveRelativeTo(settings.ExecutablePath, file, "tunnel.executablePath");
        if (executable is null || !BashExecutable.CanExecute(executable))
            throw new ConfigurationException("Cannot locate cloudflared. Set tunnel.executablePath to its executable.");

        var tunnel = new ManagedTunnelSettings(executable, tokenFile);
        tunnel.CheckCredential();
        return tunnel;
    }

    private static string ResolveTunnelCredentialLocation(TunnelSettings settings, WorkspaceLocation workspace)
    {
        var file = workspace.SettingsFile;
        var token = ResolveRelativeTo(settings.TokenFilePath, file, "tunnel.tokenFilePath");
        var overlaps = ProjectWorkspace.ContainsPath(workspace.ProjectRoot, token) || ProjectWorkspace.ContainsPath(workspace.RecoveryDirectory, token)
            || ProjectWorkspace.SamePath(file, token)
            || ProjectWorkspace.SamePath(token, Path.Combine(Path.GetDirectoryName(file)!, LocalCredential.FileName));
        return overlaps
            ? throw new ConfigurationException("Keep the tunnel credential separate from the project, settings, local credential and recovery storage.")
            : token;
    }

    private static string? FindCloudflared()
    {
        var name = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(path => path.Trim('"')).Where(Path.IsPathFullyQualified);
        return directories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(BashExecutable.CanExecute);
    }
}
