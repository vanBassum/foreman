using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

/// <summary>The VS Code workspace beside a checkout: exactly its repositories, outside them.</summary>
public sealed class VsCodeWorkspaceTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "foreman-daemon-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }

    /// <summary>A checkout folder with these repositories (a ".git" file, as a worktree has) and a folder that is none.</summary>
    private string Checkout(string project, string name, params string[] repositories)
    {
        var folder = Path.Combine(_work, project, name);
        foreach (var repository in repositories)
        {
            Directory.CreateDirectory(Path.Combine(folder, repository));
            File.WriteAllText(Path.Combine(folder, repository, ".git"), "gitdir: elsewhere");
        }
        Directory.CreateDirectory(Path.Combine(folder, ".attachments"));
        return folder;
    }

    private static List<string> Folders(string file) =>
        JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("folders").EnumerateArray()
            .Select(f => f.GetProperty("path").GetString()!).ToList();

    [Fact]
    public void Lists_each_repository_of_the_checkout_by_its_full_path_beside_the_folder()
    {
        var folder = Checkout("my-project", "ab12cd34", "web", "api");

        VsCodeWorkspace.Write(folder, NullLogger.Instance);

        var file = Path.Combine(_work, "my-project", "ab12cd34.code-workspace");
        Assert.Equal(file, VsCodeWorkspace.FileFor(folder));
        Assert.Equal([Path.Combine(folder, "api"), Path.Combine(folder, "web")], Folders(file));
        Assert.False(File.Exists(Path.Combine(folder, "ab12cd34.code-workspace")));
    }

    [Fact]
    public void Leaves_a_workspace_that_is_right_alone_and_follows_a_repository_added_later()
    {
        var folder = Checkout("p", "main", "api");
        VsCodeWorkspace.Write(folder, NullLogger.Instance);
        var file = VsCodeWorkspace.FileFor(folder);
        var written = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(file, written);

        VsCodeWorkspace.Write(folder, NullLogger.Instance);
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));

        Checkout("p", "main", "web");
        VsCodeWorkspace.Write(folder, NullLogger.Instance);
        Assert.Equal([Path.Combine(folder, "api"), Path.Combine(folder, "web")], Folders(file));
    }

    [Fact]
    public void Writes_every_checkout_of_the_work_directory_but_not_the_clones()
    {
        var options = new DaemonOptions { WorkDirectory = _work };
        var session = Checkout("p", "ab12cd34", "api");
        var environment = Checkout("p", "main", "api");
        Checkout(".foreman", "repos", "0123");
        Directory.CreateDirectory(Path.Combine(_work, "p", "empty"));

        VsCodeWorkspace.WriteAll(options, NullLogger.Instance);

        Assert.True(File.Exists(VsCodeWorkspace.FileFor(session)));
        Assert.True(File.Exists(VsCodeWorkspace.FileFor(environment)));
        Assert.False(File.Exists(Path.Combine(_work, "p", "empty.code-workspace")));
        Assert.False(File.Exists(Path.Combine(_work, ".foreman", "repos.code-workspace")));
    }
}
