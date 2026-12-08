using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Workers;

/// <summary>
/// A worker's slots as its daemon last reported them. <see cref="Capacity"/>:
/// how many sessions it runs at once (the daemon's Foreman:Capacity, as
/// Foreman allows it); <see cref="RequestedCapacity"/> only when the daemon
/// asked for more. All null when the daemon has not polled since Foreman
/// started. <see cref="RunningSessions"/>: those of them the user sees.
/// <see cref="Stale"/>: the report is older than a daemon that still polls
/// would leave it.
/// </summary>
public sealed record WorkerSlotsDto(
    int? Capacity,
    int? Running,
    int? Free,
    DateTimeOffset? ReportedAt,
    bool Stale,
    IReadOnlyList<Guid> RunningSessions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RequestedCapacity = null);

/// <summary>A worker as the scheduler sees it: its slots, how many sessions wait for it, and what it did lately.</summary>
public sealed record WorkerQueueDto(
    WorkerDto Worker,
    WorkerSlotsDto Slots,
    int Waiting,
    IReadOnlyList<SchedulerEventDto> Events);

/// <summary>
/// Why a queued session waits. <see cref="Reason"/>: next_up, behind_others,
/// worker_full, no_slot_report, worker_offline or no_worker. <see cref="Position"/>:
/// its place in line on <see cref="WorkerId"/> (1: taken first), counting
/// every session that worker may take, the user's or not. A worker takes
/// the longest unchanged first (<see cref="UpdatedAt"/>): a message to a
/// queued session puts it at the back of the line.
/// </summary>
public sealed record QueuedSessionDto(
    Guid SessionId,
    Guid ProjectId,
    string Title,
    Guid? WorkerId,
    string? WorkerName,
    int? Position,
    string Reason,
    string Detail,
    DateTime UpdatedAt);

public sealed record QueueStatusDto(IReadOnlyList<WorkerQueueDto> Workers, IReadOnlyList<QueuedSessionDto> Queued);

/// <summary>
/// Why queued sessions wait, read-only: the rule <see cref="WorkerService.Poll"/>
/// takes them by, applied to what the daemons last reported. The user sees
/// only their own workers and sessions; others' sessions count in a place in
/// line, without saying which they are.
/// </summary>
public sealed class QueueDiagnostics(ForemanDbContext db, TimeProvider clock, WorkspaceService workspace, WorkerSlots slots)
{
    /// <summary>A worker polls every two seconds; a report this old is of a daemon that stopped polling.</summary>
    public static TimeSpan Stale => WorkerProcesses.Stale;

    private sealed record Candidate(Guid WorkerId, string Name, bool Online, int Position, WorkerSlots.Report? Report);

    public async Task<QueueStatusDto> Status(Acting acting, Guid? workerId, CancellationToken ct)
    {
        var visibleWorkers = (await workspace.ListWorkers(acting, ct)).Where(w => workerId is null || w.Id == workerId).ToList();
        var sessions = await workspace.ListSessions(acting, null, null, ct);
        var visible = sessions.Select(s => s.Id).ToHashSet();
        var queuedIds = sessions.Where(s => s.Status == AgentSessionStatus.Queued).Select(s => s.Id).ToList();
        var queued = await db.AgentSessions.AsNoTracking()
            .Where(s => queuedIds.Contains(s.Id))
            .Select(s => new { s.Id, s.ProjectId, s.Title, s.WorkerId, s.StartedByUserId, s.UpdatedAt })
            .ToListAsync(ct);

        // The workers that may take one of them, and the workers asked about: each one's line.
        var starters = queued.Select(s => s.StartedByUserId).Distinct().ToList();
        var projects = queued.Select(s => s.ProjectId).Distinct().ToList();
        var pinned = queued.Where(s => s.WorkerId != null).Select(s => s.WorkerId!.Value).Distinct().ToList();
        var asked = visibleWorkers.Select(w => w.Id).ToList();
        var workers = await db.Workers.AsNoTracking()
            .Where(w => asked.Contains(w.Id) || pinned.Contains(w.Id) || starters.Contains(w.OwnerUserId)
                || db.ProjectWorkers.Any(pw => pw.WorkerId == w.Id && projects.Contains(pw.ProjectId)))
            .Select(w => new { w.Id, w.Name, w.OwnerUserId, w.LastSeenAt })
            .ToListAsync(ct);
        var online = clock.GetUtcNow().UtcDateTime - WorkspaceService.OnlineWindow;
        var lines = new Dictionary<Guid, List<Guid>>();
        foreach (var w in workers)
            lines[w.Id] = (await WorkerService.QueuedFor(db, w.Id, w.OwnerUserId).Select(s => new { s.Id, s.UpdatedAt }).ToListAsync(ct))
                .OrderBy(s => s.UpdatedAt).ThenBy(s => s.Id).Select(s => s.Id).ToList();
        var names = visibleWorkers.ToDictionary(w => w.Id, w => w.Name);

        var result = new List<QueuedSessionDto>();
        foreach (var s in queued.OrderBy(s => s.UpdatedAt).ThenBy(s => s.Id))
        {
            var candidates = workers
                .Where(w => lines[w.Id].Contains(s.Id))
                .Select(w => new Candidate(w.Id, names.GetValueOrDefault(w.Id, "a worker of someone else"),
                    w.LastSeenAt != null && w.LastSeenAt >= online, lines[w.Id].IndexOf(s.Id) + 1, slots.Of(w.Id)))
                .ToList();
            if (workerId is { } only && !candidates.Any(c => c.WorkerId == only)) continue;
            var (best, reason, detail) = Explain(s.WorkerId, candidates);
            var shown = best is not null && names.ContainsKey(best.WorkerId);
            result.Add(new QueuedSessionDto(s.Id, s.ProjectId, s.Title, shown ? best!.WorkerId : null, shown ? best!.Name : null,
                best?.Position, reason, detail, s.UpdatedAt));
        }

        return new QueueStatusDto(
            visibleWorkers.Select(w => new WorkerQueueDto(
                w,
                Slots(w.Id, visible),
                lines.GetValueOrDefault(w.Id)?.Count ?? 0,
                slots.Events(w.Id).Select(e => e.SessionId is { } id && !visible.Contains(id) ? e with { SessionId = null } : e).ToList())).ToList(),
            result);
    }

    /// <summary>A worker's slots; of the sessions it runs, only those in <paramref name="visible"/> by id.</summary>
    public WorkerSlotsDto Slots(Guid workerId, IReadOnlySet<Guid> visible)
    {
        if (slots.Of(workerId) is not { } r) return new WorkerSlotsDto(null, null, null, null, true, []);
        return new WorkerSlotsDto(
            r.Capacity,
            r.Running.Count,
            r.Free,
            r.At,
            r.At < clock.GetUtcNow() - Stale,
            r.Running.Where(visible.Contains).ToList(),
            r.ReportedCapacity != r.Capacity ? r.ReportedCapacity : null);
    }

    /// <summary>What holds the session up on the worker most likely to take it first.</summary>
    private (Candidate? Best, string Reason, string Detail) Explain(Guid? pinnedTo, List<Candidate> candidates)
    {
        if (candidates.Count == 0)
            return (null, "no_worker", pinnedTo is null
                ? "No worker may take it up: the person who started it has no worker, and none is shared with them in its project."
                : "It runs only on the worker that ran it before, and the person who started it may no longer use that worker in its project.");

        var fresh = clock.GetUtcNow() - Stale;
        var judged = candidates.Select(c =>
        {
            var ahead = c.Position - 1;
            if (!c.Online)
                return (c, Rank: 4, Reason: "worker_offline",
                    Detail: $"{c.Name} has not been seen for over {WorkspaceService.OnlineWindow.TotalSeconds:0} seconds: its daemon does not run or cannot reach Foreman.");
            if (c.Report is not { } r || r.At < fresh)
                return (c, Rank: 3, Reason: "no_slot_report",
                    Detail: $"{c.Name} is online, but its daemon has not asked for work lately (or not since Foreman started), so its free slots are unknown. {ahead} session(s) ahead of it.");
            if (r.Free == 0)
                return (c, Rank: 2, Reason: "worker_full",
                    Detail: $"All {r.Capacity} slot(s) of {c.Name} are in use (its daemon's Foreman:Capacity). It is taken up when a running session ends its turn; {ahead} session(s) ahead of it.");
            if (c.Position <= r.Free)
                return (c, Rank: 0, Reason: "next_up",
                    Detail: $"{r.Free} of {r.Capacity} slot(s) of {c.Name} are free: its daemon's next poll (every few seconds) takes it up. If it stays queued, the daemon does not take work.");
            return (c, Rank: 1, Reason: "behind_others",
                Detail: $"{r.Free} of {r.Capacity} slot(s) of {c.Name} are free, but {ahead} session(s) are ahead of it.");
        }).OrderBy(j => j.Rank).ThenBy(j => j.c.Position).First();
        return (judged.c, judged.Reason, judged.Detail);
    }
}
