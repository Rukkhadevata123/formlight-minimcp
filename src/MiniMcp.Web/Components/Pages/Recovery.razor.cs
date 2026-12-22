using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MiniMcp.Configuration;
using Formlight.Execution.Recovery;
using Formlight.Execution;

namespace MiniMcp.Web.Components.Pages;

/// <summary>Reviews one project's history and confirms an exact one-use inverse patch.</summary>
public partial class Recovery
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private NavigationManager Navigation { get; set; } = null!;
    [SupplyParameterFromQuery(Name = "workspace")] private string? Workspace { get; set; }
    [SupplyParameterFromQuery(Name = "changeId")] private string? ChangeId { get; set; }

    private ImmutableArray<RecoveryRecordSummary> _records = [];
    private RecoveryReview? _review;
    private RecoveryScope _scope;
    private (string? Workspace, string? Change) _query;
    private ImmutableArray<WorkspaceTarget> _targets = [];
    private WorkspaceKey _key;
    private string? _head;
    private Guid? _selectedId;
    private string? _project;
    private string? _loadError;
    private string? _result;
    private Guid? _newRecord;
    private long _generation;
    private bool _loading;
    private bool _writing;

    private string Link(Guid id)
    {
        return $"/recovery?workspace={_key}&changeId={id:D}";
    }

    private void SelectWorkspace(ChangeEventArgs args)
    {
        var selected = args.Value?.ToString();
        if (_writing || !_targets.Any(target => target.Key.ToString() == selected))
            return;
        _review = null;
        _generation++;
        Navigation.NavigateTo($"/recovery?workspace={selected}");
    }

    /// <inheritdoc/>
    protected override Task OnParametersSetAsync()
    {
        return LoadAsync();
    }

    private protected override Task OnSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken token)
    {
        return LoadAsync();
    }

    private Task ReloadAsync()
    {
        return LoadAsync(force: true);
    }

    private async Task LoadAsync(bool force = false)
    {
        var scope = RecoveryScope.From(Snapshot);
        if (!force && _generation > 0 && _scope == scope && _query == (Workspace, ChangeId))
            return;

        var generation = ++_generation;
        _scope = scope;
        _query = (Workspace, ChangeId);
        _selectedId = Guid.TryParse(ChangeId, out var parsed) && parsed != Guid.Empty ? parsed : null;
        _review = null;
        _loadError = null;
        _records = [];
        _targets = [];
        _project = null;
        _loading = true;
        if (!force)
        {
            _result = null;
            _newRecord = null;
        }
        StateHasChanged();
        try
        {
            if (!scope.Available)
            {
                _loadError = "请等待当前启停或清理操作完成，再查看记录。";
                return;
            }
            var selected = _selectedId;
            var targets = await Controller.RecoveryTargetsAsync(scope, PageClosed);
            if (generation != _generation)
                return;
            _targets = targets;
            var target = Workspace is null ? targets[0] : targets.FirstOrDefault(item => item.Key.ToString() == Workspace);
            if (target is null)
            {
                _key = default;
                _loadError = "找不到指定工作区，请重新选择。";
                return;
            }
            _key = target.Key;
            var data = await Controller.WithRecoveryAsync(scope, _key, async (session, token) =>
            {
                var head = await session.CurrentHeadAsync(token);
                var records = await session.ListAsync(token);
                var row = records.FirstOrDefault(item => item.ChangeId == selected);
                RecoveryReview? review = null;
                var reason = row?.Error;
                try
                {
                    if (row is { Error: null })
                        review = await session.ReviewAsync(row.ChangeId, token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // A damaged or unreadable record leaves the rest of the catalogue accessible.
                    reason = error.Message;
                }
                return (session.ProjectRoot, head, records, review, reason);
            }, PageClosed);
            if (generation != _generation)
                return;

            _project = data.ProjectRoot;
            _head = data.head;
            _records = data.records;
            _review = data.review;
            if (!string.IsNullOrEmpty(ChangeId) && _review is null)
                _loadError = data.reason ?? "此工作区没有所选记录，或记录标识无效。";
        }
        catch (Exception error) when (generation == _generation && !PageClosed.IsCancellationRequested)
        {
            _loadError = error switch
            {
                OperationCanceledException => "运行已结束，请重新载入记录。",
                ConfigurationException => RuntimeSnapshot.DescribeStartError(error, null),
                _ => error.Message
            };
        }
        catch (Exception) when (generation != _generation || PageClosed.IsCancellationRequested) { }
        finally
        {
            if (generation == _generation)
                _loading = false;
        }
    }

    private async Task ConfirmAsync(RecoveryReview review)
    {
        if (_writing || !ReferenceEquals(_review, review) || review.Preparation is not { } preparation)
            return;
        _writing = true;
        var scope = _scope;
        var key = _key;
        var generation = _generation;
        try
        {
            var paths = review.Preview.Changes.SelectMany(change => change.Summary.MoveTo is { } destination
                ? new[] { change.Summary.Path, destination } : [change.Summary.Path]).Distinct().ToArray();
            var summary = string.Join("\n", paths.Take(8));
            if (paths.Length > 8)
                summary += $"\n…另有 {paths.Length - 8} 个路径";
            if (!await JS.InvokeAsync<bool>("confirm", $"在 {key} 恢复记录 {review.Preview.ChangeId:D}？\n{_project}\n{WorkspaceList.Reference(_head)}\n\n涉及 {paths.Length} 个路径\n{summary}\n\n执行前会复核当前文件并保存恢复备份。预览过期时请重新查看差异。"))
                return;
            if (PageClosed.IsCancellationRequested || generation != _generation || !ReferenceEquals(_review, review))
                return;

            _review = null;
            _newRecord = null;
            _result = "正在复核文件并执行恢复…";
            var restored = await Controller.WithRecoveryAsync(scope, key,
                (session, token) => session.RestoreAsync(preparation, token), CancellationToken.None);
            if (generation != _generation || PageClosed.IsCancellationRequested)
                return;
            _newRecord = restored.ChangeId;
            _result = restored.CleanupIncomplete ? $"恢复已提交，清理未完成。新记录 {restored.ChangeId:D}。" : $"恢复已提交。新记录 {restored.ChangeId:D}。";
            await LoadAsync(force: true);
        }
        catch (RecoveryRestoreException error) when (generation == _generation && !PageClosed.IsCancellationRequested)
        {
            _newRecord = error.ChangeId;
            var state = error.VerifiedState switch
            {
                "RolledBack" => "已核实回滚完成",
                "Committed" => "已核实文件写入完成",
                _ => "文件或回滚状态待核实"
            };
            var cleanup = error.CleanupIncomplete ? "，清理未完成" : "";
            var record = error.RecordVerified ? "请查看恢复记录" : "最终记录未能核实，请检查磁盘和恢复记录";
            _result = $"{state}{cleanup}。{record} {error.ChangeId:D}。";
        }
        catch (Exception error) when (!PageClosed.IsCancellationRequested)
        {
            if (generation == _generation)
            {
                _review = null;
                _result = $"记录 {review.Preview.ChangeId:D} · {error.Message} 请重新载入记录，核对结果后再操作。";
            }
        }
        finally
        {
            _writing = false;
        }
    }
}
