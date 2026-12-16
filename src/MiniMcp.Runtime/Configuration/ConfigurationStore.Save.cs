using System.Security.Cryptography;
using System.Text.Json;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Configuration;

public sealed partial class ConfigurationStore
{
    /// <summary>Exports only the v3 settings fields, using the same format as an on-disk save.</summary>
    public static byte[] ExportSettings(McpSettings settings)
    {
        ValidateStructure(settings);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
        return bytes.Length <= MaxConfigurationBytes ? bytes : throw new ConfigurationException($"Settings exceed the {MaxConfigurationBytes}-byte limit.");
    }

    /// <summary>Validates a v3 draft and atomically publishes it if its disk revision still matches.</summary>
    public async Task<SettingsDocument> SaveSettingsAsync(SettingsDocument draft, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(draft.FilePath))
            throw new ConfigurationException("The settings draft requires an absolute file path.");
        var file = Path.GetFullPath(draft.FilePath);
        await ResolveSettingsAsync(draft, cancellationToken);
        var bytes = ExportSettings(draft.Settings);

        var directory = Path.GetDirectoryName(file)!;
        var staged = Path.Combine(directory, $".minimcp-{Guid.NewGuid():N}.tmp");
        try
        {
            ProjectWorkspace.RejectLinksInPath(file);
            if (OperatingSystem.IsLinux())
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else
                Directory.CreateDirectory(directory);

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(staged, options);
            try
            {
                await using (stream)
                    await stream.WriteAsync(bytes, cancellationToken);
                CommitSettings(staged, file, draft.Revision, cancellationToken);
            }
            finally
            {
                File.Delete(staged);
            }
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Cannot save '{file}': {error.Message}", error);
        }
        return new SettingsDocument(file, draft.Settings, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static void CommitSettings(string staged, string file, string? revision, CancellationToken cancellationToken)
    {
        // A named mutex covers multiple management hosts. Keep its thread-affine critical section synchronous.
        using var writers = new Mutex(false, "MiniMcp.Settings.Commit", new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false
        });
        try
        {
            if (!writers.WaitOne(TimeSpan.FromSeconds(3)))
                throw new ConfigurationException("Another settings save is in progress. Retry the save.");
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The destination still contains a complete revision.
        }

        try
        {
            ProjectWorkspace.RejectLinksInPath(file);
            string? current = null;
            try
            {
                using var original = ReadOnlyFile.OpenRead(file);
                if (original.Length > MaxConfigurationBytes)
                    throw new ConfigurationConflictException();
                current = Convert.ToHexString(SHA256.HashData(original));
            }
            catch (FileNotFoundException) { }
            if (current != revision)
                throw new ConfigurationConflictException();

            cancellationToken.ThrowIfCancellationRequested();
            if (current is null)
            {
                File.Move(staged, file);
            }
            else
            {
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(staged, File.GetUnixFileMode(file));
                File.Replace(staged, file, null);
            }
        }
        finally
        {
            writers.ReleaseMutex();
        }
    }
}
