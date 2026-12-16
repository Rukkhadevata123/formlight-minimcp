using Microsoft.AspNetCore.Components;
using MiniMcp.Services.Workspace;

namespace MiniMcp.Web.Components.Pages;

/// <summary>Displays and filters the retained events of the current management host.</summary>
public partial class Logs
{
    [SupplyParameterFromQuery(Name = "runId")]
    private string? RunFilter { get; set; }
    [SupplyParameterFromQuery(Name = "project")] private string? ProjectFilter { get; set; }
    [SupplyParameterFromQuery(Name = "workspace")] private string? WorkspaceFilter { get; set; }
    [SupplyParameterFromQuery(Name = "session")] private string? SessionFilter { get; set; }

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

    private static IEnumerable<string> Choices(RuntimeLogEntry[] logs, Func<SessionDisplay, string> value, string? selected)
    {
        var choices = logs.Where(log => log.Target is not null).Select(log => value(log.Target!.Session));
        // Retain the selection even when the last matching entry falls out of the bounded cache.
        return (string.IsNullOrEmpty(selected) ? choices : choices.Append(selected)).Distinct();
    }

    private void ChangeFilter(string name, ChangeEventArgs change)
    {
        var value = change.Value as string;
        var parameters = new Dictionary<string, object?>();
        if (name == "runId")
            parameters["project"] = null;
        if (name is "runId" or "project")
            parameters["workspace"] = null;
        if (name != "session")
            parameters["session"] = null;
        parameters[name] = string.IsNullOrEmpty(value) ? null : value;
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameters(parameters));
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
