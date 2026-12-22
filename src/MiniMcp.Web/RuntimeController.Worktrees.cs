using System.Collections.Immutable;
using MiniMcp.Configuration;
using Formlight.Execution;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Web;

internal sealed record WorktreeContext(SettingsDocument Document, ImmutableArray<WorkspaceTarget> Targets, long Version);

internal sealed partial class RuntimeController
{
    internal async Task<WorktreeContext> WorktreesAsync(CancellationToken token)
    {
        await _commands.WaitAsync(token);
        try
        {
            var document = await store.ReadSettingsAsync(SelectedFile, workingDirectory, token);
            var catalog = await store.ResolveWorkspacesAsync(document, token);
            return new(document, catalog.Targets, _snapshot.SettingsVersion);
        }
        finally
        {
            _commands.Release();
        }
    }

    internal Task<WorktreeCreation> PreviewWorktreeAsync(WorktreeContext context, WorkspaceKey source,
        string id, string branch, string root, CancellationToken token)
    {
        return store.PreviewWorktreeAsync(context.Document, source, id, branch, root, token);
    }

    internal Task<WorktreeReview> ReviewWorktreeAsync(WorktreeContext context, WorkspaceKey key, CancellationToken token)
    {
        return store.ReviewWorktreeAsync(context.Document, key, token);
    }

    internal async Task CreateWorktreeAsync(WorktreeContext context, WorktreeCreation plan, CancellationToken token)
    {
        await _commands.WaitAsync(token);
        try
        {
            CheckWorktreeContext(context);
            // A pending configuration may no longer mention a directory that is still live.
            if (_snapshot.Status == RuntimeStatus.Running)
                _snapshot.Target!.Catalog.CheckLocation(plan.Root);
            // Once confirmed, finish registration even if the management tab disconnects.
            var saved = await store.CreateWorktreeAsync(context.Document, plan, CancellationToken.None);
            PublishSettings(saved);
        }
        finally
        {
            _commands.Release();
        }
    }

    internal async Task<WorktreeRemoval> RemoveWorktreeAsync(WorktreeContext context, WorktreeReview review,
        CancellationToken token)
    {
        await _commands.WaitAsync(token);
        try
        {
            CheckWorktreeContext(context);
            if (_snapshot.Status is not (RuntimeStatus.Stopped or RuntimeStatus.StartFailed) || _resources is not null)
                throw new WorkspaceException("请先停止 MCP 服务，等待所有工作会话和调用完成清理。");
            var result = await store.RemoveWorktreeAsync(context.Document, review, CancellationToken.None);
            PublishSettings(result.Document);
            return result;
        }
        finally
        {
            _commands.Release();
        }
    }

    private void CheckWorktreeContext(WorktreeContext context)
    {
        if (context.Version != _snapshot.SettingsVersion || context.Document.FilePath != SelectedFile)
            throw new ConfigurationConflictException();
        if (_snapshot.Status is not (RuntimeStatus.Running or RuntimeStatus.Stopped or RuntimeStatus.StartFailed))
            throw new WorkspaceException("请等待服务完成启停或清理。");
    }
}
