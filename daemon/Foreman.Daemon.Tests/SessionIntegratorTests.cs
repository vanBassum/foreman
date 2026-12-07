using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

/// <summary>A session's work integrated into a target branch, on real git repositories: two per project, with conflicts.</summary>
public sealed class SessionIntegratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "foreman-daemon-tests", Guid.NewGuid().ToString("N"));
    private readonly DaemonOptions _options;
    private readonly SessionFolders _folders;
    private readonly SessionIntegrator _integrator;
    private readonly Guid _session = Guid.NewGuid();

    public SessionIntegratorTests()
    {
        _options = new DaemonOptions { WorkDirectory = Path.Combine(_root, "work") };
        _folders = new SessionFolders(_options, NullLogger<SessionFolders>.Instance);
        _integrator = new SessionIntegrator(_folders, _options, new ForemanClient(new HttpClient()), NullLogger<SessionIntegrator>.Instance);
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A git process may still hold it for a moment.
        }
    }

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Trim();
    }

    private static async Task CommitFile(string folder, string file, string content, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, file), content);
        await Git(folder, "add", ".");
        await Git(folder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", message);
    }

    /// <summary>A bare origin with main: one commit with shared.txt.</summary>
    private async Task<Repository> Origin(string name)
    {
        var seed = Path.Combine(_root, "seed", name);
        Directory.CreateDirectory(seed);
        await Git(seed, "init", "-q", "-b", "main");
        await CommitFile(seed, "shared.txt", "original\n", "first");
        var origin = Path.Combine(_root, "origin", name + ".git");
        await Git(_root, "clone", "-q", "--bare", seed, origin);
        return new Repository(Guid.NewGuid(), name, origin);
    }

    /// <summary>Someone else pushes a commit onto the origin's main.</summary>
    private async Task PushElsewhere(Repository repository, string file, string content)
    {
        var other = Path.Combine(_root, "other", Guid.NewGuid().ToString("N"));
        await Git(_root, "clone", "-q", repository.Url, other);
        await CommitFile(other, file, content, "elsewhere");
        await Git(other, "push", "-q", "origin", "main");
    }

    private static Task<string> Head(Repository repository, string branch = "main") =>
        Git(repository.Url, "rev-parse", $"refs/heads/{branch}");

    private async Task<string> Session(params Repository[] repositories) =>
        (await _folders.Prepare(new Job(_session, "Demo", repositories, null, null, []), CancellationToken.None)).Path;

    private IntegrationJob Job(string folder, string target, params Repository[] repositories) =>
        new(Guid.NewGuid(), _session, folder, SessionFolders.BranchFor(_session), target, "Merge the session", repositories);

    private Task<IReadOnlyList<IntegrationRepositoryReport>> Integrate(IntegrationJob job) =>
        _integrator.Integrate(job, CancellationToken.None);

    [Fact]
    public async Task Merges_every_repository_and_pushes_onto_the_target()
    {
        var app = await Origin("app");
        var lib = await Origin("lib");
        var folder = await Session(app, lib);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");
        await CommitFile(Path.Combine(folder, "lib"), "feature.txt", "lib work\n", "lib work");
        var sessionHead = await Git(Path.Combine(folder, "app"), "rev-parse", "HEAD");

        var reports = await Integrate(Job(folder, "main", app, lib));

        Assert.All(reports, r => Assert.Equal(IntegrationRepositoryState.Merged, r.State));
        foreach (var (repository, report) in new[] { app, lib }.Zip(reports))
        {
            Assert.Equal(await Head(repository), report.TargetCommit);
            var parents = (await Git(repository.Url, "rev-list", "--parents", "-n", "1", "main")).Split(' ');
            Assert.Equal(3, parents.Length);
            Assert.Equal("Merge the session", await Git(repository.Url, "log", "-1", "--format=%s", "main"));
        }
        // The session's own branch and folder stay as they were.
        Assert.Equal(sessionHead, await Git(Path.Combine(folder, "app"), "rev-parse", "HEAD"));
        Assert.Empty(await Git(Path.Combine(folder, "app"), "status", "--porcelain"));
        Assert.False(Directory.Exists(Path.Combine(_options.StateDirectory, "integrations")) &&
            Directory.EnumerateFiles(Path.Combine(_options.StateDirectory, "integrations"), "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task A_conflict_in_one_repository_pushes_nothing_anywhere()
    {
        var app = await Origin("app");
        var lib = await Origin("lib");
        var folder = await Session(app, lib);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");
        await CommitFile(Path.Combine(folder, "lib"), "shared.txt", "the session's\n", "lib work");
        var sessionLib = await Git(Path.Combine(folder, "lib"), "rev-parse", "HEAD");
        await PushElsewhere(lib, "shared.txt", "someone else's\n");
        var appMain = await Head(app);
        var libMain = await Head(lib);

        var reports = await Integrate(Job(folder, "main", app, lib));

        Assert.Equal(IntegrationRepositoryState.HeldBack, reports[0].State);
        Assert.Equal(IntegrationRepositoryState.Conflict, reports[1].State);
        Assert.Equal(["shared.txt"], reports[1].Files);
        Assert.Equal(sessionLib, reports[1].SessionCommit);
        Assert.Equal(libMain, reports[1].TargetCommit);
        Assert.Equal(appMain, await Head(app));
        Assert.Equal(libMain, await Head(lib));
        // Nothing of the session is lost or changed: its commit and its file are as it left them.
        Assert.Equal(sessionLib, await Git(Path.Combine(folder, "lib"), "rev-parse", "HEAD"));
        Assert.Equal("the session's\n", (await File.ReadAllTextAsync(Path.Combine(folder, "lib", "shared.txt"))).Replace("\r\n", "\n"));
        Assert.Empty(await Git(Path.Combine(folder, "lib"), "status", "--porcelain"));
    }

    [Fact]
    public async Task Once_the_session_merged_the_target_itself_the_conflict_is_gone()
    {
        var lib = await Origin("lib");
        var folder = await Session(lib);
        var sessionLib = Path.Combine(folder, "lib");
        await CommitFile(sessionLib, "shared.txt", "the session's\n", "lib work");
        await PushElsewhere(lib, "shared.txt", "someone else's\n");
        Assert.Equal(IntegrationRepositoryState.Conflict, (await Integrate(Job(folder, "main", lib)))[0].State);

        // What the agent is asked to do: merge the target into its own branch, resolve, commit.
        await Git(sessionLib, "fetch", "-q", "origin");
        await Processes.Run("git", ["merge", "origin/main"], sessionLib, CancellationToken.None);
        await CommitFile(sessionLib, "shared.txt", "both\n", "resolved");

        var reports = await Integrate(Job(folder, "main", lib));

        Assert.Equal(IntegrationRepositoryState.Merged, reports[0].State);
        Assert.Equal("both\n", (await Git(lib.Url, "show", "main:shared.txt")) + "\n");
    }

    [Fact]
    public async Task Changes_nobody_committed_hold_every_repository_back()
    {
        var app = await Origin("app");
        var lib = await Origin("lib");
        var folder = await Session(app, lib);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");
        await File.WriteAllTextAsync(Path.Combine(folder, "lib", "draft.txt"), "not committed");
        var appMain = await Head(app);

        var reports = await Integrate(Job(folder, "main", app, lib));

        Assert.Equal(IntegrationRepositoryState.HeldBack, reports[0].State);
        Assert.Equal(IntegrationRepositoryState.Uncommitted, reports[1].State);
        Assert.Equal(["draft.txt"], reports[1].Files);
        Assert.Equal(appMain, await Head(app));
        Assert.True(File.Exists(Path.Combine(folder, "lib", "draft.txt")));
    }

    [Fact]
    public async Task Asking_again_after_a_merge_has_nothing_left_to_merge()
    {
        var app = await Origin("app");
        var lib = await Origin("lib");
        var folder = await Session(app, lib);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");

        var first = await Integrate(Job(folder, "main", app, lib));
        var appMain = await Head(app);
        var second = await Integrate(Job(folder, "main", app, lib));

        Assert.Equal([IntegrationRepositoryState.Merged, IntegrationRepositoryState.UpToDate], first.Select(r => r.State));
        Assert.All(second, r => Assert.Equal(IntegrationRepositoryState.UpToDate, r.State));
        Assert.Equal(appMain, await Head(app));
    }

    [Fact]
    public async Task A_push_origin_refuses_is_rejected_and_overwrites_nothing()
    {
        var app = await Origin("app");
        var folder = await Session(app);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");
        var appMain = await Head(app);
        // Origin refuses every push to it, as one that protects its main would.
        await File.WriteAllTextAsync(Path.Combine(app.Url, "hooks", "pre-receive"), "#!/bin/sh\necho protected >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(app.Url, "hooks", "pre-receive"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var reports = await Integrate(Job(folder, "main", app));

        Assert.Equal(IntegrationRepositoryState.Rejected, reports[0].State);
        Assert.Contains("protected", reports[0].Error);
        Assert.Equal(appMain, await Head(app));
    }

    [Fact]
    public async Task A_target_origin_does_not_have_fails()
    {
        var app = await Origin("app");
        var folder = await Session(app);
        await CommitFile(Path.Combine(folder, "app"), "feature.txt", "app work\n", "app work");

        var reports = await Integrate(Job(folder, "release", app));

        Assert.Equal(IntegrationRepositoryState.Failed, reports[0].State);
        Assert.Contains("release", reports[0].Error);
        Assert.Equal("main", await Git(app.Url, "branch", "--list", "--format=%(refname:short)"));
    }

    [Fact]
    public async Task A_session_with_no_work_of_its_own_is_up_to_date()
    {
        var app = await Origin("app");
        var folder = await Session(app);

        var reports = await Integrate(Job(folder, "main", app));

        Assert.Equal(IntegrationRepositoryState.UpToDate, reports[0].State);
    }
}
