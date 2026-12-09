using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workers;

namespace Foreman.Api.Telemetry;

/// <summary>
/// The subscription's usage limits as each worker's daemon last reported them (<see cref="WorkerUsage"/>), to the
/// shared collector. Raw, per worker: per limit the percentage used, when it resets, when Claude Code said so, and the
/// account, organization and quota pool it is of when known (<see cref="ClaudeAccounts"/>). As gauges every
/// <see cref="Interval"/> (Prometheus), and as one event per new observation (Loki).
/// <para>
/// And per quota pool (<see cref="Pools"/>): workers signed in to the same account in the same organization see the
/// same limits, so the pool's limit is its latest valid observation, from whichever worker, never a sum or the highest.
/// A limit of an unknown pool stays its worker's own. No pace, no sums: what the limits mean next to the API value is
/// for the dashboard to show.
/// </para>
/// </summary>
public sealed class QuotaTelemetry(IServiceScopeFactory scopes, WorkerUsage usage, TimeProvider clock, ILogger<QuotaTelemetry> log)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    public const string EventName = "foreman.quota_snapshot";

    /// <summary>Two observations of a pool's limit reset at the same moment when this close: /usage tells the reset to the
    /// microsecond, the rate limit event of a turn to the second (as the daemon's UsageMonitor holds it).</summary>
    public static readonly TimeSpan SameReset = TimeSpan.FromMinutes(1);

    /// <summary>The last observation sent as an event, per worker and limit; one is sent again only when it changes.</summary>
    private readonly Dictionary<(Guid Worker, string Kind, string? Model), DateTimeOffset> _sent = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await ExportOnce(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // The next round sends the limits as they are then; a gauge missed is no loss.
                log.LogWarning("Quota telemetry: {Message}", e.Message);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ExportOnce(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var forwarder = scope.ServiceProvider.GetRequiredService<TelemetryForwarder>();
        if (!forwarder.Enabled) return;
        var reports = usage.All().Where(r => r.Value.Windows.Count > 0).ToList();
        if (reports.Count == 0) return;

        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var ids = reports.Select(r => r.Key).ToList();
        var names = await db.Workers.AsNoTracking().Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        var now = clock.GetUtcNow();

        var metrics = new JsonArray();
        var logs = new JsonArray();
        var fresh = new List<((Guid, string, string?) Key, DateTimeOffset ObservedAt)>();
        foreach (var (workerId, report) in reports)
        {
            var resource = Resource(workerId, names.GetValueOrDefault(workerId) ?? workerId.ToString());
            metrics.Add(new JsonObject
            {
                ["resource"] = resource.DeepClone(),
                ["scopeMetrics"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "foreman.quota" },
                    ["metrics"] = new JsonArray(
                        Gauge("foreman.quota.utilization", "%", "Share of the limit used, as Claude Code reported it", report.Windows,
                            w => w.Percent, now),
                        Gauge("foreman.quota.resets_at", "s", "When the limit resets, Unix time", report.Windows,
                            w => w.ResetsAt?.ToUnixTimeSeconds(), now),
                        Gauge("foreman.quota.observed_at", "s", "When Claude Code reported the share, Unix time", report.Windows,
                            w => w.ObservedAt.ToUnixTimeSeconds(), now)),
                }),
            });

            var records = new JsonArray();
            foreach (var w in report.Windows)
            {
                var key = (workerId, w.Kind, w.Model);
                if (_sent.TryGetValue(key, out var last) && last == w.ObservedAt) continue;
                fresh.Add((key, w.ObservedAt));
                records.Add(Snapshot(w, report));
            }
            if (records.Count > 0)
                logs.Add(new JsonObject
                {
                    ["resource"] = resource,
                    ["scopeLogs"] = new JsonArray(new JsonObject { ["scope"] = new JsonObject { ["name"] = "foreman.quota" }, ["logRecords"] = records }),
                });
        }

        var pools = Pools(reports.SelectMany(r => r.Value.Windows.Select(w => (Worker: names.GetValueOrDefault(r.Key) ?? r.Key.ToString(), Window: w))), now);
        if (pools.Count > 0) metrics.Add(PoolMetrics(pools, now));

        await forwarder.Send("metrics", new JsonObject { ["resourceMetrics"] = metrics }, ct);
        if (logs.Count == 0) return;
        await forwarder.Send("logs", new JsonObject { ["resourceLogs"] = logs }, ct);
        foreach (var (key, observedAt) in fresh) _sent[key] = observedAt;
    }

    /// <summary>
    /// A limit of one quota pool, or of one worker when its pool is not known (<see cref="Worker"/> set then):
    /// its latest valid observation. <see cref="Workers"/>: how many workers observed it in this window.
    /// </summary>
    public sealed record PoolLimit(string? QuotaPool, string? Worker, string Kind, string? Model, double Percent,
        DateTimeOffset? ResetsAt, DateTimeOffset ObservedAt, int Workers);

    /// <summary>
    /// Per quota pool, limit and window (its reset): the latest observation of any worker. Only valid ones count: a limit
    /// that has reset says nothing of the window now. Pools are only those <see cref="ClaudeAccounts"/> proved; a limit
    /// without one is its worker's alone, never joined to another's.
    /// </summary>
    public static IReadOnlyList<PoolLimit> Pools(IEnumerable<(string Worker, UsageWindowDto Window)> observations, DateTimeOffset now)
    {
        var limits = new List<PoolLimit>();
        var valid = observations.Where(o => o.Window.ResetsAt is not { } resets || resets > now);
        foreach (var group in valid.GroupBy(o => (Pool: o.Window.QuotaPool, Worker: o.Window.QuotaPool is null ? o.Worker : null, o.Window.Kind, o.Window.Model)))
        {
            // One window after the other: observations whose resets lie apart belong to different windows.
            var windows = new List<List<(string Worker, UsageWindowDto Window)>>();
            foreach (var o in group.OrderBy(o => o.Window.ResetsAt ?? DateTimeOffset.MaxValue))
            {
                var last = windows.LastOrDefault();
                if (last is not null && SameWindow(last[^1].Window.ResetsAt, o.Window.ResetsAt)) last.Add(o);
                else windows.Add([o]);
            }
            foreach (var window in windows)
            {
                var latest = window.OrderByDescending(o => o.Window.ObservedAt).ThenByDescending(o => o.Window.Percent).First().Window;
                limits.Add(new PoolLimit(group.Key.Pool, group.Key.Worker, group.Key.Kind, group.Key.Model, latest.Percent,
                    window[0].Window.ResetsAt, latest.ObservedAt, window.Select(o => o.Worker).Distinct().Count()));
            }
        }
        return limits;
    }

    private static bool SameWindow(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b is null : b is { } y && (a.Value - y).Duration() < SameReset;

    private static JsonObject PoolMetrics(IReadOnlyList<PoolLimit> pools, DateTimeOffset now)
    {
        JsonObject Gauge(string name, string unit, string description, Func<PoolLimit, double?> value)
        {
            var points = new JsonArray();
            foreach (var pool in pools)
            {
                if (value(pool) is not { } v) continue;
                var attributes = new JsonArray(Attribute("quota.window", pool.Kind));
                if (pool.Model is { } model) attributes.Add(Attribute("quota.model", model));
                if (pool.QuotaPool is { } id) attributes.Add(Attribute(ClaudeAccounts.QuotaPoolAttribute, id));
                if (pool.Worker is { } worker) attributes.Add(Attribute(TelemetryForwarder.Stamp.Worker, worker));
                // The window, to the minute: a label that stays while the observations of one window come from either source.
                attributes.Add(Attribute("quota.reset", pool.ResetsAt is { } r
                    ? r.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture) : "unknown"));
                points.Add(new JsonObject { ["timeUnixNano"] = Nanos(now), ["asDouble"] = v, ["attributes"] = attributes });
            }
            return new JsonObject { ["name"] = name, ["unit"] = unit, ["description"] = description, ["gauge"] = new JsonObject { ["dataPoints"] = points } };
        }

        return new JsonObject
        {
            ["resource"] = new JsonObject { ["attributes"] = new JsonArray(Attribute("service.name", "foreman-api")) },
            ["scopeMetrics"] = new JsonArray(new JsonObject
            {
                ["scope"] = new JsonObject { ["name"] = "foreman.quota" },
                ["metrics"] = new JsonArray(
                    Gauge("foreman.quota.pool.utilization", "%", "Share of the pool's limit used: its latest valid observation", p => p.Percent),
                    Gauge("foreman.quota.pool.resets_at", "s", "When the pool's limit resets, Unix time", p => p.ResetsAt?.ToUnixTimeSeconds()),
                    Gauge("foreman.quota.pool.observed_at", "s", "When that observation was made, Unix time", p => p.ObservedAt.ToUnixTimeSeconds()),
                    Gauge("foreman.quota.pool.workers", "1", "How many workers observed the pool's limit in this window", p => p.Workers)),
            }),
        };
    }

    private static JsonObject Resource(Guid workerId, string worker) => new()
    {
        ["attributes"] = new JsonArray(
            Attribute("service.name", "foreman-api"),
            Attribute(TelemetryForwarder.Stamp.WorkerId, workerId.ToString()),
            Attribute(TelemetryForwarder.Stamp.Worker, worker)),
    };

    private static JsonObject Gauge(string name, string unit, string description, IEnumerable<UsageWindowDto> windows,
        Func<UsageWindowDto, double?> value, DateTimeOffset now)
    {
        var points = new JsonArray();
        foreach (var w in windows)
        {
            if (value(w) is not { } v) continue;
            points.Add(new JsonObject
            {
                ["timeUnixNano"] = Nanos(now),
                ["asDouble"] = v,
                ["attributes"] = WindowAttributes(w),
            });
        }
        return new JsonObject { ["name"] = name, ["unit"] = unit, ["description"] = description, ["gauge"] = new JsonObject { ["dataPoints"] = points } };
    }

    private static JsonObject Snapshot(UsageWindowDto w, UsageReportDto report)
    {
        var attributes = WindowAttributes(w);
        attributes.Add(Attribute("event.name", EventName));
        attributes.Add(new JsonObject { ["key"] = "quota.utilization", ["value"] = new JsonObject { ["doubleValue"] = w.Percent } });
        if (w.ResetsAt is { } resets) attributes.Add(Attribute("quota.resets_at", resets.ToString("O", CultureInfo.InvariantCulture)));
        if (w.Severity is { } severity) attributes.Add(Attribute("quota.severity", severity));
        if (report.ExtraUsage is { } extra) attributes.Add(new JsonObject { ["key"] = "quota.extra_usage", ["value"] = new JsonObject { ["boolValue"] = extra } });
        return new JsonObject
        {
            ["timeUnixNano"] = Nanos(w.ObservedAt),
            ["body"] = new JsonObject { ["stringValue"] = EventName },
            ["attributes"] = attributes,
        };
    }

    private static JsonArray WindowAttributes(UsageWindowDto w)
    {
        var attributes = new JsonArray(Attribute("quota.window", w.Kind));
        if (w.Model is { } model) attributes.Add(Attribute("quota.model", model));
        if (w.Account is { } account) attributes.Add(Attribute(ClaudeAccounts.AccountAttribute, account));
        if (w.Organization is { } organization) attributes.Add(Attribute(ClaudeAccounts.OrganizationAttribute, organization));
        if (w.QuotaPool is { } pool) attributes.Add(Attribute(ClaudeAccounts.QuotaPoolAttribute, pool));
        return attributes;
    }

    private static JsonObject Attribute(string key, string value) =>
        new() { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } };

    private static string Nanos(DateTimeOffset at) =>
        ((at.ToUnixTimeMilliseconds()) * 1_000_000L).ToString(CultureInfo.InvariantCulture);
}
