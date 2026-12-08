namespace Foreman.Api.Data;

/// <summary>
/// One event of Claude Code's OpenTelemetry (Telemetry/TelemetryIngest.cs), with the few attributes Foreman
/// keeps of it: numbers, model and ids, never prompts, code or tool input. Session, project, worker and turn
/// come from Foreman's own token, not from the agent. Kept when the session is deleted: it is what was spent.
/// <para>
/// Raw as reported: no prices and no cost of Foreman's own. Whatever prices a request is a matter of analysis,
/// apart from this table, so that it can be priced again with other tariffs.
/// </para>
/// </summary>
public sealed class TelemetryEvent
{
    public const int NameMaxLength = 40;
    public const int IdMaxLength = 100;
    public const int ErrorMaxLength = 200;

    public long Id { get; set; }

    /// <summary>The same event sent twice (the collector retries) has the same key, and is kept once.</summary>
    public string DedupKey { get; set; } = "";

    /// <summary>Without "claude_code.": api_request, api_error, api_retries_exhausted, api_refusal, tool_result or user_prompt.</summary>
    public string Name { get; set; } = "";

    /// <summary>When it happened; for a request or tool, when it ended (<see cref="DurationMs"/> before is when it began).</summary>
    public DateTime At { get; set; }
    public DateTime ReceivedAt { get; set; }

    public Guid SessionId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid WorkerId { get; set; }

    /// <summary>The last message of the session the turn answers (<see cref="AgentSession.HandledThroughMessageId"/> after it).</summary>
    public long Turn { get; set; }

    /// <summary>Claude Code's session.id, prompt.id, request_id and client_request_id.</summary>
    public string? AgentSessionId { get; set; }
    public string? PromptId { get; set; }
    public string? RequestId { get; set; }
    public string? ClientRequestId { get; set; }

    /// <summary>A subagent's agent_id and its parent's; null on the main agent's events, and before Claude Code 2.1.310.</summary>
    public string? AgentId { get; set; }
    public string? ParentAgentId { get; set; }

    public string? ClaudeCodeVersion { get; set; }
    public string? Model { get; set; }

    /// <summary>Who in Claude Code asked: repl_main_thread, compact, a subagent's name, ….</summary>
    public string? QuerySource { get; set; }
    public string? Speed { get; set; }
    public string? Effort { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }

    /// <summary>All tokens written to the cache, whatever their time to live.</summary>
    public long CacheWriteTokens { get; set; }

    /// <summary>
    /// Of <see cref="CacheWriteTokens"/>, those kept five minutes and one hour. Null when Claude Code did not send
    /// them (before 2.1.300): the time to live is unknown. Claude Code also sends both as 0 when the API did not
    /// say; what they leave of <see cref="CacheWriteTokens"/> has an unknown time to live as well.
    /// </summary>
    public long? CacheWrite5mTokens { get; set; }
    public long? CacheWrite1hTokens { get; set; }

    /// <summary>Claude Code's own estimate (cost_usd): what it says, not what Foreman says it cost.</summary>
    public decimal? ReportedCostUsd { get; set; }

    public long? DurationMs { get; set; }
    public long? TimeToFirstTokenMs { get; set; }

    /// <summary>api_error: which attempt failed (the first request is 1); api_retries_exhausted: how many there were.</summary>
    public int? Attempt { get; set; }
    public int? StatusCode { get; set; }

    /// <summary>api_error's error, cut short; a tool's error is not kept (it may quote its input).</summary>
    public string? Error { get; set; }

    public string? ToolName { get; set; }
    public bool? Success { get; set; }
}
