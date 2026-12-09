using System.Security.Cryptography;
using System.Text;
using MiniMcp.Configuration;
using static Check;

internal static class ConfigurationChecks
{
    internal static async Task RunAsync(ConfigurationPaths paths, string file, DirectoryInfo fixture, CancellationToken token)
    {
        var store = new ConfigurationStore(paths);
        var original = await store.ReadSettingsAsync(file, fixture.FullName, token);
        var first = await store.LoadAsync(file, fixture.FullName, token);
        var other = fixture.CreateSubdirectory("第二个项目");
        var otherFile = Path.Combine(Path.GetDirectoryName(file)!, "other.json");
        var values = original.Settings with
        {
            ProjectRoot = "../第二个项目",
            BashPath = Path.GetRelativePath(Path.GetDirectoryName(file)!, first.BashPath),
            RecoveryDirectory = "../other-history"
        };
        var created = await store.SaveSettingsAsync(new SettingsDocument(otherFile, values, null), token);
        var bytes = await File.ReadAllBytesAsync(otherFile, token);
        Assert(created.Revision == Convert.ToHexString(SHA256.HashData(bytes)), "Revision matches actual UTF-8 bytes.");
        Assert(await store.ReadSettingsAsync(otherFile, fixture.FullName, token) == created, "Relative draft paths round trip.");
        var second = await store.LoadAsync(otherFile, fixture.FullName, token);
        Assert(first.ProjectRoot == Path.Combine(fixture.FullName, "project"), "First configuration selects the original project.");
        Assert(second.ProjectRoot == other.FullName, "Second configuration selects the other project.");
        Assert(first.RecoveryDirectory == paths.RecoveryDirectory, "First configuration keeps default recovery.");
        Assert(second.RecoveryDirectory == Path.Combine(fixture.FullName, "other-history"), "Recovery override is relative to settings.");
        Assert(second.BashPath == first.BashPath, "Configured Bash resolves to the detected executable.");
        if (OperatingSystem.IsLinux())
            Assert(File.GetUnixFileMode(otherFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "New settings are private.");

        async Task<bool> TrySaveAsync(int port)
        {
            var draft = created with { Settings = values with { Port = port } };
            try
            {
                await new ConfigurationStore(paths).SaveSettingsAsync(draft, token);
                return true;
            }
            catch (ConfigurationConflictException)
            {
                return false;
            }
        }
        var winners = await Task.WhenAll(TrySaveAsync(8123), TrySaveAsync(8124));
        Assert(winners.Count(success => success) == 1, "Only one writer can commit the same base revision.");
        var updated = await store.ReadSettingsAsync(otherFile, fixture.FullName, token);
        Assert(updated.Settings.Port == (winners[0] ? 8123 : 8124), "The winning edit is on disk.");
        Assert(second.Port == 8000, "The previously loaded runtime retains its own settings.");
        foreach (var invalid in new[] { values with { BashPath = "../missing-bash" }, values with { RecoveryDirectory = values.ProjectRoot } })
        {
            try
            {
                await store.SaveSettingsAsync(updated with { Settings = invalid }, token);
                throw new InvalidOperationException("Invalid paths must fail before replacing the file.");
            }
            catch (ConfigurationException) { }
            Assert(await store.ReadSettingsAsync(otherFile, fixture.FullName, token) == updated, "Failed save preserves settings.");
        }

        await File.AppendAllTextAsync(otherFile, "\n", Encoding.UTF8, token);
        try
        {
            await store.SaveSettingsAsync(updated, token);
            throw new InvalidOperationException("An external byte change must invalidate a draft.");
        }
        catch (ConfigurationConflictException) { }
        Assert(!Directory.EnumerateFiles(fixture.FullName, ".minimcp-*.tmp", SearchOption.AllDirectories).Any(),
            "Saves and conflicts clean up staged files.");
    }
}
