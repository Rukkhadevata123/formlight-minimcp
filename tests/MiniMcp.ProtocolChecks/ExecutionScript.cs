using MiniMcp.Services.Processes;
using MiniMcp.Services.Workspace;
using static Check;
using static MiniMcp.Services.Workspace.ExecutionRuntime;

// Inputs for direct C# execution and later MCP replay. Only the host knows the fixture paths.
internal static class ExecutionScript
{
    internal readonly record struct ToolCallId(string Value);
    internal sealed record Reply(ToolCallId Id, CallKey Key, ExecutionResult<BashResult> Result);

    internal const string Registry = "tests.list";
    internal const string Source = "checks/verify.txt";
    internal const string FirstAssertion = "Assert.Equal(\"甲\", actual)";
    internal const string SecondAssertion = "Assert.Equal(\"乙\", actual)";

    internal static async Task<string> ReadAssertionAsync(ExecutionSession session, CancellationToken token)
    {
        var registry = await session.ReadFile(Registry, 1, 1, token).Completion;
        Assert(registry is { Outcome: CallOutcome.Completed, Value.File.Content: Source + "\n" },
            "The registry selects the assertion file by relative path.");
        var assertion = await session.ReadFile(registry.Value!.File.Content.TrimEnd(), 2, 2, token).Completion;
        Assert(assertion is { Outcome: CallOutcome.Completed, Value.File.Path: Source, Value.File.StartLine: 2 }
            && assertion.Value.Project == session.Handle.Project && assertion.Value.Workspace == session.Handle.Workspace,
            "The assertion is read from the bound workspace.");
        return assertion.Value!.File.Content;
    }

    internal static async Task<Reply> RunAsync(ExecutionSession session, ToolCallId id, CancellationToken token)
    {
        // Never interpolate the registry or the assertion text into a command.
        var command = await ReadAssertionAsync(session, token) switch
        {
            FirstAssertion => """
                : > first.ready
                while [[ ! -f first.go ]]; do sleep 0.02; done
                printf 'first/%s/%s' "${PWD##*/}" "$(<../README.md)"
                """,
            SecondAssertion => """
                printf 'second/%s/%s' "${PWD##*/}" "$(<../README.md)"
                """,
            _ => throw new InvalidOperationException("No preset command for this assertion.")
        };
        var call = session.Bash(command, "checks", token: token);
        return new Reply(id, call.Key, await call.Completion);
    }
}
