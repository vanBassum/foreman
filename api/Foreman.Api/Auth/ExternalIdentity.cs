using System.Security.Claims;

namespace Foreman.Api.Auth;

/// <summary>
/// What the OpenID Connect provider told us about the person who signed in.
/// <see cref="Issuer"/> and <see cref="Subject"/> together identify them.
/// </summary>
public sealed record ExternalIdentity(
    string Issuer,
    string Subject,
    string? Email,
    bool EmailVerified,
    string? DisplayName)
{
    public const int IssuerMaxLength = 500;
    public const int SubjectMaxLength = 255;

    /// <summary>
    /// Reads the validated ID token claims (inbound claim mapping is off, so the
    /// names are the OIDC ones). The issuer is the one the token handler checked
    /// the token against, which it records on every claim.
    /// </summary>
    public static ExternalIdentity? FromPrincipal(ClaimsPrincipal? principal)
    {
        var subjectClaim = principal?.FindFirst("sub");
        if (subjectClaim is null) return null;

        var subject = subjectClaim.Value;
        var issuer = subjectClaim.Issuer;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > SubjectMaxLength) return null;
        if (string.IsNullOrWhiteSpace(issuer) || issuer == ClaimsIdentity.DefaultIssuer || issuer.Length > IssuerMaxLength) return null;

        var email = principal!.FindFirstValue("email");
        var verified = string.Equals(principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase);
        var name = principal.FindFirstValue("name");

        return new ExternalIdentity(issuer, subject, email, verified, name);
    }
}
