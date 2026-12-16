using ModelContextProtocol.Protocol;
using static Check;
using static ProtocolFixture;

internal static class ReadFileChecks
{
    private const string Tool = "read_file";
    private const string SecondLine = "第二行\r\n";

    internal static async Task RunAsync(McpSession session, ProtocolFixture files, CancellationToken cancellationToken)
    {
        var sampleFile = Path.Combine(files.Project, SampleName);
        var read = await session.CallAsync(Tool, new Dictionary<string, object?>
        {
            ["path"] = SampleName,
            ["start_line"] = 2,
            ["end_line"] = 2
        }, cancellationToken);
        var lines = McpSession.Data(read);
        Assert(lines.GetProperty("path").GetString() == SampleName, "The result preserves the relative Unicode path.");
        Assert(lines.GetProperty("content").GetString() == SecondLine, "Line two preserves its text and CRLF ending.");
        Assert(lines.GetProperty("startLine").GetInt32() == 2, "The returned start line is 2.");
        Assert(lines.GetProperty("endLine").GetInt32() == 2, "The returned end line is 2.");
        Assert(lines.GetProperty("totalLines").GetInt32() == 3, "The file contains three lines.");
        Assert(!lines.GetProperty("truncated").GetBoolean(), "This range fits within the output budget.");

        await ExpectReadErrorAsync(session, ".env", "private", cancellationToken);
        await ExpectReadErrorAsync(session, "missing.txt", "does not exist", cancellationToken);

        var reread = await session.CallAsync(Tool, new() { ["path"] = SampleName }, cancellationToken);
        Assert(McpSession.Data(reread).GetProperty("content").GetString() == Sample, "The same client reads after a tool error.");
        Assert(await File.ReadAllTextAsync(sampleFile, cancellationToken) == Sample, "Reading leaves the file intact.");
        Assert(!Directory.Exists(files.Paths.RecoveryDirectory), "Reads do not create recovery storage.");
    }

    private static async Task ExpectReadErrorAsync(McpSession session, string path, string message, CancellationToken cancellationToken)
    {
        var result = await session.CallAsync(Tool, new() { ["path"] = path }, cancellationToken);
        Assert(result.IsError == true, $"{path} returns a tool error.");
        Assert(result.StructuredContent is null, $"{path} returns no structured content.");
        Assert(result.Content.OfType<TextContentBlock>().Any(block => block.Text.Contains(message, StringComparison.Ordinal)),
            $"{path} error contains '{message}'.");
    }
}
