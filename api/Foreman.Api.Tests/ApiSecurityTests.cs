using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Endpoints;
using Foreman.Api.Security;

namespace Foreman.Api.Tests;

public class ApiSecurityTests : IDisposable
{
    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public ApiSecurityTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? cookie = null, bool csrf = true, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, csrf, json));

    [Fact]
    public async Task Me_without_session_is_401()
    {
        var response = await Send(HttpMethod.Get, "/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Me_with_session_returns_the_user()
    {
        var user = await _factory.CreateUser("onderzoeker@example.nl");
        var cookie = await _factory.SignIn(user);

        var response = await Send(HttpMethod.Get, "/api/auth/me", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var me = await response.Content.ReadFromJsonAsync<MeDto>();
        Assert.Equal(user.Id, me!.Id);
        Assert.False(me.IsAdmin);
    }

    [Fact]
    public async Task Tampered_cookie_is_401()
    {
        var user = await _factory.CreateUser("onderzoeker@example.nl");
        var cookie = await _factory.SignIn(user);
        var tampered = cookie[..^4] + (cookie.EndsWith("AAAA") ? "BBBB" : "AAAA");

        var response = await Send(HttpMethod.Get, "/api/auth/me", tampered);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_server_side_session()
    {
        var user = await _factory.CreateUser("onderzoeker@example.nl");
        var cookie = await _factory.SignIn(user);

        var logout = await Send(HttpMethod.Post, "/api/auth/logout", cookie);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        // No provider configured here: nothing to sign out of there.
        Assert.Null((await logout.Content.ReadFromJsonAsync<LogoutDto>())!.EndSessionUrl);

        // The old cookie, replayed, no longer works.
        var me = await Send(HttpMethod.Get, "/api/auth/me", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task Session_keeps_the_id_token_for_logout()
    {
        var user = await _factory.CreateUser("onderzoeker@example.nl");
        var store = _factory.Services.GetRequiredService<DbTicketStore>();
        var properties = new AuthenticationProperties { ExpiresUtc = _factory.Clock.GetUtcNow().AddHours(1) };
        properties.Items[DbTicketStore.IdTokenItem] = "id.token";

        var key = await store.StoreAsync(new AuthenticationTicket(ForemanClaims.CreatePrincipal(user, DbTicketStore.Scheme), properties, DbTicketStore.Scheme));
        var ticket = await store.RetrieveAsync(key);

        Assert.Equal("id.token", ticket!.Properties.GetString(DbTicketStore.IdTokenItem));
    }

    [Fact]
    public void End_session_url_has_the_standard_parameters()
    {
        var url = AuthEndpoints.EndSessionUrl("https://login.test/application/o/foreman/end-session/", "id.token", "foreman", "https://foreman.test/login?signedOut");

        Assert.Equal(
            "https://login.test/application/o/foreman/end-session/?id_token_hint=id.token&client_id=foreman&post_logout_redirect_uri=https%3A%2F%2Fforeman.test%2Flogin%3FsignedOut",
            url);
        Assert.Null(AuthEndpoints.EndSessionUrl(null, "id.token", "foreman", "https://foreman.test/login?signedOut"));
    }

    [Fact]
    public async Task State_change_without_csrf_header_is_403()
    {
        var user = await _factory.CreateUser("onderzoeker@example.nl");
        var cookie = await _factory.SignIn(user);

        var response = await Send(HttpMethod.Post, "/api/auth/logout", cookie, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        // And the session survived.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/auth/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task State_change_from_a_foreign_origin_is_403()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.Add(CsrfProtectionMiddleware.HeaderName, "1");
        request.Headers.Add("Origin", "https://evil.example");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task State_change_marked_cross_site_by_the_browser_is_403()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.Add(CsrfProtectionMiddleware.HeaderName, "1");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_refuse_anonymous_and_members()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/users")).StatusCode);

        var memberUser = await _factory.CreateUser("lid@example.nl");
        var member = await _factory.SignIn(memberUser);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/users", member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"/api/users/{memberUser.Id}/admin", member)).StatusCode);
    }

    [Fact]
    public async Task Admin_rights_are_granted_and_revoked_at_once()
    {
        var admin = await _factory.SignIn(await _factory.CreateUser("beheer@example.nl", isAdmin: true));
        var memberUser = await _factory.CreateUser("lid@example.nl");
        var member = await _factory.SignIn(memberUser);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, $"/api/users/{memberUser.Id}/admin", admin)).StatusCode);
        // The member's existing session has the role on its next request.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/users", member)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/users/{memberUser.Id}/admin", admin)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/users", member)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/users/{Guid.NewGuid()}/admin", admin)).StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_revoke_their_own_rights()
    {
        var adminUser = await _factory.CreateUser("beheer@example.nl", isAdmin: true);
        var admin = await _factory.SignIn(adminUser);

        var response = await Send(HttpMethod.Delete, $"/api/users/{adminUser.Id}/admin", admin);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/users", admin)).StatusCode);
    }

    [Fact]
    public async Task Disabling_a_user_ends_their_sessions_at_once()
    {
        var admin = await _factory.SignIn(await _factory.CreateUser("beheer@example.nl", isAdmin: true));
        var memberUser = await _factory.CreateUser("lid@example.nl");
        var member = await _factory.SignIn(memberUser);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/auth/me", member)).StatusCode);

        var disable = await Send(HttpMethod.Post, $"/api/users/{memberUser.Id}/disable", admin);
        Assert.Equal(HttpStatusCode.NoContent, disable.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/auth/me", member)).StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_disable_themselves()
    {
        var adminUser = await _factory.CreateUser("beheer@example.nl", isAdmin: true);
        var admin = await _factory.SignIn(adminUser);

        var response = await Send(HttpMethod.Post, $"/api/users/{adminUser.Id}/disable", admin);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Role_change_applies_on_the_next_request()
    {
        var user = await _factory.CreateUser("lid@example.nl");
        var cookie = await _factory.SignIn(user);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/users", cookie)).StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            (await db.Users.FindAsync(user.Id))!.IsAdmin = true;
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/users", cookie)).StatusCode);
    }

    [Fact]
    public async Task Idle_session_expires()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("lid@example.nl"));
        _factory.Clock.Advance(TimeSpan.FromHours(8) + TimeSpan.FromMinutes(1));

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/auth/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task Session_ends_at_absolute_lifetime_even_when_active()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("lid@example.nl"));

        // Active every 5 hours: sliding renewal keeps the idle window open...
        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromDays(7) - TimeSpan.FromHours(5); elapsed += TimeSpan.FromHours(5))
        {
            _factory.Clock.Advance(TimeSpan.FromHours(5));
            var response = await Send(HttpMethod.Get, "/api/auth/me", cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            cookie = RenewedCookie(response) ?? cookie;
        }

        // ...but not past seven days after sign-in.
        _factory.Clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/auth/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task Session_cookie_is_host_bound_httponly_strict_and_secure()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("lid@example.nl"));
        _factory.Clock.Advance(TimeSpan.FromHours(5)); // past half the idle window: the cookie is reissued

        var response = await Send(HttpMethod.Get, "/api/auth/me", cookie);
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));

        Assert.StartsWith(ForemanApiFactory.CookieName + "=", setCookie);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_without_oidc_configuration_goes_back_to_the_login_page()
    {
        var response = await Send(HttpMethod.Get, "/api/auth/login?returnUrl=%2F%2Fevil.example");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login?error=login_unavailable", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Responses_carry_security_headers()
    {
        var response = await Send(HttpMethod.Get, "/api/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(response.Headers.Contains("Strict-Transport-Security"));
        Assert.False(response.Headers.Contains("Server"));
    }

    private static string? RenewedCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        var prefix = ForemanApiFactory.CookieName + "=";
        var header = values.FirstOrDefault(v => v.StartsWith(prefix));
        return header?[prefix.Length..].Split(';')[0];
    }
}
