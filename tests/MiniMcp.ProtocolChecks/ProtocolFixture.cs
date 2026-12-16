using System.Security.Cryptography;
using MiniMcp.Configuration;
using static Check;

// Each group gets its own on-disk project, private credentials and recovery directory.
internal sealed class ProtocolFixture
{
    internal const string SampleName = "样例.txt";
    internal const string Sample = "first\n第二行\r\nthird";
    internal string Project { get; }
    internal string Config { get; }
    internal ConfigurationPaths Paths { get; }
    internal string Settings => Path.Combine(Config, "local.json");

    internal ProtocolFixture(DirectoryInfo fixture)
    {
        Project = fixture.CreateSubdirectory("project").FullName;
        Config = fixture.CreateSubdirectory("config").FullName;
        Paths = new ConfigurationPaths(Config, Path.Combine(fixture.FullName, "state"));
    }

    internal async Task<(RuntimeConfiguration Configuration, string Credential)> PrepareLocalAsync(
        ConfigurationStore store, CancellationToken cancellationToken)
    {
        var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var credentialFile = Path.Combine(Config, LocalCredential.FileName);
        await File.WriteAllTextAsync(Path.Combine(Project, SampleName), Sample, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(Project, ".env"), "fixture", cancellationToken);
        await File.WriteAllTextAsync(credentialFile, credential, cancellationToken);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(credentialFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await File.WriteAllTextAsync(Settings, """
            {
              "schemaVersion": 3,
              "projects": [{"id":"default","workspaces":[{"id":"main","root":"../project"}]}],
              "port": 8000,
              "authentication": { "mode": "Local" }
            }
            """, cancellationToken);

        var configuration = await store.LoadAsync("local.json", Config, cancellationToken: cancellationToken);
        Assert(configuration.RecoveryDirectory == Paths.RecoveryDirectory, "Recovery defaults to the user's state directory.");
        return (configuration, credential);
    }
}
