using MiniMcp.Configuration;
using MiniMcp.Recovery;
using MiniMcp.Services.Patching;
using MiniMcp.Services.Workspace;
using static Check;

internal static class PatchFaultChecks
{
    private const string Batch = """
        *** Begin Patch
        *** Update File: first.md
        @@
        -old
        +new
        *** Add File: next.md
        +second
        *** End Patch
        """;

    internal static async Task RunAsync(RuntimeConfiguration configuration, CancellationToken token)
    {
        var workspace = new ProjectWorkspace(configuration.ProjectRoot, configuration.SettingsFile);
        var source = Path.Combine(workspace.Root, "first.md");
        var next = Path.Combine(workspace.Root, "next.md");
        await File.WriteAllTextAsync(source, "old\n", token);
        var id = Guid.CreateVersion7();
        var backupFailure = new RecoveryStore(id, configuration, (stage, _) =>
            stage == RecoveryPreparationStage.BackupWritten ? throw new IOException("Injected backup failure.") : Task.CompletedTask);
        try
        {
            await new PatchService(workspace, backupFailure, CancellationToken.None).ApplyAsync(Batch, false, token);
            throw new InvalidOperationException("Patch ran despite backup failure.");
        }
        catch (IOException error) when (error.Message.Contains("Injected backup failure", StringComparison.Ordinal)) { }
        Assert(await File.ReadAllTextAsync(source, token) == "old\n" && !File.Exists(next), "Backup failure leaves the whole batch untouched.");
        Assert((await backupFailure.ListAsync(token)).IsEmpty, "Failed backup leaves no partial record.");

        var store = new RecoveryStore(id, configuration);
        var interrupted = new PatchService(workspace, store, CancellationToken.None, (stage, index) =>
            stage == PatchCommitStage.Installed && index == 0 ? throw new IOException("Interrupted installation.") : Task.CompletedTask);
        try
        {
            await interrupted.ApplyAsync(Batch, false, token);
            throw new InvalidOperationException("Interrupted install reported success.");
        }
        catch (RecordedPatchExecutionException error)
        {
            var record = await store.LoadAsync(error.Commit.Record.Manifest.ChangeId, token);
            Assert(record.Manifest.State == RecoveryRecordState.RolledBack, "Partial installation persisted verified rollback.");
            Assert(error.Message.Contains(record.Manifest.ChangeId.ToString("N"), StringComparison.Ordinal), "Failure includes recovery ID.");
        }
        Assert(await File.ReadAllTextAsync(source, token) == "old\n" && !File.Exists(next), "Rollback restores disk contents.");
        Assert(!Directory.EnumerateFiles(workspace.Root, ".minimcp-*").Any(), "Successful rollback cleans staging artifacts.");

        foreach (var fault in new[] { RecoveryManifestReplacementStage.BeforeTemporaryFile, RecoveryManifestReplacementStage.Replaced })
        {
            var transitions = 0;
            var failingStore = new RecoveryStore(id, configuration, null, replacementCheckpoint: (stage, _) =>
            {
                return stage == fault && ++transitions == 2 ? throw new IOException("Injected final manifest failure.") : Task.CompletedTask;
            });
            try
            {
                await new PatchService(workspace, failingStore, CancellationToken.None).ApplyAsync(Batch, false, token);
                throw new InvalidOperationException("Unverified record finalization reported success.");
            }
            catch (RecoveryFinalizationException error)
            {
                var record = await store.LoadAsync(error.Record.Manifest.ChangeId, token);
                Assert(error.Outcome.VerifiedState == PatchCommitState.Committed, "Failure retains the verified installation outcome.");
                var expected = fault == RecoveryManifestReplacementStage.Replaced ? RecoveryRecordState.Committed : RecoveryRecordState.Applying;
                Assert(record.Manifest.State == expected, $"On-disk record reflects the actual {fault} failure point.");
                Assert(error.Message.Contains(record.Manifest.ChangeId.ToString("N"), StringComparison.Ordinal), "Finalization failure reports record ID.");
            }
            Assert(await File.ReadAllTextAsync(source, token) == "new\n" && await File.ReadAllTextAsync(next, token) == "second\n",
                "A final metadata failure preserves the actual installed files.");
            await File.WriteAllTextAsync(source, "old\n", token);
            File.Delete(next);
        }

        var externalEdit = new PatchService(workspace, store, CancellationToken.None, async (stage, index) =>
        {
            if (stage == PatchCommitStage.Installed && index == 0)
            {
                await File.WriteAllTextAsync(source, "concurrent change", token);
                throw new IOException("Interrupted after external edit.");
            }
        });
        try
        {
            await externalEdit.ApplyAsync(Batch, false, token);
            throw new InvalidOperationException("Incomplete rollback reported success.");
        }
        catch (RecordedPatchExecutionException error)
        {
            var record = await store.LoadAsync(error.Commit.Record.Manifest.ChangeId, token);
            Assert(record.Manifest.State == RecoveryRecordState.Incomplete, "Rollback conflict is recorded as incomplete.");
        }
        Assert(await File.ReadAllTextAsync(source, token) == "concurrent change" && !File.Exists(next),
            "Rollback preserves a newer external edit.");
    }
}
