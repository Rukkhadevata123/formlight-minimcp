using MiniMcp.Services.Workspace;
using MiniMcp.Recovery;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace MiniMcp.Services.Patching;

/// <summary>File operation, relative paths, and exact before/after byte counts.</summary>
public sealed record PatchChange(string Action, string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MoveTo, int BeforeBytes, int AfterBytes);

// Independent implementation of the Codex patch syntax; see README for references and differences.
internal sealed partial class PatchService(ProjectWorkspace workspace, RecoveryStore recovery, CancellationToken stopping,
    Func<PatchCommitStage, int, Task>? checkpoint = null)
{
    internal string ProjectRoot => workspace.Root;
    internal WorkspaceWriter? Writer { get; init; }
    internal bool OwnsWorkspace(ProjectWorkspace candidate)
    {
        return ReferenceEquals(workspace, candidate);
    }

    private sealed class Change(PlannedPatchChange plan)
    {
        public PlannedPatchChange Plan => plan;
        public string Source => plan.Source;
        public string Destination => plan.Destination;
        public TextFile? Before => plan.Before;
        public ImmutableArray<byte>? After => plan.After;
        public UnixFileMode? ExactAfterMode => plan.ExactAfterMode;
        public string? Temporary { get; set; }
        public RecoveryFileIdentity? TemporaryIdentity { get; set; }
        public string? Backup { get; set; }
        public bool Installed { get; set; }
    }

    internal async Task<PatchApplyResult> ApplyAsync(string patch, bool dryRun, CancellationToken token,
        WorkspaceExecution? execution = null)
    {
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        var progress = execution?.Progress;
        var target = execution?.Target ?? await workspace.CaptureRevisionAsync(call.Token);
        using var lease = await workspace.EnterMutationAsync(target, Writer, call.Token, progress);
        progress?.Phase = CallPhase.Running;
        var plan = await PrepareAsync(patch, target, call.Token);
        var preview = PatchDiffBuilder.Create(plan, call.Token);
        PatchCommitSummary? summary = null;
        if (!dryRun)
        {
            var committed = await CommitRecordedUnderLockAsync(plan, null, call.Token, progress);
            if (committed.Outcome.VerifiedState != PatchCommitState.Committed)
                throw new RecordedPatchExecutionException(committed);
            var manifest = committed.Record.Manifest;
            summary = new(manifest.RunId, manifest.ChangeId, manifest.State.ToString(), !committed.Outcome.Installation.CleanupErrors.IsEmpty);
        }
        return new(dryRun, preview.Diff, preview.Files, preview.Statistics, summary);
    }

    private async Task<PatchPlan> PrepareAsync(string patch, WorkspaceRevision target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        workspace.ResolveDirectory(".");
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var changes = ImmutableArray.CreateBuilder<PlannedPatchChange>();
        foreach (var operation in Parse(patch))
        {
            token.ThrowIfCancellationRequested();
            changes.Add(await PrepareChangeAsync(operation, paths, token));
        }
        ValidatePathHierarchy(paths);
        return new PatchPlan(this, changes.ToImmutable(), target);
    }

    private async Task<PlannedPatchChange> PrepareChangeAsync(Operation operation, HashSet<string> paths, CancellationToken cancellationToken)
    {
        var source = workspace.ResolveFile(operation.Path);
        var destination = operation.MoveTo is null ? source : workspace.ResolveFile(operation.MoveTo);
        if (!paths.Add(source) || (destination != source && !paths.Add(destination)))
            throw new WorkspaceException("A patch may touch each path only once; split move chains into separate calls.");
        if (Directory.Exists(source) || Directory.Exists(destination))
            throw new WorkspaceException("Patch operations require file paths, not directories.");
        if ((operation.Action == "add" || operation.MoveTo is not null) && File.Exists(destination))
            throw new WorkspaceConflictException("An add/move destination already exists.");

        var before = operation.Action == "add"
            ? null : await workspace.SnapshotRegularAsync(source, cancellationToken).ConfigureAwait(false);
        ImmutableArray<byte>? after = operation.Action switch
        {
            "add" => ProjectWorkspace.Encode(operation.Content!).ToImmutableArray(),
            "update" => ProjectWorkspace.Encode(Update(before!.Text, operation.Chunks), before.HasBom).ToImmutableArray(),
            _ => null
        };
        var summary = new PatchChange(operation.MoveTo is null ? operation.Action : "move", workspace.Relative(source),
            operation.MoveTo is null ? null : workspace.Relative(destination), before?.Bytes.Length ?? 0, after?.Length ?? 0);
        return new PlannedPatchChange(source, destination, before, after, summary);
    }

    private void ValidatePathHierarchy(HashSet<string> paths)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in paths)
        {
            if (paths.Any(other => other.StartsWith(path + Path.DirectorySeparatorChar, comparison)))
                throw new WorkspaceException("Patch file paths cannot be ancestors of other patch paths.");
            for (var parent = Path.GetDirectoryName(path); parent != workspace.Root && parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent))
                    throw new WorkspaceException("A parent path is a file.");
            }
        }
    }

    // Caller retains the workspace mutation lock, including any surrounding recovery transaction.
    private async Task<PatchCommitOutcome> ExecuteAndVerifyCoreAsync(PatchPlan plan, PatchExecutionContext context, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? validateSourceRecord = null)
    {
        // Reject stale plans before creating any directories, staging files or rollback backups.
        context.Start(plan);
        try
        {
            await ValidatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            if (validateSourceRecord is not null)
                await validateSourceRecord(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // An Applying attempt that was refused before staging still needs truthful final
            // evidence. Verify the original state; external changes downgrade it to Incomplete.
            var declined = new PatchInstallation(PatchCommitState.RolledBack, failure, [], []);
            return await VerifyOutcomeCoreAsync(plan, context, declined).ConfigureAwait(false);
        }
        var outcome = await CommitCoreAsync(plan, cancellationToken, validateSourceRecord).ConfigureAwait(false);
        return await VerifyOutcomeCoreAsync(plan, context, outcome).ConfigureAwait(false);
    }

    private async Task ValidatePlanAsync(PatchPlan plan, CancellationToken cancellationToken)
    {
        workspace.ResolveDirectory(".");
        foreach (var change in plan.Changes)
            await ValidateChangeAsync(change, cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateChangeAsync(PlannedPatchChange change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        workspace.ResolveFile(workspace.Relative(change.Source));
        workspace.ResolveFile(workspace.Relative(change.Destination));
        if (!Directory.Exists(workspace.Root))
            throw new WorkspaceException("The project root no longer exists.");
        if (Directory.Exists(change.Source) || Directory.Exists(change.Destination))
            throw new WorkspaceException("A patch path became a directory; prepare a new plan.");
        foreach (var path in new[] { change.Source, change.Destination })
        {
            for (var parent = Path.GetDirectoryName(path); parent != workspace.Root && parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (File.Exists(parent))
                    throw new WorkspaceException("A patch parent path became a file; prepare a new plan.");
            }
        }
        if (change.Before is not null)
        {
            var current = await workspace.SnapshotRegularAsync(change.Source, cancellationToken).ConfigureAwait(false);
            if (current.Identity != change.Before.Identity || current.Mode != change.Before.Mode ||
                !current.Bytes.AsSpan().SequenceEqual(change.Before.Bytes.AsSpan()))
            {
                throw new WorkspaceConflictException("A file changed since the patch was prepared; prepare a new plan.");
            }
        }
        if ((change.Before is null || change.Source != change.Destination) && File.Exists(change.Destination))
            throw new WorkspaceConflictException("A patch destination appeared since the patch was prepared.");
    }

    private async Task<PatchInstallation> CommitCoreAsync(PatchPlan plan, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? validateSourceRecord)
    {
        var changes = plan.Changes.Select(change => new Change(change)).ToList();
        var directories = new List<(string Path, RecoveryFileIdentity Identity)>();
        var committed = false;
        Exception? failure = null;
        var rollbackErrors = ImmutableArray.CreateBuilder<Exception>();
        var cleanupErrors = ImmutableArray.CreateBuilder<Exception>();

        try
        {
            await StageAndValidateAsync(plan, changes, directories, validateSourceRecord, cancellationToken).ConfigureAwait(false);
            await InstallAllAsync(plan, changes, validateSourceRecord, cancellationToken).ConfigureAwait(false);
            committed = true;
        }
        catch (Exception error)
        {
            failure = error;
            await RollbackChangesAsync(changes, plan, rollbackErrors).ConfigureAwait(false);
        }
        finally
        {
            CleanupChanges(changes, directories, committed, cleanupErrors);
        }

        var state = committed ? PatchCommitState.Committed
            : rollbackErrors.Count == 0 && cleanupErrors.Count == 0 ? PatchCommitState.RolledBack
            : PatchCommitState.Incomplete;
        return new PatchInstallation(state, failure, rollbackErrors.ToImmutable(), cleanupErrors.ToImmutable());
    }

    // Stage all new contents before changing any existing file; cancellation is still honoured here.
    private async Task StageAndValidateAsync(PatchPlan plan, List<Change> changes, List<(string Path, RecoveryFileIdentity Identity)> directories,
        Func<CancellationToken, Task>? validateSourceRecord, CancellationToken cancellationToken)
    {
        await StageChangesAsync(changes, directories, cancellationToken);
        await Checkpoint(PatchCommitStage.Staged, -1).ConfigureAwait(false);
        await ValidatePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        if (validateSourceRecord is not null)
            await validateSourceRecord(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Once installation starts, finish or roll back instead of leaving half a patch on cancellation.
    private async Task InstallAllAsync(PatchPlan plan, List<Change> changes, Func<CancellationToken, Task>? validateSourceRecord,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < changes.Count; i++)
        {
            await Checkpoint(PatchCommitStage.BeforeInstall, i).ConfigureAwait(false);
            var token = i == 0 ? cancellationToken : CancellationToken.None;
            if (i == 0)
                await plan.Target.VerifyAsync(workspace, token);
            if (validateSourceRecord is not null)
                await validateSourceRecord(token).ConfigureAwait(false);

            // Earlier operations may already be installed, so recheck this untouched operation
            // rather than the full original plan. Late cancellation must not split the batch.
            await ValidateChangeAsync(plan.Changes[i], token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Install(changes[i]);
            await Checkpoint(PatchCommitStage.Installed, i).ConfigureAwait(false);
        }

        if (validateSourceRecord is not null)
            await validateSourceRecord(CancellationToken.None).ConfigureAwait(false);
    }

    private static void Install(Change change)
    {
        if (change.Before is not null)
        {
            var backup = Path.Combine(Path.GetDirectoryName(change.Source)!, $".minimcp-{Guid.NewGuid():N}.bak");
            File.Move(change.Source, backup);
            change.Backup = backup;
            CheckIdentity(backup, change.Before.Identity);
        }

        if (change.Temporary is not null)
        {
            CheckIdentity(change.Temporary, change.TemporaryIdentity);
            File.Move(change.Temporary, change.Destination);
            change.Temporary = null;
            change.Installed = true;
        }
    }

    private async Task StageChangesAsync(List<Change> changes, List<(string Path, RecoveryFileIdentity Identity)> directories, CancellationToken cancellationToken)
    {
        foreach (var change in changes.Where(change => change.After is not null))
        {
            var parent = Path.GetDirectoryName(change.Destination)!;
            var missing = new Stack<string>();
            for (var current = parent; !Directory.Exists(current); current = Path.GetDirectoryName(current)!)
                missing.Push(current);
            while (missing.TryPop(out var directory))
            {
                ProjectWorkspace.RejectLinksInPath(directory);
                if (RecoveryFileSystem.CreateDirectory(directory, unixMode: 0x1ff)) // 0777 subject to umask
                    directories.Add((directory, RecoveryFileSystem.DirectoryIdentity(directory)));
            }
            workspace.ResolveFile(workspace.Relative(change.Destination));
            var temporary = Path.Combine(parent, $".minimcp-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var stream = new FileStream(temporary, options);
            change.Temporary = temporary;
            change.TemporaryIdentity = RecoveryFileSystem.FileIdentity(stream);
            await stream.WriteAsync(change.After!.Value.AsMemory(), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            if (OperatingSystem.IsLinux() && (change.ExactAfterMode ?? change.Before?.Mode) is { } mode)
                File.SetUnixFileMode(stream.SafeFileHandle, mode);
        }
    }

    private async Task RollbackChangesAsync(List<Change> changes, PatchPlan plan, ImmutableArray<Exception>.Builder errors)
    {
        foreach (var change in changes.AsEnumerable().Reverse())
        {
            try
            {
                workspace.ResolveFile(workspace.Relative(change.Source));
                workspace.ResolveFile(workspace.Relative(change.Destination));
                if (change.Backup is not null)
                    CheckIdentity(change.Backup, change.Before!.Identity);
                if (change.Installed)
                {
                    // Undo only the bytes/mode installed by this attempt. An external edit is
                    // preserved with its rollback backup and an explicit Incomplete outcome.
                    await VerifyInstalledForRollbackAsync(change.Plan, plan).ConfigureAwait(false);
                    File.Delete(change.Destination);
                }
                if (change.Backup is not null)
                {
                    File.Move(change.Backup, change.Source);
                    change.Backup = null;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
            {
                errors.Add(error);
            }
        }
    }

    private static void CleanupChanges(List<Change> changes, List<(string Path, RecoveryFileIdentity Identity)> directories, bool committed, ImmutableArray<Exception>.Builder errors)
    {
        foreach (var change in changes)
        {
            if (change.Temporary is not null)
                TryDelete(change.Temporary, change.TemporaryIdentity, errors);
            if (committed && change.Backup is not null)
                TryDelete(change.Backup, change.Before!.Identity, errors);
        }
        if (committed)
            return;

        foreach (var directory in directories.AsEnumerable().Reverse())
        {
            try
            {
                ProjectWorkspace.RejectLinksInPath(directory.Path);
                if (RecoveryFileSystem.DirectoryIdentity(directory.Path) != directory.Identity)
                    throw new IOException("A staging directory was replaced; cleanup preserved it.");
                Directory.Delete(directory.Path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
            {
                errors.Add(error);
            }
        }
    }

    private async Task VerifyInstalledForRollbackAsync(PlannedPatchChange change, PatchPlan plan)
    {
        var current = await workspace.SnapshotRegularAsync(change.Destination, CancellationToken.None).ConfigureAwait(false);
        var mode = change.TargetMode(plan);
        var creation = change.RequestsCreationMode;
        if (change.After is null || !current.Bytes.AsSpan().SequenceEqual(change.After.Value.AsSpan()) ||
            (!creation && current.Mode != mode) || (creation && current.Mode is { } actual && mode is { } request && (actual & ~request) != 0))
        {
            throw new IOException("Rollback refused to overwrite a file changed after installation; the original backup was preserved.");
        }
    }

    private Task Checkpoint(PatchCommitStage stage, int index)
    {
        return checkpoint?.Invoke(stage, index) ?? Task.CompletedTask;
    }

    private static void TryDelete(string path, RecoveryFileIdentity? identity, ImmutableArray<Exception>.Builder errors)
    {
        try
        {
            CheckIdentity(path, identity);
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
        {
            errors.Add(error);
        }
    }
    private static void CheckIdentity(string path, RecoveryFileIdentity? identity)
    {
        ProjectWorkspace.RejectLinksInPath(path);
        using var file = RecoveryFileSystem.OpenSharedRead(path);
        if (RecoveryFileSystem.FileIdentity(file) != identity)
            throw new IOException("A staging or rollback file was replaced; the replacement was preserved.");
    }
}
