using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Mcp;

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

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public McpTests() => _client = _factory.CreateClient();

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
}
