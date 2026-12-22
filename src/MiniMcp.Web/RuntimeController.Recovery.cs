using System.Collections.Immutable;
using MiniMcp.Configuration;
using Formlight.Execution.Recovery;
using Formlight.Execution;

namespace MiniMcp.Web;

internal readonly record struct RecoveryScope(RuntimeStatus Status, Guid? RunId, long SettingsVersion)
{
    internal bool Available => Status is RuntimeStatus.Stopped or RuntimeStatus.StartFailed or RuntimeStatus.Running;

    internal static RecoveryScope From(RuntimeSnapshot snapshot)
    {
        // A pending settings save cannot replace the running workspace.
        return new(snapshot.Status, snapshot.RunId, snapshot.Status == RuntimeStatus.Running ? 0 : snapshot.SettingsVersion);
    }
}

internal sealed partial class RuntimeController
{
    private sealed record Maintenance(SettingsDocument Document, WorkspaceCatalog Catalog)
    {
        internal Dictionary<WorkspaceKey, LocalRecoverySession> Sessions { get; } = [];
    }

    private Maintenance? _maintenance;

    private void CheckScope(RecoveryScope scope)
    {
        if (!scope.Available || scope != RecoveryScope.From(_snapshot))
            throw new InvalidOperationException("运行状态或配置已改变，请重新载入修改记录。");
    }

    private async Task<Maintenance> MaintenanceAsync(CancellationToken token)
    {
        // Re-read the disk revision on confirmation too. Another management host may have saved a new file.
        var document = await store.ReadSettingsAsync(SelectedFile, workingDirectory, token);
        if (_maintenance is not { } current || current.Document.FilePath != document.FilePath
            || current.Document.Revision != document.Revision)
        {
            _maintenance = new Maintenance(document, await store.ResolveWorkspacesAsync(document, token));
        }
        return _maintenance;
    }

    internal async Task<ImmutableArray<WorkspaceTarget>> RecoveryTargetsAsync(RecoveryScope scope, CancellationToken token)
    {
        await _commands.WaitAsync(token);
        try
        {
            CheckScope(scope);
            return scope.Status == RuntimeStatus.Running
                ? _snapshot.Target!.Workspaces : (await MaintenanceAsync(token)).Catalog.Targets;
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task<T> WithRecoveryAsync<T>(RecoveryScope scope, WorkspaceKey key,
        Func<LocalRecoverySession, CancellationToken, Task<T>> action, CancellationToken token)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping);
        await _commands.WaitAsync(call.Token);
        LocalRecoverySession live;
        try
        {
            CheckScope(scope);
            if (_resources is McpRuntime runtime)
            {
                live = runtime.RecoveryFor(key);
            }
            else
            {
                // Hold the lifecycle gate during offline work so startup cannot create a second mutation lock.
                var maintenance = await MaintenanceAsync(call.Token);
                if (!maintenance.Sessions.TryGetValue(key, out var session))
                {
                    session = LocalRecoverySession.Open(maintenance.Catalog, key);
                    maintenance.Sessions.Add(key, session);
                }
                return await action(session, call.Token);
            }
        }
        finally
        {
            _commands.Release();
        }
        // Live calls share the runtime's mutation lock and stop token. A stop may cancel pending work.
        return await action(live, call.Token);
    }
}
