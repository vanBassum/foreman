using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Foreman.Api.Data;
using Foreman.Api.Telemetry;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>Claude Code's logs, metrics and traces, passed on to the shared collector with what Foreman knows of the turn.</summary>
public sealed class TelemetryForwardTests : IDisposable
{
    private const string LogsEndpoint = "https://foreman.test/api/telemetry/v1/logs";
    private const string Collector = "http://otel-collector:4319";
    private const string StandaloneToken = "desk-secret";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly Collected _collected = new();
    private readonly ForemanApiFactory _factory;
    private readonly HttpClient _client;

    public TelemetryForwardTests()
    {
        _factory = new ForemanApiFactory(new Dictionary<string, string>
        {
            ["Telemetry:LogsEndpoint"] = LogsEndpoint,
            ["Telemetry:CollectorToken"] = "collector-secret",
            ["Telemetry:ForwardEndpoint"] = Collector,
            ["Telemetry:ForwardToken"] = "forward-secret",
            ["Telemetry:StandaloneClients:DESKTOP-TEST"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(StandaloneToken))),
        }, services => services.AddHttpClient(TelemetryForwarder.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _collected));
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    /// <summary>The shared collector: keeps what it gets, or answers <see cref="Status"/>.</summary>
    private sealed class Collected : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<(string Path, string? Authorization, JsonObject Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (Requests) Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(Status) { Content = new StringContent("{}") };
        }
    }

    /* ------------------------------- helpers ------------------------------ */

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, string cookie, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, json: json));

    private Task<HttpResponseMessage> Daemon(string path, string? token, object json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(json) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private async Task<string> Pair(string cookie)
    {
        var start = await Read<PairingStartDto>(await Daemon("/api/worker/pair", null, new { name = "dev-01" }));
        await Daemon("/api/worker/pair/token", null, new { deviceCode = start.DeviceCode });
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, new { })).StatusCode);
        return (await Read<PairingTokenDto>(await Daemon("/api/worker/pair/token", null, new { deviceCode = start.DeviceCode }))).Token;
    }

    private async Task<(WorkerJobDto Job, Guid WorkerId, string WorkerToken, Guid ProjectId)> FirstTurn()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("ann@example.com"));
        var worker = await Pair(cookie);
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Foreman" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Add a health check." }));
        var poll = await Read<PollResultDto>(await Daemon("/api/worker/poll", worker, new { capacity = 1 }));
        return (Assert.Single(poll.Jobs), poll.WorkerId, worker, project.Id);
    }

    private static JsonObject Attribute(string key, string value) => new() { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } };

    private static JsonObject Resource(string? token, params JsonObject[] more)
    {
        var attributes = new JsonArray(Attribute("service.name", "claude-code"));
        if (token is not null) attributes.Add(Attribute(TelemetryIngest.TokenAttribute, token));
        foreach (var a in more) attributes.Add(a);
        return new JsonObject { ["attributes"] = attributes };
    }

    private static JsonObject Metrics(params JsonObject[] resources) => new()
    {
        ["resourceMetrics"] = new JsonArray(resources.Select(r => (JsonNode)new JsonObject
        {
            ["resource"] = r,
            ["scopeMetrics"] = new JsonArray(new JsonObject
            {
                ["metrics"] = new JsonArray(new JsonObject
                {
                    ["name"] = "claude_code.cost.usage",
                    ["unit"] = "USD",
                    ["sum"] = new JsonObject
                    {
                        ["aggregationTemporality"] = 2,
                        ["isMonotonic"] = true,
                        ["dataPoints"] = new JsonArray(new JsonObject { ["asDouble"] = 0.08, ["timeUnixNano"] = "1765188000000000000" }),
                    },
                }),
            }),
        }).ToArray()),
    };

    /// <summary>What the collector makes of a resource that came in with <paramref name="bearer"/>.</summary>
    private static JsonObject Gate(string bearer) => Attribute(TelemetryTokens.CollectorAuthorizationAttribute, $"Bearer {bearer}");

    private static JsonObject Logs(string? token, params JsonObject[] more) => new()
    {
        ["resourceLogs"] = new JsonArray(new JsonObject
        {
            ["resource"] = Resource(token, more),
            ["scopeLogs"] = new JsonArray(new JsonObject
            {
                ["logRecords"] = new JsonArray(new JsonObject
                {
                    ["timeUnixNano"] = "1765188000000000000",
                    ["body"] = new JsonObject { ["stringValue"] = "claude_code.api_request" },
                    ["attributes"] = new JsonArray(Attribute("event.name", "api_request"), Attribute("session.id", "cc"), Attribute("request_id", "req_1")),
                }),
            }),
        }),
    };

    private Task<HttpResponseMessage> Post(string path, JsonObject export) =>
        _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(export.ToJsonString(), Encoding.UTF8, "application/json"),
        });

    private static Dictionary<string, string?> ResourceAttributes(JsonObject export, string key) =>
        export[key]!.AsArray().Single()!["resource"]!["attributes"]!.AsArray()
            .ToDictionary(a => a!["key"]!.GetValue<string>(), a => a!["value"]!["stringValue"]?.GetValue<string>());

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task A_turn_gets_endpoints_for_metrics_and_traces_next_to_its_logs()
    {
        var (job, _, _, _) = await FirstTurn();

        var telemetry = Assert.IsType<WorkerTelemetryDto>(job.Telemetry);
        Assert.Equal("https://foreman.test/api/telemetry/v1/metrics", telemetry.MetricsEndpoint);
        Assert.Equal("https://foreman.test/api/telemetry/v1/traces", telemetry.TracesEndpoint);
    }

    [Fact]
    public async Task Metrics_go_on_with_the_session_worker_and_project_instead_of_the_token()
    {
        var (job, workerId, _, projectId) = await FirstTurn();

        var response = await Post(TelemetryEndpoints.MetricsPath,
            Metrics(Resource(job.Telemetry!.Token, Attribute("foreman.project", "someone else's"))));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (path, authorization, body) = Assert.Single(_collected.Requests);
        Assert.Equal($"{Collector}/v1/metrics", path);
        Assert.Equal("Bearer forward-secret", authorization);
        var attributes = ResourceAttributes(body, "resourceMetrics");
        Assert.False(attributes.ContainsKey(TelemetryIngest.TokenAttribute));
        Assert.Equal("foreman", attributes["foreman.source"]);
        Assert.Equal(job.SessionId.ToString(), attributes["foreman.session_id"]);
        Assert.Equal("1", attributes["foreman.turn"]);
        Assert.Equal(workerId.ToString(), attributes["foreman.worker_id"]);
        Assert.Equal("dev-01", attributes["foreman.worker"]);
        Assert.Equal(projectId.ToString(), attributes["foreman.project_id"]);
        Assert.Equal("Foreman", attributes["foreman.project"]);
        Assert.Equal("claude-code", attributes["service.name"]);
        // The data point as it came: nothing added up.
        Assert.Equal(0.08, body["resourceMetrics"]![0]!["scopeMetrics"]![0]!["metrics"]![0]!["sum"]!["dataPoints"]![0]!["asDouble"]!.GetValue<double>());
    }

    [Fact]
    public async Task A_resource_without_a_valid_token_is_dropped()
    {
        var (job, _, _, _) = await FirstTurn();

        var response = await Post(TelemetryEndpoints.MetricsPath, Metrics(Resource(null), Resource("forged"), Resource(job.Telemetry!.Token)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (_, _, body) = Assert.Single(_collected.Requests);
        Assert.Single(body["resourceMetrics"]!.AsArray());

        _collected.Requests.Clear();
        Assert.Equal(HttpStatusCode.OK, (await Post(TelemetryEndpoints.TracesPath, new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject { ["resource"] = Resource("forged"), ["scopeSpans"] = new JsonArray() }),
        })).StatusCode);
        Assert.Empty(_collected.Requests);
    }

    [Fact]
    public async Task Claude_Code_outside_Foreman_goes_on_as_its_machine_and_nothing_more()
    {
        var response = await Post(TelemetryEndpoints.MetricsPath,
            Metrics(Resource(null, Gate(StandaloneToken), Attribute("foreman.project", "made up"), Attribute("foreman.session_id", "made up"))));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (path, _, body) = Assert.Single(_collected.Requests);
        Assert.Equal($"{Collector}/v1/metrics", path);
        var attributes = ResourceAttributes(body, "resourceMetrics");
        Assert.Equal("standalone", attributes["foreman.source"]);
        Assert.Equal("DESKTOP-TEST", attributes["foreman.worker"]);
        Assert.Equal("claude-code", attributes["service.name"]);
        Assert.False(attributes.ContainsKey(TelemetryTokens.CollectorAuthorizationAttribute));
        Assert.DoesNotContain(attributes.Keys, k => k is "foreman.project" or "foreman.session_id" or "foreman.turn" or "foreman.worker_id");
    }

    [Fact]
    public async Task Standalone_logs_go_on_but_are_not_kept_as_a_sessions()
    {
        var response = await Post(TelemetryEndpoints.LogsPath, Logs(null, Gate(StandaloneToken)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("partialSuccess", await response.Content.ReadAsStringAsync());
        Assert.Equal("standalone", ResourceAttributes(Assert.Single(_collected.Requests).Body, "resourceLogs")["foreman.source"]);
        await using var scope = _factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ForemanDbContext>().TelemetryEvents.ToListAsync());
    }

    [Fact]
    public async Task Only_a_standalone_clients_token_makes_telemetry_standalone()
    {
        var (job, _, _, _) = await FirstTurn();

        // The workers' collector token, a wrong token, none, and a forged turn's token with a standalone client's: all dropped.
        var response = await Post(TelemetryEndpoints.MetricsPath, Metrics(
            Resource(null, Gate("collector-secret")), Resource(null, Gate("desk-secret-not")), Resource(null),
            Resource("forged", Gate(StandaloneToken))));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_collected.Requests);

        // A turn on that same machine stays the turn's, whatever token it came through the collector with.
        Assert.Equal(HttpStatusCode.OK, (await Post(TelemetryEndpoints.MetricsPath, Metrics(Resource(job.Telemetry!.Token, Gate(StandaloneToken))))).StatusCode);
        var attributes = ResourceAttributes(Assert.Single(_collected.Requests).Body, "resourceMetrics");
        Assert.Equal("foreman", attributes["foreman.source"]);
        Assert.Equal(job.SessionId.ToString(), attributes["foreman.session_id"]);
    }

    [Fact]
    public async Task Traces_go_to_the_collectors_traces()
    {
        var (job, _, _, _) = await FirstTurn();

        var response = await Post(TelemetryEndpoints.TracesPath, new JsonObject
        {
            ["resourceSpans"] = new JsonArray(new JsonObject
            {
                ["resource"] = Resource(job.Telemetry!.Token),
                ["scopeSpans"] = new JsonArray(new JsonObject
                {
                    ["spans"] = new JsonArray(new JsonObject { ["name"] = "claude_code.interaction", ["traceId"] = "0102030405060708090a0b0c0d0e0f10", ["spanId"] = "0102030405060708" }),
                }),
            }),
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (path, _, body) = Assert.Single(_collected.Requests);
        Assert.Equal($"{Collector}/v1/traces", path);
        Assert.Equal("Foreman", ResourceAttributes(body, "resourceSpans")["foreman.project"]);
        Assert.Equal("claude_code.interaction", body["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Logs_are_kept_and_passed_on_and_kept_once_when_the_collector_was_down()
    {
        var (job, _, _, _) = await FirstTurn();
        _collected.Status = HttpStatusCode.ServiceUnavailable;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Post(TelemetryEndpoints.LogsPath, Logs(job.Telemetry!.Token))).StatusCode);
        _collected.Status = HttpStatusCode.OK;
        Assert.Equal(HttpStatusCode.OK, (await Post(TelemetryEndpoints.LogsPath, Logs(job.Telemetry!.Token))).StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<ForemanDbContext>().TelemetryEvents.ToListAsync();
        Assert.Equal(job.SessionId, Assert.Single(stored).SessionId);
        Assert.Equal(2, _collected.Requests.Count);
        Assert.All(_collected.Requests, r => Assert.Equal($"{Collector}/v1/logs", r.Path));
        Assert.Equal("Foreman", ResourceAttributes(_collected.Requests[^1].Body, "resourceLogs")["foreman.project"]);
    }

    [Fact]
    public async Task The_usage_limits_go_raw_as_gauges_and_once_per_observation_as_events()
    {
        var (_, workerId, workerToken, _) = await FirstTurn();
        var at = DateTimeOffset.Parse("2026-12-08T10:00:00Z");
        await Read<PollResultDto>(await Daemon("/api/worker/poll", workerToken, new
        {
            capacity = 1,
            usage = new
            {
                windows = new object[]
                {
                    new { kind = "session", percent = 28.0, resetsAt = at.AddHours(4), severity = "normal", observedAt = at },
                    new { kind = "weekly_scoped", model = "Fable", percent = 18.0, resetsAt = at.AddDays(3), observedAt = at },
                },
                checkedAt = at,
                extraUsage = false,
            },
        }));
        var quota = _factory.Services.GetServices<IHostedService>().OfType<QuotaTelemetry>().Single();
        _collected.Requests.Clear();

        await quota.ExportOnce(CancellationToken.None);
        await quota.ExportOnce(CancellationToken.None);

        var metrics = _collected.Requests.Where(r => r.Path.EndsWith("/v1/metrics")).ToList();
        var logs = _collected.Requests.Where(r => r.Path.EndsWith("/v1/logs")).ToList();
        Assert.Equal(2, metrics.Count);
        var gauges = metrics[0].Body["resourceMetrics"]![0]!["scopeMetrics"]![0]!["metrics"]!.AsArray();
        var utilization = gauges.Single(g => g!["name"]!.GetValue<string>() == "foreman.quota.utilization")!;
        Assert.Equal([28.0, 18.0], utilization["gauge"]!["dataPoints"]!.AsArray().Select(p => p!["asDouble"]!.GetValue<double>()));
        var resets = gauges.Single(g => g!["name"]!.GetValue<string>() == "foreman.quota.resets_at")!;
        Assert.Equal(at.AddHours(4).ToUnixTimeSeconds(), resets["gauge"]!["dataPoints"]![0]!["asDouble"]!.GetValue<double>());
        Assert.Equal(workerId.ToString(), ResourceAttributes(metrics[0].Body, "resourceMetrics")["foreman.worker_id"]);

        var (_, _, body) = Assert.Single(logs);
        var records = body["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]!.AsArray();
        Assert.Equal(2, records.Count);
        Assert.Contains(records[1]!["attributes"]!.AsArray(), a => a!["key"]!.GetValue<string>() == "quota.model" && a["value"]!["stringValue"]!.GetValue<string>() == "Fable");
    }
}
