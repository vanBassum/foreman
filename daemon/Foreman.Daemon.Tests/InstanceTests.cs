using Microsoft.Extensions.Configuration;

namespace Foreman.Daemon.Tests;

/// <summary>Two workers on one machine: what each keeps apart, and what stops them from sharing a folder.</summary>
public sealed class InstanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"foreman-instances-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static DaemonOptions Completed(string? instance, string? inheritedClaudeFolder = null, Action<DaemonOptions>? given = null)
    {
        var options = new DaemonOptions { ApiUrl = "https://foreman.example.nl/", Instance = instance };
        given?.Invoke(options);
        options.Complete(inheritedClaudeFolder);
        return options;
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void The_one_worker_of_a_machine_keeps_what_it_always_had()
    {
        var options = Completed(instance: "");

        Assert.Null(options.Instance);
        Assert.Equal(Path.Combine(Home, "foreman-work"), options.WorkDirectory);
        Assert.Null(options.Name);
        Assert.Null(options.Claude.ConfigDirectory);
        Assert.Equal(WorkerSettings.DefaultPath, WorkerSettings.PathFor(null));
        Assert.Equal("https://foreman.example.nl", options.ApiUrl);
    }

    [Fact]
    public void The_one_worker_follows_a_claude_folder_it_was_started_with()
    {
        var folder = Path.Combine(_root, "claude");

        Assert.Equal(folder, Completed(instance: null, inheritedClaudeFolder: folder).Claude.ConfigDirectory);
    }

    [Fact]
    public void Two_instances_get_their_own_settings_folder_name_and_claude_sign_in()
    {
        var work = Completed("work");
        var home = Completed("home");

        Assert.Equal(Path.Combine(Home, "foreman-work-work"), work.WorkDirectory);
        Assert.Equal(Path.Combine(Home, "foreman-work-home"), home.WorkDirectory);
        Assert.Equal($"{Environment.MachineName}-work", work.Name);
        Assert.Equal(Path.Combine(WorkerSettings.Folder("work"), "claude"), work.Claude.ConfigDirectory);
        Assert.NotEqual(work.Claude.ConfigDirectory, home.Claude.ConfigDirectory);
        Assert.NotEqual(WorkerSettings.PathFor("work"), WorkerSettings.PathFor("home"));
        Assert.NotEqual(WorkerSettings.PathFor(null), WorkerSettings.PathFor("work"));
    }

    [Fact]
    public void What_is_given_wins_over_an_instances_defaults()
    {
        var claude = Path.Combine(_root, "claude-given");
        var options = Completed("work", inheritedClaudeFolder: Path.Combine(_root, "inherited"), given: o =>
        {
            o.WorkDirectory = Path.Combine(_root, "work");
            o.Name = "laptop";
            o.Claude.ConfigDirectory = claude;
        });

        Assert.Equal(Path.Combine(_root, "work"), options.WorkDirectory);
        Assert.Equal("laptop", options.Name);
        Assert.Equal(claude, options.Claude.ConfigDirectory);
    }

    [Fact]
    public void An_instance_started_with_a_claude_folder_keeps_it() =>
        Assert.Equal(Path.Combine(_root, "inherited"), Completed("work", inheritedClaudeFolder: Path.Combine(_root, "inherited")).Claude.ConfigDirectory);

    [Theory]
    [InlineData("work", true)]
    [InlineData("Home_2", true)]
    [InlineData("a-b", true)]
    [InlineData("-work", false)]
    [InlineData("../work", false)]
    [InlineData("work home", false)]
    [InlineData("a234567890123456789012345678901234", false)]
    public void An_instance_name_is_safe_in_a_folder_name(string name, bool valid) =>
        Assert.Equal(valid, WorkerSettings.IsValidInstance(name));

    [Fact]
    public void Two_instances_remember_their_own_settings()
    {
        var workPath = Path.Combine(_root, "instances", "work", "worker.json");
        var homePath = Path.Combine(_root, "instances", "home", "worker.json");

        WorkerSettings.Apply(Config(("Foreman:ApiUrl", "https://work.example.nl"), ("Foreman:WorkDirectory", "D:/work")), workPath);
        WorkerSettings.Apply(Config(("Foreman:ApiUrl", "https://home.example.nl"), ("Foreman:WorkDirectory", "D:/home")), homePath);

        Assert.Equal("https://work.example.nl", WorkerSettings.Load(workPath).ApiUrl);
        Assert.Equal("D:/home", WorkerSettings.Load(homePath).WorkDirectory);
    }

    [Fact]
    public void A_second_worker_in_the_same_folder_is_refused_until_the_first_ends()
    {
        var state = Path.Combine(_root, "work", ".foreman");

        using (var first = WorkDirectoryLock.TryAcquire(state))
        {
            Assert.NotNull(first);
            Assert.Null(WorkDirectoryLock.TryAcquire(state));
        }
        using var next = WorkDirectoryLock.TryAcquire(state);
        Assert.NotNull(next);
    }

    [Fact]
    public void Workers_in_their_own_folders_run_side_by_side()
    {
        using var work = WorkDirectoryLock.TryAcquire(Path.Combine(_root, "work", ".foreman"));
        using var home = WorkDirectoryLock.TryAcquire(Path.Combine(_root, "home", ".foreman"));

        Assert.NotNull(work);
        Assert.NotNull(home);
    }

    [Fact]
    public void One_worker_at_a_time_swaps_a_shared_file()
    {
        Directory.CreateDirectory(_root);
        var exe = Path.Combine(_root, "foreman-worker.exe");

        using (var first = Updater.TryLockUpdate(exe))
        {
            Assert.NotNull(first);
            Assert.Null(Updater.TryLockUpdate(exe));
        }
        using var next = Updater.TryLockUpdate(exe);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task A_file_another_worker_put_in_place_is_recognised_by_its_hash()
    {
        Directory.CreateDirectory(_root);
        var exe = Path.Combine(_root, "foreman-worker.exe");
        await File.WriteAllTextAsync(exe, "new version");
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("new version"u8));

        Assert.True(await Updater.HasHash(exe, sha256.ToUpperInvariant(), CancellationToken.None));
        Assert.False(await Updater.HasHash(exe, new string('0', 64), CancellationToken.None));
    }

    private static ConfigurationManager Config(params (string Key, string Value)[] values)
    {
        var config = new ConfigurationManager();
        foreach (var (key, value) in values) config[key] = value;
        return config;
    }
}
