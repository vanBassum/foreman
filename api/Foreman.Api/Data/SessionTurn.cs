namespace Foreman.Api.Data;

/// <summary>
/// One turn of a session as its worker reported it over: how long the agent ran, and what Claude Code's own
/// output said it used (the same numbers <see cref="AgentSession"/>'s usage totals add up). Next to the
/// <see cref="TelemetryEvent"/>s of the same turn, it shows agent time and whether either count is off.
/// Kept when the session is deleted, as its telemetry is.
/// </summary>
public sealed class SessionTurn
{
    public long Id { get; set; }

    public Guid SessionId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }

    /// <summary>The last message the turn answers; the same as <see cref="TelemetryEvent.Turn"/>.</summary>
    public long Turn { get; set; }

    public DateTime EndedAt { get; set; }

    /// <summary>
    /// How long Claude Code ran for the turn, measured by the daemon: from starting it to its exit. Not the time
    /// the session was queued, or the checkout was prepared. Null from a daemon that does not measure it.
    /// </summary>
    public long? AgentMs { get; set; }

    public bool Failed { get; set; }
    public bool Stopped { get; set; }

    /// <summary>From Claude Code's stream-json output; null when the daemon reported no usage.</summary>
    public int? Calls { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CacheReadTokens { get; set; }
    public long? CacheWriteTokens { get; set; }
}
