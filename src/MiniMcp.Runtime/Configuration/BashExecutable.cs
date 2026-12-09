using System.Runtime.InteropServices;

namespace MiniMcp.Configuration;

internal static partial class BashExecutable
{
    internal const string Setsid = "/usr/bin/setsid";

    internal static string Find(string? configured)
    {
        if (OperatingSystem.IsLinux() && !IsExecutable(Setsid))
            throw new ConfigurationException("Linux Bash requires /usr/bin/setsid from util-linux.");

        if (configured is not null)
        {
            if (OperatingSystem.IsWindows() && File.Exists(configured))
                configured = UnwrapGitBash(configured);
            return IsExecutable(configured) ? configured
                : throw new ConfigurationException($"bashPath must point to Bash (Git Bash on Windows): '{configured}'.");
        }

        var path = Candidates().FirstOrDefault(IsExecutable);
        return path ?? throw new ConfigurationException("Cannot locate Bash. Install Bash (Git for Windows) or set bashPath.");
    }

    private static bool IsExecutable(string path)
    {
        return CanExecute(path) && (!OperatingSystem.IsWindows()
            || Path.GetFileName(path).Equals("bash.exe", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "msys-2.0.dll")));
    }

    internal static bool CanExecute(string path)
    {
        if (!File.Exists(path))
            return false;
        if (OperatingSystem.IsLinux())
        {
            const int execute = 1; // X_OK checks the caller's permissions, including ACLs.
            return Access(path, execute) == 0;
        }
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    private static IEnumerable<string> Candidates()
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(entry => entry.Trim('"')).Where(Path.IsPathFullyQualified);
        if (OperatingSystem.IsWindows())
        {
            var roots = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git")
            };
            foreach (var root in roots.Where(Path.IsPathFullyQualified))
                yield return Path.Combine(root, "usr", "bin", "bash.exe");
            // Git puts cmd/, bin/ or usr/bin/ on PATH. Ignore the Windows System32 WSL launcher.
            foreach (var entry in directories)
            {
                var directory = new DirectoryInfo(entry);
                if (directory.Name.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
                    directory.Name.Equals("bin", StringComparison.OrdinalIgnoreCase))
                {
                    var root = directory.Parent;
                    if (root?.Name.Equals("usr", StringComparison.OrdinalIgnoreCase) == true)
                        root = root.Parent;
                    if (root is not null)
                        yield return Path.Combine(root.FullName, "usr", "bin", "bash.exe");
                }
            }
        }
        else
        {
            yield return "/usr/bin/bash";
            yield return "/bin/bash";
            foreach (var directory in directories)
                yield return Path.Combine(directory, "bash");
        }
    }

    private static string UnwrapGitBash(string path)
    {
        var bin = new FileInfo(path).Directory!;
        if (bin.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) && bin.Parent is { } root &&
            Path.GetFileName(path).Equals("bash.exe", StringComparison.OrdinalIgnoreCase))
        {
            var shell = Path.Combine(root.FullName, "usr", "bin", "bash.exe");
            if (File.Exists(shell))
                return shell;
        }
        return path;
    }
}
