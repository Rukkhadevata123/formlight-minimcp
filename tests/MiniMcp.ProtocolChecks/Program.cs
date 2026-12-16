using System.Net.Http.Headers;
using MiniMcp.Configuration;
using static Check;

if (args is ["tunnel", "--no-autoupdate", "run", "--token-file", var marker])
    return await AccessChecks.RunConnectorFixtureAsync(marker);
if (args is ["--cleanup-fixture", .. var webArgs])
    return await ManagementChecks.RunBrowserHostAsync(webArgs);
if (args is ["--ownership-fixture", var file, var scenario])
    return await OwnershipHost.RunAsync(file, scenario);

string[] groups = ["read_file", "sessions", "execution", "workspace_patches", "ownership", "mcp_sessions", "bash", "configuration",
    "apply_patch", "patch_faults", "access", "tunnel", "management", "settings_recovery", "worktrees"];
if (args is ["--filter", var group] && groups.Contains(group))
{
    groups = [group];
}
else if (args.Length != 0)
{
    Console.Error.WriteLine($"Usage: MiniMcp.ProtocolChecks [--filter {string.Join('|', groups)}]");
    return 2;
}

var fixture = Directory.CreateTempSubdirectory("minimcp-protocol-");
var exitCode = 0;
try
{
    foreach (var name in groups)
    {
        Console.WriteLine($"RUN {name}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await CheckGroupAsync(fixture.CreateSubdirectory(name), name, deadline.Token);
        Console.WriteLine(name is "read_file" or "mcp_sessions" or "bash" or "apply_patch" or "access" or "tunnel"
            ? $"PASS {name} (Streamable HTTP {ProtocolVersion})" : $"PASS {name}");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: {error}");
    exitCode = 1;
}
finally
{
    try
    {
        fixture.Delete(recursive: true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot remove the temporary protocol fixture '{fixture.FullName}': {error.Message}");
        exitCode = 1;
    }
}
return exitCode;

static async Task CheckGroupAsync(DirectoryInfo fixture, string group, CancellationToken cancellationToken)
{
    switch (group)
    {
        case "sessions":
            await SessionChecks.RunAsync(fixture, cancellationToken);
            return;
        case "execution":
            await ExecutionChecks.RunAsync(fixture, cancellationToken);
            return;
        case "workspace_patches":
            await WorkspacePatchChecks.RunAsync(fixture, cancellationToken);
            return;
        case "ownership":
            await OwnershipChecks.RunAsync(fixture, cancellationToken);
            return;
    }

    var files = new ProtocolFixture(fixture);
    var store = new ConfigurationStore(files.Paths);
    var settings = files.Settings;
    if (group is "access" or "tunnel")
    {
        await AccessChecks.RunAsync(store, settings, files.Project, group == "tunnel", cancellationToken);
        return;
    }
    var (configuration, credential) = await files.PrepareLocalAsync(store, cancellationToken);
    if (group == "worktrees")
    {
        await ManagementChecks.CheckWorktreesAsync(store, settings, fixture, cancellationToken);
        return;
    }
    if (group == "mcp_sessions")
    {
        await McpWorkspaceChecks.RunAsync(fixture.CreateSubdirectory("local"), store,
            await store.ReadSettingsAsync(settings, files.Config, cancellationToken), cancellationToken,
            http => http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential));
        await AccessChecks.CheckSessionsAsync(fixture.CreateSubdirectory("access"), store,
            Path.Combine(files.Config, "access.json"), cancellationToken);
        return;
    }
    if (group == "configuration")
    {
        await ConfigurationChecks.RunAsync(files.Paths, settings, fixture, cancellationToken);
        return;
    }
    if (group == "management")
    {
        await ManagementChecks.RunAsync(store, settings, cancellationToken);
        await ManagementChecks.CheckActivityAsync(store, settings, credential, cancellationToken);
        return;
    }
    if (group == "settings_recovery")
    {
        await ManagementChecks.CheckSettingsRecoveryAsync(new ConfigurationStore(files.Paths), settings, fixture, cancellationToken);
        return;
    }
    if (group == "patch_faults")
    {
        await PatchFaultChecks.RunAsync(configuration.Catalog.Resolve(new("default", "main")).Location, cancellationToken);
        await RecoveryStorageChecks.RunAsync(configuration, fixture.CreateSubdirectory("storage-checks"), cancellationToken);
        return;
    }
    await LocalToolChecks.RunAsync(group, files, configuration, credential, cancellationToken);
}
