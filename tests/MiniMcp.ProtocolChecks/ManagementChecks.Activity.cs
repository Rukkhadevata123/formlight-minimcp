using System.Text.Json;
using MiniMcp;
using MiniMcp.Configuration;
using MiniMcp.Services.Workspace;
using MiniMcp.Web;
using static Check;

internal static partial class ManagementChecks
{
    internal static async Task CheckActivityAsync(ConfigurationStore store, string file, string credential, CancellationToken token)
    {
        await using var controller = new RuntimeController(store, file, Path.GetDirectoryName(file)!, new HostLifetime(token),
            (config, ct, id, writeLog) => McpRuntime.StartAsync(config, 0, ct, id, writeLog: writeLog));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Authorization = new("Bearer", credential);
        await controller.StartRunAsync(null);
        var run = controller.Snapshot.RunId!.Value;
        var target = controller.Snapshot.Target!;
        var root = target.Workspaces.Single().Root;
        await using var client = await McpSession.ConnectAsync(target.Endpoint, http, token);
        var first = await McpSession.OpenAsync(client, token, conversation: "private-first");
        var second = await McpSession.OpenAsync(client, token, conversation: "private-second");
        var sessions = controller.InspectSessions(run);
        Assert(sessions.Length == 2 && sessions[0].Display.Workspace == sessions[1].Display.Workspace
            && sessions[0].Display.Number != sessions[1].Display.Number, "Shared roots still have distinct display numbers.");
        var denied = await (first with { Conversation = second.Conversation }).CallAsync("read_file", new() { ["path"] = "private" }, token);
        Assert(denied.IsError is true && controller.Snapshot.Logs[^1].Target is null
            && controller.InspectSessions(run).All(s => s.LastCompleted is null),
            "An unverified handle cannot place activity in another session.");

        var held = first.CallAsync("bash", new() { ["command"] = ": > active.ready; sleep 45" }, token);
        await BashChecks.WaitForMarkerAsync(root, "active", token);
        var queued = second.CallAsync("bash", new() { ["command"] = "touch private-queued" }, token);
        var running = await WaitForAsync(run, 1, CallPhase.Running);
        var waiting = await WaitForAsync(run, 2, CallPhase.Queued);
        Assert(waiting.Key.RunId == run && running.Key != waiting.Key && waiting.Elapsed >= TimeSpan.Zero,
            "Every activity has a distinct cancellable key and elapsed time.");
        var snapshot = JsonSerializer.Serialize(controller.InspectSessions(run));
        Assert(!snapshot.Contains("private-") && !snapshot.Contains("sleep") && !snapshot.Contains(first.Id.ToString())
            && !snapshot.Contains(second.Id.ToString()) && !snapshot.Contains(credential), "Session snapshots contain no request material.");
        Assert(!await controller.CancelCallAsync(waiting.Key with { RunId = Guid.NewGuid() })
            && !await controller.CancelCallAsync(waiting.Key with { CallId = Guid.NewGuid() }) && !queued.IsCompleted,
            "Both run and call must match before cancellation.");
        Assert(await controller.CancelCallAsync(waiting.Key) && (await queued).IsError is true && !held.IsCompleted
            && !await controller.CancelCallAsync(waiting.Key), "Cancelling twice cannot affect the other session.");
        var cancelled = controller.InspectSessions(run).Single(s => s.Display.Number == 2).LastCompleted;
        Assert(cancelled is { Outcome: CallOutcome.Cancelled, Phase: CallPhase.Finished } && cancelled.Key == waiting.Key,
            "A cancelled operation is retained as a result, not a live call.");
        Assert(await controller.CancelCallAsync(running.Key) && (await held).IsError is true
            && !File.Exists(Path.Combine(root, "private-queued")), "The queued command never ran.");

        var applied = await second.CallAsync("apply_patch", new()
        {
            ["patch"] = "*** Begin Patch\n*** Add File: private-file.txt\n+private-content\n*** End Patch"
        }, token);
        var change = McpSession.Data(applied).GetProperty("commit").GetProperty("changeId").GetGuid();
        var commit = controller.InspectSessions(run).Single(s => s.Display.Number == 2).LastCompleted!;
        Assert(commit.ChangeId == change && commit.Outcome == CallOutcome.Completed
            && commit.Key.CallId == Structured(applied).GetProperty("callId").GetGuid(), "The UI links the result to the real commit.");
        _ = Structured(await second.CloseAsync(token));
        var logs = controller.Snapshot.Logs;
        var scoped = logs.Where(log => log.Target?.Session.Number == 2).ToArray();
        Assert(controller.InspectSessions(run) is [{ Display.Number: 1 }] && scoped.Length == 4
            && scoped[1].Target?.CallId == waiting.Key.CallId && scoped[2].Target?.ChangeId == change
            && scoped[3].Message.Contains("close_session"), "Validated opens, cancellations, commits and closes share one filter.");
        var export = string.Join('\n', logs.Select(log => log.ExportLine));
        Assert(export.Contains("会话 #2") && export.Contains(change.ToString()) && !export.Contains("private-")
            && !export.Contains("sleep") && !export.Contains(root) && !export.Contains(credential)
            && !export.Contains(first.Id.ToString()) && !export.Contains(second.Id.ToString()),
            "Export has display numbers without caller, directory, command, body, bearer token or session handles.");

        await controller.StopRunAsync(run);
        await controller.StartRunAsync(run);
        var next = controller.Snapshot.RunId!.Value;
        await using var peer = await McpSession.ConnectAsync(controller.Snapshot.Target!.Endpoint, http, token);
        var reopened = await McpSession.OpenAsync(peer, token);
        var current = reopened.CallAsync("bash", new() { ["command"] = ": > again.ready; sleep 45" }, token);
        await BashChecks.WaitForMarkerAsync(root, "again", token);
        var replacement = await WaitForAsync(next, 1, CallPhase.Running);
        Assert(controller.InspectSessions(run).IsEmpty && !await controller.CancelCallAsync(running.Key)
            && !await controller.CancelCallAsync(replacement.Key with { RunId = run })
            && !await controller.CancelCallAsync(running.Key with { RunId = next }) && !current.IsCompleted,
            "A stale tab cannot affect the new run even after display numbers restart.");
        Assert(await controller.CancelCallAsync(replacement.Key) && (await current).IsError is true,
            "The new call can still be cancelled by its own key.");
        await controller.StopRunAsync(next);

        async Task<CallSnapshot> WaitForAsync(Guid runId, long number, CallPhase phase)
        {
            while (true)
            {
                var session = controller.InspectSessions(runId).Single(s => s.Display.Number == number);
                if (session.Calls.SingleOrDefault() is { } call && call.Phase == phase)
                    return call;
                await Task.Delay(20, token);
            }
        }
    }
}
