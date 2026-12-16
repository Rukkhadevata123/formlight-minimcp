using System.Security.Cryptography;
using System.Text;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Configuration;

internal sealed class LocalCredential(byte[] tokenHash)
{
    internal const string FileName = "local-mcp-token";
    private const int TokenLength = 64;

    internal static string PathFor(string settingsFile)
    {
        return Path.Combine(Path.GetDirectoryName(settingsFile)!, FileName);
    }

    internal static async Task<LocalCredential> LoadAsync(string file, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            ProjectWorkspace.RejectLinksInPath(file);
            if (OperatingSystem.IsLinux())
            {
                const UnixFileMode shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                if ((File.GetUnixFileMode(file) & shared) != 0)
                    throw new ConfigurationException($"Restrict '{file}' to the current user (chmod 600).");
            }
            bytes = await ReadOnlyFile.ReadAsync(file, 128, cancellationToken);
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Cannot read the local MCP credential '{file}': {error.Message}", error);
        }

        var token = Encoding.ASCII.GetString(bytes).TrimEnd('\r', '\n');
        var validToken = token.Length == TokenLength && token.All(char.IsAsciiHexDigit);
        return validToken
            ? new LocalCredential(SHA256.HashData(Encoding.ASCII.GetBytes(token)))
            : throw new ConfigurationException($"'{file}' must contain a 64-character hexadecimal token.");
    }

    internal bool Matches(string? token)
    {
        return token?.Length == TokenLength && token.All(char.IsAsciiHexDigit)
            && CryptographicOperations.FixedTimeEquals(tokenHash, SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    }
}
