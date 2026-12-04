using System.Collections.Concurrent;
using System.Text;

namespace Foreman.Daemon;

/// <summary>
/// A session's working folder: "&lt;work&gt;/&lt;project&gt;/&lt;session&gt;", with a
/// subfolder per repository of the project. Each is a git worktree on the
/// session's own branch, so sessions side by side do not touch each other's
/// files. The clones they come from live in ".foreman/repos", one per
/// repository, fetched before a new worktree is made.
/// </summary>
public sealed class SessionFolders(DaemonOptions options, ILogger<SessionFolders> logger)
{
    // Git locks a clone while it fetches or adds a worktree: one session at a time per clone.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public static string BranchFor(Guid sessionId) => $"foreman/{ShortId(sessionId)}";

    /// <summary>The random end of the id: the start of a version 7 id is a timestamp, shared by sessions started close together.</summary>
    public static string ShortId(Guid sessionId) => sessionId.ToString("N")[^8..];

    /// <summary>A folder name from a project name: "Why am I broke" gives "why-am-i-broke".</summary>
    public static string Slug(string name)
    {
        var slug = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        var result = slug.ToString().Trim('-');
        return result.Length == 0 ? "project" : result[..Math.Min(result.Length, 60)];
    }

    /// <summary>
    /// Makes sure the folder is there with every repository of the project in
    /// it: the first time all of them, later only repositories added since.
    /// Returns the folder and the branch.
    /// </summary>
    public async Task<(string Path, string Branch)> Prepare(Job job, CancellationToken ct)
    {
        var branch = job.Checkout?.Branch ?? BranchFor(job.SessionId);
        var folder = job.Checkout?.Path
            ?? Path.Combine(options.WorkDirectory, Slug(job.ProjectName), ShortId(job.SessionId));
        Directory.CreateDirectory(folder);

        foreach (var repository in job.Repositories)
        {
            var target = Path.Combine(folder, repository.Name);
            if (Directory.Exists(target)) continue;
            var gate = _locks.GetOrAdd(repository.Id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                var clone = await Clone(repository, ct);
                await AddWorktree(clone, target, branch, ct);
            }
            finally
            {
                gate.Release();
            }
        }
        return (folder, branch);
    }

    /// <summary>The folder name of a project's own folder, beside its sessions' (whose names are 8 hex digits).</summary>
    public const string ProjectFolderName = "main";

    /// <summary>
    /// The project's own folder, "&lt;work&gt;/&lt;project&gt;/main", where its
    /// processes run: every repository on the head of its default branch,
    /// detached, so nothing is committed there by accident. Each time, a
    /// repository is brought to the latest of it, unless it has changes.
    /// </summary>
    public async Task<string> PrepareProject(Job job, CancellationToken ct)
    {
        var folder = Path.Combine(options.WorkDirectory, Slug(job.ProjectName), ProjectFolderName);
        Directory.CreateDirectory(folder);
        foreach (var repository in job.Repositories)
        {
            var target = Path.Combine(folder, repository.Name);
            var gate = _locks.GetOrAdd(repository.Id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                var clone = await Clone(repository, ct);
                var head = await Succeeds(clone, ct, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/HEAD");
                if (!Directory.Exists(target))
                {
                    if (head) await Git(clone, ct, "worktree", "add", "--detach", target, "origin/HEAD");
                    else Directory.CreateDirectory(target);
                }
                else if (head && Path.Exists(Path.Combine(target, ".git")))
                {
                    var status = await Processes.Run("git", ["status", "--porcelain"], target, ct);
                    if (status.ExitCode == 0 && status.Output.Trim().Length == 0)
                        await Git(target, ct, "checkout", "--detach", "origin/HEAD");
                }
            }
            finally
            {
                gate.Release();
            }
        }
        return folder;
    }

    private async Task<string> Clone(Repository repository, CancellationToken ct)
    {
        var repos = Path.Combine(options.StateDirectory, "repos");
        Directory.CreateDirectory(repos);
        var clone = Path.Combine(repos, repository.Id.ToString("N"));
        if (Directory.Exists(Path.Combine(clone, ".git")))
        {
            logger.LogInformation("Fetching {Repository}", repository.Url);
            await Git(clone, ct, "fetch", "--prune", "origin");
        }
        else
        {
            logger.LogInformation("Cloning {Repository}", repository.Url);
            // "--" ends the options: the URL is never read as one.
            await Git(repos, ct, "clone", "--no-checkout", "--", repository.Url, clone);
        }
        return clone;
    }

    private async Task AddWorktree(string clone, string target, string branch, CancellationToken ct)
    {
        if (await Succeeds(clone, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"))
            await Git(clone, ct, "worktree", "add", target, branch);
        else if (await Succeeds(clone, ct, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/HEAD"))
            // No tracking: the session's branch must never push onto the default branch.
            await Git(clone, ct, "worktree", "add", "--no-track", "-b", branch, target, "origin/HEAD");
        else
            // An empty repository: nothing to start from.
            await Git(clone, ct, "worktree", "add", "--orphan", "-b", branch, target);
    }

    private static async Task<bool> Succeeds(string directory, CancellationToken ct, params string[] arguments) =>
        (await Processes.Run("git", arguments, directory, ct)).ExitCode == 0;

    private static async Task Git(string directory, CancellationToken ct, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {arguments[0]} failed: {result.Error.Trim()}");
    }
}
