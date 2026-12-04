namespace Foreman.Api.Auth;

/// <summary>The "Auth" configuration section.</summary>
public sealed class AuthSettings
{
    public const string Section = "Auth";

    /// <summary>
    /// The origin the browser sees, e.g. "https://foreman.example.nl" (no path, no
    /// trailing slash). UI and API share it: the API lives under /api. Used for
    /// the OAuth redirect URI and to check the Origin of state-changing requests.
    /// </summary>
    public string PublicOrigin { get; set; } = "";

    /// <summary>
    /// The verified address that becomes the first admin, as long as no active
    /// admin exists. Gives no rights once an admin exists.
    /// </summary>
    public string? BootstrapAdminEmail { get; set; }

    /// <summary>A session ends after this long without requests (sliding, renewed after half of it).</summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromHours(8);

    /// <summary>A session ends this long after sign-in, however active.</summary>
    public TimeSpan SessionAbsoluteLifetime { get; set; } = TimeSpan.FromDays(7);

    public OidcSettings Oidc { get; set; } = new();

    public DevLoginSettings DevLogin { get; set; } = new();

    /// <summary>
    /// Local development only: sign in as a fixed test user without a provider
    /// (see <see cref="Auth.DevLogin"/>). Startup fails when enabled outside Development.
    /// </summary>
    public sealed class DevLoginSettings
    {
        public bool Enabled { get; set; }
        public string Email { get; set; } = "dev@foreman.localhost";
        public string DisplayName { get; set; } = "Dev User";
    }

    /// <summary>
    /// The OpenID Connect provider that signs people in (Authentik). It decides
    /// who may open Foreman at all; Foreman decides what they may do in it.
    /// </summary>
    public sealed class OidcSettings
    {
        /// <summary>The issuer, e.g. "https://login.example.nl/application/o/foreman/"; its discovery document is read from there.</summary>
        public string? Authority { get; set; }
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Authority)
            && !string.IsNullOrWhiteSpace(ClientId)
            && !string.IsNullOrWhiteSpace(ClientSecret);
    }

    public static bool IsValidOrigin(string? origin, bool requireHttps)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && (requireHttps || uri.Scheme != Uri.UriSchemeHttp)) return false;
        // Exactly scheme://host[:port], nothing after it.
        return origin == uri.GetLeftPart(UriPartial.Authority);
    }
}
