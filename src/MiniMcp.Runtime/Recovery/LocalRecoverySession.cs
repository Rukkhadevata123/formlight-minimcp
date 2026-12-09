using System.Collections.Immutable;
using System.Text;
using MiniMcp.Configuration;
using MiniMcp.Services.Patching;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Recovery;

/// <summary>A local history entry for the selected project.</summary>
public sealed record RecoveryRecordSummary(Guid ChangeId, string Name, Guid? RecordRunId,
    DateTimeOffset? CreatedAtUtc, string State, int PathCount, string? Error);

/// <summary>The persisted manifest together with an inspection of the current project files.</summary>
public sealed record RecoveryRecordDetails(string ManifestJson, RecoveryPreviewResult Preview)
{
    internal static RecoveryRecordDetails Create(RecoveryManifest manifest, RecoveryPreviewResult preview)
    {
        return new(Encoding.UTF8.GetString(RecoveryManifestJson.Serialize(manifest)), preview);
    }
}

/// <summary>The new recovery record produced by a confirmed inverse patch.</summary>
public sealed record RecoveryRestoreResult(Guid SourceChangeId, Guid ChangeId, string State, bool CleanupIncomplete);

/// <summary>The exact one-use preview that the local owner must confirm.</summary>
public sealed class LocalRecoveryPreparation
{
    internal LocalRecoveryPreparation(RecoveryRestorePlan plan)
    {
        Plan = plan;
    }

    internal RecoveryRestorePlan Plan { get; }

    /// <summary>The complete inverse diff for this preparation.</summary>
    public RecoveryPreviewResult Preview => Plan.Preview;
}

/// <summary>Local management access to the project's recorded patches.</summary>
public sealed class LocalRecoverySession
{
    private readonly RecoveryStore _store;
    private readonly RecoveryPreviewService _previews;
    private readonly RecoveryRestoreService _restores;
    private readonly CancellationToken _stopping;

    internal LocalRecoverySession(ProjectWorkspace workspace, PatchService patches, RecoveryStore store, CancellationToken stopping)
    {
        _store = store;
        _previews = new(workspace, store);
        _restores = new(workspace, patches, store, _previews);
        _stopping = stopping;
    }

    /// <summary>Opens local maintenance while the MCP listener is stopped.</summary>
    public static LocalRecoverySession Open(RuntimeConfiguration configuration)
    {
        var workspace = new ProjectWorkspace(ProjectWorkspace.ValidateRoot(configuration.ProjectRoot), configuration.SettingsFile);
        var store = new RecoveryStore(Guid.CreateVersion7(), configuration);
        var patches = new PatchService(workspace, store, CancellationToken.None);
        return new(workspace, patches, store, CancellationToken.None);
    }

    /// <summary>Lists records for this project, newest first.</summary>
    public async Task<ImmutableArray<RecoveryRecordSummary>> ListAsync(CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return await _store.ListAsync(call.Token);
    }

    /// <summary>Reads a record and reports any conflicts with the current workspace.</summary>
    public async Task<RecoveryRecordDetails> ReadAsync(Guid changeId, CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return await _previews.ReadAsync(changeId, call.Token);
    }

    /// <summary>Prepares the complete inverse diff for local confirmation.</summary>
    public async Task<LocalRecoveryPreparation> PrepareAsync(Guid changeId, CancellationToken token = default)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        return new(await _restores.PrepareAsync(changeId, call.Token));
    }

    /// <summary>Revalidates the confirmed preview and records its restoration as a new change.</summary>
    public async Task<RecoveryRestoreResult> RestoreAsync(LocalRecoveryPreparation preparation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        var restored = await _restores.CommitAsync(preparation.Plan, call.Token);
        if (restored.Commit.Outcome.VerifiedState != PatchCommitState.Committed)
            throw new RecordedPatchExecutionException(restored.Commit);
        var manifest = restored.Commit.Record.Manifest;
        return new(restored.SourceChangeId, manifest.ChangeId, manifest.State.ToString(), !restored.Commit.Outcome.Installation.CleanupErrors.IsEmpty);
    }
}
