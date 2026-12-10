using System.Diagnostics;

namespace MiniMcp.Services.Processes;

/// <summary>A live Bash invocation and the monotonic start of its current phase.</summary>
public sealed record BashInvocation(Guid Id, string Workdir, string Command, bool Running, long Since)
{
    /// <summary>Time spent waiting or executing.</summary>
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(Since);
}

/// <summary>Transient calls belonging to one listener, available to the local management host.</summary>
public sealed class BashActivity
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, BashInvocation> _calls = [];

    /// <summary>Raised after a call enters, changes phase or leaves.</summary>
    public event Action? Changed;

    /// <summary>Returns the calls currently waiting for the workspace or executing.</summary>
    public IReadOnlyList<BashInvocation> GetCalls()
    {
        lock (_gate)
            return [.. _calls.Values];
    }

    internal void Update(BashInvocation call)
    {
        lock (_gate)
            _calls[call.Id] = call;
        NotifyChanged();
    }

    internal void Remove(Guid id)
    {
        lock (_gate)
            _calls.Remove(id);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A management observer must not interrupt a command or prevent workspace cleanup.
        }
    }
}
