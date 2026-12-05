using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

/// <summary>A project's environment carried out on real git repositories: switching, going back, refusing changes.</summary>
public sealed class EnvironmentRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "foreman-daemon-tests", Guid.NewGuid().ToString("N"));
    private readonly DevProcesses _processes = new(NullLogger<DevProcesses>.Instance);
    private readonly SessionFolders _folders;
    private readonly EnvironmentRunner _runner;
    private readonly Guid _project = Guid.NewGuid();
    private readonly string _work;

    public EnvironmentRunnerTests()
    {
        _work = Path.Combine(_root, "work");
        _folders = new SessionFolders(new DaemonOptions { WorkDirectory = _work }, NullLogger<SessionFolders>.Instance);
        _runner = new EnvironmentRunner(_folders, _processes, NullLogger<EnvironmentRunner>.Instance) { HealthWindow = TimeSpan.FromSeconds(3) };
    }

    public void Dispose()
    {
        _processes.Dispose();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A process may still hold it for a moment.
        }
    }

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Trim();
    }

    private static Task Commit(string origin, string message) =>
        Git(origin, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", message);

    /// <summary>
    /// An origin with main (one commit) and a branch "broken" whose app fails:
    /// it has a file fail.txt the process looks for.
    /// </summary>
    private async Task<string> Origin()
    {
        var origin = Path.Combine(_root, "origin", "app");
        Directory.CreateDirectory(origin);
        await Git(origin, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(origin, "README.md"), "main");
        await Git(origin, "add", ".");
        await Commit(origin, "first");
        await Git(origin, "checkout", "-q", "-b", "broken");
        await File.WriteAllTextAsync(Path.Combine(origin, "fail.txt"), "x");
        await Git(origin, "add", ".");
        await Commit(origin, "breaks the app");
        await Git(origin, "checkout", "-q", "main");
        return origin;
    }

    /// <summary>Prints an address and keeps running; ends with exit code 3 when fail.txt is there.</summary>
    private static string App => OperatingSystem.IsWindows()
        ? "if exist fail.txt (exit 3) else (echo Local: http://localhost:5301/ && ping -n 60 127.0.0.1 >nul)"
        : "if [ -f fail.txt ]; then exit 3; else echo 'Local: http://localhost:5301/' && sleep 60; fi";

    private EnvironmentSpec Spec(int generation, string origin, string? @ref, Guid repository) => new(
        _project, "Demo", generation,
        [new EnvironmentRepository(repository, "app", origin, @ref)],
        [new EnvironmentProcessSpec("app", App, "app")]);

    private async Task<EnvironmentReport> Carry(EnvironmentSpec spec)
    {
        _runner.Sync([spec], CancellationToken.None);
        var report = await _runner.WaitFor(_project, spec.Generation, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.NotNull(report);
        Assert.NotEqual(EnvironmentState.Applying, report.State);
        return report;
    }

    private string Folder => Path.Combine(_work, "demo", SessionFolders.ProjectFolderName, "app");

    [Fact]
    public async Task It_runs_the_default_branch_and_switches_to_a_commit_restarting_its_processes()
    {
        var origin = await Origin();
        var repository = Guid.NewGuid();
        var main = await Git(origin, "rev-parse", "main");

        var first = await Carry(Spec(1, origin, null, repository));
        Assert.Equal(EnvironmentState.Running, first.State);
        Assert.Equal(main, Assert.Single(first.Repositories).Commit);
        var process = Assert.Single(_processes.OfEnvironment(_project));
        Assert.Equal(DevProcessStatus.Running, process.Status);
        Assert.Contains(5301, process.Ports);
        Assert.Null(process.SessionId);

        // A new commit on main: the same ref again runs the latest.
        await File.WriteAllTextAsync(Path.Combine(origin, "README.md"), "second");
        await Git(origin, "add", ".");
        await Commit(origin, "second");
        var second = await Carry(Spec(2, origin, "main", repository));
        Assert.Equal(EnvironmentState.Running, second.State);
        Assert.Equal(await Git(origin, "rev-parse", "main"), Assert.Single(second.Repositories).Commit);
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(Folder, "README.md")));

        // A commit by its id.
        var third = await Carry(Spec(3, origin, main, repository));
        Assert.Equal(main, Assert.Single(third.Repositories).Commit);
        Assert.Equal(main, await Git(Folder, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task A_switch_whose_process_fails_goes_back_to_what_ran_before()
    {
        var origin = await Origin();
        var repository = Guid.NewGuid();
        var main = await Git(origin, "rev-parse", "main");
        Assert.Equal(EnvironmentState.Running, (await Carry(Spec(1, origin, "main", repository))).State);

        var failed = await Carry(Spec(2, origin, "broken", repository));
        Assert.Equal(EnvironmentState.Failed, failed.State);
        Assert.Equal(2, failed.Generation);
        Assert.Contains("app", failed.Error);
        Assert.Contains("exit code 3", failed.Error);
        // Back on main, with the app running again.
        var back = Assert.Single(failed.Repositories);
        Assert.Equal((main, "main"), (back.Commit, back.Ref));
        Assert.Equal(main, await Git(Folder, "rev-parse", "HEAD"));
        var process = Assert.Single(_processes.OfEnvironment(_project));
        for (var i = 0; i < 100 && process.Ports.Count == 0; i++) await Task.Delay(50);
        Assert.Equal(DevProcessStatus.Running, process.Status);

        // It does not try the same generation again.
        _runner.Sync([Spec(2, origin, "broken", repository)], CancellationToken.None);
        Assert.False(_runner.Busy);
    }

    [Fact]
    public async Task A_folder_with_changes_nobody_committed_is_not_switched()
    {
        var origin = await Origin();
        var repository = Guid.NewGuid();
        await Carry(Spec(1, origin, null, repository));
        await File.WriteAllTextAsync(Path.Combine(Folder, "README.md"), "changed here");

        var report = await Carry(Spec(2, origin, "broken", repository));
        Assert.Equal(EnvironmentState.Failed, report.State);
        Assert.Contains("changes nobody committed", report.Error);
        Assert.Equal("changed here", await File.ReadAllTextAsync(Path.Combine(Folder, "README.md")));
    }

    [Fact]
    public async Task An_environment_no_longer_sent_stops_its_processes()
    {
        var origin = await Origin();
        await Carry(Spec(1, origin, null, Guid.NewGuid()));
        Assert.Single(_processes.OfEnvironment(_project));

        _runner.Sync([], CancellationToken.None);
        for (var i = 0; i < 100 && _processes.OfEnvironment(_project).Count > 0; i++) await Task.Delay(50);
        Assert.Empty(_processes.OfEnvironment(_project));
        Assert.Null(_runner.Of(_project));

        // A Foreman without environments sends none at all: nothing changes.
        await Carry(Spec(2, origin, null, Guid.NewGuid()));
        _runner.Sync(null, CancellationToken.None);
        Assert.Single(_processes.OfEnvironment(_project));
    }

    [Fact]
    public async Task A_branch_runs_whichever_of_the_workers_and_the_remotes_is_ahead()
    {
        var origin = await Origin();
        var clone = Path.Combine(_root, "clone");
        await Git(_root, "clone", "-q", "--no-checkout", "--", origin, clone);
        var first = await Git(origin, "rev-parse", "main");

        // The clone's own main stays where it was cloned; the remote's moves on.
        await File.WriteAllTextAsync(Path.Combine(origin, "README.md"), "later");
        await Git(origin, "add", ".");
        await Commit(origin, "later");
        await Git(clone, "fetch", "-q", "origin");
        Assert.Equal(await Git(origin, "rev-parse", "main"), await SessionFolders.Resolve(clone, "main", CancellationToken.None));

        // A session's branch, only on this worker, ahead of nothing on the remote.
        await Git(clone, "branch", "foreman/abcd1234", first);
        Assert.Equal(first, await SessionFolders.Resolve(clone, "foreman/abcd1234", CancellationToken.None));
        Assert.Null(await SessionFolders.Resolve(clone, "nothing-like-it", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionFolders.Resolve(clone, "--upload-pack=x", CancellationToken.None));
    }
}
