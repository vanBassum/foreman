using System.Collections.Concurrent;

namespace Foreman.Api.Workers;

/// <summary>What a worker is doing with a project's environment.</summary>
public enum EnvironmentState
{
    /// <summary>Switching to a generation: checking out, (re)starting its processes, waiting to see them stay up.</summary>
    Applying,
    /// <summary>The generation it reports runs.</summary>
    Running,
    /// <summary>The generation it reports failed; it went back to what ran before (see the repositories' refs).</summary>
    Failed,
}

/// <summary>A repository of an environment as the worker has it: the commit checked out, and the ref that commit came from.</summary>
public sealed record EnvironmentRepositoryReportInput(Guid Id, string? Commit, string? Ref);

/// <summary>
/// An environment as the daemon reports it in its poll. <see cref="Generation"/>:
/// the generation it ran last (Running, Failed) or is switching to (Applying).
/// <see cref="Folder"/>: where it runs on the worker; an older daemon does not say.
/// </summary>
public sealed record EnvironmentReportInput(
    Guid ProjectId,
    int Generation,
    EnvironmentState State,
    string? Error,
    EnvironmentRepositoryReportInput[]? Repositories,
    string? Folder = null);

/// <summary>
/// The environments on the workers, as their daemons last reported them. Kept
/// in memory only, like <see cref="WorkerProcesses"/>: what the environment
/// should run is in the database, what it runs is the daemon's to say.
/// </summary>
public sealed class WorkerEnvironments(TimeProvider clock)
{
    public const int MaxEnvironments = 32;
    public const int MaxRepositories = 32;
    public const int CommitMaxLength = 64;
    public const int RefMaxLength = 250;

    private sealed record Report(DateTimeOffset At, IReadOnlyDictionary<Guid, EnvironmentReportInput> Environments);

    private readonly ConcurrentDictionary<Guid, Report> _reports = new();

    public void Reported(Guid workerId, IEnumerable<EnvironmentReportInput>? environments)
    {
        var list = new Dictionary<Guid, EnvironmentReportInput>();
        foreach (var e in (environments ?? []).Take(MaxEnvironments))
            list[e.ProjectId] = e with
            {
                Error = Cut(e.Error, Data.ProjectEnvironment.ErrorMaxLength),
                Folder = e.Folder is { Length: <= Data.Checkout.PathMaxLength } ? e.Folder : null,
                Repositories = (e.Repositories ?? []).Take(MaxRepositories)
                    .Select(r => new EnvironmentRepositoryReportInput(r.Id, Cut(r.Commit, CommitMaxLength), Cut(r.Ref, RefMaxLength)))
                    .ToArray(),
            };
        _reports[workerId] = new Report(clock.GetUtcNow(), list);
    }

    /// <summary>What the worker's daemon reported lately of the project's environment; null if nothing, or it went away.</summary>
    public EnvironmentReportInput? Of(Guid workerId, Guid projectId)
    {
        var report = _reports.GetValueOrDefault(workerId);
        if (report is null || report.At < clock.GetUtcNow() - WorkerProcesses.Stale) return null;
        return report.Environments.GetValueOrDefault(projectId);
    }

    /// <summary>The worker is gone: so is what it reported.</summary>
    public void Forget(Guid workerId) => _reports.TryRemove(workerId, out _);

    private static string? Cut(string? value, int max) =>
        value is null ? null : value.Length > max ? value[..max] : value;
}
