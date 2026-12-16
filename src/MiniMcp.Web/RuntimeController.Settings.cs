using System.Collections.Immutable;
using MiniMcp.Configuration;
using MiniMcp.Services.Workspace;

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
            return new(path, new McpSettings(3, [new("default", [new("main", "")])], new("Local")), null);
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
            PublishSettings(saved);
            return saved;
        }
        finally
        {
            _commands.Release();
        }
    }

    private void PublishSettings(SettingsDocument saved)
    {
        SelectedFile = saved.FilePath;
        _maintenance = null;
        lock (_updates)
        {
            Broadcast(_snapshot with
            {
                SettingsVersion = _snapshot.SettingsVersion + 1,
                PendingChanges = _activeDocument is null ? [] : CompareSettings(_activeDocument, saved)
            });
        }
    }

    private static ImmutableArray<string> CompareSettings(SettingsDocument active, SettingsDocument saved)
    {
        var changes = ImmutableArray.CreateBuilder<string>();
        var previous = active.Settings;
        var next = saved.Settings;
        Add("配置文件", active.FilePath, saved.FilePath);
        var beforeRoots = Roots(active);
        var afterRoots = Roots(saved);
        foreach (var key in beforeRoots.Keys.Union(afterRoots.Keys))
        {
            if (!beforeRoots.TryGetValue(key, out var before))
                changes.Add($"新增工作区 {key} · {afterRoots[key]}");
            else if (!afterRoots.TryGetValue(key, out var after))
                changes.Add($"移除工作区 {key} · {before}");
            else
                Add($"工作区 {key}", before, after);
        }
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

        static Dictionary<WorkspaceKey, string> Roots(SettingsDocument document)
        {
            var directory = Path.GetDirectoryName(document.FilePath)!;
            return document.Settings.Projects.SelectMany(p => p.Workspaces.Select(w => (Key: new WorkspaceKey(p.Id, w.Id), w.Root)))
                .ToDictionary(entry => entry.Key, entry => Path.GetFullPath(entry.Root, directory));
        }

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
