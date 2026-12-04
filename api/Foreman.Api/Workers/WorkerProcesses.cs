using System.Collections.Concurrent;

namespace Foreman.Api.Workers;

public enum ProcessStatus
{
    Running,
    Stopped,
    Failed,
}

/// <summary>
/// A process as the daemon reports it in its poll. <see cref="SessionId"/>:
/// the session whose folder it runs in, null for the project's folder.
/// Daemons before project processes send no <see cref="ProjectId"/>: it is
/// then the session's project.
/// </summary>
public sealed record ProcessReportInput(
    Guid Id,
    Guid? SessionId,
    string? Name,
    string? Command,
    string? Directory,
    ProcessStatus Status,
    int? ExitCode,
    int[]? Ports,
    string[]? Output,
    Guid? ProjectId = null);

/// <summary>
/// A long-running process of a project on a worker (a dev server, an API, a
/// tool): in the project's folder there, or in a session's folder
/// (<see cref="SessionId"/>). <see cref="Ports"/>: the localhost ports it
/// printed, which open through Foreman (see Forwarding).
/// </summary>
public sealed record ProcessDto(
    Guid Id,
    Guid WorkerId,
    Guid ProjectId,
    Guid? SessionId,
    string Name,
    string Command,
    string Directory,
    ProcessStatus Status,
    int? ExitCode,
    IReadOnlyList<int> Ports,
    IReadOnlyList<string> Output);

/// <summary>What the person asked for, for the daemon to do: "stop", "restart" or "remove".</summary>
public sealed record ProcessCommandDto(Guid ProcessId, string Action);

/// <summary>
/// The processes on the workers, as their daemons last reported them, and
/// what the owners asked to be done with them. Kept in memory only: they are
/// the state of a running daemon, gone when it is, and every poll (two
/// seconds) reports them anew.
/// </summary>
public sealed class WorkerProcesses(TimeProvider clock)
{
    public static readonly IReadOnlySet<string> Actions = new HashSet<string> { "stop", "restart", "remove" };

    /// <summary>A report older than this is of a daemon that went away.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(20);

    public const int MaxProcesses = 32;
    public const int MaxPorts = 16;
    public const int MaxOutputLines = 200;
    public const int LineMaxLength = 1000;

    private sealed record Report(DateTimeOffset At, IReadOnlyList<ProcessDto> Processes);

    private readonly ConcurrentDictionary<Guid, Report> _reports = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<ProcessCommandDto>> _commands = new();

    /// <summary>
    /// The daemon's report replaces the last one; returns what it is asked to
    /// do meanwhile. <paramref name="projectOf"/>: the project of each session
    /// a process without a project names. One of neither is left out.
    /// </summary>
    public IReadOnlyList<ProcessCommandDto> Reported(Guid workerId, IEnumerable<ProcessReportInput>? processes, IReadOnlyDictionary<Guid, Guid>? projectOf = null)
    {
        Guid? Project(ProcessReportInput p) =>
            p.ProjectId is { } id && id != Guid.Empty ? id
            : p.SessionId is { } session && projectOf?.TryGetValue(session, out var project) == true ? project
            : null;
        var list = (processes ?? []).Take(MaxProcesses).Where(p => Project(p) is not null).Select(p => new ProcessDto(
            p.Id,
            workerId,
            Project(p)!.Value,
            p.SessionId,
            Cut(p.Name, 60),
            Cut(p.Command, 2000),
            Cut(p.Directory, 300) is { Length: > 0 } d ? d : ".",
            p.Status,
            p.ExitCode,
            (p.Ports ?? []).Where(port => port is > 0 and <= 65535).Distinct().Take(MaxPorts).ToList(),
            (p.Output ?? []).TakeLast(MaxOutputLines).Select(l => Cut(l, LineMaxLength)).ToList())).ToList();
        _reports[workerId] = new Report(clock.GetUtcNow(), list);

        var commands = new List<ProcessCommandDto>();
        if (_commands.TryGetValue(workerId, out var queue))
            while (queue.TryDequeue(out var command)) commands.Add(command);
        return commands;
    }

    /// <summary>The processes of these workers, of daemons still there.</summary>
    public IReadOnlyList<ProcessDto> Of(IEnumerable<Guid> workerIds)
    {
        var fresh = clock.GetUtcNow() - Stale;
        return workerIds
            .Select(id => _reports.GetValueOrDefault(id))
            .Where(r => r is not null && r.At >= fresh)
            .SelectMany(r => r!.Processes)
            .ToList();
    }

    /// <summary>Whether the worker's daemon reported this process lately.</summary>
    public bool Has(Guid workerId, Guid processId) =>
        Of([workerId]).Any(p => p.Id == processId);

    public void Ask(Guid workerId, Guid processId, string action) =>
        _commands.GetOrAdd(workerId, _ => new ConcurrentQueue<ProcessCommandDto>()).Enqueue(new ProcessCommandDto(processId, action));

    /// <summary>The worker is gone: so are its processes.</summary>
    public void Forget(Guid workerId)
    {
        _reports.TryRemove(workerId, out _);
        _commands.TryRemove(workerId, out _);
    }

    private static string Cut(string? value, int max)
    {
        var text = value ?? "";
        return text.Length > max ? text[..max] : text;
    }
}
