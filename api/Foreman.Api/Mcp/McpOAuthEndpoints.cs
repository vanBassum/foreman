using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Security;

namespace Foreman.Api.Mcp;

public sealed record McpClientDto(string ClientId, string ClientName, IReadOnlyList<string> RedirectUris);

/// <summary>The signed-in user allowed the client on the consent screen.</summary>
public sealed record McpAuthorizeDto(string ClientId, string RedirectUri, string CodeChallenge, string CodeChallengeMethod, string? State);

public sealed record McpAuthorizeResultDto(string RedirectUrl);

public sealed record McpClientRegistration(
    [property: JsonPropertyName("client_name")] string? ClientName,
    [property: JsonPropertyName("redirect_uris")] string[]? RedirectUris);

/// <summary>
/// The OAuth 2.1 authorization server an AI client uses to connect, per the MCP
/// authorization spec: discovery (RFC 9728, RFC 8414), dynamic client
/// registration (RFC 7591) for public clients, authorization code with PKCE
/// (S256) only. The authorization endpoint is the UI's consent screen
/// (/connect): there the user signs in as always and allows the
/// client. The token is an <see cref="McpToken"/>.
/// </summary>
public static class McpOAuthEndpoints
{
    public const string McpPath = "/api/mcp";
    public const string RegisterPath = "/api/oauth/register";
    public const string TokenPath = "/api/oauth/token";
    private const string ConsentPath = "/connect";
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StaleClientAge = TimeSpan.FromDays(1);

    private const int MaxRequestBytes = 16 * 1024;
    private const int MaxRedirectUris = 5;
    private const int MaxRedirectUriLength = 2000;

    /// <summary>The origin clients reach Foreman on (Auth:PublicOrigin), never the Host header.</summary>
    private static string Origin(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<AuthSettings>>().Value.PublicOrigin;

    public static string ResourceMetadataUrl(HttpContext context) =>
        $"{Origin(context)}/.well-known/oauth-protected-resource{McpPath}";

    public static IEndpointRouteBuilder MapMcpOAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // Discovery: the path-specific and the root form of the resource metadata.
        app.MapGet("/.well-known/oauth-protected-resource" + McpPath, ProtectedResourceMetadata).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/.well-known/oauth-protected-resource", ProtectedResourceMetadata).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/.well-known/oauth-authorization-server", AuthorizationServerMetadata).AllowAnonymous().ExcludeFromDescription();

        // Called by the AI client itself, without a session: OAuth's own wire
        // format. Exempt from the CSRF check (CsrfProtectionMiddleware), so they
        // must never read the session cookie.
        app.MapPost(RegisterPath, Register)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .ExcludeFromDescription();
        app.MapPost(TokenPath, Token)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
            .ExcludeFromDescription();

        // Called by the consent screen, in the user's session.
        var oauth = app.MapGroup("/api/oauth").WithTags("AI");
        oauth.MapGet("/clients/{clientId}", GetClient).WithName("Mcp_Client");
        oauth.MapPost("/authorize", Authorize).WithName("Mcp_Authorize");

        return app;
    }

    private static IResult ProtectedResourceMetadata(HttpContext context) => Results.Json(new Dictionary<string, object>
    {
        ["resource"] = Origin(context) + McpPath,
        ["authorization_servers"] = new[] { Origin(context) },
        ["bearer_methods_supported"] = new[] { "header" },
        ["resource_name"] = "Foreman",
    });

    private static IResult AuthorizationServerMetadata(HttpContext context)
    {
        var origin = Origin(context);
        return Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = origin,
            ["authorization_endpoint"] = origin + ConsentPath,
            ["token_endpoint"] = origin + TokenPath,
            ["registration_endpoint"] = origin + RegisterPath,
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
        });
    }

    private static async Task<IResult> Register(McpClientRegistration request, ForemanDbContext db, TimeProvider clock)
    {
        var redirectUris = request.RedirectUris ?? [];
        if (redirectUris.Length is 0 or > MaxRedirectUris)
            return OAuthError("invalid_redirect_uri", $"Register 1 to {MaxRedirectUris} redirect URIs.");
        if (!redirectUris.All(IsAllowedRedirectUri))
            return OAuthError("invalid_redirect_uri",
                $"Redirect URIs must be https, or http on localhost, and at most {MaxRedirectUriLength} characters.");

        // Anyone may register, so registrations nobody allowed within a day go.
        var stale = clock.GetUtcNow().UtcDateTime - StaleClientAge;
        await db.McpClients
            .Where(c => c.CreatedAt < stale && !db.McpTokens.Any(t => t.ClientId == c.Id))
            .ExecuteDeleteAsync();

        var name = string.IsNullOrWhiteSpace(request.ClientName) ? "AI client" : request.ClientName.Trim();
        var client = new McpClient
        {
            Id = McpSecrets.Random(),
            Name = name.Length > McpClient.NameMaxLength ? name[..McpClient.NameMaxLength] : name,
            RedirectUris = JsonSerializer.Serialize(redirectUris),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.McpClients.Add(client);
        await db.SaveChangesAsync();

        return Results.Json(new Dictionary<string, object>
        {
            ["client_id"] = client.Id,
            ["client_id_issued_at"] = new DateTimeOffset(client.CreatedAt).ToUnixTimeSeconds(),
            ["client_name"] = client.Name,
            ["redirect_uris"] = redirectUris,
            ["grant_types"] = new[] { "authorization_code" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = "none",
        }, statusCode: StatusCodes.Status201Created);
    }

    // https anywhere; plain http only back to this machine (a CLI's local callback).
    private static bool IsAllowedRedirectUri(string uri) =>
        uri.Length <= MaxRedirectUriLength
        && Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && string.IsNullOrEmpty(parsed.Fragment)
        && (parsed.Scheme == Uri.UriSchemeHttps || (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback));

    private static string[] RedirectUrisOf(McpClient client) =>
        JsonSerializer.Deserialize<string[]>(client.RedirectUris) ?? [];

    private static async Task<IResult> GetClient(string clientId, ForemanDbContext db)
    {
        var client = await db.McpClients.FindAsync(clientId);
        return client is null
            ? Results.NotFound()
            : Results.Ok(new McpClientDto(client.Id, client.Name, RedirectUrisOf(client)));
    }

    private static async Task<IResult> Authorize(McpAuthorizeDto request, HttpContext http, ForemanDbContext db, TimeProvider clock)
    {
        var client = await db.McpClients.FindAsync(request.ClientId);
        if (client is null || !RedirectUrisOf(client).Contains(request.RedirectUri))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "unknown_client");
        // RFC 7636: a challenge is the base64url SHA-256 of a 43 to 128 character verifier.
        if (request.CodeChallengeMethod != "S256" || request.CodeChallenge is not { Length: 43 })
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "pkce_required");

        var code = McpSecrets.Random();
        db.McpAuthorizationCodes.Add(new McpAuthorizationCode
        {
            CodeHash = McpSecrets.Hash(code),
            ClientId = client.Id,
            UserId = http.User.GetUserId()!.Value,
            RedirectUri = request.RedirectUri,
            CodeChallenge = request.CodeChallenge,
            ExpiresAt = clock.GetUtcNow().UtcDateTime + CodeLifetime,
        });
        await db.SaveChangesAsync();

        var query = $"code={Uri.EscapeDataString(code)}";
        if (request.State is not null) query += $"&state={Uri.EscapeDataString(request.State)}";
        var separator = request.RedirectUri.Contains('?') ? '&' : '?';
        return Results.Ok(new McpAuthorizeResultDto($"{request.RedirectUri}{separator}{query}"));
    }

    private static async Task<IResult> Token(HttpRequest request, ForemanDbContext db, TimeProvider clock,
        IOptions<McpOptions> options, AuditLog audit)
    {
        if (!request.HasFormContentType)
            return OAuthError("invalid_request", "Expected application/x-www-form-urlencoded.");
        var form = await request.ReadFormAsync();
        if (form["grant_type"] != "authorization_code")
            return OAuthError("unsupported_grant_type", "Only authorization_code is supported.");

        string code = form["code"].ToString(), clientId = form["client_id"].ToString();
        string redirectUri = form["redirect_uri"].ToString(), verifier = form["code_verifier"].ToString();
        if (code.Length == 0 || clientId.Length == 0 || redirectUri.Length == 0 || verifier.Length == 0)
            return OAuthError("invalid_request", "code, client_id, redirect_uri and code_verifier are required.");

        var now = clock.GetUtcNow().UtcDateTime;
        await db.McpAuthorizationCodes.Where(c => c.ExpiresAt < now).ExecuteDeleteAsync();

        // Single use: the code is gone after this, whether the exchange succeeds or not.
        var hash = McpSecrets.Hash(code);
        var stored = await db.McpAuthorizationCodes.AsNoTracking().SingleOrDefaultAsync(c => c.CodeHash == hash);
        if (stored is null || await db.McpAuthorizationCodes.Where(c => c.CodeHash == hash).ExecuteDeleteAsync() == 0)
            return OAuthError("invalid_grant", "Unknown, used or expired code.");
        if (stored.ClientId != clientId || stored.RedirectUri != redirectUri || !PkceMatches(verifier, stored.CodeChallenge))
            return OAuthError("invalid_grant", "The code does not match this client, redirect URI or code verifier.");

        var user = await db.Users.SingleAsync(u => u.Id == stored.UserId);
        if (user.DisabledAt is not null)
            return OAuthError("invalid_grant", "This account is blocked.");

        var client = await db.McpClients.SingleAsync(c => c.Id == clientId);
        var token = McpSecrets.NewToken();
        var lifetime = options.Value.TokenLifetime;
        db.McpTokens.Add(new McpToken
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            ClientId = client.Id,
            Name = client.Name,
            TokenHash = McpSecrets.Hash(token),
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        });
        audit.Add(AuditTypes.AiConnected, user.Id, user.Email, client.Name);
        await db.SaveChangesAsync();

        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return Results.Json(new Dictionary<string, object>
        {
            ["access_token"] = token,
            ["token_type"] = "Bearer",
            ["expires_in"] = (long)lifetime.TotalSeconds,
        });
    }

    private static bool PkceMatches(string verifier, string challenge) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            Encoding.ASCII.GetBytes(challenge));

    private static IResult OAuthError(string error, string description) => Results.Json(
        new Dictionary<string, string> { ["error"] = error, ["error_description"] = description },
        statusCode: StatusCodes.Status400BadRequest);
}
