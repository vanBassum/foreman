using System.Text.Json;

namespace Foreman.Daemon.Tests;

/// <summary>A personal checkout on the person's own computer, on real git repositories: cloned once, then left as it is.</summary>
public sealed class LocalCheckoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "foreman-daemon-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _project = Guid.NewGuid();

    private string Workspace => Path.Combine(_root, "Workspace");
    private string ProjectFolder => Path.Combine(Workspace, "demo");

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

    /* ------------------------------- helpers ------------------------------ */

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Trim();
    }

    private static async Task CommitFile(string folder, string file, string content)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, file), content);
        await Git(folder, "add", ".");
        await Git(folder, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", file);
    }

    /// <summary>A bare origin with main and one commit.</summary>
    private async Task<LocalRepository> Origin(string name)
    {
        var seed = Path.Combine(_root, "seed", name);
        Directory.CreateDirectory(seed);
        await Git(seed, "init", "-q", "-b", "main");
        await CommitFile(seed, "readme.txt", "hello\n");
        var origin = Path.Combine(_root, "origin", name + ".git");
        await Git(_root, "clone", "-q", "--bare", seed, origin);
        return new LocalRepository(name, origin);
    }

    private LocalRequest Request(params LocalRepository[] repositories) => new(_project, "Demo", "demo", null, repositories);

    private static LocalCheckout Checkout(params string[] workerFolders) => new(workerFolders);

    private async Task<(LocalPlan Plan, LocalOutcome? Outcome)> Open(LocalRequest request, LocalCheckout? checkout = null)
    {
        checkout ??= Checkout();
        var plan = await checkout.Plan(request, Workspace, CancellationToken.None);
        return (plan, plan.CanGo ? await checkout.Run(plan, CancellationToken.None) : null);
    }

    private static List<string> Folders(string file) =>
        JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("folders").EnumerateArray()
            .Select(f => f.GetProperty("path").GetString()!).ToList();

    private static string Link(object payload) =>
        "foreman-local://open?d=" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /* --------------------------------- clone --------------------------------- */

    [Fact]
    public async Task Clones_every_repository_into_the_project_folder_with_a_workspace_of_relative_paths()
    {
        var api = await Origin("api");
        var web = await Origin("web");

        var (plan, outcome) = await Open(Request(web, api));

        Assert.True(plan.Changes);
        Assert.Equal([LocalRepositoryState.Clone, LocalRepositoryState.Clone], plan.Repositories.Select(r => r.State));
        Assert.Equal(["web", "api"], outcome!.Cloned);
        Assert.Empty(outcome.Failed);
        Assert.Equal("main", await Git(Path.Combine(ProjectFolder, "api"), "branch", "--show-current"));
        Assert.Equal(Path.Combine(ProjectFolder, "demo.code-workspace"), outcome.WorkspaceFile);
        Assert.Equal(["web", "api"], Folders(outcome.WorkspaceFile!));
        Assert.Contains(_project.ToString(), File.ReadAllText(Path.Combine(ProjectFolder, LocalCheckout.MarkerFile)));
    }

    [Fact]
    public async Task Leaves_an_existing_clone_as_it_is_no_switch_no_pull_no_reset()
    {
        var api = await Origin("api");
        await Open(Request(api));
        var clone = Path.Combine(ProjectFolder, "api");
        await Git(clone, "switch", "-q", "-c", "mine");
        await File.WriteAllTextAsync(Path.Combine(clone, "readme.txt"), "my edit\n");
        var head = await Git(clone, "rev-parse", "HEAD");
        // Someone pushes to the origin meanwhile.
        var other = Path.Combine(_root, "other");
        await Git(_root, "clone", "-q", api.Url, other);
        await CommitFile(other, "new.txt", "x");
        await Git(other, "push", "-q", "origin", "main");
        var workspace = Path.Combine(ProjectFolder, "demo.code-workspace");
        var written = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(workspace, written);

        var (plan, outcome) = await Open(Request(api));

        var reuse = Assert.Single(plan.Repositories);
        Assert.Equal((LocalRepositoryState.Reuse, "on mine, 1 uncommitted change"), (reuse.State, reuse.Note));
        Assert.False(plan.Changes);
        Assert.Empty(outcome!.Cloned);
        Assert.Equal("mine", await Git(clone, "branch", "--show-current"));
        Assert.Equal(head, await Git(clone, "rev-parse", "HEAD"));
        Assert.Equal("my edit\n", await File.ReadAllTextAsync(Path.Combine(clone, "readme.txt")));
        Assert.Equal(written, File.GetLastWriteTimeUtc(workspace));
    }

    [Fact]
    public async Task Takes_a_clone_made_by_another_address_of_the_same_repository()
    {
        var api = await Origin("api");
        await Open(Request(api));
        await Git(Path.Combine(ProjectFolder, "api"), "remote", "set-url", "origin", "git@github.com:Me/Api.git");

        var (plan, _) = await Open(Request(api with { Url = "https://github.com/me/api" }));

        Assert.Equal(LocalRepositoryState.Reuse, Assert.Single(plan.Repositories).State);
    }

    [Fact]
    public async Task Adds_a_repository_added_to_the_project_later_and_keeps_the_rest_of_the_workspace()
    {
        var api = await Origin("api");
        await Open(Request(api));
        var workspace = Path.Combine(ProjectFolder, "demo.code-workspace");
        await File.WriteAllTextAsync(workspace, """{ "folders": [ { "path": "./api" }, { "path": "../notes" } ], "settings": { "editor.tabSize": 2 } }""");
        var web = await Origin("web");

        var (plan, outcome) = await Open(Request(api, web));

        Assert.Equal([LocalRepositoryState.Reuse, LocalRepositoryState.Clone], plan.Repositories.Select(r => r.State));
        Assert.Equal(WorkspaceChange.AddFolders, plan.Workspace);
        Assert.Equal(["./api", "../notes", "web"], Folders(workspace));
        Assert.Equal(2, JsonDocument.Parse(File.ReadAllText(workspace)).RootElement.GetProperty("settings").GetProperty("editor.tabSize").GetInt32());
        Assert.Equal(["web"], outcome!.Cloned);
    }

    [Fact]
    public async Task Leaves_a_workspace_with_comments_alone_and_says_what_to_add()
    {
        var api = await Origin("api");
        Directory.CreateDirectory(ProjectFolder);
        var workspace = Path.Combine(ProjectFolder, "demo.code-workspace");
        const string mine = "{\n  // mine\n  \"folders\": []\n}\n";
        await File.WriteAllTextAsync(workspace, mine);

        var (plan, _) = await Open(Request(api));

        Assert.Equal(WorkspaceChange.CannotUpdate, plan.Workspace);
        Assert.Contains(plan.Warnings, w => w.Contains("comments") && w.Contains("api"));
        Assert.Equal(mine, await File.ReadAllTextAsync(workspace));
    }

    [Fact]
    public async Task Leaves_out_a_repository_that_is_a_path_on_the_worker()
    {
        var api = await Origin("api");

        var (plan, outcome) = await Open(Request(api, new LocalRepository("tools", @"D:\worker\repos\tools-that-are-not-here")));

        Assert.Equal(LocalRepositoryState.Skip, plan.Repositories[1].State);
        Assert.Contains(plan.Warnings, w => w.StartsWith("tools is left out"));
        Assert.Equal(["api"], Folders(outcome!.WorkspaceFile!));
    }

    /* ------------------------------- collisions ------------------------------ */

    [Fact]
    public async Task Refuses_a_folder_with_files_that_is_no_repository_and_changes_nothing()
    {
        var api = await Origin("api");
        var web = await Origin("web");
        Directory.CreateDirectory(Path.Combine(ProjectFolder, "web"));
        await File.WriteAllTextAsync(Path.Combine(ProjectFolder, "web", "notes.txt"), "mine");

        var (plan, outcome) = await Open(Request(api, web));

        Assert.Null(outcome);
        Assert.Contains(plan.Problems, p => p.StartsWith("web:") && p.Contains("no git repository"));
        Assert.False(Directory.Exists(Path.Combine(ProjectFolder, "api")));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(Path.Combine(ProjectFolder, "web")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Refuses_a_clone_of_another_repository()
    {
        var api = await Origin("api");
        var other = await Origin("other");
        Directory.CreateDirectory(ProjectFolder);
        await Git(ProjectFolder, "clone", "-q", other.Url, "api");

        var (plan, _) = await Open(Request(api));

        Assert.Contains(plan.Problems, p => p.StartsWith("api:") && p.Contains("is a clone of"));
    }

    [Fact]
    public async Task Refuses_a_worktree_and_a_project_folder_of_another_project()
    {
        var api = await Origin("api");
        Directory.CreateDirectory(Path.Combine(ProjectFolder, "api"));
        await File.WriteAllTextAsync(Path.Combine(ProjectFolder, "api", ".git"), "gitdir: C:/Users/x/foreman-work/.foreman/repos/1/worktrees/api");
        await File.WriteAllTextAsync(Path.Combine(ProjectFolder, LocalCheckout.MarkerFile), $$"""{ "projectId": "{{Guid.NewGuid()}}" }""");

        var (plan, _) = await Open(Request(api));

        Assert.Contains(plan.Problems, p => p.Contains("checkout of another Foreman project"));
        Assert.Contains(plan.Problems, p => p.Contains("worktree of a Foreman worker's repository"));
    }

    [Fact]
    public async Task Refuses_a_root_inside_a_repository()
    {
        var api = await Origin("api");
        Directory.CreateDirectory(Workspace);
        await Git(Workspace, "init", "-q");

        var (plan, _) = await Open(Request(api));

        Assert.Contains(plan.Problems, p => p.Contains("inside the git repository"));
        Assert.False(Directory.Exists(ProjectFolder));
    }

    /* ---------------------------- worker's folders ---------------------------- */

    [Fact]
    public async Task Never_works_in_the_work_directory_of_a_worker()
    {
        var api = await Origin("api");

        // The root is a known worker's folder; the project folder would be one (found by its lock); it would hold one.
        var (inKnown, _) = await Open(Request(api), Checkout(Workspace));
        Assert.Contains(inKnown.Problems, p => p.Contains("work directory of a Foreman worker"));

        Directory.CreateDirectory(Path.Combine(ProjectFolder, ".foreman"));
        await File.WriteAllTextAsync(Path.Combine(ProjectFolder, ".foreman", "worker.lock"), "");
        var (byLock, _) = await Open(Request(api));
        Assert.Contains(byLock.Problems, p => p.Contains("work directory of a Foreman worker"));
        Directory.Delete(Path.Combine(ProjectFolder, ".foreman"), recursive: true);

        var (holding, outcome) = await Open(Request(api), Checkout(Path.Combine(ProjectFolder, "deeper", "foreman-work")));
        Assert.Contains(holding.Problems, p => p.Contains("work directory of a Foreman worker"));
        Assert.Null(outcome);
        Assert.False(Directory.Exists(Path.Combine(ProjectFolder, "api")));
    }

    /* ---------------------------------- links --------------------------------- */

    [Fact]
    public void Reads_a_link_as_Foreman_makes_it()
    {
        var link = Link(new
        {
            v = 1,
            project = _project,
            name = "Demo",
            folder = "demo",
            branch = "foreman/ab12cd34",
            repositories = new[] { new { name = "api", url = "git@github.com:me/api.git" } },
        });

        var request = LocalRequest.Parse(link);

        Assert.Equal((_project, "Demo", "demo", "foreman/ab12cd34"), (request.ProjectId, request.ProjectName, request.Folder, request.Branch));
        Assert.Equal([new LocalRepository("api", "git@github.com:me/api.git")], request.Repositories);
    }

    [Theory]
    [InlineData("..", "a")]
    [InlineData("a/b", "a")]
    [InlineData(".git", "a")]
    [InlineData("CON", "a")]
    [InlineData("nul.txt", "a")]
    [InlineData("api", "../../x")]
    [InlineData("api", "Demo")]
    public void Refuses_names_that_are_no_safe_folder(string repository, string folder) =>
        Assert.Throws<LocalCheckoutException>(() => LocalRequest.Parse(Link(new
        {
            v = 1,
            project = _project,
            name = "Demo",
            folder,
            repositories = new[] { new { name = repository, url = "https://example.com/x.git" } },
        })));

    [Fact]
    public void Refuses_a_link_of_another_version_or_damaged()
    {
        var newer = Assert.Throws<LocalCheckoutException>(() => LocalRequest.Parse(Link(new { v = 2, project = _project })));
        Assert.Contains("newer foreman-worker", newer.Message);
        Assert.Throws<LocalCheckoutException>(() => LocalRequest.Parse("foreman-local://open?d=%%%"));
        Assert.Throws<LocalCheckoutException>(() => LocalRequest.Parse("https://evil.example/?d=x"));
        Assert.Throws<LocalCheckoutException>(() => LocalRequest.Parse(Link(new
        {
            v = 1, project = _project, name = "Demo", folder = "demo",
            repositories = new[] { new { name = "api", url = "https://x/a.git" }, new { name = "API", url = "https://x/b.git" } },
        })));
    }

    [Theory]
    [InlineData("git@github.com:me/api.git", true)]
    [InlineData("https://github.com/me/api", true)]
    [InlineData("ssh://git@host:2222/me/api.git", true)]
    [InlineData("https://me:ghp_secret@github.com/me/api.git", false)]
    [InlineData("file:///srv/git/api.git", false)]
    [InlineData(@"C:\repos\api", false)]
    [InlineData("/srv/git/api.git", false)]
    [InlineData("ext::sh -c touch% /tmp/x", false)]
    [InlineData("-uhttps://x", false)]
    [InlineData("-oProxyCommand=x:y", false)]
    [InlineData("ssh://-oProxyCommand=x/y", false)]
    [InlineData("ftp://host/api.git", false)]
    public void Clones_only_network_addresses_without_credentials(string url, bool cloneable) =>
        Assert.Equal(cloneable, GitUrl.Problem(url) is null);

    [Fact]
    public void Tells_the_same_repository_apart_from_another_whatever_the_address()
    {
        Assert.True(GitUrl.Same("git@github.com:Me/Api.git", "https://github.com/me/api/"));
        Assert.True(GitUrl.Same("ssh://git@github.com/me/api", "https://user@github.com/me/api.git"));
        Assert.False(GitUrl.Same("git@github.com:me/api.git", "git@github.com:me/web.git"));
        Assert.False(GitUrl.Same("git@github.com:me/api.git", "git@gitlab.com:me/api.git"));
        Assert.Equal("https://github.com/me/api.git", GitUrl.Redact("https://me:secret@github.com/me/api.git"));
    }

    [Theory]
    [InlineData(@"C:\Workspace", true)]
    [InlineData(@"relative\folder", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"C:\Workspace\..\Windows", false)]
    public void Takes_only_a_plain_local_root(string root, bool valid)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(valid, LocalCheckout.ValidRoot(root, out _) is not null);
    }

    [Fact]
    public void Opens_the_workspace_through_a_vscode_link_in_a_window_of_its_own()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("vscode://file/C:/Work%20Space/demo/demo.code-workspace?windowId=_blank",
            LocalCheckout.VsCodeUri(@"C:\Work Space\demo\demo.code-workspace"));
    }

    [Fact]
    public void The_link_handler_passes_the_link_alone()
    {
        Assert.Equal("\"C:\\Tools\\foreman-worker.exe\" local handle \"%1\"", LocalLinkHandler.WindowsCommand(@"C:\Tools\foreman-worker.exe"));
    }
}
