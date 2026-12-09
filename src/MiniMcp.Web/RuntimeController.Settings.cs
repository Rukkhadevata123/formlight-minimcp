using System.Collections.Immutable;
using MiniMcp.Configuration;

namespace MiniMcp.Web;

internal sealed partial class RuntimeController
{
    private SettingsDocument? _activeDocument;
    internal string SelectedFile { get => field ?? store.ResolveSettingsPath(settingsPath, workingDirectory); private set; }

    internal async Task<SettingsDocument> OpenDraftAsync(string file, CancellationToken token)
    {
        var path = store.ResolveSettingsPath(file, workingDirectory);
        try
        {
            return await store.ReadSettingsAsync(path, workingDirectory, token);
        }
        catch (ConfigurationException error) when (error.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(path, new McpSettings(2, "", new("Local")), null);
        }
    }

    internal async Task<RunTarget> CheckDraftAsync(SettingsDocument draft, CancellationToken token)
    {
        return RunTarget.From(await store.ValidateDraftAsync(draft, token));
    }

    internal async Task<SettingsDocument> SaveDraftAsync(SettingsDocument draft, long expectedVersion, CancellationToken token)
    {
        await _commands.WaitAsync(token);
        try
        {
            if (_snapshot.SettingsVersion != expectedVersion)
                throw new ConfigurationConflictException();
            var saved = await store.SaveSettingsAsync(draft, token);
            SelectedFile = saved.FilePath;
            _maintenance = null;
            lock (_updates)
            {
                Broadcast(_snapshot with
                {
                    SettingsVersion = expectedVersion + 1,
                    PendingChanges = _activeDocument is null ? [] : CompareSettings(_activeDocument, saved)
                });
            }
            return saved;
        }
        finally
        {
            _commands.Release();
        }
    }

    private static ImmutableArray<string> CompareSettings(SettingsDocument active, SettingsDocument saved)
    {
        var changes = ImmutableArray.CreateBuilder<string>();
        var previous = active.Settings;
        var next = saved.Settings;
        Add("配置文件", active.FilePath, saved.FilePath);
        Add("项目目录", previous.ProjectRoot, next.ProjectRoot);
        Add("端口", previous.Port.ToString(), next.Port.ToString());
        Add("认证方式", previous.Authentication.Mode, next.Authentication.Mode);
        Add("公网地址", previous.Authentication.PublicOrigin, next.Authentication.PublicOrigin);
        if (previous.Authentication.Team != next.Authentication.Team || previous.Authentication.Audience != next.Authentication.Audience)
            changes.Add("Cloudflare Access 身份校验配置已变更");
        Add("Bash", previous.BashPath, next.BashPath);
        Add("恢复目录", previous.RecoveryDirectory, next.RecoveryDirectory);
        if (previous.Tunnel != next.Tunnel)
            changes.Add("受管隧道配置已变更");
        return changes.ToImmutable();

        void Add(string field, string? before, string? after)
        {
            if ((before ?? "") != (after ?? ""))
                changes.Add($"{field} · {Display(before)} → {Display(after)}");
        }
        static string Display(string? value)
        {
            return string.IsNullOrEmpty(value) ? "默认" : value;
        }
    }
}
