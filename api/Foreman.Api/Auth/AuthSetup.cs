using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Foreman.Api.Auth;

public static class AuthSetup
{
    /// <summary>The sign-in scheme. Users are identified by the token's issuer and subject, not by this name.</summary>
    public const string OidcScheme = "Oidc";
    public const string OidcCallbackPath = "/api/auth/callback/oidc";
    public const string AdminPolicy = "Admin";

    /// <summary>
    /// Backend-for-frontend authentication: the API runs the OpenID Connect code
    /// flow (with PKCE) against the configured provider (Authentik) as a
    /// confidential client and gives the browser only an HttpOnly session cookie.
    /// No token ever reaches the browser, and the provider's tokens are not kept.
    /// </summary>
    public static IServiceCollection AddForemanAuth(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var section = config.GetSection(AuthSettings.Section);
        var settings = section.Get<AuthSettings>() ?? new AuthSettings();
        var requireHttps = !env.IsDevelopment();

        services.AddOptions<AuthSettings>()
            .Bind(section)
            .Validate(s => AuthSettings.IsValidOrigin(s.PublicOrigin, requireHttps),
                "Auth:PublicOrigin must be scheme://host[:port] without a path (https outside Development).")
            .Validate(s => s.SessionIdleTimeout > TimeSpan.Zero && s.SessionAbsoluteLifetime >= s.SessionIdleTimeout,
                "Auth:SessionIdleTimeout must be positive and not exceed Auth:SessionAbsoluteLifetime.")
            .Validate(s => !s.DevLogin.Enabled || env.IsDevelopment(),
                "Auth:DevLogin:Enabled signs anyone in without a password: it is allowed only in Development.")
            .Validate(s => !s.DevLogin.Enabled || EmailAddress.IsValid(s.DevLogin.Email),
                "Auth:DevLogin:Email must be a bare e-mail address.")
            .ValidateOnStart();

        services.AddHttpContextAccessor();
        services.AddSingleton<DbTicketStore>();
        services.AddScoped<AuditLog>();
        services.AddScoped<AdmissionService>();

        // In Development the UI runs on http://localhost, where browsers still
        // honour Secure cookies, but test clients may not: keep SameAsRequest there.
        var securePolicy = env.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        var auth = services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = DbTicketStore.Scheme;
                o.DefaultChallengeScheme = DbTicketStore.Scheme;
            })
            .AddCookie(DbTicketStore.Scheme, o =>
            {
                // __Host- binds the cookie to exactly this host, path "/" and https.
                o.Cookie.Name = env.IsDevelopment() ? "foreman-session" : "__Host-foreman-session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = securePolicy;
                o.Cookie.Path = "/";
                o.ExpireTimeSpan = settings.SessionIdleTimeout;
                o.SlidingExpiration = true;

                // An API answers with a status code, never with a redirect to a login page.
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            });

        services.AddOptions<CookieAuthenticationOptions>(DbTicketStore.Scheme)
            .Configure<DbTicketStore>((o, store) => o.SessionStore = store);

        if (settings.Oidc.IsConfigured)
        {
            auth.AddOpenIdConnect(OidcScheme, o =>
            {
                // The issuer from the discovery document is the only one accepted.
                o.Authority = settings.Oidc.Authority;
                // A developer may run a local provider over http (README, "Local
                // development"); everywhere else the provider must be https.
                o.RequireHttpsMetadata = requireHttps;
                o.ClientId = settings.Oidc.ClientId;
                o.ClientSecret = settings.Oidc.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                // The code comes back on a top-level GET, so the correlation and
                // nonce cookies can be SameSite=Lax instead of None.
                o.ResponseMode = OpenIdConnectResponseMode.Query;
                o.UsePkce = true;
                o.Scope.Clear();
                o.Scope.Add("openid");
                o.Scope.Add("email");
                o.Scope.Add("profile");
                o.SaveTokens = false;
                o.GetClaimsFromUserInfoEndpoint = false;
                o.MapInboundClaims = false;
                o.CallbackPath = OidcCallbackPath;
                o.SignInScheme = DbTicketStore.Scheme;
                o.RemoteAuthenticationTimeout = TimeSpan.FromMinutes(10);
                o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                o.CorrelationCookie.SecurePolicy = securePolicy;
                o.NonceCookie.SameSite = SameSiteMode.Lax;
                o.NonceCookie.SecurePolicy = securePolicy;
                o.TokenValidationParameters.NameClaimType = "name";

                o.Events = new OpenIdConnectEvents
                {
                    // The redirect URI comes from configuration, not from the Host
                    // header of the request.
                    OnRedirectToIdentityProvider = ctx =>
                    {
                        ctx.ProtocolMessage.RedirectUri = settings.PublicOrigin + OidcCallbackPath;
                        return Task.CompletedTask;
                    },
                    // Kept with the session (DbTicketStore), only for the id_token_hint at logout.
                    OnTokenValidated = ctx =>
                    {
                        var idToken = ctx.TokenEndpointResponse?.IdToken ?? ctx.ProtocolMessage.IdToken;
                        if (!string.IsNullOrEmpty(idToken)) ctx.Properties!.Items[DbTicketStore.IdTokenItem] = idToken;
                        return Task.CompletedTask;
                    },
                    OnTicketReceived = OnTicketReceived,
                    OnAccessDenied = ctx =>
                    {
                        ctx.Response.Redirect("/login?error=cancelled");
                        ctx.HandleResponse();
                        return Task.CompletedTask;
                    },
                    OnRemoteFailure = ctx =>
                    {
                        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                            .CreateLogger(typeof(AuthSetup))
                            .LogWarning(ctx.Failure, "Sign-in failed");
                        ctx.Response.Redirect("/login?error=login_failed");
                        ctx.HandleResponse();
                        return Task.CompletedTask;
                    },
                };
            });
        }

        services.AddAuthorizationBuilder()
            // Secure by default: every endpoint needs a signed-in user unless it says otherwise.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser().RequireRole(ForemanClaims.AdminRole));

        return services;
    }

    /// <summary>
    /// The provider has authenticated someone. Decide whether they may enter and, if so,
    /// replace its claims by our own principal before the session is created.
    /// </summary>
    private static async Task OnTicketReceived(TicketReceivedContext ctx)
    {
        var identity = ExternalIdentity.FromPrincipal(ctx.Principal);
        if (identity is null)
        {
            ctx.Response.Redirect("/login?error=login_failed");
            ctx.HandleResponse();
            return;
        }

        var admission = ctx.HttpContext.RequestServices.GetRequiredService<AdmissionService>();
        var result = await admission.AdmitAsync(identity, ctx.HttpContext.RequestAborted);
        if (result.User is null)
        {
            ctx.Response.Redirect($"/login?error={Uri.EscapeDataString(result.DenialReason!)}");
            ctx.HandleResponse();
            return;
        }

        ctx.Principal = ForemanClaims.CreatePrincipal(result.User, DbTicketStore.Scheme);
        var properties = ctx.Properties ?? new AuthenticationProperties();
        properties.IsPersistent = true;
        properties.RedirectUri = ReturnUrl.Sanitize(properties.RedirectUri);
        ctx.Properties = properties;
    }
}
