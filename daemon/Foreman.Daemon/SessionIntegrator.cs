using System.Collections.Concurrent;

namespace Foreman.Daemon;

/// <summary>
/// Integrates a session's work when an orchestrator asks for it: merges the
/// session's branch into a target branch in every repository of the project,
/// and pushes the merges to origin. Two steps:
///
/// 1. per repository, merge the session's last commit into origin's target in
///    a scratch worktree (never in the session's own folder, which stays as
///    it is);
/// 2. only when every repository merged cleanly (or had nothing to merge),
///    push each merge onto the target, never forced: a target that moved
///    meanwhile is refused by origin, and nothing on it is overwritten.
///
/// A conflict, or changes nobody committed, holds every repository back: what
/// lands on the targets is the whole of the session's work or none of it.
/// Origin can still refuse one push after another went through; asking again
/// is safe, as a repository already merged has nothing left to merge.
/// </summary>
public sealed class SessionIntegrator(SessionFolders folders, DaemonOptions options, ForemanClient client, ILogger<SessionIntegrator> logger)
{
    // When git has no identity on this worker, the merge commits still need an author.
    private static readonly string[] FallbackName = ["-c", "user.name=Foreman"];
    private static readonly string[] FallbackEmail = ["-c", "user.email=foreman@localhost"];

    private readonly ConcurrentDictionary<Guid, Task> _integrations = new();

    /// <summary>
    /// Starts the integrations Foreman sends that are not started yet. One
    /// whose report did not reach Foreman starts again at a next poll.
    /// </summary>
    public void Sync(IReadOnlyList<IntegrationJob>? jobs, CancellationToken ct)
    {
        foreach (var job in jobs ?? [])
            _integrations.GetOrAdd(job.IntegrationId, _ => Task.Run(() => IntegrateAndReport(job, ct), CancellationToken.None));
    }

    /// <summary>Whether an integration is under way: the daemon does not update itself meanwhile.</summary>
    public bool Busy => _integrations.Values.Any(t => !t.IsCompleted);

    private async Task IntegrateAndReport(IntegrationJob job, CancellationToken ct)
    {
        try
        {
            logger.LogInformation("Session {Session}: integrating {Branch} into {Target}", job.SessionId, job.Branch, job.Target);
            var reports = await Integrate(job, ct);
            foreach (var report in reports)
                logger.LogInformation("Session {Session}: {Repository} {State}", job.SessionId, report.Name, report.State);
            await client.ReportIntegration(job.IntegrationId, reports, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Session {Session}: integration {Integration} not reported; tried again at a next poll", job.SessionId, job.IntegrationId);
            _integrations.TryRemove(job.IntegrationId, out _);
        }
    }

    /// <summary>A repository after step 1; <see cref="Merge"/> is set when it merged cleanly and waits to be pushed.</summary>
    private sealed record Attempt(Repository Repository, IntegrationRepositoryReport Report, string? Merge = null);

    public async Task<IReadOnlyList<IntegrationRepositoryReport>> Integrate(IntegrationJob job, CancellationToken ct)
    {
        var attempts = new List<Attempt>();
        foreach (var repository in job.Repositories)
            attempts.Add(await Merge(job, repository, ct));

        var everyRepositoryClean = attempts.All(a => a.Merge is not null || a.Report.State == IntegrationRepositoryState.UpToDate);
        var reports = new List<IntegrationRepositoryReport>();
        foreach (var attempt in attempts)
        {
            if (attempt.Merge is null)
                reports.Add(attempt.Report);
            else if (!everyRepositoryClean)
                reports.Add(attempt.Report with { State = IntegrationRepositoryState.HeldBack });
            else
                reports.Add(await Push(job, attempt, ct));
        }
        return reports;
    }

    private async Task<Attempt> Merge(IntegrationJob job, Repository repository, CancellationToken ct)
    {
        IntegrationRepositoryReport Report(IntegrationRepositoryState state, string? session = null, string? target = null,
            IReadOnlyList<string>? files = null, string? error = null) =>
            new(repository.Id, repository.Name, state, session, target, files, error);

        try
        {
            var sessionFolder = Path.Combine(job.Folder, repository.Name);
            // The session never had this repository (it came later): nothing of it to integrate.
            if (!Path.Exists(Path.Combine(sessionFolder, ".git")))
                return new Attempt(repository, Report(IntegrationRepositoryState.UpToDate));

            var uncommitted = await Lines(sessionFolder, ct, "status", "--porcelain");
            if (uncommitted.Count > 0)
                return new Attempt(repository, Report(IntegrationRepositoryState.Uncommitted,
                    files: uncommitted.Select(line => line.Length > 3 ? line[3..] : line).ToList()));

            return await folders.InClone(repository, async clone =>
            {
                var session = await Commit(clone, $"refs/heads/{job.Branch}", ct);
                if (session is null)
                    return new Attempt(repository, Report(IntegrationRepositoryState.UpToDate));
                var target = await Commit(clone, $"refs/remotes/origin/{job.Target}", ct);
                if (target is null)
                    return new Attempt(repository, Report(IntegrationRepositoryState.Failed, session,
                        error: $"origin has no branch \"{job.Target}\"."));
                if (await Succeeds(clone, ct, "merge-base", "--is-ancestor", session, target))
                    return new Attempt(repository, Report(IntegrationRepositoryState.UpToDate, session, target));

                var scratch = Path.Combine(options.StateDirectory, "integrations", job.IntegrationId.ToString("N"), repository.Id.ToString("N"));
                await RemoveScratch(clone, scratch);
                await Git(clone, ct, "worktree", "add", "--detach", scratch, target);
                try
                {
                    var merge = await Processes.Run("git",
                        [.. await Identity(clone, ct), "merge", "--no-ff", "--no-edit", "-m", job.Message, session], scratch, ct);
                    if (merge.ExitCode == 0)
                        return new Attempt(repository, Report(IntegrationRepositoryState.HeldBack, session, target),
                            await Commit(scratch, "HEAD", ct));
                    var conflicted = await Lines(scratch, ct, "diff", "--name-only", "--diff-filter=U");
                    return conflicted.Count > 0
                        ? new Attempt(repository, Report(IntegrationRepositoryState.Conflict, session, target, conflicted))
                        : new Attempt(repository, Report(IntegrationRepositoryState.Failed, session, target,
                            error: $"git merge failed: {Reason(merge)}"));
                }
                finally
                {
                    await RemoveScratch(clone, scratch);
                }
            }, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new Attempt(repository, Report(IntegrationRepositoryState.Failed, error: e.Message));
        }
    }

    private async Task<IntegrationRepositoryReport> Push(IntegrationJob job, Attempt attempt, CancellationToken ct)
    {
        try
        {
            return await folders.InClone(attempt.Repository, async clone =>
            {
                // A plain push: origin refuses it unless the merge has the target's commit in it.
                var push = await Processes.Run("git", ["push", "origin", $"{attempt.Merge}:refs/heads/{job.Target}"], clone, ct);
                return push.ExitCode == 0
                    ? attempt.Report with { State = IntegrationRepositoryState.Merged, TargetCommit = attempt.Merge }
                    : attempt.Report with { State = IntegrationRepositoryState.Rejected, Error = $"git push was refused: {Reason(push)}" };
            }, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return attempt.Report with { State = IntegrationRepositoryState.Failed, Error = e.Message };
        }
    }

    private static async Task<List<string>> Identity(string clone, CancellationToken ct)
    {
        var identity = new List<string>();
        if (!await Succeeds(clone, ct, "config", "user.name")) identity.AddRange(FallbackName);
        if (!await Succeeds(clone, ct, "config", "user.email")) identity.AddRange(FallbackEmail);
        return identity;
    }

    /// <summary>Removes a scratch worktree, also one a crash left behind.</summary>
    private static async Task RemoveScratch(string clone, string scratch)
    {
        if (Directory.Exists(scratch))
        {
            await Processes.Run("git", ["worktree", "remove", "--force", scratch], clone, CancellationToken.None);
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
        await Processes.Run("git", ["worktree", "prune"], clone, CancellationToken.None);
    }

    private static string Reason(ProcessResult result)
    {
        var text = (result.Error.Trim().Length > 0 ? result.Error : result.Output).Trim();
        return text.Length <= 500 ? text : text[..500];
    }

    private static async Task<string?> Commit(string directory, string name, CancellationToken ct)
    {
        var result = await Processes.Run("git", ["rev-parse", "--verify", "--quiet", $"{name}^{{commit}}"], directory, ct);
        return result.ExitCode == 0 && result.Output.Trim() is { Length: > 0 } commit ? commit : null;
    }

    private static async Task<IReadOnlyList<string>> Lines(string directory, CancellationToken ct, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, ct);
        if (result.ExitCode != 0) throw new InvalidOperationException($"git {arguments[0]} failed: {result.Error.Trim()}");
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd()).ToList();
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
