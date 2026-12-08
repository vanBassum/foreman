using System.Buffers.Text;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Endpoints;
using Foreman.Api.Mcp;
using Foreman.Api.Workspace;
using Foreman.Api.Workers;

namespace Foreman.Api.Tests;

/// <summary>
/// Connecting an AI client: OAuth discovery, registration, consent and token,
/// and the MCP endpoint that only such a token opens. There are no tools yet;
/// "ping" shows whether a request gets in.
/// </summary>
public class McpTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private const string RedirectUri = "http://127.0.0.1:33418/callback";

    private readonly FakeFetcher _fetcher = new();
    private readonly ForemanApiFactory _factory;
    private readonly HttpClient _client;

    public McpTests()
    {
        _factory = new ForemanApiFactory(services: s => s.AddSingleton<IAttachmentFetcher>(_fetcher));
        _client = _factory.CreateClient();
    }

    /// <summary>The internet, as far as the tests go: whatever URL is asked for, these bytes.</summary>
    private sealed class FakeFetcher : IAttachmentFetcher
    {
        public List<string> Asked { get; } = [];

        public Task<FetchedFile> Fetch(string url, CancellationToken ct)
        {
            Asked.Add(url);
            return Task.FromResult(new FetchedFile(new Uri(url).Segments[^1], "application/octet-stream", AttachmentTests.Png));
        }
    }

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private sealed record Participant(User User, string Cookie);

    private async Task<Participant> Join(string email)
    {
        var user = await _factory.CreateUser(email);
        return new Participant(user, await _factory.SignIn(user));
    }

    private static string Challenge(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private async Task<string> RegisterClient(string name = "Claude")
    {
        var response = await _client.PostAsJsonAsync("/api/oauth/register",
            new { client_name = name, redirect_uris = new[] { RedirectUri } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["client_id"]!.GetValue<string>();
    }

    /// <summary>The consent screen's Allow: the code it sends the browser back with.</summary>
    private async Task<string> Allow(Participant p, string clientId, string verifier)
    {
        var response = await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/oauth/authorize", p.Cookie, json: new
        {
            clientId,
            redirectUri = RedirectUri,
            codeChallenge = Challenge(verifier),
            codeChallengeMethod = "S256",
            state = "xyz",
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var redirect = new Uri((await response.Content.ReadFromJsonAsync<McpAuthorizeResultDto>(Json))!.RedirectUrl);
        Assert.StartsWith(RedirectUri, redirect.ToString());
        var query = System.Web.HttpUtility.ParseQueryString(redirect.Query);
        Assert.Equal("xyz", query["state"]);
        return query["code"]!;
    }

    private Task<HttpResponseMessage> ExchangeCode(string clientId, string code, string verifier) =>
        _client.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        }));

    /// <summary>The whole flow an AI client goes through; returns its access token.</summary>
    private async Task<string> Connect(Participant p)
    {
        var clientId = await RegisterClient();
        var verifier = McpSecrets.Random();
        var code = await Allow(p, clientId, verifier);
        var response = await ExchangeCode(clientId, code, verifier);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["access_token"]!.GetValue<string>();
    }

    /// <summary>A JSON-RPC call on /api/mcp, as an MCP client makes it (streamable HTTP).</summary>
    private async Task<HttpResponseMessage> McpPost(string? token, string method, object? @params = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = @params ?? new { } }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (cookie is not null) request.Headers.Add("Cookie", $"{ForemanApiFactory.CookieName}={cookie}");
        return await _client.SendAsync(request);
    }

    /// <summary>The JSON-RPC answer, from a JSON body or the data line of an event stream.</summary>
    private static async Task<JsonNode> RpcResult(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("data:"));
        return JsonNode.Parse(data is null ? body : data["data:".Length..])!["result"]!;
    }

    /// <summary>Calls a tool that must succeed; returns what it returned, parsed.</summary>
    private async Task<JsonNode?> Tool(string token, string name, object? arguments = null)
    {
        var result = await RpcResult(await McpPost(token, "tools/call", new { name, arguments = arguments ?? new { } }));
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.False(result["isError"]?.GetValue<bool>() ?? false, text);
        return text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[') ? JsonNode.Parse(text) : JsonValue.Create(text);
    }

    /// <summary>Calls a tool that must refuse; returns the refusal's text.</summary>
    private async Task<string> ToolError(string token, string name, object? arguments = null)
    {
        var result = await RpcResult(await McpPost(token, "tools/call", new { name, arguments = arguments ?? new { } }));
        Assert.True(result["isError"]?.GetValue<bool>() ?? false);
        return result["content"]![0]!["text"]!.GetValue<string>();
    }

    /// <summary>A worker of the user, as pairing leaves it, seen just now.</summary>
    private async Task<Guid> AddWorker(Participant p, string name)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var worker = new Worker
        {
            Id = Guid.NewGuid(),
            OwnerUserId = p.User.Id,
            Name = name,
            CreatedAt = _factory.Clock.GetUtcNow().UtcDateTime,
            LastSeenAt = _factory.Clock.GetUtcNow().UtcDateTime,
            TokenHash = RandomNumberGenerator.GetBytes(32),
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker.Id;
    }

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task An_ai_sets_up_a_project_with_its_repositories()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);

        var project = (await Tool(token, "create_project", new { name = "SourFace" }))!;
        Assert.Contains("name_in_use", await ToolError(token, "create_project", new { name = "sourface" }));

        var repo = (await Tool(token, "add_repository", new { project = "SourFace", url = "git@github.com:me/sour-face.git" }))!;
        Assert.Equal("sour-face", repo["name"]!.GetValue<string>());
        var repoId = repo["id"]!.GetValue<Guid>();

        // Only what is given changes.
        var moved = (await Tool(token, "update_repository", new { repositoryId = repoId, url = "https://example.com/me/sour-face.git" }))!;
        Assert.Equal(("sour-face", "https://example.com/me/sour-face.git"), (moved["name"]!.GetValue<string>(), moved["url"]!.GetValue<string>()));
        var renamed = (await Tool(token, "update_repository", new { repositoryId = repoId, name = "app" }))!;
        Assert.Equal(("app", "https://example.com/me/sour-face.git"), (renamed["name"]!.GetValue<string>(), renamed["url"]!.GetValue<string>()));

        await Tool(token, "rename_project", new { project = project["id"]!.GetValue<Guid>().ToString(), name = "Sour Face" });
        var got = (await Tool(token, "get_project", new { project = "sour face" }))!;
        Assert.Equal("app", Assert.Single(got["repositories"]!.AsArray())!["name"]!.GetValue<string>());

        // Someone else's is not there.
        var bob = await Join("bob@example.com");
        var bobs = await Connect(bob);
        Assert.Contains("project_not_found", await ToolError(bobs, "get_project", new { project = "Sour Face" }));
        Assert.Contains("repository_not_found", await ToolError(bobs, "remove_repository", new { repositoryId = repoId }));

        await Tool(token, "remove_repository", new { repositoryId = repoId });
        Assert.Empty((await Tool(token, "get_project", new { project = "Sour Face" }))!["repositories"]!.AsArray());
        await Tool(token, "delete_project", new { project = "Sour Face" });
        Assert.Empty((await Tool(token, "list_projects"))!.AsArray());
    }

    [Fact]
    public async Task An_ai_sees_the_workers_and_runs_a_session_on_one()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        var workerId = await AddWorker(p, "dev-01");
        await AddWorker(await Join("bob@example.com"), "bobs-box");

        var worker = Assert.Single((await Tool(token, "list_workers"))!.AsArray())!;
        Assert.Equal(("dev-01", true), (worker["name"]!.GetValue<string>(), worker["online"]!.GetValue<bool>()));
        Assert.Contains("worker_not_found", await ToolError(token, "get_worker", new { worker = "bobs-box" }));

        await Tool(token, "create_project", new { name = "SourFace" });
        var session = (await Tool(token, "start_session", new { project = "SourFace", message = "Go.", worker = "DEV-01" }))!;
        Assert.Equal(workerId, session["workerId"]!.GetValue<Guid>());
        Assert.Contains("worker_not_found", await ToolError(token, "start_session", new { project = "SourFace", message = "Go.", worker = "bobs-box" }));

        var detail = (await Tool(token, "get_worker", new { worker = workerId.ToString() }))!;
        Assert.Equal(session["id"]!.GetValue<Guid>(), Assert.Single(detail["activeSessions"]!.AsArray())!["id"]!.GetValue<Guid>());

        var renamed = (await Tool(token, "rename_worker", new { worker = "dev-01", name = "laptop" }))!;
        Assert.Equal("laptop", renamed["name"]!.GetValue<string>());
        await Tool(token, "remove_worker", new { worker = "laptop" });
        Assert.Empty((await Tool(token, "list_workers"))!.AsArray());
    }

    /// <summary>The daemon's poll, as the endpoint makes it: capacity and the sessions it runs; returns the sessions it took up.</summary>
    private async Task<List<Guid>> Poll(Guid workerId, int capacity, params Guid[] running)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<Foreman.Api.Workers.WorkerService>().Poll(workerId, capacity, running, default);
        return result.Jobs.Select(j => j.SessionId).ToList();
    }

    [Fact]
    public async Task An_ai_sees_why_a_session_stays_queued()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        var workerId = await AddWorker(p, "dev-01");
        await Tool(token, "create_project", new { name = "SourFace" });
        var ids = new List<Guid>();
        foreach (var title in new[] { "one", "two", "three" })
        {
            ids.Add((await Tool(token, "start_session", new { project = "SourFace", message = "Go.", title }))!["id"]!.GetValue<Guid>());
            _factory.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        // Before its daemon polled, Foreman does not know its slots.
        var queued = (await Tool(token, "queue_status"))!["queued"]!.AsArray();
        Assert.Equal(3, queued.Count);
        Assert.All(queued, q => Assert.Equal("no_slot_report", q!["reason"]!.GetValue<string>()));

        // Two slots, two taken up: the third waits, first in line.
        Assert.Equal(ids[..2], await Poll(workerId, 2));
        var status = (await Tool(token, "queue_status", new { worker = "dev-01" }))!;
        var worker = Assert.Single(status["workers"]!.AsArray())!;
        Assert.Equal((2, 2, 0), (worker["slots"]!["capacity"]!.GetValue<int>(), worker["slots"]!["running"]!.GetValue<int>(), worker["slots"]!["free"]!.GetValue<int>()));
        Assert.Equal(ids[..2], worker["slots"]!["runningSessions"]!.AsArray().Select(i => i!.GetValue<Guid>()));
        Assert.Equal(1, worker["waiting"]!.GetValue<int>());
        Assert.Equal(2, worker["events"]!.AsArray().Count(e => e!["text"]!.GetValue<string>().StartsWith("Took")));
        var third = Assert.Single(status["queued"]!.AsArray())!;
        Assert.Equal((ids[2], "worker_full", 1, workerId), (third["sessionId"]!.GetValue<Guid>(), third["reason"]!.GetValue<string>(),
            third["position"]!.GetValue<int>(), third["workerId"]!.GetValue<Guid>()));
        Assert.Contains("All 2 slot(s) of dev-01 are in use", third["detail"]!.GetValue<string>());

        var detail = (await Tool(token, "get_worker", new { worker = "dev-01" }))!;
        Assert.Equal((2, 0), (detail["slots"]!["capacity"]!.GetValue<int>(), detail["slots"]!["free"]!.GetValue<int>()));

        // A fourth, then a message to the third: that puts the third at the back.
        _factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var fourth = (await Tool(token, "start_session", new { project = "SourFace", message = "Go.", title = "four" }))!["id"]!.GetValue<Guid>();
        _factory.Clock.Advance(TimeSpan.FromSeconds(1));
        await Tool(token, "send_message", new { sessionId = ids[2], text = "Still there?" });
        var line = (await Tool(token, "queue_status"))!["queued"]!.AsArray()
            .ToDictionary(q => q!["sessionId"]!.GetValue<Guid>(), q => q!["position"]!.GetValue<int>());
        Assert.Equal((1, 2), (line[fourth], line[ids[2]]));

        // The daemon no longer runs the second session (it restarted): queued again, and taken up with the fourth.
        Assert.Equal([ids[1], fourth], await Poll(workerId, 3, ids[0]));
        // Then it asks for more than Foreman allows, with a slot free: the first in line is next.
        _factory.Services.GetRequiredService<Foreman.Api.Workers.WorkerSlots>().Polled(workerId, 20, 8, [ids[0], fourth]);
        status = (await Tool(token, "queue_status"))!;
        Assert.Equal((8, 20), (status["workers"]![0]!["slots"]!["capacity"]!.GetValue<int>(), status["workers"]![0]!["slots"]!["requestedCapacity"]!.GetValue<int>()));
        Assert.Equal("next_up", Assert.Single(status["queued"]!.AsArray())!["reason"]!.GetValue<string>());
        var events = status["workers"]![0]!["events"]!.AsArray();
        Assert.Contains(events, e => e!["sessionId"]?.GetValue<Guid>() == ids[1] && e["text"]!.GetValue<string>().StartsWith("Queued this session again"));
        Assert.Contains(events, e => e!["sessionId"]?.GetValue<Guid>() == ids[1] && e["text"]!.GetValue<string>().StartsWith("Slot free"));

        // A daemon that stopped polling, then a worker gone quiet.
        _factory.Clock.Advance(Foreman.Api.Workers.WorkerProcesses.Stale + TimeSpan.FromSeconds(1));
        Assert.All((await Tool(token, "queue_status"))!["queued"]!.AsArray(), q => Assert.Equal("no_slot_report", q!["reason"]!.GetValue<string>()));
        Assert.True((await Tool(token, "queue_status"))!["workers"]![0]!["slots"]!["stale"]!.GetValue<bool>());
        _factory.Clock.Advance(Foreman.Api.Workspace.WorkspaceService.OnlineWindow);
        Assert.All((await Tool(token, "queue_status"))!["queued"]!.AsArray(), q => Assert.Equal("worker_offline", q!["reason"]!.GetValue<string>()));

        // Someone else sees neither the worker nor the sessions.
        var bobs = await Connect(await Join("bob@example.com"));
        var theirs = (await Tool(bobs, "queue_status"))!;
        Assert.Empty(theirs["workers"]!.AsArray());
        Assert.Empty(theirs["queued"]!.AsArray());
        Assert.Contains("worker_not_found", await ToolError(bobs, "queue_status", new { worker = "dev-01" }));
    }

    [Fact]
    public async Task An_ai_chooses_the_model_and_context_limit_of_a_session()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        await Tool(token, "create_project", new { name = "SourFace" });

        var options = (await Tool(token, "list_models"))!;
        Assert.Equal(("claude-opus-5-5", "medium", 200_000),
            (options["defaultModel"]!.GetValue<string>(), options["defaultEffort"]!.GetValue<string>(), options["defaultContextLimit"]!.GetValue<int>()));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], options["efforts"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()));
        Assert.Contains("claude-sonnet-5-5", options["models"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Contains(1_000_000, options["contextLimits"]!.AsArray().Select(l => l!["tokens"]!.GetValue<int>()));

        var plain = (await Tool(token, "start_session", new { project = "SourFace", message = "Go." }))!;
        Assert.Equal(("claude-opus-5-5", 200_000, "medium"),
            (plain["model"]!.GetValue<string>(), plain["contextLimit"]!.GetValue<int>(), plain["effort"]!.GetValue<string>()));
        Assert.Equal(0, plain["usage"]!["calls"]!.GetValue<int>());

        var chosen = (await Tool(token, "start_session", new { project = "SourFace", message = "Go.", model = "Sonnet", contextLimit = 1_000_000, effort = "X-High" }))!;
        Assert.Equal(("claude-sonnet-5-5", 1_000_000, "xhigh"),
            (chosen["model"]!.GetValue<string>(), chosen["contextLimit"]!.GetValue<int>(), chosen["effort"]!.GetValue<string>()));
        Assert.Contains("effort_invalid", await ToolError(token, "start_session", new { project = "SourFace", message = "Go.", effort = "extreme" }));
        Assert.Contains("model_invalid", await ToolError(token, "start_session", new { project = "SourFace", message = "Go.", model = "gpt-5" }));
        Assert.Contains("context_limit_invalid", await ToolError(token, "start_session", new { project = "SourFace", message = "Go.", contextLimit = 50_000 }));

        // Changed for the next turn; what is left out stays.
        var id = plain["id"]!.GetValue<Guid>();
        var changed = (await Tool(token, "set_session_model", new { sessionId = id, contextLimit = 100_000 }))!;
        Assert.Equal(("claude-opus-5-5", 100_000), (changed["model"]!.GetValue<string>(), changed["contextLimit"]!.GetValue<int>()));
        changed = (await Tool(token, "set_session_model", new { sessionId = id, model = "claude-haiku-5-5", effort = "low" }))!;
        Assert.Equal(("claude-haiku-5-5", 100_000, "low"),
            (changed["model"]!.GetValue<string>(), changed["contextLimit"]!.GetValue<int>(), changed["effort"]!.GetValue<string>()));

        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("session_not_found", await ToolError(bobs, "set_session_model", new { sessionId = id, model = "opus" }));
    }

    [Fact]
    public async Task An_ai_deletes_a_session_it_no_longer_needs()
    {
        var ann = await Connect(await Join("ann@example.com"));
        var bob = await Connect(await Join("bob@example.com"));
        await Tool(ann, "create_project", new { name = "SourFace" });
        await Tool(ann, "share_project", new { project = "SourFace", email = "bob@example.com" });
        var anns = (await Tool(ann, "start_session", new { project = "SourFace", message = "Try." }))!["id"]!.GetValue<Guid>();
        var bobs = (await Tool(bob, "start_session", new { project = "SourFace", message = "Mine." }))!["id"]!.GetValue<Guid>();
        var other = await Connect(await Join("cas@example.com"));

        // Only whoever started it, or the project's owner; someone outside does not even see it.
        Assert.Contains("owner_only", await ToolError(bob, "delete_session", new { sessionId = anns }));
        Assert.Contains("session_not_found", await ToolError(other, "delete_session", new { sessionId = anns }));

        // Not while its agent runs.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            (await db.AgentSessions.SingleAsync(s => s.Id == bobs)).Status = AgentSessionStatus.Running;
            await db.SaveChangesAsync();
        }
        Assert.Contains("session_running", await ToolError(ann, "delete_session", new { sessionId = bobs }));

        await Tool(ann, "delete_session", new { sessionId = anns });
        Assert.Contains("session_not_found", await ToolError(ann, "get_session", new { sessionId = anns }));
        Assert.Equal(bobs, Assert.Single((await Tool(ann, "list_sessions"))!.AsArray())!["id"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task An_ai_stops_a_session_that_waits_its_turn_and_archiving_is_gone()
    {
        var ann = await Connect(await Join("ann@example.com"));
        await Tool(ann, "create_project", new { name = "SourFace" });
        var id = (await Tool(ann, "start_session", new { project = "SourFace", message = "Try." }))!["id"]!.GetValue<Guid>();

        // Queued: stopped at once, and then nothing of it runs.
        var stopped = (await Tool(ann, "stop_session", new { sessionId = id }))!;
        Assert.Equal(("Idle", false), (stopped["status"]!.GetValue<string>(), stopped["stopping"]!.GetValue<bool>()));
        Assert.Contains("not_running", await ToolError(ann, "stop_session", new { sessionId = id }));

        var tools = (await RpcResult(await McpPost(ann, "tools/list")))["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("archive_session", tools);
        Assert.DoesNotContain("restore_session", tools);
        Assert.Equal(id, Assert.Single((await Tool(ann, "list_sessions"))!.AsArray())!["id"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task Only_an_orchestrator_completes_an_idle_session_and_reopens_it()
    {
        var annP = await Join("ann@example.com");
        var ann = await Connect(annP);
        await Tool(ann, "create_project", new { name = "SourFace" });
        var id = (await Tool(ann, "start_session", new { project = "SourFace", message = "Try." }))!["id"]!.GetValue<Guid>();
        var outsider = await Connect(await Join("cas@example.com"));

        // Queued is not idle, and idle is not completed.
        Assert.Contains("not_idle", await ToolError(ann, "complete_session", new { sessionId = id }));
        Assert.Equal("Idle", (await Tool(ann, "stop_session", new { sessionId = id }))!["status"]!.GetValue<string>());
        Assert.Contains("session_not_found", await ToolError(outsider, "complete_session", new { sessionId = id }));

        // The person in the UI cannot: there is no endpoint, and the service refuses a person too.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var workspace = scope.ServiceProvider.GetRequiredService<WorkspaceService>();
            var refused = await Assert.ThrowsAsync<WorkspaceException>(() => workspace.CompleteSession(new Acting(annP.User.Id, null), id, CancellationToken.None));
            Assert.Equal("orchestrator_only", refused.Code);
        }

        var completed = (await Tool(ann, "complete_session", new { sessionId = id }))!;
        Assert.Equal("Completed", completed["status"]!.GetValue<string>());
        Assert.Contains("already_completed", await ToolError(ann, "complete_session", new { sessionId = id }));
        Assert.Contains("session_completed", await ToolError(ann, "send_message", new { sessionId = id, text = "More." }));
        Assert.Equal(id, Assert.Single((await Tool(ann, "list_sessions", new { status = "Completed" }))!.AsArray())!["id"]!.GetValue<Guid>());
        Assert.Empty((await Tool(ann, "list_sessions", new { status = "Idle" }))!.AsArray());

        Assert.Equal("Idle", (await Tool(ann, "reopen_session", new { sessionId = id }))!["status"]!.GetValue<string>());
        Assert.Contains("not_completed", await ToolError(ann, "reopen_session", new { sessionId = id }));
        await Tool(ann, "send_message", new { sessionId = id, text = "More." });
        Assert.Equal("Queued", (await Tool(ann, "get_session", new { sessionId = id }))!["session"]!["status"]!.GetValue<string>());

        await using var check = _factory.Services.CreateAsyncScope();
        var audit = await check.ServiceProvider.GetRequiredService<ForemanDbContext>().AuditEvents
            .Where(a => a.Type == "session_completed" || a.Type == "session_reopened").Select(a => a.Type).ToListAsync();
        Assert.Equal(["session_completed", "session_reopened"], audit.Order());
    }

    [Fact]
    public async Task A_message_sent_as_the_session_is_completed_does_not_queue_it_again()
    {
        var annP = await Join("ann@example.com");
        var ann = await Connect(annP);
        await Tool(ann, "create_project", new { name = "SourFace" });
        var id = (await Tool(ann, "start_session", new { project = "SourFace", message = "Try." }))!["id"]!.GetValue<Guid>();
        await Tool(ann, "stop_session", new { sessionId = id });

        await using var scope = _factory.Services.CreateAsyncScope();
        var connection = scope.ServiceProvider.GetRequiredService<ForemanDbContext>().Database.GetDbConnection();
        await using var racing = new ForemanDbContext(new DbContextOptionsBuilder<ForemanDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new CompleteBeforeSessionUpdate())
            .Options);
        var workspace = ActivatorUtilities.CreateInstance<WorkspaceService>(scope.ServiceProvider, racing);

        var refused = await Assert.ThrowsAsync<WorkspaceException>(() =>
            workspace.Send(new Acting(annP.User.Id, "Claude"), id, "More.", CancellationToken.None));
        Assert.Equal("session_completed", refused.Code);

        var session = (await Tool(ann, "get_session", new { sessionId = id }))!;
        Assert.Equal("Completed", session["session"]!["status"]!.GetValue<string>());
        Assert.DoesNotContain(session["messages"]!.AsArray(), m => m!["text"]!.GetValue<string>() == "More.");
    }

    /// <summary>
    /// complete_session, committed after Send read the session as idle and before Send writes anything:
    /// just before Send's transaction begins (SaveChanges begins one too).
    /// </summary>
    private sealed class CompleteBeforeSessionUpdate : DbTransactionInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            if (_done) return result;
            _done = true;
            await using var complete = connection.CreateCommand();
            complete.CommandText = "UPDATE AgentSessions SET Status = 'Completed' WHERE Status = 'Idle'";
            Assert.Equal(1, await complete.ExecuteNonQueryAsync(ct));
            return result;
        }
    }

    [Fact]
    public async Task A_session_archived_before_archiving_went_is_listed_like_any_other_and_loses_nothing()
    {
        var ann = await Connect(await Join("ann@example.com"));
        await Tool(ann, "create_project", new { name = "SourFace" });
        var id = (await Tool(ann, "start_session", new { project = "SourFace", message = "Old." }))!["id"]!.GetValue<Guid>();
        await Tool(ann, "stop_session", new { sessionId = id });

        var archivedAt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            (await db.AgentSessions.SingleAsync(s => s.Id == id)).ArchivedAt = archivedAt;
            await db.SaveChangesAsync();
        }

        var listed = Assert.Single((await Tool(ann, "list_sessions"))!.AsArray())!;
        Assert.Equal(id, listed["id"]!.GetValue<Guid>());
        Assert.Null(listed["archivedAt"]);
        Assert.Equal(id, (await Tool(ann, "get_session", new { sessionId = id }))!["session"]!["id"]!.GetValue<Guid>());

        // The old data stays in the database; a new message works on the session as on any other.
        await Tool(ann, "send_message", new { sessionId = id, text = "Go on." });
        Assert.Equal("Queued", Assert.Single((await Tool(ann, "list_sessions"))!.AsArray())!["status"]!.GetValue<string>());
        using var check = _factory.Services.CreateScope();
        Assert.Equal(archivedAt, (await check.ServiceProvider.GetRequiredService<ForemanDbContext>().AgentSessions.SingleAsync(s => s.Id == id)).ArchivedAt);
    }

    [Fact]
    public async Task An_ai_reads_the_subscription_usage_of_the_users_own_workers()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        var worker = await AddWorker(p, "desk");
        var at = _factory.Clock.GetUtcNow();
        _factory.Services.GetRequiredService<WorkerUsage>().Reported(worker,
            new UsageReportInput([new UsageWindowInput("session", null, 62.5, at.AddHours(2), null, at)]));

        var usage = Assert.Single((await Tool(token, "get_usage"))!.AsArray())!;
        Assert.Equal("desk", usage["workerName"]!.GetValue<string>());
        var window = Assert.Single(usage["usage"]!["windows"]!.AsArray())!;
        Assert.Equal(("session", 62.5), (window["kind"]!.GetValue<string>(), window["percent"]!.GetValue<double>()));
        // Two of the five hours left: evenly spent it would be at 60%, so 2.5 points ahead.
        Assert.Equal((60.0, 2.5), (window["evenPacePercent"]!.GetValue<double>(), window["aheadPoints"]!.GetValue<double>()));

        var bob = await Connect(await Join("bob@example.com"));
        Assert.Empty((await Tool(bob, "get_usage"))!.AsArray());
    }

    [Fact]
    public async Task An_ai_keeps_a_projects_goals_and_links_sessions_to_them()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        await Tool(token, "create_project", new { name = "SourFace" });
        await Tool(token, "create_project", new { name = "Other" });

        var goal = (await Tool(token, "create_goal", new { project = "SourFace", title = "Goals", description = "Per project." }))!;
        var goalId = goal["id"]!.GetValue<Guid>();
        Assert.Equal(("Open", "Claude"), (goal["status"]!.GetValue<string>(), goal["createdBy"]!["client"]!.GetValue<string>()));
        Assert.Contains("status_invalid", await ToolError(token, "create_goal", new { project = "SourFace", title = "X", status = "later" }));
        var otherGoal = (await Tool(token, "create_goal", new { project = "Other", title = "Elsewhere", status = "Done" }))!["id"]!.GetValue<Guid>();

        var updated = (await Tool(token, "update_goal", new { goalId, status = "in_progress" }))!;
        Assert.Equal(("InProgress", "Per project."), (updated["status"]!.GetValue<string>(), updated["description"]!.GetValue<string>()));

        // Found by project, status and text.
        Assert.Equal(2, (await Tool(token, "list_goals"))!.AsArray().Count);
        Assert.Equal(goalId, Assert.Single((await Tool(token, "list_goals", new { project = "sourface" }))!.AsArray())!["id"]!.GetValue<Guid>());
        Assert.Equal(otherGoal, Assert.Single((await Tool(token, "list_goals", new { status = "done" }))!.AsArray())!["id"]!.GetValue<Guid>());
        Assert.Equal(goalId, Assert.Single((await Tool(token, "list_goals", new { search = "PER PROJ" }))!.AsArray())!["id"]!.GetValue<Guid>());

        var started = (await Tool(token, "start_session", new { project = "SourFace", message = "Build goals.", goalId }))!;
        Assert.Equal(goalId, started["goalId"]!.GetValue<Guid>());
        var loose = (await Tool(token, "start_session", new { project = "SourFace", message = "Something else." }))!["id"]!.GetValue<Guid>();
        Assert.Contains("goal_not_found", await ToolError(token, "link_session_to_goal", new { sessionId = loose, goalId = otherGoal }));
        await Tool(token, "link_session_to_goal", new { sessionId = loose, goalId });

        var detail = (await Tool(token, "get_goal", new { goalId }))!;
        Assert.Equal(2, detail["sessions"]!.AsArray().Count);
        Assert.Equal((2, 2), (detail["goal"]!["sessions"]!["total"]!.GetValue<int>(), detail["goal"]!["sessions"]!["queued"]!.GetValue<int>()));

        var unlinked = (await Tool(token, "unlink_session_from_goal", new { sessionId = loose }))!;
        Assert.Null(unlinked["goalId"]);

        // Not for someone outside the project.
        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("goal_not_found", await ToolError(bobs, "get_goal", new { goalId }));
        Assert.Contains("goal_not_found", await ToolError(bobs, "update_goal", new { goalId, status = "done" }));
        Assert.Empty((await Tool(bobs, "list_goals"))!.AsArray());

        await Tool(token, "delete_goal", new { goalId });
        Assert.Equal(2, (await Tool(token, "list_sessions", new { project = "SourFace" }))!.AsArray().Count);
    }

    [Fact]
    public async Task An_ai_reads_and_sets_how_many_sessions_run_at_once_on_the_users_worker()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        await AddWorker(p, "dev-01");

        var limit = (await Tool(token, "get_worker_limit", new { worker = "dev-01" }))!;
        Assert.Null(limit["maxSessions"]);
        Assert.Equal(0, limit["activeSessions"]!.GetValue<int>());

        var set = (await Tool(token, "set_worker_limit", new { worker = "dev-01", maxSessions = 4 }))!;
        Assert.Equal((4, 4), (set["maxSessions"]!.GetValue<int>(), set["limit"]!.GetValue<int>()));
        Assert.Contains("max_sessions_invalid", await ToolError(token, "set_worker_limit", new { worker = "dev-01", maxSessions = 9 }));
        Assert.Equal(4, (await Tool(token, "get_worker", new { worker = "dev-01" }))!["worker"]!["maxSessions"]!.GetValue<int>());

        // Left out: back to the worker's own setting.
        Assert.Null((await Tool(token, "set_worker_limit", new { worker = "dev-01" }))!["maxSessions"]);

        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("worker_not_found", await ToolError(bobs, "set_worker_limit", new { worker = "dev-01", maxSessions = 1 }));
    }

    [Fact]
    public async Task An_ai_reads_and_stops_the_processes_with_links_to_their_apps()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        var workerId = await AddWorker(p, "dev-01");
        var projectId = (await Tool(token, "create_project", new { name = "SourFace" }))!["id"]!.GetValue<Guid>();
        await Tool(token, "create_project", new { name = "Other" });
        var sessionId = (await Tool(token, "start_session", new { project = "SourFace", message = "Go." }))!["id"]!.GetValue<Guid>();
        var processId = Guid.NewGuid();
        var processes = _factory.Services.GetRequiredService<Foreman.Api.Workers.WorkerProcesses>();
        processes.Reported(workerId, [
            new(processId, sessionId, "ui", "npm run dev", "ui", Foreman.Api.Workers.ProcessStatus.Running, null, [5173],
                [.. Enumerable.Range(1, 150).Select(i => $"line {i}")], projectId),
            // In the project's own folder: of no session.
            new(Guid.NewGuid(), null, "api", "dotnet run", ".", Foreman.Api.Workers.ProcessStatus.Running, null, [], [], projectId),
        ]);

        Assert.Equal(2, (await Tool(token, "list_processes", new { project = "SourFace" }))!.AsArray().Count);
        Assert.Empty((await Tool(token, "list_processes", new { project = "Other" }))!.AsArray());
        var listed = Assert.Single((await Tool(token, "list_processes", new { sessionId }))!.AsArray())!;
        Assert.Equal(projectId, listed["projectId"]!.GetValue<Guid>());
        var app = Assert.Single(listed["apps"]!.AsArray())!;
        Assert.Equal($"{ForemanApiFactory.Origin}/api/forward/open?worker={workerId}&port=5173", app["url"]!.GetValue<string>());
        Assert.Null(listed["output"]);
        Assert.Empty((await Tool(token, "list_processes", new { sessionId = Guid.NewGuid() }))!.AsArray());

        var output = (await Tool(token, "process_output", new { processId, lines = 2 }))!;
        Assert.Equal(["line 149", "line 150"], output["lines"]!.AsArray().Select(l => l!.GetValue<string>()));

        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("process_not_found", await ToolError(bobs, "stop_process", new { processId }));

        // A link the AI fetches itself: no sign-in, more than once, then no more.
        var link = (await Tool(token, "app_link", new { processId, path = "/play?seed=1" }))!["url"]!.GetValue<string>();
        Assert.StartsWith($"https://5173-{workerId:N}.foreman.test/__foreman/sign-in?ticket=", link);
        for (var i = 0; i < 2; i++)
        {
            var opened = await _client.GetAsync(link);
            // Let in: the worker has no tunnel, so the app itself cannot answer.
            Assert.Equal(HttpStatusCode.BadGateway, opened.StatusCode);
            Assert.StartsWith("__Host-foreman-app=", Assert.Single(opened.Headers.GetValues("Set-Cookie")));
        }
        Assert.Contains("port_not_listening", await ToolError(token, "app_link", new { processId, port = 22 }));
        Assert.Contains("process_not_found", await ToolError(bobs, "app_link", new { processId }));
        _factory.Clock.Advance(Foreman.Api.Forwarding.Forwarding.AppLinkLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync(link)).StatusCode);
        processes.Reported(workerId, [new(processId, sessionId, "ui", "npm run dev", "ui", Foreman.Api.Workers.ProcessStatus.Running, null, [5173], [], projectId)]);

        await Tool(token, "restart_process", new { processId });
        var commands = processes.Reported(workerId, []);
        Assert.Equal(new Foreman.Api.Workers.ProcessCommandDto(processId, "restart"), Assert.Single(commands));
    }

    [Fact]
    public async Task Without_a_token_mcp_points_the_client_at_sign_in()
    {
        var response = await McpPost(null, "ping");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            $"Bearer resource_metadata=\"{ForemanApiFactory.Origin}/.well-known/oauth-protected-resource/api/mcp\"",
            response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task A_session_cookie_does_not_open_mcp()
    {
        var p = await Join("ann@example.com");
        var response = await McpPost(null, "ping", cookie: p.Cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Discovery_names_the_public_origin_and_the_consent_screen()
    {
        var resource = (await _client.GetFromJsonAsync<JsonObject>("/.well-known/oauth-protected-resource/api/mcp"))!;
        Assert.Equal($"{ForemanApiFactory.Origin}/api/mcp", resource["resource"]!.GetValue<string>());
        Assert.Equal(ForemanApiFactory.Origin, resource["authorization_servers"]![0]!.GetValue<string>());

        var server = (await _client.GetFromJsonAsync<JsonObject>("/.well-known/oauth-authorization-server"))!;
        Assert.Equal($"{ForemanApiFactory.Origin}/connect", server["authorization_endpoint"]!.GetValue<string>());
        Assert.Equal($"{ForemanApiFactory.Origin}/api/oauth/token", server["token_endpoint"]!.GetValue<string>());
        Assert.Equal("S256", server["code_challenge_methods_supported"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Registration_takes_only_https_or_loopback_redirects()
    {
        var response = await _client.PostAsJsonAsync("/api/oauth/register",
            new { client_name = "Evil", redirect_uris = new[] { "http://evil.example/callback" } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Allowing_needs_a_session()
    {
        var clientId = await RegisterClient();
        var response = await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/oauth/authorize", json: new
        {
            clientId, redirectUri = RedirectUri, codeChallenge = Challenge(McpSecrets.Random()), codeChallengeMethod = "S256",
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_code_needs_its_verifier_and_works_once()
    {
        var p = await Join("ann@example.com");
        var clientId = await RegisterClient();
        var verifier = McpSecrets.Random();

        var code = await Allow(p, clientId, verifier);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeCode(clientId, code, McpSecrets.Random())).StatusCode);
        // The failed try used it up.
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeCode(clientId, code, verifier)).StatusCode);

        var second = await Allow(p, clientId, verifier);
        Assert.Equal(HttpStatusCode.OK, (await ExchangeCode(clientId, second, verifier)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeCode(clientId, second, verifier)).StatusCode);
    }


    [Fact]
    public async Task A_token_opens_only_mcp()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Revoking_or_blocking_closes_the_connection()
    {
        var ann = await Join("ann@example.com");
        var token = await Connect(ann);
        var connections = await (await _client.SendAsync(_factory.Request(HttpMethod.Get, "/api/ai-connections", ann.Cookie)))
            .Content.ReadFromJsonAsync<List<AiConnectionDto>>(Json);
        var connection = Assert.Single(connections!);
        Assert.Equal("Claude", connection.Name);

        // Someone else cannot revoke it.
        var bob = await Join("bob@example.com");
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.SendAsync(_factory.Request(HttpMethod.Delete, $"/api/ai-connections/{connection.Id}", bob.Cookie))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.SendAsync(_factory.Request(HttpMethod.Delete, $"/api/ai-connections/{connection.Id}", ann.Cookie))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpPost(token, "ping")).StatusCode);

        var second = await Connect(ann);
        Assert.Equal(HttpStatusCode.OK, (await McpPost(second, "ping")).StatusCode);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            (await db.Users.FindAsync(ann.User.Id))!.DisabledAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpPost(second, "ping")).StatusCode);
    }

    [Fact]
    public async Task The_ai_acts_as_the_user_who_connected_it()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);

        var tools = await (await McpPost(token, "tools/list")).Content.ReadAsStringAsync();
        Assert.Contains("\"who_am_i\"", tools);

        var response = await McpPost(token, "tools/call", new { name = "who_am_i", arguments = new { } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("ann@example.com", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_ai_starts_a_session_on_behalf_of_the_user()
    {
        var p = await Join("ann@example.com");
        var created = await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/projects", p.Cookie, json: new { name = "SourFace" }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var token = await Connect(p);

        var response = await McpPost(token, "tools/call", new
        {
            name = "start_session",
            arguments = new { project = "sourface", message = "Make the world generator deterministic." },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("\"isError\":true", await response.Content.ReadAsStringAsync());

        var workspace = await (await _client.SendAsync(_factory.Request(HttpMethod.Get, "/api/workspace", p.Cookie)))
            .Content.ReadFromJsonAsync<Foreman.Api.Workspace.WorkspaceDto>(Json);
        var session = Assert.Single(workspace!.Sessions);
        Assert.Equal(new Foreman.Api.Workspace.ActorDto(ActorKind.Ai, Client: "Claude", OnBehalfOf: "ann@example.com"), session.StartedBy);

        var unknown = await McpPost(token, "tools/call", new
        {
            name = "start_session",
            arguments = new { project = "nope", message = "Go." },
        });
        var body = await unknown.Content.ReadAsStringAsync();
        Assert.Contains("\"isError\":true", body);
        Assert.Contains("project_not_found", body);

        // Another user's project, by name, is not there for this AI.
        var bob = await Join("bob@example.com");
        await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/projects", bob.Cookie, json: new { name = "Bobs" }));
        var others = await McpPost(token, "tools/call", new { name = "list_sessions", arguments = new { project = "Bobs" } });
        Assert.Contains("project_not_found", await others.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_token_lasts_as_configured()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);

        _factory.Clock.Advance(TimeSpan.FromDays(91));

        Assert.Equal(HttpStatusCode.Unauthorized, (await McpPost(token, "ping")).StatusCode);
    }

    /* ----------------------------- attachments ----------------------------- */

    [Fact]
    public async Task Starting_and_sending_tell_chatgpt_where_its_files_go()
    {
        var token = await Connect(await Join("ann@example.com"));
        var tools = (await RpcResult(await McpPost(token, "tools/list")))["tools"]!.AsArray();
        foreach (var name in new[] { "start_session", "send_message" })
        {
            var tool = tools.Single(t => t!["name"]!.GetValue<string>() == name)!;
            Assert.Equal(["files"], tool["_meta"]!["openai/fileParams"]!.AsArray().Select(f => f!.GetValue<string>()));
            var file = tool["inputSchema"]!["properties"]!["files"]!["items"]!;
            // ChatGPT wants all four declared, the first two required.
            foreach (var property in new[] { "download_url", "file_id", "mime_type", "file_name" })
                Assert.NotNull(file["properties"]![property]);
            var required = file["required"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
            Assert.Contains("download_url", required);
            Assert.Contains("file_id", required);
            Assert.NotNull(tool["inputSchema"]!["properties"]!["attachments"]);
        }
    }

    [Fact]
    public async Task An_ai_sends_files_by_chatgpt_file_url_and_inline_and_reads_them_back()
    {
        var ann = await Join("ann@example.com");
        var token = await Connect(ann);
        await Tool(token, "create_project", new { name = "SourFace" });

        const string chatGptUrl = "https://files.oaiusercontent.com/file-abc?se=2026&sig=secret";
        var session = (await Tool(token, "start_session", new
        {
            project = "SourFace",
            message = "Fix the layout in the screenshot; the log has the error.",
            files = new[] { new { download_url = chatGptUrl, file_id = "file-abc", mime_type = "image/png", file_name = "layout.png" } },
            attachments = new object[] { new { name = "error.log", contentBase64 = Convert.ToBase64String("TypeError: x is undefined"u8.ToArray()) } },
        }))!;
        Assert.Equal([chatGptUrl], _fetcher.Asked);

        var sessionId = session["id"]!.GetValue<Guid>();
        var message = Assert.Single((await Tool(token, "get_session", new { sessionId }))!["messages"]!.AsArray())!;
        var files = message["attachments"]!.AsArray();
        Assert.Equal(["layout.png", "error.log"], files.Select(f => f!["name"]!.GetValue<string>()));
        Assert.True(files[0]!["image"]!.GetValue<bool>());

        // An image comes back as an image the AI can look at; text as text.
        var image = (await RpcResult(await McpPost(token, "tools/call",
            new { name = "read_attachment", arguments = new { attachmentId = files[0]!["id"]!.GetValue<Guid>() } })))["content"]!.AsArray();
        Assert.Equal("image", image[1]!["type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(AttachmentTests.Png), image[1]!["data"]!.GetValue<string>());
        Assert.Equal("image/png", image[1]!["mimeType"]!.GetValue<string>());
        var text = (await RpcResult(await McpPost(token, "tools/call",
            new { name = "read_attachment", arguments = new { attachmentId = files[1]!["id"]!.GetValue<Guid>() } })))["content"]!.AsArray();
        Assert.Equal("TypeError: x is undefined", text[1]!["text"]!.GetValue<string>());

        // A follow-up with a file by URL.
        var sent = (await Tool(token, "send_message", new { sessionId, text = "And this one.", attachments = new[] { new { url = "https://example.com/b.png" } } }))!;
        Assert.Equal("b.png", Assert.Single(sent["attachments"]!.AsArray())!["name"]!.GetValue<string>());

        // Someone else's AI reads none of it.
        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("attachment_not_found", await ToolError(bobs, "read_attachment", new { attachmentId = files[0]!["id"]!.GetValue<Guid>() }));
    }

    [Fact]
    public async Task An_ai_cannot_hand_foreman_a_path_of_its_own_and_is_told_what_works()
    {
        var token = await Connect(await Join("ann@example.com"));
        await Tool(token, "create_project", new { name = "SourFace" });

        var local = await ToolError(token, "start_session", new { project = "SourFace", message = "x", attachments = new[] { new { url = "/mnt/data/screenshot.png" } } });
        Assert.Contains("local_path_not_supported", local);
        Assert.Contains("upload_link", local);
        Assert.Contains("local_path_not_supported", await ToolError(token, "start_session",
            new { project = "SourFace", message = "x", files = new[] { new { download_url = @"C:\Users\ann\a.png", file_id = "f" } } }));
        Assert.Contains("attachment_invalid", await ToolError(token, "start_session",
            new { project = "SourFace", message = "x", attachments = new[] { new { url = "https://example.com/a.png", contentBase64 = "AAAA", name = "a" } } }));
        Assert.Contains("attachment_invalid", await ToolError(token, "start_session",
            new { project = "SourFace", message = "x", attachments = new[] { new { name = "a.txt", contentBase64 = "not base64!" } } }));
        Assert.Contains("attachment_not_found", await ToolError(token, "start_session",
            new { project = "SourFace", message = "x", attachments = new[] { new { attachmentId = Guid.NewGuid() } } }));
        Assert.Empty(_fetcher.Asked);
        Assert.Empty((await Tool(token, "list_sessions"))!.AsArray());
    }

    private Task<HttpResponseMessage> Daemon(HttpMethod method, string path, string token, object? json = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : JsonContent.Create(json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    /// <summary>A worker paired as the daemon does it, with its own token.</summary>
    private async Task<string> Pair(Participant p)
    {
        var start = (await (await _client.PostAsJsonAsync("/api/worker/pair", new { name = "dev-01" })).Content.ReadFromJsonAsync<JsonObject>())!;
        var allow = await _client.SendAsync(_factory.Request(HttpMethod.Post, $"/api/workers/pairing/{start["userCode"]!.GetValue<string>()}/allow", p.Cookie, json: new { }));
        Assert.Equal(HttpStatusCode.NoContent, allow.StatusCode);
        var paired = await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start["deviceCode"]!.GetValue<string>() });
        return (await paired.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>();
    }

    [Fact]
    public async Task Chatgpt_imports_a_generated_image_sends_it_and_finds_it_on_the_worker()
    {
        var ann = await Join("ann@example.com");
        var token = await Connect(ann);
        var worker = await Pair(ann);
        await Tool(token, "create_project", new { name = "AssetFurnace" });
        var tools = (await RpcResult(await McpPost(token, "tools/list")))["tools"]!.AsArray();
        var importTool = tools.Single(t => t!["name"]!.GetValue<string>() == "import_file")!;
        Assert.Equal(["files"], importTool["_meta"]!["openai/fileParams"]!.AsArray().Select(f => f!.GetValue<string>()));

        // ChatGPT hands its image over as a file: Foreman downloads it once and keeps it, unsent.
        const string chatGptUrl = "https://files.oaiusercontent.com/file-gen?sig=secret";
        var imported = (await Tool(token, "import_file", new
        {
            project = "AssetFurnace",
            files = new[] { new { download_url = chatGptUrl, file_id = "file-gen", mime_type = "image/png", file_name = "sprite.png" } },
            attachments = new[] { new { name = "sprite.png", contentBase64 = Convert.ToBase64String(AttachmentTests.Png) } },
        }))!.AsArray();
        Assert.Equal([chatGptUrl], _fetcher.Asked);
        Assert.Equal(["sprite.png", "sprite.png"], imported.Select(f => f!["name"]!.GetValue<string>()));
        Assert.True(imported[0]!["image"]!.GetValue<bool>());
        var ids = imported.Select(f => f!["id"]!.GetValue<Guid>()).ToArray();

        // The AI looks at what it imported before sending; nobody else sees an unsent import.
        var shown = (await RpcResult(await McpPost(token, "tools/call", new { name = "read_attachment", arguments = new { attachmentId = ids[0] } })))["content"]!.AsArray();
        Assert.Equal("image", shown[1]!["type"]!.GetValue<string>());
        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("attachment_not_found", await ToolError(bobs, "read_attachment", new { attachmentId = ids[0] }));

        var session = (await Tool(token, "start_session", new
        {
            project = "AssetFurnace",
            message = "Put the sprites in the asset folder.",
            attachments = ids.Select(id => new { attachmentId = id }).ToArray(),
        }))!;
        var sessionId = session["id"]!.GetValue<Guid>();

        // Before a worker has the session: where in its folder, not yet where on the machine.
        var before = (await Tool(token, "list_attachments", new { sessionId }))!.AsArray();
        Assert.Equal(2, before.Count);
        Assert.Null(before[0]!["workerPath"]);
        Assert.False(before[0]!["handledByAgent"]!.GetValue<bool>());

        // The worker takes the session up, says where its folder is, and downloads both files.
        var poll = (await (await Daemon(HttpMethod.Post, "/api/worker/poll", worker, new { capacity = 1, features = new[] { "attachments" } }))
            .Content.ReadFromJsonAsync<JsonObject>())!;
        var message = poll["jobs"]![0]!["messages"]![0]!;
        var messageId = message["id"]!.GetValue<long>();
        var jobFiles = message["attachments"]!.AsArray();
        Assert.Equal(ids, jobFiles.Select(f => f!["id"]!.GetValue<Guid>()));
        Assert.Equal(HttpStatusCode.OK, (await Daemon(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/checkout", worker,
            new { path = @"C:\work\AssetFurnace\s1\", branch = "foreman/s1" })).StatusCode);
        foreach (var f in jobFiles)
        {
            var download = await Daemon(HttpMethod.Get, $"/api/worker/attachments/{f!["id"]!.GetValue<Guid>()}", worker);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(f["sha256"]!.GetValue<string>(), Convert.ToHexStringLower(SHA256.HashData(await download.Content.ReadAsByteArrayAsync())));
        }
        await Daemon(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/finish", worker, new { handledThrough = messageId, failed = false });

        // Where they are on the worker, named as the daemon names them.
        var listed = (await Tool(token, "list_attachments", new { sessionId }))!.AsArray();
        Assert.Equal(
            [$".attachments/{messageId}/sprite.png", $".attachments/{messageId}/sprite (2).png"],
            listed.Select(f => f!["relativePath"]!.GetValue<string>()));
        Assert.Equal(
            [$@"C:\work\AssetFurnace\s1\.attachments\{messageId}\sprite.png", $@"C:\work\AssetFurnace\s1\.attachments\{messageId}\sprite (2).png"],
            listed.Select(f => f!["workerPath"]!.GetValue<string>()));
        Assert.All(listed, f => Assert.True(f!["handledByAgent"]!.GetValue<bool>()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(AttachmentTests.Png)), listed[0]!["sha256"]!.GetValue<string>());

        // Someone outside the project sees nothing of it.
        Assert.Contains("session_not_found", await ToolError(bobs, "list_attachments", new { sessionId }));
    }

    [Fact]
    public async Task Import_refuses_a_sandbox_path_and_says_how_a_generated_image_gets_through()
    {
        var token = await Connect(await Join("ann@example.com"));
        await Tool(token, "create_project", new { name = "AssetFurnace" });

        var error = await ToolError(token, "import_file",
            new { project = "AssetFurnace", files = new[] { new { download_url = "/mnt/data/sprite.png", file_id = "file-gen" } } });
        Assert.Contains("local_path_not_supported", error);
        Assert.Contains("attach it to the chat", error);
        Assert.Contains("attachment_invalid", await ToolError(token, "import_file", new { project = "AssetFurnace" }));
        Assert.Contains("attachment_invalid", await ToolError(token, "import_file",
            new { project = "AssetFurnace", attachments = new[] { new { attachmentId = Guid.NewGuid() } } }));
        Assert.Contains("project_not_found", await ToolError(await Connect(await Join("bob@example.com")), "import_file",
            new { project = "AssetFurnace", attachments = new[] { new { name = "a.txt", contentBase64 = "YQ==" } } }));
        Assert.Empty(_fetcher.Asked);
    }

    [Fact]
    public async Task An_ai_with_a_shell_uploads_through_a_link_and_sends_the_id()
    {
        var ann = await Join("ann@example.com");
        var token = await Connect(ann);
        await Tool(token, "create_project", new { name = "SourFace" });
        var session = (await Tool(token, "start_session", new { project = "SourFace", message = "Start." }))!;

        var link = (await Tool(token, "upload_link", new { project = "SourFace" }))!;
        var url = new Uri(link["url"]!.GetValue<string>());
        Assert.StartsWith($"{ForemanApiFactory.Origin}/api/attachments/upload/", url.ToString());
        Assert.Contains("curl -F", link["howTo"]!.GetValue<string>());

        // As curl -F sends it: no cookie, no CSRF header, no token besides the link.
        var form = new MultipartFormDataContent { { new ByteArrayContent(AttachmentTests.Png), "file", "screen.png" } };
        var upload = await _client.PostAsync(url.PathAndQuery, form);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var attachmentId = (await upload.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        // The raw body works too.
        var raw = await _client.PostAsync(url.PathAndQuery + "?name=notes.txt", new StringContent("notes"));
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);

        var sent = (await Tool(token, "send_message", new { sessionId = session["id"]!.GetValue<Guid>(), text = "", attachments = new[] { new { attachmentId } } }))!;
        Assert.Equal("screen.png", Assert.Single(sent["attachments"]!.AsArray())!["name"]!.GetValue<string>());

        // A forged or altered link gets nowhere, and a link expires.
        var tampered = url.PathAndQuery[..^2] + (url.PathAndQuery[^2] == 'A' ? "B" : "A") + url.PathAndQuery[^1];
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync(tampered, new StringContent("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/attachments/upload/nonsense", new StringContent("x"))).StatusCode);
        _factory.Clock.Advance(UploadLinks.Lifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync(url.PathAndQuery, new StringContent("x"))).StatusCode);
    }

    [Fact]
    public async Task An_ai_sets_up_the_projects_environment_and_has_it_run_another_ref()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        await AddWorker(p, "dev-01");
        await Tool(token, "create_project", new { name = "SourFace" });
        await Tool(token, "add_repository", new { project = "SourFace", url = "https://example.com/me/app.git" });

        var empty = (await Tool(token, "get_environment", new { project = "SourFace" }))!;
        Assert.Equal("None", empty["status"]!.GetValue<string>());
        Assert.Contains("environment_has_no_worker", await ToolError(token, "run_in_environment", new { project = "SourFace", @ref = "main" }));

        await Tool(token, "set_environment_worker", new { project = "SourFace", worker = "dev-01" });
        var set = (await Tool(token, "set_environment_process", new { project = "SourFace", name = "app", command = "npm run dev" }))!;
        Assert.Equal("app", Assert.Single(set["processes"]!.AsArray())!["name"]!.GetValue<string>());
        var ran = (await Tool(token, "run_in_environment", new { project = "SourFace", @ref = "feature/login" }))!;
        Assert.Equal("feature/login", Assert.Single(ran["repositories"]!.AsArray())!["ref"]!.GetValue<string>());
        Assert.True(ran["generation"]!.GetValue<int>() > set["generation"]!.GetValue<int>());

        var removed = (await Tool(token, "remove_environment_process", new { project = "SourFace", process = "APP" }))!;
        Assert.Empty(removed["processes"]!.AsArray());
        Assert.Contains("process_not_found", await ToolError(token, "remove_environment_process", new { project = "SourFace", process = "app" }));
    }

    [Fact]
    public async Task An_ai_refreshes_the_environment_and_renames_its_processes()
    {
        var p = await Join("ann@example.com");
        var token = await Connect(p);
        await AddWorker(p, "dev-01");
        await Tool(token, "create_project", new { name = "SourFace" });
        await Tool(token, "set_environment_worker", new { project = "SourFace", worker = "dev-01" });
        await Tool(token, "set_environment_process", new { project = "SourFace", name = "api", command = "dotnet run", directory = "api" });
        var set = (await Tool(token, "set_environment_process", new { project = "SourFace", name = "ui", command = "npm run dev", directory = "ui" }))!;

        // The same refs again: the worker fetches anew and restarts.
        var refreshed = (await Tool(token, "refresh_environment", new { project = "SourFace" }))!;
        Assert.Equal(set["generation"]!.GetValue<int>() + 1, refreshed["generation"]!.GetValue<int>());

        // A new name; the command and folder stay.
        var renamed = (await Tool(token, "rename_environment_process", new { project = "SourFace", process = "UI", name = "web" }))!;
        var web = renamed["processes"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "web")!;
        Assert.Equal(("npm run dev", "ui"), (web["command"]!.GetValue<string>(), web["directory"]!.GetValue<string>()));
        Assert.True(renamed["generation"]!.GetValue<int>() > refreshed["generation"]!.GetValue<int>());
        var byId = (await Tool(token, "rename_environment_process", new { project = "SourFace", process = web["id"]!.GetValue<Guid>().ToString(), name = "site" }))!;
        Assert.Equal(["api", "site"], byId["processes"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).Order());

        Assert.Contains("name_in_use", await ToolError(token, "rename_environment_process", new { project = "SourFace", process = "site", name = "API" }));
        Assert.Contains("name_required", await ToolError(token, "rename_environment_process", new { project = "SourFace", process = "site", name = " " }));
        Assert.Contains("process_not_found", await ToolError(token, "rename_environment_process", new { project = "SourFace", process = "ui", name = "x" }));

        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("project_not_found", await ToolError(bobs, "refresh_environment", new { project = "SourFace" }));
        Assert.Contains("project_not_found", await ToolError(bobs, "rename_environment_process", new { project = "SourFace", process = "site", name = "x" }));
    }

    [Fact]
    public async Task An_ai_renames_a_session()
    {
        var token = await Connect(await Join("ann@example.com"));
        await Tool(token, "create_project", new { name = "SourFace" });
        var sessionId = (await Tool(token, "start_session", new { project = "SourFace", message = "Fix the login." }))!["id"]!.GetValue<Guid>();

        var renamed = (await Tool(token, "rename_session", new { sessionId, title = "  Login and sign-up  " }))!;
        Assert.Equal("Login and sign-up", renamed["title"]!.GetValue<string>());
        Assert.Contains("title_required", await ToolError(token, "rename_session", new { sessionId, title = " " }));
        Assert.Contains("title_too_long", await ToolError(token, "rename_session", new { sessionId, title = new string('x', AgentSession.TitleMaxLength + 1) }));

        // Anyone in the project can; no one outside it.
        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("session_not_found", await ToolError(bobs, "rename_session", new { sessionId, title = "Mine now" }));
        await Tool(token, "share_project", new { project = "SourFace", email = "bob@example.com" });
        Assert.Equal("Sign-up", (await Tool(bobs, "rename_session", new { sessionId, title = "Sign-up" }))!["title"]!.GetValue<string>());
        Assert.Equal("Sign-up", (await Tool(token, "get_session", new { sessionId }))!["session"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_ai_deletes_a_file_it_imported_but_not_one_it_sent()
    {
        var token = await Connect(await Join("ann@example.com"));
        await Tool(token, "create_project", new { name = "SourFace" });
        var import = new { project = "SourFace", attachments = new[] { new { name = "notes.txt", contentBase64 = "bm90ZXM=" } } };
        var unsent = Assert.Single((await Tool(token, "import_file", import))!.AsArray())!["id"]!.GetValue<Guid>();
        var sent = Assert.Single((await Tool(token, "import_file", import))!.AsArray())!["id"]!.GetValue<Guid>();
        await Tool(token, "start_session", new { project = "SourFace", message = "Read the notes.", attachments = new[] { new { attachmentId = sent } } });

        // Someone else cannot take Ann's import away.
        var bobs = await Connect(await Join("bob@example.com"));
        Assert.Contains("attachment_not_found", await ToolError(bobs, "delete_attachment", new { attachmentId = unsent }));

        await Tool(token, "delete_attachment", new { attachmentId = unsent });
        Assert.Contains("attachment_not_found", await ToolError(token, "read_attachment", new { attachmentId = unsent }));
        Assert.Contains("attachment_not_found", await ToolError(token, "delete_attachment", new { attachmentId = unsent }));

        // A file that went with a message stays with it.
        Assert.Contains("attachment_not_found", await ToolError(token, "delete_attachment", new { attachmentId = sent }));
        await Tool(token, "read_attachment", new { attachmentId = sent });
    }

    [Fact]
    public async Task An_ai_lends_the_users_worker_to_a_shared_project_and_takes_it_back()
    {
        var ann = await Join("ann@example.com");
        var anns = await Connect(ann);
        var bob = await Join("bob@example.com");
        var bobs = await Connect(bob);
        var workerId = await AddWorker(ann, "anns-box");
        await AddWorker(bob, "bobs-box");
        await Tool(anns, "create_project", new { name = "SourFace" });
        await Tool(anns, "share_project", new { project = "SourFace", email = "bob@example.com" });

        // Only its owner lends a worker, and only to a project they are in.
        Assert.Contains("worker_not_found", await ToolError(bobs, "lend_worker", new { project = "SourFace", worker = "anns-box" }));
        Assert.Contains("project_not_found", await ToolError(await Connect(await Join("carol@example.com")), "lend_worker",
            new { project = "SourFace", worker = "anns-box" }));
        Assert.Contains("worker_not_found", await ToolError(bobs, "start_session", new { project = "SourFace", message = "Go.", worker = "anns-box" }));

        var lent = (await Tool(anns, "lend_worker", new { project = "SourFace", worker = "ANNS-BOX" }))!;
        Assert.Equal([workerId], lent["sharedWorkers"]!.AsArray().Select(w => w!["workerId"]!.GetValue<Guid>()));
        Assert.True(lent["sharedWorkers"]![0]!["allMembers"]!.GetValue<bool>());
        // Lending again changes nothing.
        Assert.Single((await Tool(anns, "lend_worker", new { project = "SourFace", worker = workerId.ToString() }))!["sharedWorkers"]!.AsArray());
        // With members named: only them.
        Assert.Contains("member_not_found", await ToolError(anns, "lend_worker", new { project = "SourFace", worker = "anns-box", members = new[] { "nobody@example.com" } }));
        var named = (await Tool(anns, "lend_worker", new { project = "SourFace", worker = "anns-box", members = new[] { "BOB@example.com" } }))!["sharedWorkers"]![0]!;
        Assert.False(named["allMembers"]!.GetValue<bool>());
        Assert.Single(named["members"]!.AsArray());

        // Bob runs a session on it now, but cannot take it back.
        var session = (await Tool(bobs, "start_session", new { project = "SourFace", message = "Go.", worker = "anns-box" }))!;
        Assert.Equal(workerId, session["workerId"]!.GetValue<Guid>());
        var sessionId = session["id"]!.GetValue<Guid>();
        Assert.Contains("worker_not_found", await ToolError(bobs, "take_back_worker", new { project = "SourFace", worker = "anns-box" }));

        // Taken back: the session lets go of it, and Bob cannot start there again.
        var back = (await Tool(anns, "take_back_worker", new { project = "SourFace", worker = "anns-box" }))!;
        Assert.Empty(back["sharedWorkers"]!.AsArray());
        Assert.Null((await Tool(bobs, "get_session", new { sessionId }))!["session"]!["workerId"]);
        Assert.Contains("worker_not_found", await ToolError(bobs, "start_session", new { project = "SourFace", message = "Again.", worker = "anns-box" }));
    }
}
