using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MiniMcp.Configuration;
using Formlight.Execution;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Web.Components.Pages;

/// <summary>Local-only review and explicit creation or removal of linked worktrees.</summary>
public partial class Worktrees
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    private WorktreeContext? _context;
    private WorkspaceTarget? _target;
    private WorktreeCreation? _plan;
    private WorktreeReview? _review;
    private string _id = "";
    private string _branch = "";
    private string _root = "";
    private string? _message;
    private bool _error;
    private bool _busy;
    private bool Disabled => _busy || _context?.Version != Snapshot.SettingsVersion;

    /// <inheritdoc/>
    protected override Task OnInitializedAsync()
    {
        return ReloadAsync();
    }

    private Task ReloadAsync()
    {
        return RunAsync(() => LoadAsync(_target?.Key));
    }

    private async Task LoadAsync(WorkspaceKey? preferred)
    {
        _context = null;
        _target = null;
        ClearPreview();
        _context = await Controller.WorktreesAsync(PageClosed);
        _target = _context.Targets.FirstOrDefault(t => t.Head is not null && t.Key == preferred)
            ?? _context.Targets.FirstOrDefault(t => t.Head is not null);
    }

    private void Select(ChangeEventArgs args)
    {
        if (Disabled || _context is null)
            return;
        _target = _context.Targets.FirstOrDefault(t => t.Head is not null && t.Key.ToString() == args.Value?.ToString());
        ClearPreview();
        _message = null;
    }

    private void ClearPreview()
    {
        _plan = null;
        _review = null;
    }

    private void Keep()
    {
        ClearPreview();
        _message = "保留工作区。未更改配置、分支或目录。";
        _error = false;
    }

    private Task InspectAsync()
    {
        return RunAsync(async () =>
        {
            ClearPreview();
            _review = await Controller.ReviewWorktreeAsync(_context!, _target!.Key, PageClosed);
            _target = _target with { Head = _review.Head };
        });
    }

    private Task PreviewAsync()
    {
        return RunAsync(async () =>
        {
            ClearPreview();
            _plan = await Controller.PreviewWorktreeAsync(_context!, _target!.Key, _id, _branch, _root, PageClosed);
        });
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        try
        {
            return await JS.InvokeAsync<bool>("confirm", PageClosed, message);
        }
        catch (JSException)
        {
            _error = true;
            _message = "没有收到有效的页面确认。";
            return false;
        }
    }

    private Task CreateAsync(WorktreeCreation plan)
    {
        return RunAsync(async () =>
        {
            if (!ReferenceEquals(_plan, plan) || !await ConfirmAsync(
                $"从 {plan.Source} 的 {plan.Commit} 创建分支 {plan.Branch}？\n{plan.Root}\n\n创建后登记为 {plan.Key}。"))
            {
                return;
            }
            await Controller.CreateWorktreeAsync(_context!, plan, PageClosed);
            _id = _branch = _root = "";
            _message = $"已创建并登记 {plan.Key}。分支 {plan.Branch}，目录 {plan.Root}。";
            await LoadAsync(plan.Key);
        });
    }

    private Task RemoveAsync(WorktreeReview review)
    {
        return RunAsync(async () =>
        {
            if (!ReferenceEquals(_review, review) || !await ConfirmAsync(
                $"确认解除登记并由 Git 移除 {review.Key} 的目录？\n{review.Root}\n{review.Commit}\n"
                + $"未合入 {review.BaseReference} 的提交数为 {review.Unmerged}。\n保留分支 {review.Head} 和恢复记录。"))
            {
                return;
            }
            var result = await Controller.RemoveWorktreeAsync(_context!, review, PageClosed);
            _message = result.Message;
            _error = !result.Removed;
            await LoadAsync(null);
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        _message = null;
        _error = false;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (PageClosed.IsCancellationRequested) { }
        catch (Exception error) when (error is WorkspaceException or ConfigurationException or IOException
            or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            ClearPreview();
            _error = true;
            _message += error switch
            {
                ConfigurationConflictException => "配置已改变，请重新载入后核对目标。",
                WorkspaceBusyException => "工作区仍被占用，请等待运行实例和子进程退出。",
                System.Text.Json.JsonException => "无法核实工作区创建凭据，已停止操作。",
                _ => error.Message
            };
        }
        finally
        {
            _busy = false;
        }
    }
}
