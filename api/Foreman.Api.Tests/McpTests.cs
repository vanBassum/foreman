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

    /* -------------------------------- tests ------------------------------- */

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
