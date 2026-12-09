using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workers;

namespace Foreman.Api.Telemetry;

/// <summary>
/// The subscription's usage limits as each worker's daemon last reported them (<see cref="WorkerUsage"/>), to the
/// shared collector, raw: per limit the percentage used, when it resets and when Claude Code said so. As gauges
/// every <see cref="Interval"/> (Prometheus), and as one event per new observation (Loki). No pace, no sums: what
/// the limits mean next to the API value is for the dashboard to show.
/// </summary>
public sealed class QuotaTelemetry(IServiceScopeFactory scopes, WorkerUsage usage, TimeProvider clock, ILogger<QuotaTelemetry> log)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    public const string EventName = "foreman.quota_snapshot";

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

        await forwarder.Send("metrics", new JsonObject { ["resourceMetrics"] = metrics }, ct);
        if (logs.Count == 0) return;
        await forwarder.Send("logs", new JsonObject { ["resourceLogs"] = logs }, ct);
        foreach (var (key, observedAt) in fresh) _sent[key] = observedAt;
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
        return attributes;
    }

    private static JsonObject Attribute(string key, string value) =>
        new() { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } };

    private static string Nanos(DateTimeOffset at) =>
        ((at.ToUnixTimeMilliseconds()) * 1_000_000L).ToString(CultureInfo.InvariantCulture);
}
