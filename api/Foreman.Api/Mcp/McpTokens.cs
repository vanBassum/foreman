using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Mcp;

public sealed class McpOptions
{
    public const string Section = "Mcp";

    /// <summary>How long a connection lasts; then the AI client signs in again (OAuth, in the browser).</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromDays(90);

}

public static class McpSecrets
{
    /// <summary>An access token: "foreman_" and 256 random bits.</summary>
    public static string NewToken() => "foreman_" + Random();

    /// <summary>256 random bits, base64url (authorization codes, client ids).</summary>
    public static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    // A plain SHA-256 is enough: tokens and codes are 256 random bits, not passwords.
    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
}

/// <summary>
/// "Authorization: Bearer foreman_…": an AI client's token from the OAuth flow
/// (<see cref="McpOAuthEndpoints"/>). Only the MCP endpoint takes this scheme;
/// everywhere else a token counts for nothing. The principal is the same as a
/// session's, rebuilt from the database on every request, so a blocked user's
/// AI is out at once.
/// </summary>
public sealed class McpTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ForemanDbContext db,
    TimeProvider clock)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpToken";

    /// <summary>The connection (<see cref="McpToken"/>) a request comes in on.</summary>
    public const string ConnectionIdClaim = "foreman:ai_connection";

    /// <summary>The AI client's name, as the user allowed it ("Claude").</summary>
    public const string ConnectionNameClaim = "foreman:ai_name";
    private const string BearerPrefix = "Bearer ";

    // A 401 points the client at the protected resource metadata, where it finds
    // the authorization server and starts the OAuth flow (MCP authorization).
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{McpOAuthEndpoints.ResourceMetadataUrl(Context)}\"";
        return Task.CompletedTask;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var hash = McpSecrets.Hash(header[BearerPrefix.Length..].Trim());
        var now = clock.GetUtcNow().UtcDateTime;
        var token = await db.McpTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash && t.ExpiresAt > now && t.User.DisabledAt == null)
            .Select(t => new { t.Id, t.Name, t.User })
            .SingleOrDefaultAsync(Context.RequestAborted);
        if (token is null)
            return AuthenticateResult.Fail("Invalid or expired access token.");

        await db.McpTokens.Where(t => t.Id == token.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), Context.RequestAborted);

        var principal = ForemanClaims.CreatePrincipal(token.User, SchemeName);
        ((ClaimsIdentity)principal.Identity!).AddClaims([
            new Claim(ConnectionIdClaim, token.Id.ToString()),
            new Claim(ConnectionNameClaim, token.Name),
        ]);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
}
