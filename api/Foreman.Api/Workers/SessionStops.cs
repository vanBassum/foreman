using System.Collections.Concurrent;

namespace Foreman.Api.Workers;

/// <summary>
/// Sessions someone asked to stop while their agent runs. The worker hears of
/// it at its next poll, ends the agent, and finishes the turn as stopped. Kept
/// in memory only, as the process commands are: should Foreman restart in
/// between, the turn runs on and the stop is asked again.
/// </summary>
public sealed class SessionStops
{
    private readonly ConcurrentDictionary<Guid, byte> _asked = new();

    public void Ask(Guid sessionId) => _asked[sessionId] = 0;

    public bool Asked(Guid sessionId) => _asked.ContainsKey(sessionId);

    /// <summary>Of the sessions a worker runs, those to stop.</summary>
    public IReadOnlyList<Guid> Among(IEnumerable<Guid> running) => running.Where(_asked.ContainsKey).Distinct().ToList();

    /// <summary>The turn is over, stopped or not.</summary>
    public void Done(Guid sessionId) => _asked.TryRemove(sessionId, out _);
}
