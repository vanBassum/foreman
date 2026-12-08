using System.Collections.Concurrent;
using System.Text;

namespace Foreman.Daemon;

/// <summary>
/// A session's working folder: "&lt;work&gt;/&lt;project&gt;/&lt;session&gt;", with a
/// subfolder per repository of the project. Each is a git worktree on the
/// session's own branch, so sessions side by side do not touch each other's
/// files. The project's environment has a folder beside them, "main", with
/// detached worktrees on the refs it runs. The clones they come from live in
/// ".foreman/repos", one per repository, fetched before a worktree is made or moved.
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
        VsCodeWorkspace.Write(folder, logger);
        return (folder, branch);
    }

    /// <summary>The folder name of a project's environment, beside its sessions' (whose names are 8 hex digits).</summary>
    public const string ProjectFolderName = "main";

    /// <summary>The project's environment's folder: "&lt;work&gt;/&lt;project&gt;/main".</summary>
    public string EnvironmentFolder(string projectName) =>
        Path.Combine(options.WorkDirectory, Slug(projectName), ProjectFolderName);

    /// <summary>
    /// Brings a repository of the environment's folder to <paramref name="ref"/>
    /// (a branch, a session's own included, a tag or a commit; null for the head
    /// of the default branch), detached, so nothing is committed there by
    /// accident. Fetches first, so a branch runs its latest commit. Returns the
    /// commit, or null for an empty repository. Refuses a folder with changes:
    /// they would be lost, or mixed in.
    /// </summary>
    public async Task<string?> CheckoutEnvironment(string folder, Repository repository, string? @ref, CancellationToken ct)
    {
        var target = Path.Combine(folder, repository.Name);
        var gate = _locks.GetOrAdd(repository.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var clone = await Clone(repository, ct);
            var commit = await Resolve(clone, @ref, ct);
            if (commit is null)
            {
                if (@ref is not null) throw new InvalidOperationException($"{repository.Name}: there is no branch, tag or commit \"{@ref}\" on this worker.");
                Directory.CreateDirectory(target);
                return null;
            }
            if (!Path.Exists(Path.Combine(target, ".git")))
            {
                if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                    throw new InvalidOperationException($"{repository.Name}: the folder {target} is in the way; it is not a checkout.");
                if (Directory.Exists(target)) Directory.Delete(target);
                await Git(clone, ct, "worktree", "prune");
                await Git(clone, ct, "worktree", "add", "--detach", target, commit);
                return commit;
            }
            var status = await Processes.Run("git", ["status", "--porcelain"], target, ct);
            if (status.ExitCode != 0) throw new InvalidOperationException($"{repository.Name}: git status failed: {status.Error.Trim()}");
            if (status.Output.Trim().Length > 0)
                throw new InvalidOperationException($"{repository.Name}: the environment's folder has changes nobody committed; commit or discard them first.");
            await Git(target, ct, "checkout", "--detach", commit);
            return commit;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the repository's clone, fetched first, while no
    /// session or environment uses the clone. Gets the clone's path.
    /// </summary>
    public async Task<T> InClone<T>(Repository repository, Func<string, Task<T>> work, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(repository.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await work(await Clone(repository, ct));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The commit a folder of the environment has checked out; null when it has none.</summary>
    public static async Task<string?> CurrentCommit(string target, CancellationToken ct)
    {
        if (!Path.Exists(Path.Combine(target, ".git"))) return null;
        var result = await Processes.Run("git", ["rev-parse", "--verify", "--quiet", "HEAD"], target, ct);
        return result.ExitCode == 0 ? result.Output.Trim() : null;
    }

    /// <summary>
    /// The commit a ref names in the clone: a branch (of this worker, such as a
    /// session's own even when not pushed, or of the remote, whichever is
    /// ahead: the clone's own default branch never moves), a tag, or a commit.
    /// Null when there is none.
    /// </summary>
    internal static async Task<string?> Resolve(string clone, string? @ref, CancellationToken ct)
    {
        // Never one git could read as an option.
        if (@ref is not null && (@ref.Length == 0 || @ref.StartsWith('-') || @ref.Any(char.IsWhiteSpace)))
            throw new InvalidOperationException($"\"{@ref}\" is not a branch, tag or commit.");
        if (@ref is null) return await Commit(clone, "refs/remotes/origin/HEAD", ct);

        var local = await Commit(clone, $"refs/heads/{@ref}", ct);
        var remote = await Commit(clone, $"refs/remotes/origin/{@ref}", ct);
        if (local is not null && remote is not null)
            return local == remote || await Succeeds(clone, ct, "merge-base", "--is-ancestor", local, remote) ? remote : local;
        return local ?? remote
            ?? await Commit(clone, $"refs/tags/{@ref}", ct)
            ?? await Commit(clone, @ref, ct);
    }

    private static async Task<string?> Commit(string clone, string name, CancellationToken ct)
    {
        var result = await Processes.Run("git", ["rev-parse", "--verify", "--quiet", $"{name}^{{commit}}"], clone, ct);
        return result.ExitCode == 0 && result.Output.Trim() is { Length: > 0 } commit ? commit : null;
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
