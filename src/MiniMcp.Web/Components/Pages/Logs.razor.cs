using Microsoft.AspNetCore.Components;

namespace MiniMcp.Web.Components.Pages;

/// <summary>Displays and filters the retained events of the current management host.</summary>
public partial class Logs
{
    [SupplyParameterFromQuery(Name = "runId")]
    private string? RunFilter { get; set; }

    [Inject]
    private NavigationManager Navigation { get; set; } = null!;

    private readonly HashSet<long> _selected = [];
    private Guid? _selectedRun;
    private bool _confirmClear;

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        _selectedRun = Guid.TryParse(RunFilter, out var id) ? id : null;
        _selected.Clear();
        _confirmClear = false;
    }

    private void ChangeFilter(ChangeEventArgs change)
    {
        var value = change.Value as string;
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("runId", string.IsNullOrEmpty(value) ? null : value));
    }

    private void ToggleSelection(long sequence)
    {
        if (!_selected.Remove(sequence))
            _selected.Add(sequence);
    }

    private void Reload()
    {
        Navigation.Refresh(forceReload: true);
    }

    private void Clear()
    {
        Controller.ClearLogs();
        _selected.Clear();
        _confirmClear = false;
    }

    private protected override Task OnSnapshotAsync(RuntimeSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Logs.IsEmpty)
        {
            _selected.Clear();
            _confirmClear = false;
        }
        else
        {
            _selected.RemoveWhere(sequence => sequence < snapshot.Logs[0].Sequence);
        }
        return Task.CompletedTask;
    }
}
