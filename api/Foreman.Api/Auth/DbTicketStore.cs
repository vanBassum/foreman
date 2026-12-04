using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Data;

namespace Foreman.Api.Auth;

/// <summary>
/// Server-side sessions for the cookie handler. The cookie holds only a random
/// 256-bit key (itself encrypted by Data Protection); the database holds its
/// hash and the expiry times. The principal is rebuilt from the user row on
/// every request, so blocking a user or changing a role works immediately, and
/// deleting a session row signs that browser out.
/// </summary>
public sealed class DbTicketStore(
    IServiceScopeFactory scopes,
    IOptions<AuthSettings> settings,
    TimeProvider clock) : ITicketStore
{
    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary>The ticket property that carries the sign-in's ID token into the session, and back out for logout.</summary>
    public const string IdTokenItem = "foreman.id_token";
    public const int IdTokenMaxLength = 8000;

    public Task<string> StoreAsync(AuthenticationTicket ticket) => StoreAsync(ticket, null!, CancellationToken.None);
    public Task RenewAsync(string key, AuthenticationTicket ticket) => RenewAsync(key, ticket, null!, CancellationToken.None);
    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveAsync(key, null!, CancellationToken.None);
    public Task RemoveAsync(string key) => RemoveAsync(key, null!, CancellationToken.None);

    public Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext) => StoreAsync(ticket, httpContext, CancellationToken.None);
    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext) => RenewAsync(key, ticket, httpContext, CancellationToken.None);
    public Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext) => RetrieveAsync(key, httpContext, CancellationToken.None);
    public Task RemoveAsync(string key, HttpContext httpContext) => RemoveAsync(key, httpContext, CancellationToken.None);

    public async Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var userId = ticket.Principal.GetUserId()
            ?? throw new InvalidOperationException("A Foreman session needs a user id claim.");

        var now = Now();
        var absolute = now + settings.Value.SessionAbsoluteLifetime;
        var idle = Min(ticket.Properties.ExpiresUtc?.UtcDateTime ?? now + settings.Value.SessionIdleTimeout, absolute);

        var key = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();

        // Housekeeping: expired sessions are useless; drop them while we are here.
        await db.Sessions.Where(s => s.IdleExpiresAt <= now || s.AbsoluteExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        db.Sessions.Add(new UserSession
        {
            KeyHash = Hash(key),
            UserId = userId,
            CreatedAt = now,
            RenewedAt = now,
            IdleExpiresAt = idle,
            AbsoluteExpiresAt = absolute,
            IpAddress = httpContext?.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Truncate(httpContext?.Request.Headers.UserAgent.ToString(), 512),
            IdToken = IdTokenOf(ticket),
        });
        await db.SaveChangesAsync(cancellationToken);
        return key;
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (!TryHash(key, out var hash)) return null;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();

        var session = await db.Sessions.AsNoTracking()
            .Include(s => s.User)
            .SingleOrDefaultAsync(s => s.KeyHash == hash, cancellationToken);
        if (session is null) return null;

        var now = Now();
        if (now >= Utc(session.IdleExpiresAt) || now >= Utc(session.AbsoluteExpiresAt) || session.User.DisabledAt is not null)
        {
            await db.Sessions.Where(s => s.KeyHash == hash).ExecuteDeleteAsync(cancellationToken);
            return null;
        }

        var properties = new AuthenticationProperties
        {
            IssuedUtc = new DateTimeOffset(Utc(session.RenewedAt)),
            ExpiresUtc = new DateTimeOffset(Utc(session.IdleExpiresAt)),
            IsPersistent = true,
            AllowRefresh = true,
        };
        if (session.IdToken is not null) properties.Items[IdTokenItem] = session.IdToken;
        return new AuthenticationTicket(ForemanClaims.CreatePrincipal(session.User, Scheme), properties, Scheme);
    }

    public async Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (!TryHash(key, out var hash)) return;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();

        var session = await db.Sessions.SingleOrDefaultAsync(s => s.KeyHash == hash, cancellationToken);
        if (session is null) return;

        var now = Now();
        session.RenewedAt = ticket.Properties.IssuedUtc?.UtcDateTime ?? now;
        // Never past the absolute end, whatever the cookie handler asks for.
        session.IdleExpiresAt = Min(
            ticket.Properties.ExpiresUtc?.UtcDateTime ?? now + settings.Value.SessionIdleTimeout,
            Utc(session.AbsoluteExpiresAt));
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        if (!TryHash(key, out var hash)) return;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        await db.Sessions.Where(s => s.KeyHash == hash).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Ends every session of a user (used when an admin blocks the account).</summary>
    public static Task<int> RevokeAllAsync(ForemanDbContext db, Guid userId, CancellationToken ct) =>
        db.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);

    private static string? IdTokenOf(AuthenticationTicket ticket) =>
        ticket.Properties.Items.TryGetValue(IdTokenItem, out var token) && token is { Length: > 0 and <= IdTokenMaxLength }
            ? token
            : null;

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private static bool TryHash(string? key, out byte[] hash)
    {
        // Our keys are 32 bytes, base64url: 43 characters.
        if (string.IsNullOrEmpty(key) || key.Length != 43)
        {
            hash = [];
            return false;
        }
        hash = Hash(key);
        return true;
    }

    private static byte[] Hash(string key) => SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(key));

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime Min(DateTime a, DateTime b) => Utc(a) <= Utc(b) ? Utc(a) : Utc(b);

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length > max ? value[..max] : value;
}
