using System.Text.Json;
using MiniMcp;
using Formlight.Execution.Processes;
using ModelContextProtocol.Protocol;
using static Check;

internal static class BashChecks
{
    internal static async Task RunAsync(McpSession session, string project, BashActivity activity, CancellationToken token)
    {
        var directory = Directory.CreateDirectory(Path.Combine(project, "子 目录"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "你好.txt"), "目标行\n", token);
        var query = await RunAsync("""
            set -e
            command -v git >&2
            git init -q
            ls '子 目录'
            if command -v rg >/dev/null; then rg --no-heading --no-filename '目标' '子 目录'; else grep -h '目标' '子 目录/你好.txt'; fi
            git rev-parse --is-inside-work-tree
            """);
        Assert(query.GetProperty("exitCode").GetInt32() == 0, query.GetProperty("stderr").GetString()!);
        var lines = query.GetProperty("stdout").GetString()!.ReplaceLineEndings("\n");
        Assert(lines == "你好.txt\n目标行\ntrue\n", $"Directory listing, search and Git output: {lines}");
        Assert(query.GetProperty("stderr").GetString()!.Contains("git", StringComparison.Ordinal), "Git is on the shell PATH.");
        var stale = await CallAsync("pwd", ".", 30, token);
        Assert(stale.IsError == true && stale.Meta?["minimcp/outcome"]?.GetValue<string>() == "Conflict",
            "git init changed HEAD and the old binding cannot run another command.");
        Assert((await session.CloseAsync(token)).IsError != true, "Close the pre-Git session.");
        session = await McpSession.OpenAsync(session.Client, token);

        var nonzero = await RunAsync("read -r line && exit 99; printf '%s' \"$PWD\"; printf diagnostic >&2; exit 7", "子 目录");
        Assert(nonzero.GetProperty("exitCode").GetInt32() == 7, "Nonzero exits are structured results, and stdin is closed.");
        Assert(nonzero.GetProperty("stdout").GetString()!.EndsWith("/子 目录", StringComparison.Ordinal), "workdir selects a subdirectory.");
        Assert(nonzero.GetProperty("stderr").GetString() == "diagnostic", "Stderr stays separate.");
        Assert(!nonzero.GetProperty("outputTruncated").GetBoolean(), "Short output is complete.");
        var longCommand = await RunAsync("printf 'long command'\n#" + new string('a', 40000));
        Assert(longCommand.GetProperty("stdout").GetString() == "long command", "Scripts larger than a Windows command line run intact.");
        var large = await RunAsync("printf '%0160000d' 0 >&2 & printf '%015999d😀%0160000d' 0 0; wait");
        Assert(large.GetProperty("exitCode").GetInt32() == 0, "Concurrent large streams drain without deadlock.");
        Assert(large.GetProperty("stdout").GetString()!.Length == 15999, "Truncation preserves a supplementary character boundary.");
        Assert(large.GetProperty("stderr").GetString()!.Length == 16000, "Stderr uses its own 16000-character budget.");
        Assert(large.GetProperty("outputTruncated").GetBoolean(), "Truncation is reported.");
        Assert((await CallAsync("pwd", "..", 30, token)).IsError == true, "workdir must be within the project.");
        Assert((await CallAsync("pwd", ".", 0, token)).IsError == true, "Invalid deadlines return a tool error.");

        var normal = await RunAsync(ChildCommand("normal") + "\nexit 0");
        Assert(normal.GetProperty("exitCode").GetInt32() == 0, "A background child does not hold the call open.");
        var timeout = await RunAsync(ChildCommand("timeout") + "\nprintf partial; wait", seconds: 2);
        Assert(timeout.GetProperty("timedOut").GetBoolean(), "Timeout is reported.");
        Assert(timeout.GetProperty("exitCode").ValueKind == JsonValueKind.Null, "Timeout has no exit code.");
        Assert(timeout.GetProperty("stdout").GetString() == "partial", "Timeout preserves partial output.");
        Assert(File.Exists(Path.Combine(project, "timeout.ready")), "The timeout exercised a live child.");
        Assert(activity.GetCalls().Count == 0, "Completed, rejected and timed-out calls must leave the active list.");
        Assert(activity.LastCompleted is { TimedOut: true, ExitCode: null }, "The most recent completed Bash call is retained in memory.");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = CallAsync(ChildCommand("cancel") + "\nwait", ".", 30, cancel.Token);
        await WaitForMarkerAsync(project, "cancel", token);
        Assert(activity.GetCalls() is [{ Running: true }], "The live child appears as executing before cancellation.");
        await cancel.CancelAsync();
        try
        {
            await pending;
            throw new InvalidOperationException("Client cancellation did not interrupt the call.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        await Task.Delay(TimeSpan.FromSeconds(4), token);
        Assert(activity.GetCalls().Count == 0, "Client cancellation removes the live command.");
        foreach (var scenario in new[] { "normal", "timeout", "cancel" })
        {
            Assert(File.Exists(Path.Combine(project, scenario + ".ready")), $"{scenario} started its background child.");
            Assert(!File.Exists(Path.Combine(project, scenario + ".late")), $"{scenario} cleaned up its background child.");
        }
        var again = await RunAsync("printf ready");
        Assert(again.GetProperty("stdout").GetString() == "ready", "A fresh shell works after cancellation.");
        Assert(activity.LastCompleted is { Command: "printf ready", ExitCode: 0, TimedOut: false, Cancelled: false },
            "A later Bash call replaces the retained completed call.");

        async Task<JsonElement> RunAsync(string command, string workdir = ".", int seconds = 30)
        {
            return McpSession.Data(await CallAsync(command, workdir, seconds, token));
        }
        Task<CallToolResult> CallAsync(string command, string workdir, int seconds, CancellationToken callToken)
        {
            return session.CallAsync("bash", new Dictionary<string, object?>
            {
                ["command"] = command,
                ["workdir"] = workdir,
                ["timeout_seconds"] = seconds
            }, callToken);
        }
    }

    internal static async Task CheckHostStopAsync(McpRuntime runtime, McpSession session, string project, HttpClient http, CancellationToken token)
    {
        using var request = CreateToolRequest(new Uri(runtime.Address, "/mcp"), "tools/call", "bash",
            session.Bind(new() { ["command"] = ChildCommand("stop") + "\nwait" }));
        Task<HttpResponseMessage> pending;
        await using (runtime)
        {
            // Keep the HTTP client connected while the owner stops this listener.
            pending = http.SendAsync(request, token);
            await WaitForMarkerAsync(project, "stop", token);
        }
        using var response = await pending;
        Assert(runtime.BashActivity.GetCalls().Count == 0, "Stopping the listener clears its live Bash command.");
        var body = await response.Content.ReadAsStringAsync(token);
        Assert(!body.Contains("\"exitCode\":0", StringComparison.Ordinal), "Host stop interrupted the command.");
        await Task.Delay(TimeSpan.FromSeconds(4), token);
        Assert(!File.Exists(Path.Combine(project, "stop.late")), "Host stop cleaned up the live child.");
    }

    internal static string ChildCommand(string name)
    {
        return $"""
            (printf ready > {name}.ready; sleep 3.5; printf late > {name}.late) &
            while [ ! -f {name}.ready ]; do sleep 0.02; done
            """;
    }

    internal static async Task WaitForMarkerAsync(string project, string name, CancellationToken token)
    {
        while (!File.Exists(Path.Combine(project, name + ".ready")))
            await Task.Delay(20, token);
    }
}
