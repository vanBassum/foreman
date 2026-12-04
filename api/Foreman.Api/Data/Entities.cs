namespace Foreman.Api.Data;

// All timestamps are UTC (timestamptz in PostgreSQL).

public sealed class User
{
    public Guid Id { get; set; }
    public required string Email { get; set; }
    public required string NormalizedEmail { get; set; }
    public string? DisplayName { get; set; }
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>Set when an admin blocks the account. A disabled user has no sessions and cannot sign in.</summary>
    public DateTime? DisabledAt { get; set; }

    public List<ExternalLogin> Logins { get; set; } = [];
}

/// <summary>
/// Binds an OpenID Connect identity to a user: the token's issuer and subject,
/// which together are unique and never change. Never the e-mail address: an
/// address can change hands, a subject cannot.
/// </summary>
public sealed class ExternalLogin
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    /// <summary>The <c>iss</c> of the ID token, e.g. "https://login.example.nl/application/o/foreman/".</summary>
    public required string Issuer { get; set; }
    public required string Subject { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// A signed-in browser. The cookie carries a random key; only its SHA-256 hash
/// is stored, so a database leak does not yield usable sessions. Deleting the
/// row ends the session immediately.
/// </summary>
public sealed class UserSession
{
    public required byte[] KeyHash { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime RenewedAt { get; set; }
    public DateTime IdleExpiresAt { get; set; }
    public DateTime AbsoluteExpiresAt { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }

    /// <summary>
    /// The provider's ID token from the sign-in, for the id_token_hint when this
    /// session signs out at the provider too (OIDC RP-Initiated Logout).
    /// </summary>
    public string? IdToken { get; set; }
}

public sealed class AuditEvent
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public required string Type { get; set; }
    public Guid? UserId { get; set; }
    public string? Email { get; set; }
    public string? IpAddress { get; set; }
    public string? Detail { get; set; }
}

/// <summary>
/// An AI client (Claude, ChatGPT, an editor) that registered itself to connect
/// over MCP (OAuth dynamic client registration). Public client: no secret.
/// Registering gives no access; a user allowing it on the consent screen does.
/// </summary>
public sealed class McpClient
{
    public const int NameMaxLength = 100;

    /// <summary>256 random bits, base64url.</summary>
    public required string Id { get; set; }
    public required string Name { get; set; }

    /// <summary>JSON array of the redirect URIs it registered; a code only goes to one of these.</summary>
    public required string RedirectUris { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A one-time OAuth authorization code: a user allowed a client; the client exchanges it for a token within minutes.</summary>
public sealed class McpAuthorizationCode
{
    /// <summary>SHA-256 of the code; the code itself is never stored.</summary>
    public required byte[] CodeHash { get; set; }
    public required string ClientId { get; set; }
    public Guid UserId { get; set; }
    public required string RedirectUri { get; set; }

    /// <summary>PKCE S256: base64url SHA-256 of the verifier the client keeps.</summary>
    public required string CodeChallenge { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// An AI client's access for one user over MCP, with that user's rights. The user sees and revokes it under Your AI in the menu.
/// </summary>
public sealed class McpToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public User User { get; set; } = null!;
    public required string ClientId { get; set; }

    /// <summary>The client's name when it was allowed, as the user saw it.</summary>
    public required string Name { get; set; }

    /// <summary>SHA-256 of the token; the token itself is never stored.</summary>
    public required byte[] TokenHash { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}
