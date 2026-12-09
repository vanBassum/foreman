using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Data;

namespace Foreman.Api.Telemetry;

/// <param name="Forwarded">Resources passed on, each with what Foreman checked about it.</param>
/// <param name="Rejected">Resources without a valid token of Foreman or of a standalone client, or of a session that is gone: dropped.</param>
public sealed record ForwardResult(int Forwarded, int Rejected);

/// <summary>The shared collector did not take an export; the collector in front of Foreman should send it again.</summary>
public sealed class TelemetryForwardException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Passes Claude Code's logs, metrics and traces on to the shared collector (<see cref="TelemetrySettings.ForwardEndpoint"/>),
/// as they came, with one change per resource: the turn's token goes, and what Foreman read from it, and only from it,
/// comes instead (<see cref="Stamp"/>). Claude Code outside Foreman comes without a turn's token, through the collector
/// with a standalone client's token, and goes on as <see cref="Stamp.Standalone"/> with only that client's name as
/// worker: no session, turn or project. A turn's token always wins; one that is not valid is never made standalone.
/// Both get the Claude account, organization and quota pool Claude Code reported, as pseudonyms (<see cref="ClaudeAccounts"/>);
/// the raw ids the collector lifted from its records never go on. A resource without a valid token is dropped.
/// Nothing is added up or priced here.
/// </summary>
public sealed class TelemetryForwarder(HttpClient http, IOptions<TelemetrySettings> settings, TelemetryTokens tokens, ClaudeAccounts accounts,
    ForemanDbContext db)
{
    public const string HttpClientName = "telemetry-forward";

    public static readonly string[] Signals = ["logs", "metrics", "traces"];

    /// <summary>The resource attributes Foreman sets; the shared collector takes foreman.* from Foreman alone.</summary>
    public static class Stamp
    {
        public const string SessionId = "foreman.session_id";
        public const string Session = "foreman.session";
        public const string Turn = "foreman.turn";
        public const string WorkerId = "foreman.worker_id";
        public const string Worker = "foreman.worker";
        public const string ProjectId = "foreman.project_id";
        public const string Project = "foreman.project";

        /// <summary>Who ran Claude Code: <see cref="Foreman"/> (a turn) or <see cref="Standalone"/> (someone's own machine).</summary>
        public const string Source = "foreman.source";
        public const string Foreman = "foreman";
        public const string Standalone = "standalone";
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(settings.Value.ForwardEndpoint);

    /// <param name="signal">"logs", "metrics" or "traces": the OTLP export <paramref name="export"/> is of.</param>
    /// <exception cref="TelemetryForwardException">The shared collector is not reachable or refused the export.</exception>
    public async Task<ForwardResult> Forward(string signal, JsonObject export, CancellationToken ct)
    {
        var key = ResourceKey(signal);
        if (export[key] is not JsonArray resources) return new ForwardResult(0, 0);

        var grants = new Dictionary<JsonObject, TelemetryGrant>();
        foreach (var resource in resources.OfType<JsonObject>())
            if (Token(resource) is { } token && tokens.Read(token) is { } grant) grants[resource] = grant;

        var sessionIds = grants.Values.Select(g => g.SessionId).Distinct().ToList();
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Join(db.Projects, s => s.ProjectId, p => p.Id, (s, p) => new { s.Id, s.Title, s.ProjectId, Project = p.Name })
            .ToDictionaryAsync(s => s.Id, ct);
        var workerIds = grants.Values.Select(g => g.WorkerId).Distinct().ToList();
        var workers = await db.Workers.AsNoTracking().Where(w => workerIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct);

        var kept = new JsonArray();
        var rejected = 0;
        foreach (var resource in resources.OfType<JsonObject>().ToList())
        {
            if (!grants.TryGetValue(resource, out var grant))
            {
                // Only without a turn's token: a resource is of a turn or of a standalone client, never both.
                if (Token(resource) is null && Attribute(resource, TelemetryTokens.CollectorAuthorizationAttribute) is { } authorization
                    && tokens.Standalone(authorization) is { } client)
                {
                    resources.Remove(resource);
                    SetAttributes(resource, WithAccount(resource, new Dictionary<string, string> { [Stamp.Source] = Stamp.Standalone, [Stamp.Worker] = client }));
                    kept.Add(resource);
                }
                else rejected++;
                continue;
            }
            if (!sessions.TryGetValue(grant.SessionId, out var session)) { rejected++; continue; }
            resources.Remove(resource);
            SetAttributes(resource, WithAccount(resource, new Dictionary<string, string>
            {
                [Stamp.Source] = Stamp.Foreman,
                [Stamp.SessionId] = grant.SessionId.ToString(),
                [Stamp.Session] = session.Title,
                [Stamp.Turn] = grant.Turn.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [Stamp.WorkerId] = grant.WorkerId.ToString(),
                [Stamp.Worker] = workers.GetValueOrDefault(grant.WorkerId) ?? grant.WorkerId.ToString(),
                [Stamp.ProjectId] = session.ProjectId.ToString(),
                [Stamp.Project] = session.Project,
            }));
            kept.Add(resource);
        }
        if (kept.Count == 0) return new ForwardResult(0, rejected);

        await Send(signal, new JsonObject { [key] = kept }, ct);
        return new ForwardResult(kept.Count, rejected);
    }

    /// <summary>An export Foreman made itself (<see cref="QuotaTelemetry"/>), as it is.</summary>
    public async Task Send(string signal, JsonObject export, CancellationToken ct)
    {
        var s = settings.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{s.ForwardEndpoint!.TrimEnd('/')}/v1/{signal}")
        {
            Content = new StringContent(export.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(s.ForwardToken)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ForwardToken);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new TelemetryForwardException("the shared collector is not reachable", e);
        }
        using (response)
            if (!response.IsSuccessStatusCode)
                throw new TelemetryForwardException($"the shared collector answered {(int)response.StatusCode}");
    }

    public static string ResourceKey(string signal) => signal switch
    {
        "logs" => "resourceLogs",
        "metrics" => "resourceMetrics",
        "traces" => "resourceSpans",
        _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, null),
    };

    /// <summary>Adds the pseudonyms of the account and organization the resource's records reported, those that are known.</summary>
    private Dictionary<string, string> WithAccount(JsonObject resource, Dictionary<string, string> stamps)
    {
        var identity = accounts.Of(Attribute(resource, ClaudeAccounts.RawAccountAttribute), Attribute(resource, ClaudeAccounts.RawOrganizationAttribute));
        if (identity.Account is { } account) stamps[ClaudeAccounts.AccountAttribute] = account;
        if (identity.Organization is { } organization) stamps[ClaudeAccounts.OrganizationAttribute] = organization;
        if (identity.QuotaPool is { } pool) stamps[ClaudeAccounts.QuotaPoolAttribute] = pool;
        return stamps;
    }

    private static string? Token(JsonObject resource) => Attribute(resource, TelemetryIngest.TokenAttribute);

    private static string? Attribute(JsonObject resource, string key) =>
        Attributes(resource)?.OfType<JsonObject>()
            .FirstOrDefault(a => a["key"]?.GetValue<string>() == key)?["value"]?["stringValue"]?.GetValue<string>();

    private static JsonArray? Attributes(JsonObject resource) => resource["resource"]?["attributes"] as JsonArray;

    /// <summary>Drops the token, the raw account ids and any foreman.* the sender put there itself, then sets <paramref name="stamps"/>.</summary>
    private static void SetAttributes(JsonObject resource, Dictionary<string, string> stamps)
    {
        if (resource["resource"] is not JsonObject r) resource["resource"] = r = new JsonObject();
        if (r["attributes"] is not JsonArray attributes) r["attributes"] = attributes = new JsonArray();
        foreach (var attribute in attributes.OfType<JsonObject>()
                     .Where(a => a["key"]?.GetValue<string>() is { } k && k.StartsWith("foreman.", StringComparison.Ordinal)).ToList())
            attributes.Remove(attribute);
        foreach (var (key, value) in stamps)
            attributes.Add(new JsonObject { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } });
    }
}
