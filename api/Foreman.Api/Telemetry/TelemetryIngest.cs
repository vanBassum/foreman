using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Telemetry;

/// <param name="Rejected">Records without a valid token of Foreman, or of a session that is gone.</param>
public sealed record IngestResult(int Stored, int Duplicates, int Ignored, int Rejected);

/// <summary>
/// Keeps Claude Code's events about API requests, errors, tools and prompts, as <see cref="TelemetryEvent"/>s.
/// Every other event is ignored. Of an event only the attributes named here are read: whatever else Claude Code
/// sends (a prompt, tool input, an e-mail address), even when someone turned it on, never reaches the database.
/// </summary>
public sealed class TelemetryIngest(ForemanDbContext db, TelemetryTokens tokens, TimeProvider clock)
{
    /// <summary>The resource attribute that carries the turn's token (<see cref="TelemetryTokens"/>).</summary>
    public const string TokenAttribute = "foreman.telemetry";

    private static readonly HashSet<string> KeptEvents =
        ["api_request", "api_error", "api_retries_exhausted", "api_refusal", "tool_result", "user_prompt"];

    public async Task<IngestResult> Store(IReadOnlyList<OtlpLogRecord> records, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        int ignored = 0, rejected = 0;
        var grants = new Dictionary<string, TelemetryGrant?>();
        var events = new List<TelemetryEvent>();
        foreach (var record in records)
        {
            var name = EventName(record);
            if (name is null || !KeptEvents.Contains(name)) { ignored++; continue; }

            var token = record.Resource.GetValueOrDefault(TokenAttribute);
            if (token is null)
            {
                // Claude Code outside Foreman: of no session here, only passed on (TelemetryForwarder).
                if (record.Resource.GetValueOrDefault(TelemetryTokens.CollectorAuthorizationAttribute) is { } authorization
                    && tokens.Standalone(authorization) is not null) ignored++;
                else rejected++;
                continue;
            }
            if (!grants.TryGetValue(token, out var grant)) grants[token] = grant = tokens.Read(token);
            if (grant is null) { rejected++; continue; }

            events.Add(ToEvent(name, record, grant, now));
        }

        var sessionIds = events.Select(e => e.SessionId).Distinct().ToList();
        var projects = await db.AgentSessions.Where(s => sessionIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.ProjectId, ct);
        var known = events.Where(e => projects.ContainsKey(e.SessionId)).ToList();
        rejected += events.Count - known.Count;
        foreach (var e in known) e.ProjectId = projects[e.SessionId];

        // The collector sends a batch again when it saw no answer; what is in already stays as it is.
        var keys = known.Select(e => e.DedupKey).Distinct().ToList();
        var existing = (await db.TelemetryEvents.Where(e => keys.Contains(e.DedupKey)).Select(e => e.DedupKey).ToListAsync(ct)).ToHashSet();
        var fresh = known.Where(e => existing.Add(e.DedupKey)).ToList();
        db.TelemetryEvents.AddRange(fresh);
        await db.SaveChangesAsync(ct);
        return new IngestResult(fresh.Count, known.Count - fresh.Count, ignored, rejected);
    }

    private static string? EventName(OtlpLogRecord record)
    {
        var name = record.Attributes.GetValueOrDefault("event.name") ?? record.EventName ?? record.Body;
        const string prefix = "claude_code.";
        return name?.StartsWith(prefix, StringComparison.Ordinal) == true ? name[prefix.Length..] : name;
    }

    private static TelemetryEvent ToEvent(string name, OtlpLogRecord record, TelemetryGrant grant, DateTime receivedAt)
    {
        var a = record.Attributes;
        return new TelemetryEvent
        {
            DedupKey = DedupKey(name, record, grant),
            Name = name,
            At = At(record) ?? receivedAt,
            ReceivedAt = receivedAt,
            SessionId = grant.SessionId,
            WorkerId = grant.WorkerId,
            Turn = grant.Turn,
            AgentSessionId = Text(a, "session.id", TelemetryEvent.IdMaxLength),
            PromptId = Text(a, "prompt.id", TelemetryEvent.IdMaxLength),
            RequestId = Text(a, "request_id", TelemetryEvent.IdMaxLength),
            ClientRequestId = Text(a, "client_request_id", TelemetryEvent.IdMaxLength),
            AgentId = Text(a, "agent_id", TelemetryEvent.IdMaxLength),
            ParentAgentId = Text(a, "parent_agent_id", TelemetryEvent.IdMaxLength),
            ClaudeCodeVersion = Text(a, "app.version", TelemetryEvent.NameMaxLength)
                ?? Text(record.Resource, "service.version", TelemetryEvent.NameMaxLength),
            Model = Text(a, "model", TelemetryEvent.IdMaxLength),
            QuerySource = Text(a, "query_source", TelemetryEvent.NameMaxLength),
            Speed = Text(a, "speed", TelemetryEvent.NameMaxLength),
            Effort = Text(a, "effort", TelemetryEvent.NameMaxLength),
            InputTokens = Long(a, "input_tokens"),
            OutputTokens = Long(a, "output_tokens"),
            CacheReadTokens = Long(a, "cache_read_tokens"),
            CacheWriteTokens = Long(a, "cache_creation_tokens"),
            CacheWrite5mTokens = NullableLong(a, "cache_creation_5m_tokens"),
            CacheWrite1hTokens = NullableLong(a, "cache_creation_1h_tokens"),
            ReportedCostUsd = Decimal(a, "cost_usd"),
            DurationMs = NullableLong(a, "duration_ms") ?? NullableLong(a, "total_retry_duration_ms"),
            TimeToFirstTokenMs = NullableLong(a, "ttft_ms"),
            Attempt = (int?)(NullableLong(a, "attempt") ?? NullableLong(a, "total_attempts")),
            StatusCode = (int?)NullableLong(a, "status_code"),
            Error = name is "api_error" or "api_retries_exhausted" ? Text(a, "error", TelemetryEvent.ErrorMaxLength) : null,
            ToolName = name == "tool_result" ? Text(a, "tool_name", TelemetryEvent.IdMaxLength) : null,
            Success = a.GetValueOrDefault("success") switch { "true" => true, "false" => false, _ => null },
        };
    }

    /// <summary>
    /// The record itself, as the collector would send it again: what makes it itself in its turn (its sequence
    /// number in the turn's Claude Code process, its time, its ids). Deliberately not the request_id alone: a
    /// request Claude Code reported twice, as two records, stays twice, so that analysis can find it.
    /// </summary>
    private static string DedupKey(string name, OtlpLogRecord record, TelemetryGrant grant)
    {
        var a = record.Attributes;
        var identity = string.Join('|', name, grant.SessionId, grant.Turn, a.GetValueOrDefault("session.id"), a.GetValueOrDefault("prompt.id"),
            a.GetValueOrDefault("event.sequence"), a.GetValueOrDefault("request_id"), a.GetValueOrDefault("client_request_id"),
            a.GetValueOrDefault("tool_use_id"), record.TimeUnixNano, a.GetValueOrDefault("event.timestamp"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static DateTime? At(OtlpLogRecord record)
    {
        if (record.TimeUnixNano > 0) return DateTime.UnixEpoch.AddTicks((long)(record.TimeUnixNano / 100));
        return DateTimeOffset.TryParse(record.Attributes.GetValueOrDefault("event.timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null;
    }

    private static string? Text(IReadOnlyDictionary<string, string> attributes, string key, int maxLength) =>
        attributes.GetValueOrDefault(key) is { Length: > 0 } value ? value[..Math.Min(value.Length, maxLength)] : null;

    private static long Long(IReadOnlyDictionary<string, string> attributes, string key) => NullableLong(attributes, key) ?? 0;

    private static long? NullableLong(IReadOnlyDictionary<string, string> attributes, string key) =>
        double.TryParse(attributes.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? (long)value
            : null;

    private static decimal? Decimal(IReadOnlyDictionary<string, string> attributes, string key) =>
        decimal.TryParse(attributes.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}
