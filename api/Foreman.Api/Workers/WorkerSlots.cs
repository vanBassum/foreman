using System.Collections.Concurrent;

namespace Foreman.Api.Workers;

/// <summary>Something the scheduler did on a worker, for diagnostics. <see cref="SessionId"/>: the session it concerns, if one.</summary>
public sealed record SchedulerEventDto(DateTimeOffset At, string Text, Guid? SessionId = null);

/// <summary>
/// How many sessions each worker runs at once and which it runs now, as its
/// daemon said at its last poll, and a short log of what the scheduler did
/// there: sessions taken up, slots freed, sessions queued again, a changed
/// capacity. Kept in memory only, like <see cref="WorkerProcesses"/>: the
/// daemon reports it anew every poll, and the log starts over when Foreman
/// does. Nothing in it comes from the daemon but numbers and session ids.
/// </summary>
public sealed class WorkerSlots(TimeProvider clock)
{
    public const int MaxEvents = 50;

    /// <summary>
    /// The worker's slots at its last poll. <see cref="ReportedCapacity"/>: what
    /// the daemon asked for; <see cref="Capacity"/>: what Foreman allows of it
    /// (0 to <see cref="WorkerService.MaxCapacity"/>).
    /// </summary>
    public sealed record Report(DateTimeOffset At, int ReportedCapacity, int Capacity, IReadOnlyList<Guid> Running)
    {
        public int Free => Math.Max(Capacity - Running.Count, 0);
    }

    private sealed class State
    {
        public Report? Last;
        public readonly Queue<SchedulerEventDto> Events = new();
    }

    private readonly ConcurrentDictionary<Guid, State> _workers = new();

    /// <summary>The daemon polled: what it may run and what it runs. Notes a changed capacity and freed slots.</summary>
    public void Polled(Guid workerId, int reportedCapacity, int capacity, IReadOnlyCollection<Guid> running)
    {
        var state = _workers.GetOrAdd(workerId, _ => new State());
        lock (state)
        {
            var last = state.Last;
            if (last is null || last.ReportedCapacity != reportedCapacity)
                Add(state, reportedCapacity == capacity
                    ? $"The daemon runs up to {capacity} session(s) at once."
                    : $"The daemon asks for {reportedCapacity} session(s) at once; Foreman allows {capacity}.");
            foreach (var ended in (last?.Running ?? []).Except(running))
                Add(state, "Slot free: the daemon no longer runs this session.", ended);
            state.Last = new Report(clock.GetUtcNow(), reportedCapacity, capacity, running.ToList());
        }
    }

    /// <summary>The scheduler took a session up at this poll: it counts as running from now on.</summary>
    public void Took(Guid workerId, Guid sessionId)
    {
        var state = _workers.GetOrAdd(workerId, _ => new State());
        lock (state)
        {
            if (state.Last is { } last && !last.Running.Contains(sessionId))
                state.Last = last with { Running = [.. last.Running, sessionId] };
            Add(state, $"Took this session up: {state.Last?.Running.Count ?? 1} of {state.Last?.Capacity ?? 1} slot(s) in use.", sessionId);
        }
    }

    /// <summary>Something else the scheduler did on the worker.</summary>
    public void Note(Guid workerId, string text, Guid? sessionId = null)
    {
        var state = _workers.GetOrAdd(workerId, _ => new State());
        lock (state) Add(state, text, sessionId);
    }

    /// <summary>The worker's last poll, or null when it has not polled since Foreman started.</summary>
    public Report? Of(Guid workerId)
    {
        if (!_workers.TryGetValue(workerId, out var state)) return null;
        lock (state) return state.Last;
    }

    /// <summary>What the scheduler did on the worker, newest last.</summary>
    public IReadOnlyList<SchedulerEventDto> Events(Guid workerId)
    {
        if (!_workers.TryGetValue(workerId, out var state)) return [];
        lock (state) return state.Events.ToList();
    }

    /// <summary>The worker is gone: so is what it reported.</summary>
    public void Forget(Guid workerId) => _workers.TryRemove(workerId, out _);

    private void Add(State state, string text, Guid? sessionId = null)
    {
        state.Events.Enqueue(new SchedulerEventDto(clock.GetUtcNow(), text, sessionId));
        while (state.Events.Count > MaxEvents) state.Events.Dequeue();
    }
}
