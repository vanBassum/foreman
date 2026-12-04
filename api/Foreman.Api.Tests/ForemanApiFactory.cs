using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Security;

namespace Foreman.Api.Tests;

/// <summary>
/// The real API in its production configuration (https origin, __Host- cookie,
/// Secure cookies), on SQLite and a fake clock.
/// No OIDC provider is configured.
/// </summary>
public sealed class ForemanApiFactory : WebApplicationFactory<Program>
{
    public const string Origin = "https://foreman.test";
    public const string CookieName = "__Host-foreman-session";

    private readonly TestDb _sqlite;
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    private readonly IReadOnlyDictionary<string, string> _settings;
    private readonly Action<IServiceCollection>? _services;

    public ForemanApiFactory(IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        _sqlite = new TestDb();
        _settings = settings ?? new Dictionary<string, string>();
        _services = services;
        ClientOptions.BaseAddress = new Uri(Origin);
        ClientOptions.AllowAutoRedirect = false;
        ClientOptions.HandleCookies = false;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:Foreman", "Host=unused");
        builder.UseSetting("Database:MigrateOnStartup", "false");
        builder.UseSetting("Auth:PublicOrigin", Origin);
        builder.UseSetting("Auth:BootstrapAdminEmail", "");
        foreach (var (key, value) in _settings) builder.UseSetting(key, value);

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<ForemanDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<ForemanDbContext>>();
            services.AddDbContext<ForemanDbContext>(o => o.UseSqlite(_sqlite.Connection));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            _services?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _sqlite.Dispose();
    }

    public async Task<User> CreateUser(string email, bool isAdmin = false)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            Email = email,
            NormalizedEmail = EmailAddress.Normalize(email),
            DisplayName = email,
            IsAdmin = isAdmin,
            CreatedAt = Clock.GetUtcNow().UtcDateTime,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>
    /// Creates a server-side session for the user and returns the cookie value,
    /// exactly as the cookie handler would after a sign-in.
    /// </summary>
    public async Task<string> SignIn(User user)
    {
        var store = Services.GetRequiredService<DbTicketStore>();
        var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(DbTicketStore.Scheme);
        var now = Clock.GetUtcNow();

        var ticket = new AuthenticationTicket(
            ForemanClaims.CreatePrincipal(user, DbTicketStore.Scheme),
            new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now + options.ExpireTimeSpan, IsPersistent = true },
            DbTicketStore.Scheme);
        var key = await store.StoreAsync(ticket);

        var keyOnly = new ClaimsIdentity([new Claim("Microsoft.AspNetCore.Authentication.Cookies-SessionId", key)], DbTicketStore.Scheme);
        return options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(keyOnly), null, DbTicketStore.Scheme));
    }

    public HttpRequestMessage Request(HttpMethod method, string path, string? cookie = null, bool csrf = true, object? json = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (cookie is not null) request.Headers.Add("Cookie", $"{CookieName}={cookie}");
        if (csrf)
        {
            request.Headers.Add(CsrfProtectionMiddleware.HeaderName, "1");
            request.Headers.Add("Origin", Origin);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
        }
        if (json is not null) request.Content = JsonContent.Create(json);
        return request;
    }
}
