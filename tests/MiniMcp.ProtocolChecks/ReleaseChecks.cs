using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Formlight.Execution;
using MiniMcp.Configuration;
using static Check;

// Exercise the installed coordination protocol and recovery format against a real pre-extraction CLI.
internal static class ReleaseChecks
{
    internal static async Task RunAsync(DirectoryInfo fixture, string cli, CancellationToken token)
    {
        var files = new ProtocolFixture(fixture);
        var store = new ConfigurationStore(files.Paths);
        var (_, credential) = await files.PrepareLocalAsync(store, token);
        var document = await store.ReadSettingsAsync(files.Settings, files.Config, token);
        var port = FreePort();
        var saved = await store.SaveSettingsAsync(document with
        {
            Settings = document.Settings with { Port = port, RecoveryDirectory = files.Paths.RecoveryDirectory }
        }, token);
        var configuration = await store.ValidateDraftAsync(saved, token);
        var catalog = configuration.Catalog;
        var key = new WorkspaceKey("default", "main");

        // An old writer must see the new writer even when no session is open.
        await using (var writer = Open())
        {
            using var refused = Start();
            try
            {
                var message = await refused.StandardError.ReadLineAsync(token);
                Assert(message?.Contains("Another writer owns workspace", StringComparison.Ordinal) == true,
                    "Previous CLI did not recognize the active writer.");
                await refused.WaitForExitAsync(token);
                Assert(refused.ExitCode != 0, "Previous CLI acquired an occupied checkout.");
            }
            finally
            {
                await StopAsync(refused);
            }
        }

        Guid id;
        using var server = Start();
        try
        {
            var ready = await server.StandardOutput.ReadLineAsync(token);
            var endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
            Assert(ready?.StartsWith($"MCP {endpoint} ", StringComparison.Ordinal) == true,
                "Previous CLI could not take over the released checkout.");
            try
            {
                await using var unexpected = Open();
                throw new InvalidOperationException("New writer bypassed the previous CLI.");
            }
            catch (WorkspaceBusyException error) when (error.Key == key) { }

            using var http = CreateLoopbackClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            await using var client = await McpSession.ConnectAsync(endpoint, http, token);
            var session = await McpSession.OpenAsync(client, token);
            const string patch = "*** Begin Patch\n*** Update File: 样例.txt\n@@\n-first\n+edited\n*** End Patch";
            var reply = await session.CallAsync("apply_patch", new() { ["patch"] = patch }, token);
            id = McpSession.Data(reply).GetProperty("commit").GetProperty("changeId").GetGuid();
            Structured(await session.CloseAsync(token));
        }
        finally
        {
            await StopAsync(server);
        }

        await using var successor = await WaitForReleaseAsync();
        var history = successor.Recovery(new(key.ProjectId), new(key.WorkspaceId));
        var file = Path.Combine(configuration.RecoveryDirectory, id.ToString("N"), "manifest.json");
        var previousBytes = await File.ReadAllBytesAsync(file, token);
        var current = await history.ReadAsync(id, token);
        Assert(previousBytes.SequenceEqual(Encoding.UTF8.GetBytes(current.ManifestJson)),
            "Reading and serializing a v2.0.1 manifest must preserve its exact UTF-8 representation.");
        var result = await history.RestoreAsync(await history.PrepareAsync(id, token), token);
        Assert(result.SourceChangeId == id && result.State == "Committed"
            && await File.ReadAllTextAsync(Path.Combine(files.Project, ProtocolFixture.SampleName), token) == ProtocolFixture.Sample,
            "The new writer must restore the previous release's original bytes.");

        // Windows can report process exit shortly before retiring the named writer object.
        // Only probe admission. Never replay the patch or its inverse.
        async Task<ExecutionRuntime> WaitForReleaseAsync()
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    return Open();
                }
                catch (WorkspaceBusyException error) when (error.Key == key && watch.Elapsed < TimeSpan.FromSeconds(2))
                {
                    await Task.Delay(10, token);
                }
            }
        }

        ExecutionRuntime Open()
        {
            return new ExecutionRuntime(catalog, configuration.BashPath, 1, TimeSpan.FromMinutes(1));
        }

        Process Start()
        {
            var start = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { cli, "run", "--config", files.Settings },
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            return Process.Start(start) ?? throw new InvalidOperationException("Could not start the previous CLI.");
        }
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
            process.Kill();
        await process.WaitForExitAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
