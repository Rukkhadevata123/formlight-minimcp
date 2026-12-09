namespace MiniMcp.Configuration;

internal sealed class ConfigurationPaths(string configurationDirectory, string stateDirectory)
{
    internal string SettingsFile { get; } = Path.Combine(configurationDirectory, "settings.json");
    internal string RecoveryDirectory { get; } = Path.Combine(stateDirectory, "recovery");

    internal static ConfigurationPaths ForCurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
            var local = UserFolder(Environment.SpecialFolder.LocalApplicationData);
            var directory = Path.Combine(local, "MiniMcp");
            return new ConfigurationPaths(directory, directory);
        }

        if (OperatingSystem.IsLinux())
        {
            var home = UserFolder(Environment.SpecialFolder.UserProfile);
            var config = XdgDirectory("XDG_CONFIG_HOME", Path.Combine(home, ".config"));
            var state = XdgDirectory("XDG_STATE_HOME", Path.Combine(home, ".local", "state"));
            return new ConfigurationPaths(Path.Combine(config, "minimcp"), Path.Combine(state, "minimcp"));
        }

        throw new PlatformNotSupportedException("MiniMcp supports Windows and Linux.");
    }

    private static string UserFolder(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        return Path.IsPathFullyQualified(path)
            ? path
            : throw new ConfigurationException($"Cannot determine an absolute user directory for {folder}.");
    }

    private static string XdgDirectory(string variable, string fallback)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        return path is not null && Path.IsPathFullyQualified(path) ? path : fallback;
    }
}
