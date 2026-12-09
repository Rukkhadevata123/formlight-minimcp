using MiniMcp.Configuration;
using MiniMcp.Recovery;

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
    private (SettingsDocument Document, LocalRecoverySession Session)? _maintenance;

    internal async Task<T> WithRecoveryAsync<T>(RecoveryScope scope,
        Func<LocalRecoverySession, CancellationToken, Task<T>> action, CancellationToken token)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.ApplicationStopping);
        await _commands.WaitAsync(call.Token);
        LocalRecoverySession live;
        try
        {
            if (!scope.Available || scope != RecoveryScope.From(_snapshot))
                throw new InvalidOperationException("运行状态或配置已改变，请重新载入修改记录。");
            if (_resources is McpRuntime runtime)
            {
                live = runtime.Recovery;
            }
            else
            {
                // Hold the lifecycle gate during offline work so startup cannot create a second mutation lock.
                var document = await store.ReadSettingsAsync(SelectedFile, workingDirectory, call.Token);
                if (_maintenance is not { } maintenance || maintenance.Document != document)
                {
                    maintenance = (document, LocalRecoverySession.Open(store, document));
                    _maintenance = maintenance;
                }
                return await action(maintenance.Session, call.Token);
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
