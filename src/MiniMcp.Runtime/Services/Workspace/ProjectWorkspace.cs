using System.Text;
using System.Collections.Immutable;
using MiniMcp.Recovery;
using MiniMcp.Configuration;

namespace MiniMcp.Services.Workspace;

/// <summary>A rejected workspace operation with a bounded diagnostic.</summary>
public class WorkspaceException(string message) : Exception(message);
internal sealed class WorkspaceConflictException(string message) : WorkspaceException(message);
internal sealed record ReadResult(string Path, int StartLine, int EndLine, int TotalLines, bool Truncated, string Content);

internal sealed record TextFile(ImmutableArray<byte> Bytes, string Text, bool HasBom, UnixFileMode? Mode, RecoveryFileIdentity Identity);
internal sealed record TextLine(string Text, string Ending);

internal sealed partial class ProjectWorkspace(string root, string settingsFile)
{
    internal const int MaxFileBytes = 256 * 1024;
    private const int MaxOutputCharacters = 16_000;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal string Root => root;
    internal RecoveryFileIdentity Identity { get; } = RecoveryFileSystem.DirectoryIdentity(root);
    internal SemaphoreSlim Mutations { get; } = new(1, 1);
    private static readonly HashSet<string> PrivateNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".git", ".ssh", ".aws", ".config", ".codex", ".agents", ".cloudflared", "tunnel-token",
        LocalCredential.FileName
    ];
    private static readonly HashSet<string> PrivateExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".pfx", ".p12", ".key", ".pem"
    ];

    internal static string ValidateRoot(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(path);
        if (!Directory.Exists(root))
            throw new WorkspaceException("The project root must be an existing project directory.");
        ValidateRootPath(root);
        return root;
    }

    internal static void ValidateRootPath(string root)
    {
        var profile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (SamePath(root, Path.GetPathRoot(root)) || SamePath(root, profile))
            throw new WorkspaceException("Choose a project directory below the filesystem root or home directory.");

        foreach (var part in root.Split(Path.DirectorySeparatorChar))
        {
            if (PrivateNames.Contains(part) || part.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException("Private directories cannot be registered as workspaces.");
        }
        RejectLinksInPath(root);
    }

    internal async Task<ReadResult> ReadFileAsync(string path, int startLine, int? endLine, CancellationToken cancellationToken)
    {
        if (startLine < 1 || endLine < startLine)
            throw new WorkspaceException("Use 1-based line numbers with end_line >= start_line.");

        var file = ResolveFile(path);
        string text;
        try
        {
            var bytes = await ReadOnlyFile.ReadAsync(file, MaxFileBytes, cancellationToken);
            text = Decode(bytes, out _);
        }
        catch (FileSizeLimitException)
        {
            throw new WorkspaceException("File exceeds the 256 KiB limit.");
        }

        return SelectLines(Relative(file), text, startLine, endLine);
    }

    internal string ResolveDirectory(string path)
    {
        var full = ResolveProjectPath(root, path);
        RejectLinksInPath(full);
        return Directory.Exists(full) ? full : throw new WorkspaceException("workdir must name an existing project directory.");
    }

    internal void VerifyIdentity()
    {
        if (RecoveryFileSystem.DirectoryIdentity(ResolveDirectory(".")) != Identity)
            throw new WorkspaceConflictException("The registered workspace directory has been replaced.");
    }

    internal async Task<WorkspaceRevision> CaptureRevisionAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        VerifyIdentity();
        var head = await GitWorktree.HeadAsync(root, token);
        VerifyIdentity();
        token.ThrowIfCancellationRequested();
        return new WorkspaceRevision(Identity, head);
    }

    internal sealed class Mutation(SemaphoreSlimExtensions.Lease lease, WorkspaceWriter writer, bool ownsWriter) : IDisposable
    {
        internal WorkspaceWriter Writer => writer;

        public void Dispose()
        {
            if (ownsWriter)
                writer.Dispose();
            lease.Dispose();
        }
    }

    internal async ValueTask<Mutation> EnterMutationAsync(WorkspaceRevision? target, WorkspaceWriter? writer,
        CancellationToken token, CallProgress? progress = null)
    {
        progress?.Phase = CallPhase.Queued;
        var lease = await Mutations.EnterAsync(token);
        var ownsWriter = writer is null;
        try
        {
            progress?.Phase = CallPhase.Checking;
            token.ThrowIfCancellationRequested();
            // Standalone operations (including offline restore) acquire only for this mutation.
            writer ??= WorkspaceWriter.Acquire(this);
            writer.Validate(this);
            if (target is null)
                VerifyIdentity();
            else
                await target.VerifyAsync(this, token);
            return new Mutation(lease, writer, ownsWriter);
        }
        catch
        {
            if (ownsWriter)
                writer?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    private static string ResolveProjectPath(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains('\\')
            || path.Contains(':') || path.Contains('\0'))
        {
            throw new WorkspaceException("Use a relative project path with / separators.");
        }

        var full = Path.GetFullPath(path, root);
        return ContainsPath(root, full) ? full : throw new WorkspaceException("The path is outside the project root.");
    }

    internal string ResolveFile(string path)
    {
        var full = ResolvePath(root, path);
        if (SamePath(full, settingsFile))
            throw new WorkspaceException("The active settings file is private.");
        RejectLinksInPath(full);
        return full;
    }

    internal static string ResolvePath(string root, string path)
    {
        var full = ResolveProjectPath(root, path);
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".")
            throw new WorkspaceException("The path must name a file.");

        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if (OperatingSystem.IsWindows())
                ValidateWindowsName(part);
            if (PrivateNames.Contains(part) || PrivateExtensions.Contains(Path.GetExtension(part))
                || part.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceException("Credential files and private metadata directories are not exposed by file tools.");
            }
        }

        return full;
    }

    private static ReadResult SelectLines(string path, string text, int startLine, int? endLine)
    {
        var content = new StringBuilder();
        var total = 0;
        var last = startLine - 1;
        var truncated = false;

        // Keep line terminators in the returned content, including a final CRLF when present.
        for (var offset = 0; offset < text.Length;)
        {
            var newline = text.IndexOf('\n', offset);
            var next = newline < 0 ? text.Length : newline + 1;
            total++;
            if (!truncated && total >= startLine && total <= (endLine ?? int.MaxValue))
            {
                var length = next - offset;
                var remaining = MaxOutputCharacters - content.Length;
                if (length > remaining)
                {
                    truncated = true;
                    if (remaining > 0 && char.IsHighSurrogate(text[offset + remaining - 1]))
                        remaining--;
                    if (content.Length < MaxOutputCharacters)
                        last = total;
                    content.Append(text, offset, remaining);
                }
                else
                {
                    content.Append(text, offset, length);
                    last = total;
                }
            }
            offset = next;
        }

        return startLine <= Math.Max(1, total)
            ? new ReadResult(path, startLine, last, total, truncated, content.ToString())
            : throw new WorkspaceException("start_line is beyond the end of the file.");
    }

    internal static bool ContainsPath(string directory, string path)
    {
        return !IsOutside(Path.GetRelativePath(directory, path));
    }

    internal static bool SamePath(string left, string? right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }

    private static bool IsOutside(string relative)
    {
        return relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static void RejectLinksInPath(string path)
    {
        for (var part = new DirectoryInfo(path); part is not null; part = part.Parent)
        {
            try
            {
                if ((File.GetAttributes(part.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new WorkspaceException("Symbolic links and junctions are not supported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void ValidateWindowsName(string name)
    {
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        var serial = stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
            || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]);
        if (serial || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new WorkspaceException("Use regular Windows project file names.");
        }
    }
}
