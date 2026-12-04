using Microsoft.AspNetCore.Authentication;

namespace Foreman.Api.Auth;

/// <summary>
/// Local development only: signs the browser in as a fixed test user, so Foreman
/// can be run without setting up an OpenID Connect provider (Authentik). The user
/// goes through the same admission and gets the same server-side session as after
/// a real sign-in, as an identity of its own issuer. Active only when
/// Auth:DevLogin:Enabled is set and the environment is Development; startup fails
/// when it is enabled anywhere else.
/// </summary>
public static class DevLogin
{
    /// <summary>The issuer of dev identities; no real provider can have it.</summary>
    public const string Issuer = "urn:foreman:dev-login";

    public static bool IsActive(AuthSettings settings, IHostEnvironment env) =>
        settings.DevLogin.Enabled && env.IsDevelopment();

    public static async Task<IResult> SignInAsync(HttpContext http, AuthSettings.DevLoginSettings dev, string returnUrl)
    {
        var identity = new ExternalIdentity(Issuer, dev.Email, dev.Email, EmailVerified: true, dev.DisplayName);
        var admission = http.RequestServices.GetRequiredService<AdmissionService>();
        var result = await admission.AdmitAsync(identity, http.RequestAborted);
        if (result.User is null)
            return Results.Redirect($"/login?error={Uri.EscapeDataString(result.DenialReason!)}");

        await http.SignInAsync(
            DbTicketStore.Scheme,
            ForemanClaims.CreatePrincipal(result.User, DbTicketStore.Scheme),
            new AuthenticationProperties { IsPersistent = true });
        return Results.Redirect(returnUrl);
    }
}
