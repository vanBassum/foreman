using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Security;

namespace Foreman.Api.Endpoints;

public sealed record MeDto(Guid Id, string Email, string DisplayName, bool IsAdmin);

/// <summary>Where the browser goes next to sign out at the provider too; null when it cannot (Foreman only).</summary>
public sealed record LogoutDto(string? EndSessionUrl);

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        // Starts the sign-in. A browser navigation, not a fetch: the
        // response is a redirect to the provider (Authentik). Changes no state of ours,
        // except with the dev login (Development only), which signs in at once.
        group.MapGet("/login", async (string? returnUrl, HttpContext http, IAuthenticationSchemeProvider schemes,
                IOptions<AuthSettings> settings, IHostEnvironment env) =>
            {
                var target = ReturnUrl.Sanitize(returnUrl);
                if (http.User.Identity?.IsAuthenticated == true) return Results.Redirect(target);
                if (DevLogin.IsActive(settings.Value, env))
                    return await DevLogin.SignInAsync(http, settings.Value.DevLogin, target);
                if (await schemes.GetSchemeAsync(AuthSetup.OidcScheme) is null)
                    return Results.Redirect("/login?error=login_unavailable");

                return Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [AuthSetup.OidcScheme]);
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .ExcludeFromDescription();

        group.MapGet("/me", (HttpContext http) =>
            {
                var user = http.User;
                return Results.Ok(new MeDto(
                    user.GetUserId()!.Value,
                    user.FindFirst(ForemanClaims.Email)!.Value,
                    user.FindFirst(ForemanClaims.Name)!.Value,
                    user.IsInRole(ForemanClaims.AdminRole)));
            })
            .WithName("Auth_Me")
            .Produces<MeDto>()
            .Produces(StatusCodes.Status401Unauthorized);

        // Anonymous so that a browser whose session already expired can still
        // clear its cookie. Deletes the server-side session, and answers where
        // to sign out at the provider as well (OIDC RP-Initiated Logout).
        group.MapPost("/logout", async (HttpContext http, AuditLog audit, ForemanDbContext db,
                IAuthenticationSchemeProvider schemes, IOptionsMonitor<OpenIdConnectOptions> oidcOptions, IOptions<AuthSettings> settings) =>
            {
                var userId = http.User.GetUserId();
                var idToken = (await http.AuthenticateAsync(DbTicketStore.Scheme)).Properties?.GetString(DbTicketStore.IdTokenItem);
                await http.SignOutAsync(DbTicketStore.Scheme);
                if (userId is not null)
                {
                    audit.Add(AuditTypes.Logout, userId, http.User.FindFirst(ForemanClaims.Email)?.Value);
                    await db.SaveChangesAsync(http.RequestAborted);
                }

                string? endSessionUrl = null;
                if (idToken is not null && await schemes.GetSchemeAsync(AuthSetup.OidcScheme) is not null)
                {
                    var oidc = oidcOptions.Get(AuthSetup.OidcScheme);
                    var configuration = await oidc.ConfigurationManager!.GetConfigurationAsync(http.RequestAborted);
                    endSessionUrl = EndSessionUrl(configuration.EndSessionEndpoint, idToken, oidc.ClientId!, settings.Value.PublicOrigin + SignedOutPath);
                }
                return Results.Ok(new LogoutDto(endSessionUrl));
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .WithName("Auth_Logout")
            .Produces<LogoutDto>();

        return app;
    }

    /// <summary>The UI's page that says the user signed out; the provider sends the browser back there.</summary>
    public const string SignedOutPath = "/login?signedOut";

    /// <summary>The provider's end_session_endpoint with the standard parameters, or null if it has none.</summary>
    public static string? EndSessionUrl(string? endSessionEndpoint, string idToken, string clientId, string postLogoutRedirectUri)
    {
        if (string.IsNullOrEmpty(endSessionEndpoint)) return null;
        return QueryHelpers.AddQueryString(endSessionEndpoint, new Dictionary<string, string?>
        {
            ["id_token_hint"] = idToken,
            ["client_id"] = clientId,
            ["post_logout_redirect_uri"] = postLogoutRedirectUri,
        });
    }
}
