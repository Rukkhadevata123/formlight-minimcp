using System.Diagnostics;
using MiniMcp.Services.Workspace;
using static Check;

internal static class SessionChecks
{
    private static readonly ProjectId Repo = new("repo");
    private static readonly ProjectId Plain = new("plain");
    private static readonly WorkspaceId First = new("first");
    private static readonly WorkspaceId Second = new("second");
    private static readonly SessionCaller Owner = new("owner", "chat-a");

    internal static async Task RunAsync(DirectoryInfo fixture, CancellationToken token)
    {
        var main = fixture.CreateSubdirectory("main").FullName;
        try
        {
            await CheckWorktreesAsync(fixture, main, token);
        }
        finally
        {
            // Git's loose objects are read-only on Windows. Allow the fixture owner to delete them.
            var objects = new DirectoryInfo(Path.Combine(main, ".git", "objects"));
            if (OperatingSystem.IsWindows() && objects.Exists)
            {
                foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories))
                    file.IsReadOnly = false;
            }
        }
    }

    private static async Task CheckWorktreesAsync(DirectoryInfo fixture, string main, CancellationToken token)
    {
        var first = Path.Combine(fixture.FullName, "工作区 A");
        var second = Path.Combine(fixture.FullName, "worktree B");
        var plain = fixture.CreateSubdirectory("plain").FullName;
        var settings = Path.Combine(fixture.FullName, "settings.json");
        var recovery = Path.Combine(fixture.FullName, "recovery");

        await GitAsync(main, token, "init", "-q", "-b", "main");
        await GitAsync(main, token, "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "fixture");
        await GitAsync(main, token, "worktree", "add", "-q", "-b", "task-a", first);
        await GitAsync(main, token, "worktree", "add", "-q", "-b", "task-b", second);
        await File.WriteAllTextAsync(Path.Combine(first, "README.md"), "title\n甲\r\nend", token);
        await File.WriteAllTextAsync(Path.Combine(second, "README.md"), "title\n乙\r\nend", token);
        await File.WriteAllTextAsync(Path.Combine(plain, "README.md"), "title\n丙\r\nend", token);

        // Reuse a workspace short name across projects to exercise both parts of the key.
        ProjectDefinition[] projects = [new(Repo, [new(First, first), new(Second, second)]), new(Plain, [new(First, plain)])];
        var catalog = await WorkspaceCatalog.CreateAsync(projects, settings, recovery, token);
        await CheckCatalogAsync(fixture, settings, recovery, first, plain, token);
        await CheckReadsAsync(catalog, token);
        await CheckLifetimeAsync(catalog, token);
        await CheckShutdownAsync(catalog, token);
        await CheckRootReplacementAsync(catalog, plain, token);

        foreach (var (path, branch, expected) in new[] { (first, "task-a", "甲"), (second, "task-b", "乙") })
        {
            Assert(await GitAsync(path, token, "branch", "--show-current") == branch, "The original branch is checked out.");
            Assert(await GitAsync(path, token, "status", "--porcelain") == "?? README.md", "Uncommitted work survives close.");
            Assert(await File.ReadAllTextAsync(Path.Combine(path, "README.md"), token) == $"title\n{expected}\r\nend",
                "The uncommitted file is unchanged.");
        }
        Assert(await GitAsync(main, token, "status", "--porcelain") == "", "The main worktree is clean.");
        Assert(!Directory.Exists(recovery), "Read-only sessions never create recovery storage.");
    }

    private static async Task CheckCatalogAsync(DirectoryInfo fixture, string settings, string recovery,
        string first, string plain, CancellationToken token)
    {
        Task Invalid(params ProjectDefinition[] projects)
        {
            return RejectAsync(() => WorkspaceCatalog.CreateAsync(projects, settings, recovery, token));
        }

        await Invalid();
        await Invalid(new ProjectDefinition(Repo, []));
        await Invalid(new ProjectDefinition(new("Upper"), [new(First, first)]));
        await Invalid(new ProjectDefinition(Repo, [new(new("../bad"), first)]));
        await Invalid(new(Repo, [new(First, first)]), new(Repo, [new(Second, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, first), new(First, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, Path.Combine(plain, "missing"))]));
        await Invalid(new ProjectDefinition(Repo, [new(First, ".")]));
        await Invalid(new(Repo, [new(First, first)]), new(Plain, [new(First, Path.Combine(first, "."))]));
        var nested = Directory.CreateDirectory(Path.Combine(plain, "child")).FullName;
        await Invalid(new(Repo, [new(First, nested)]), new(Plain, [new(First, plain)]));
        await Invalid(new ProjectDefinition(Repo, [new(First, fixture.FullName)]));
        await RejectAsync(() => WorkspaceCatalog.CreateAsync([new(Plain, [new(First, plain)])],
            settings, Path.Combine(plain, "history"), token));
        await RejectAsync(() => WorkspaceCatalog.CreateAsync([new(Plain, [new(First, plain)])],
            settings, recovery, token, Path.Combine(plain, "tunnel-token")));

        var other = fixture.CreateSubdirectory("other-repo").FullName;
        await GitAsync(other, token, "init", "-q");
        await Invalid(new ProjectDefinition(Repo, [new(First, first), new(Second, other)]));
    }

    private static async Task CheckReadsAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        var other = new SessionCaller("owner", "chat-b");
        var local = new SessionCaller("local");
        SessionHandle shared;
        await using (var sessions = new WorkspaceSessions(catalog, 4, TimeSpan.FromMinutes(5)))
        {
            RejectOpen(sessions, Plain, Second, Owner);
            RejectOpen(sessions, Repo, First, default);
            var a = sessions.Open(Repo, First, Owner);
            var b = sessions.Open(Repo, Second, other);
            var c = sessions.Open(Plain, First, local);
            shared = sessions.Open(Repo, First, other);
            Assert(a.Id != shared.Id, "A second session on the same workspace has its own handle.");

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = new[] { ReadAsync(a, Owner, "甲"), ReadAsync(b, other, "乙"),
                ReadAsync(c, local, "丙"), ReadAsync(shared, other, "甲") };
            start.SetResult();
            await Task.WhenAll(readers);

            await RejectAsync(() => ReadFile(a with { Project = Plain }, Owner));
            await RejectAsync(() => ReadFile(a with { Workspace = Second }, Owner));
            await RejectAsync(() => ReadFile(a with { Id = b.Id }, Owner));
            await RejectAsync(() => ReadFile(a with { Id = default }, Owner));
            await RejectAsync(() => ReadFile(a, Owner with { Subject = "stranger" }));
            await RejectAsync(() => ReadFile(a, other));
            await RejectAsync(() => ReadFile(a, Owner with { Conversation = null }));
            await RejectAsync(() => sessions.CloseAsync(a.Id, other));
            await RejectAsync(() => ReadFile(a, Owner, ".git"));
            await RejectAsync(() => ReadFile(a, Owner, "../plain/README.md"));
            await CancelledAsync(sessions.ReadFileAsync(a, Owner, "README.md", 1, null, new CancellationToken(true)));
            await ReadFile(a, Owner);
            await sessions.CloseAsync(a.Id, Owner);
            await RejectAsync(() => ReadFile(a, Owner));
            await Task.WhenAll(ReadAsync(b, other, "乙"), ReadAsync(c, local, "丙"), ReadAsync(shared, other, "甲"));

            Task<SessionReadResult> ReadFile(SessionHandle handle, SessionCaller caller, string path = "README.md")
            {
                return sessions.ReadFileAsync(handle, caller, path, 2, 2, token);
            }

            async Task ReadAsync(SessionHandle handle, SessionCaller caller, string expected)
            {
                await start.Task.WaitAsync(token);
                for (var i = 0; i < 8; i++)
                {
                    var result = await ReadFile(handle, caller);
                    Assert(result.Project == handle.Project && result.Workspace == handle.Workspace
                        && result.File is { Path: "README.md", StartLine: 2, EndLine: 2, TotalLines: 3, Truncated: false }
                        && result.File.Content == expected + "\r\n", "The correct workspace supplied the requested line.");
                }
            }
        }

        await using var restarted = new WorkspaceSessions(catalog, 1, TimeSpan.FromMinutes(1));
        await RejectAsync(() => restarted.ReadFileAsync(shared, other, "README.md", 1, null, token));
    }

    private static async Task CheckLifetimeAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        var clock = new ManualClock();
        var timeout = TimeSpan.FromMinutes(1);
        await using var sessions = new WorkspaceSessions(catalog, 2, timeout, clock);
        var a = sessions.Open(Repo, First, Owner);
        var b = sessions.Open(Repo, First, Owner);
        RejectOpen(sessions, Plain, First, Owner);
        clock.Advance(TimeSpan.FromSeconds(40));
        await ReadAsync(a);
        clock.Advance(TimeSpan.FromSeconds(20));
        await RejectAsync(() => ReadAsync(b));
        await ReadAsync(a);
        var c = sessions.Open(Repo, Second, Owner);

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = sessions.RunAsync(a, Owner, async (workspace, call) =>
        {
            using var registration = call.Register(() => cancelled.TrySetResult());
            await release.Task.WaitAsync(token);
            call.ThrowIfCancellationRequested();
            return workspace.Root;
        }, token);
        Task closing;
        try
        {
            clock.Advance(timeout);
            await RejectAsync(() => ReadAsync(c));
            var shared = sessions.Open(Repo, First, Owner);
            RejectOpen(sessions, Plain, First, Owner);
            closing = sessions.CloseAsync(a.Id, Owner);
            await cancelled.Task.WaitAsync(token);
            Assert(!closing.IsCompleted, "Close waits until the last cancelled call finishes.");
            await RejectAsync(() => ReadAsync(a));
            await ReadAsync(shared);
        }
        finally
        {
            release.SetResult();
        }
        await CancelledAsync(pending);
        await closing.WaitAsync(token);
        await ReadAsync(sessions.Open(Repo, Second, Owner));

        Task ReadAsync(SessionHandle handle)
        {
            return sessions.ReadFileAsync(handle, Owner, "README.md", 1, null, token);
        }
    }

    private static async Task CheckShutdownAsync(WorkspaceCatalog catalog, CancellationToken token)
    {
        await using var sessions = new WorkspaceSessions(catalog, 2, TimeSpan.FromMinutes(1));
        var a = sessions.Open(Repo, First, Owner);
        var b = sessions.Open(Plain, First, Owner);
        var first = HoldAsync(a);
        var second = HoldAsync(a);
        var third = HoldAsync(b);
        var closing = sessions.CloseAsync(a.Id, Owner);
        await sessions.DisposeAsync().AsTask().WaitAsync(token);
        await closing.WaitAsync(token);
        await CancelledAsync(first);
        await CancelledAsync(second);
        await CancelledAsync(third);

        Task HoldAsync(SessionHandle handle)
        {
            return sessions.RunAsync(handle, Owner, async (workspace, call) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call);
                return workspace.Root;
            }, token);
        }
    }

    private static async Task CheckRootReplacementAsync(WorkspaceCatalog catalog, string plain, CancellationToken token)
    {
        await using var sessions = new WorkspaceSessions(catalog, 1, TimeSpan.FromMinutes(1));
        var handle = sessions.Open(Plain, First, Owner);
        Directory.Move(plain, plain + "-original");
        Directory.CreateDirectory(plain);
        await File.WriteAllTextAsync(Path.Combine(plain, "README.md"), "replacement", token);
        await RejectAsync(() => sessions.ReadFileAsync(handle, Owner, "README.md", 1, null, token));
        await sessions.CloseAsync(handle.Id, Owner);
        RejectOpen(sessions, Plain, First, Owner);
    }

    private static void RejectOpen(WorkspaceSessions sessions, ProjectId project, WorkspaceId workspace, SessionCaller caller)
    {
        try
        {
            sessions.Open(project, workspace, caller);
            throw new InvalidOperationException("Expected session open to be rejected.");
        }
        catch (WorkspaceException) { }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("Expected the workspace operation to be rejected.");
        }
        catch (WorkspaceException) { }
    }

    private static async Task CancelledAsync(Task operation)
    {
        try
        {
            await operation;
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<string> GitAsync(string root, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(name);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "absent.gitconfig");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Git.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        Assert(process.ExitCode == 0, $"Git fixture failed: {await errors}");
        return (await output).TrimEnd();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            return _ticks;
        }
        internal void Advance(TimeSpan interval)
        {
            _ticks += interval.Ticks;
        }
    }
}
