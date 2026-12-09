using Microsoft.AspNetCore.Components;

namespace MiniMcp.Web.Components;

/// <summary>Subscribes a management page to the host until navigation or circuit disposal.</summary>
public abstract class RuntimePage : ComponentBase, IAsyncDisposable
{
    private readonly CancellationTokenSource _closed = new();
    private Task _watch = Task.CompletedTask;

    [Inject]
    private protected RuntimeController Controller { get; set; } = null!;
    private protected RuntimeSnapshot Snapshot { get; private set; } = new();

    /// <inheritdoc/>
    protected override void OnInitialized()
    {
        _watch = WatchAsync(_closed.Token);
    }

    private async Task WatchAsync(CancellationToken token)
    {
        try
        {
            await foreach (var snapshot in Controller.WatchAsync(token))
            {
                Snapshot = snapshot;
                StateHasChanged();
                await OnSnapshotAsync(snapshot, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private protected virtual Task OnSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync();
        await _watch;
        _closed.Dispose();
        GC.SuppressFinalize(this);
    }
}
