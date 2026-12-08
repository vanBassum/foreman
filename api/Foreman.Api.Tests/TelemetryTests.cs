using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Telemetry;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>Claude Code's OpenTelemetry events, as a turn's agent sends them with the token Foreman gave the turn.</summary>
public sealed class TelemetryTests : IDisposable
{
    private const string LogsEndpoint = "https://foreman.test/api/telemetry/v1/logs";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new(new Dictionary<string, string>
    {
        ["Telemetry:LogsEndpoint"] = LogsEndpoint,
        ["Telemetry:CollectorToken"] = "collector-secret",
    });
    private readonly HttpClient _client;

    public TelemetryTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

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

    /// <summary>A session taken up by a worker: the job the daemon got for its first turn.</summary>
    private async Task<(WorkerJobDto Job, Guid WorkerId, string WorkerToken)> FirstTurn()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("ann@example.com"));
        var worker = await Pair(cookie);
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Foreman" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Add a health check." }));
        var poll = await Read<PollResultDto>(await Daemon("/api/worker/poll", worker, new { capacity = 1 }));
        return (Assert.Single(poll.Jobs), poll.WorkerId, worker);
    }

    private static object Attribute(string key, object value) => value switch
    {
        long or int => new { key, value = new { intValue = value.ToString() } },
        double d => new { key, value = new { doubleValue = d } },
        bool b => new { key, value = new { boolValue = b } },
        _ => new { key, value = new { stringValue = value.ToString() } },
    };

    /// <summary>An export as Claude Code sends it with OTEL_EXPORTER_OTLP_LOGS_PROTOCOL=http/json.</summary>
    private static object Export(string token, params (string Name, long TimeUnixNano, object[] Attributes)[] records) => new
    {
        resourceLogs = new[]
        {
            new
            {
                resource = new { attributes = new[] { Attribute("service.name", "claude-code"), Attribute("service.version", "2.1.326"), Attribute(TelemetryIngest.TokenAttribute, token) } },
                scopeLogs = new[]
                {
                    new
                    {
                        scope = new { name = "com.anthropic.claude_code.events" },
                        logRecords = records.Select(r => new
                        {
                            timeUnixNano = r.TimeUnixNano.ToString(),
                            body = new { stringValue = $"claude_code.{r.Name}" },
                            attributes = r.Attributes.Prepend(Attribute("event.name", r.Name)).ToArray(),
                        }).ToArray(),
                    },
                },
            },
        },
    };

    private Task<HttpResponseMessage> Send(object export) =>
        _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, TelemetryEndpoints.LogsPath)
        {
            Content = new StringContent(JsonSerializer.Serialize(export), Encoding.UTF8, "application/json"),
        });

    private async Task<List<TelemetryEvent>> Events()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ForemanDbContext>().TelemetryEvents.OrderBy(e => e.At).ToListAsync();
    }

    private static readonly long T0 = DateTimeOffset.Parse("2026-12-08T10:00:00Z").ToUnixTimeMilliseconds() * 1_000_000;

    private static (string, long, object[]) Request(string requestId, long atMs, string model = "claude-opus-5-5") => ("api_request", T0 + atMs * 1_000_000,
    [
        Attribute("session.id", "cc-session"), Attribute("prompt.id", "prompt-1"), Attribute("event.sequence", atMs),
        Attribute("user.email", "ann@example.com"), Attribute("user.account_uuid", "acc"),
        Attribute("model", model), Attribute("query_source", "main"), Attribute("request_id", requestId),
        Attribute("cost_usd", 0.0312), Attribute("duration_ms", 4000L), Attribute("ttft_ms", 900L),
        Attribute("input_tokens", 1000L), Attribute("output_tokens", 2000L), Attribute("cache_read_tokens", 100_000L),
        Attribute("cache_creation_tokens", 3000L), Attribute("cache_creation_5m_tokens", 1000L), Attribute("cache_creation_1h_tokens", 2000L),
    ]);

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task A_turn_gets_where_to_send_its_events_and_a_token_that_names_session_worker_and_turn()
    {
        var (job, workerId, _) = await FirstTurn();

        var telemetry = Assert.IsType<WorkerTelemetryDto>(job.Telemetry);
        Assert.Equal(LogsEndpoint, telemetry.LogsEndpoint);
        Assert.Equal("collector-secret", telemetry.CollectorToken);
        var grant = _factory.Services.GetRequiredService<TelemetryTokens>().Read(telemetry.Token);
        Assert.Equal(new TelemetryGrant(job.SessionId, workerId, job.Messages[^1].Id), grant);
    }

    [Fact]
    public void A_token_fits_in_a_resource_attribute_and_only_reads_back_whole()
    {
        var tokens = _factory.Services.GetRequiredService<TelemetryTokens>();
        var grant = new TelemetryGrant(Guid.NewGuid(), Guid.NewGuid(), long.MaxValue);

        var token = tokens.Issue(grant);

        Assert.InRange(token.Length, 1, TelemetryTokens.MaxLength);
        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.Equal(grant, tokens.Read(token));
        Assert.Null(tokens.Read(token[..^2] + (token[^2] == 'A' ? "B" : "A") + token[^1]));
        Assert.Null(tokens.Read("not a token"));
    }

    [Fact]
    public async Task Without_an_endpoint_no_turn_sends_events()
    {
        using var factory = new ForemanApiFactory();
        var tokens = factory.Services.GetRequiredService<TelemetryTokens>();
        Assert.Null(tokens.ForTurn(new TelemetryGrant(Guid.NewGuid(), Guid.NewGuid(), 1)));
    }

    [Fact]
    public async Task Events_are_kept_once_as_reported_with_numbers_and_ids_only()
    {
        var (job, workerId, _) = await FirstTurn();
        var token = job.Telemetry!.Token;
        var export = Export(token,
            ("user_prompt", T0, [Attribute("prompt_length", 42L), Attribute("prompt", "secret plans"), Attribute("session.id", "cc-session"), Attribute("event.sequence", 0L)]),
            Request("req_1", 5000),
            ("tool_result", T0 + 7000L * 1_000_000, [Attribute("tool_name", "Bash"), Attribute("success", true), Attribute("duration_ms", 1500L),
                Attribute("tool_parameters", "{\"command\":\"cat .env\"}"), Attribute("event.sequence", 7000L)]),
            ("api_error", T0 + 9000L * 1_000_000, [Attribute("model", "claude-opus-5-5"), Attribute("error", "Overloaded"), Attribute("status_code", 529L),
                Attribute("attempt", 3L), Attribute("duration_ms", 800L), Attribute("event.sequence", 9000L)]),
            ("hook_execution_start", T0, [Attribute("hook_definitions", "[…]")]));

        var answer = await Read<JsonObject>(await Send(export));
        Assert.Null(answer["partialSuccess"]);
        // The collector sends it again: nothing changes.
        await Read<JsonObject>(await Send(export));

        var events = await Events();
        Assert.Equal(["user_prompt", "api_request", "tool_result", "api_error"], events.Select(e => e.Name));
        Assert.All(events, e =>
        {
            Assert.Equal(job.SessionId, e.SessionId);
            Assert.Equal(job.ProjectId, e.ProjectId);
            Assert.Equal(workerId, e.WorkerId);
            Assert.Equal(job.Messages[^1].Id, e.Turn);
        });

        var request = events[1];
        Assert.Equal(("claude-opus-5-5", "main", "req_1", "2.1.326"), (request.Model, request.QuerySource, request.RequestId, request.ClaudeCodeVersion));
        Assert.Equal((1000L, 2000L, 100_000L, 3000L, (long?)1000, (long?)2000), (request.InputTokens, request.OutputTokens, request.CacheReadTokens,
            request.CacheWriteTokens, request.CacheWrite5mTokens, request.CacheWrite1hTokens));
        // Claude Code's estimate, as it said it; Foreman prices nothing.
        Assert.Equal(0.0312m, request.ReportedCostUsd);
        Assert.Equal((4000L, 900L), (request.DurationMs, request.TimeToFirstTokenMs));
        Assert.Equal(DateTime.UnixEpoch.AddTicks((T0 + 5000L * 1_000_000) / 100), request.At);

        Assert.Equal(("Bash", true, 1500L), (events[2].ToolName, events[2].Success, events[2].DurationMs));
        Assert.Equal(("Overloaded", 529, 3), (events[3].Error, events[3].StatusCode, events[3].Attempt));
    }

    [Fact]
    public async Task Events_without_a_valid_token_are_refused_and_not_sent_again()
    {
        await FirstTurn();
        var forged = Export("not-a-token", Request("req_x", 1));
        var missing = new { resourceLogs = new[] { new { resource = new { attributes = Array.Empty<object>() }, scopeLogs = new[] { new { logRecords = new[] {
            new { timeUnixNano = T0.ToString(), attributes = new[] { Attribute("event.name", "api_request") } } } } } } } };

        foreach (var export in new[] { forged, missing })
        {
            var answer = await Read<JsonObject>(await Send(export));
            Assert.Equal(1, answer["partialSuccess"]!["rejectedLogRecords"]!.GetValue<int>());
        }
        Assert.Empty(await Events());
    }

    [Fact]
    public async Task Only_json_is_taken()
    {
        var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, TelemetryEndpoints.LogsPath)
        {
            Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("application/x-protobuf") } },
        });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_cache_split_the_time_to_live_is_unknown_and_a_request_reported_twice_stays_twice()
    {
        var (job, _, _) = await FirstTurn();
        // Claude Code before 2.1.300: no cache_creation_5m_tokens or cache_creation_1h_tokens.
        (string, long, object[]) Old(long sequence) => ("api_request", T0 + sequence * 1_000_000,
        [
            Attribute("session.id", "cc-session"), Attribute("event.sequence", sequence), Attribute("request_id", "req_same"),
            Attribute("model", "claude-sonnet-5-5"), Attribute("input_tokens", 10L), Attribute("cache_creation_tokens", 500L),
        ]);
        await Read<JsonObject>(await Send(Export(job.Telemetry!.Token, Old(1), Old(2))));

        var events = await Events();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal((500L, (long?)null, (long?)null), (e.CacheWriteTokens, e.CacheWrite5mTokens, e.CacheWrite1hTokens)));
        Assert.All(events, e => Assert.Equal("req_same", e.RequestId));
    }

    [Fact]
    public async Task A_subagents_events_say_which_agent_asked()
    {
        var (job, _, _) = await FirstTurn();
        var (name, at, attributes) = Request("req_sub", 10);
        await Read<JsonObject>(await Send(Export(job.Telemetry!.Token,
            (name, at, [.. attributes, Attribute("agent_id", "agent-7"), Attribute("parent_agent_id", "agent-1"), Attribute("client_request_id", "c-1")]))));

        var request = Assert.Single(await Events());
        Assert.Equal(("agent-7", "agent-1", "c-1"), (request.AgentId, request.ParentAgentId, request.ClientRequestId));
    }

    [Fact]
    public async Task A_finished_turn_is_kept_with_its_agent_time_and_usage_once()
    {
        var (job, workerId, worker) = await FirstTurn();
        var finish = new
        {
            handledThrough = job.Messages[^1].Id, agentSessionId = "cc-session", failed = false,
            usage = new { calls = 3, inputTokens = 10, outputTokens = 20, cacheReadTokens = 30, cacheWriteTokens = 40 },
            agentMs = 61_000,
        };
        Assert.Equal(HttpStatusCode.NoContent, (await Daemon($"/api/worker/sessions/{job.SessionId}/finish", worker, finish)).StatusCode);
        // Sent again, as a daemon does that saw no answer: the session no longer runs there.
        Assert.False((await Daemon($"/api/worker/sessions/{job.SessionId}/finish", worker, finish)).IsSuccessStatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var turn = Assert.Single(await scope.ServiceProvider.GetRequiredService<ForemanDbContext>().SessionTurns.ToListAsync());
        Assert.Equal((job.SessionId, job.ProjectId, workerId, job.Messages[^1].Id), (turn.SessionId, turn.ProjectId, turn.WorkerId, turn.Turn));
        Assert.Equal((61_000L, false, false), (turn.AgentMs, turn.Failed, turn.Stopped));
        Assert.Equal((3, 10L, 20L, 30L, 40L), (turn.Calls, turn.InputTokens, turn.OutputTokens, turn.CacheReadTokens, turn.CacheWriteTokens));
    }
}
