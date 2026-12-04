using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;

namespace Foreman.Api.Forwarding;

/// <summary>Section "Forwarding": where the apps on workers are reached.</summary>
public sealed class ForwardingSettings
{
    /// <summary>
    /// The origin the app addresses hang under: an app is at
    /// scheme://{port}-{worker}.{host}. Empty: Auth:PublicOrigin, which needs a
    /// wildcard DNS record and certificate for *.{host}.
    /// </summary>
    public string BaseUrl { get; set; } = "";
}

/// <summary>An app on a worker: what listens on localhost:Port there.</summary>
public sealed record AppAddress(Guid WorkerId, int Port)
{
    public string Label => $"{Port}-{WorkerId:N}";
}

/// <summary>
/// Apps on workers, reached through Foreman on a host of their own:
/// "5173-{worker}.foreman.example.nl" is localhost:5173 on that worker. Their
/// own host, not a path under Foreman: an app is code an agent wrote, and on
/// Foreman's origin its script could use the user's Foreman session.
/// </summary>
public sealed partial class Forwarding(
    IOptions<ForwardingSettings> settings,
    IOptions<AuthSettings> auth,
    IDataProtectionProvider protection,
    TimeProvider clock)
{
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(1);

    /// <summary>How long a link for an AI (<see cref="NewAppLink"/>) opens its app.</summary>
    public static readonly TimeSpan AppLinkLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(12);
    public const string SignInPath = "/__foreman/sign-in";

    private readonly Uri _base = new(settings.Value.BaseUrl is { Length: > 0 } url ? url : auth.Value.PublicOrigin);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("Foreman.Forwarding.v1").ToTimeLimitedDataProtector();
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new();
    private readonly ConcurrentDictionary<Guid, TunnelMux> _tunnels = new();

    /// <param name="Direct">An AI's link: reusable until it expires, and it serves the page itself rather than a redirect.</param>
    private sealed record Ticket(Guid UserId, AppAddress App, string Path, DateTimeOffset Expires, bool Direct = false);

    /// <summary>A ticket taken on an app's sign-in path: whom it signs in, where to, and whether to serve that at once.</summary>
    public sealed record TakenTicket(Guid UserId, string Path, bool Direct);

    public bool Secure => _base.Scheme == Uri.UriSchemeHttps;

    /// <summary>The access cookie: per app host, so one app never sees another's.</summary>
    public string CookieName => Secure ? "__Host-foreman-app" : "foreman-app";

    public string Origin(AppAddress app) => $"{_base.Scheme}://{app.Label}.{_base.Authority}";

    /// <summary>The app a request's host names, or null for any other host.</summary>
    public AppAddress? Parse(HostString host)
    {
        var value = host.Value?.ToLowerInvariant();
        var suffix = "." + _base.Authority.ToLowerInvariant();
        if (value is null || !value.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var match = LabelPattern().Match(value[..^suffix.Length]);
        if (!match.Success) return null;
        var port = int.Parse(match.Groups[1].Value);
        return port is > 0 and <= 65535 ? new AppAddress(Guid.ParseExact(match.Groups[2].Value, "N"), port) : null;
    }

    [GeneratedRegex("^([0-9]{1,5})-([0-9a-f]{32})$")]
    private static partial Regex LabelPattern();

    /* ------------------------------- tickets ------------------------------ */

    /// <summary>
    /// One use, one minute: carries the signed-in user from Foreman's host to
    /// the app's, where Foreman's own cookie does not go.
    /// </summary>
    public string NewTicket(Guid userId, AppAddress app, string path) =>
        Add(new Ticket(userId, app, path, clock.GetUtcNow() + TicketLifetime));

    /// <summary>
    /// A link an AI fetches or hands to a browser to test an app: it opens
    /// that one app as the user, for <see cref="AppLinkLifetime"/>, as often as
    /// needed, and serves the page itself, as a fetcher need not carry a cookie
    /// over a redirect. Whoever has it can open the app until then.
    /// </summary>
    public (string Url, DateTimeOffset Expires) NewAppLink(Guid userId, AppAddress app, string path)
    {
        var expires = clock.GetUtcNow() + AppLinkLifetime;
        var ticket = Add(new Ticket(userId, app, path, expires, Direct: true));
        return ($"{Origin(app)}{SignInPath}?ticket={ticket}", expires);
    }

    private string Add(Ticket ticket)
    {
        var now = clock.GetUtcNow();
        foreach (var (key, old) in _tickets)
            if (old.Expires < now) _tickets.TryRemove(key, out _);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _tickets[id] = ticket;
        return id;
    }

    /// <summary>A browser's ticket works once; an AI's link until it expires.</summary>
    public TakenTicket? TakeTicket(string? ticket, AppAddress app)
    {
        if (ticket is null || !_tickets.TryGetValue(ticket, out var found)) return null;
        if (!found.Direct) _tickets.TryRemove(ticket, out _);
        if (found.Expires < clock.GetUtcNow() || found.App != app) return null;
        return new TakenTicket(found.UserId, found.Path, found.Direct);
    }

    /// <summary>A path as a ticket carries it ("/x?y=1"), for <see cref="Path"/> and <see cref="QueryString"/>.</summary>
    public static (PathString Path, QueryString Query) SplitPath(string path)
    {
        var q = path.IndexOf('?');
        return q < 0
            ? (PathString.FromUriComponent(path), QueryString.Empty)
            : (PathString.FromUriComponent(path[..q]), new QueryString(path[q..]));
    }

    public string Protect(Guid userId, AppAddress app, TimeSpan? lifetime = null) =>
        _protector.Protect($"{userId:N}|{app.Label}", clock.GetUtcNow() + (lifetime ?? AccessLifetime));

    /// <summary>The user an access cookie is for, if it is valid and for this app.</summary>
    public Guid? Unprotect(string? cookie, AppAddress app)
    {
        if (string.IsNullOrEmpty(cookie)) return null;
        try
        {
            var parts = _protector.Unprotect(cookie).Split('|');
            return parts.Length == 2 && parts[1] == app.Label && Guid.TryParseExact(parts[0], "N", out var user) ? user : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /* ------------------------------- tunnels ------------------------------ */

    public TunnelMux? Tunnel(Guid workerId) => _tunnels.TryGetValue(workerId, out var mux) && mux.IsOpen ? mux : null;

    /* ------------------------------ owner checks ---------------------------- */

    /// <summary>How long a positive owner check holds: an app's page loads many files, the database need not answer each.</summary>
    public static readonly TimeSpan OwnerCheck = TimeSpan.FromSeconds(30);

    // Per port: someone in a shared project may open only its apps on another's worker.
    private readonly ConcurrentDictionary<(Guid User, AppAddress App), DateTimeOffset> _allowed = new();

    public bool AllowedRecently(Guid userId, AppAddress app) =>
        _allowed.TryGetValue((userId, app), out var until) && until > clock.GetUtcNow();

    public void Remember(Guid userId, AppAddress app, bool allowed)
    {
        if (allowed) _allowed[(userId, app)] = clock.GetUtcNow() + OwnerCheck;
        else _allowed.TryRemove((userId, app), out _);
    }

    /// <summary>
    /// The worker was removed: its tunnel closes now, and with it every app
    /// request and WebSocket going through it; app cookies for it no longer
    /// pass the owner check.
    /// </summary>
    public void Revoke(Guid workerId)
    {
        foreach (var key in _allowed.Keys)
            if (key.App.WorkerId == workerId) _allowed.TryRemove(key, out _);
        if (_tunnels.TryRemove(workerId, out var mux)) mux.Close();
    }

    /// <summary>Holds a daemon's tunnel until it closes; a newer one from the same worker replaces it.</summary>
    public async Task Serve(Guid workerId, WebSocket socket, CancellationToken ct)
    {
        var mux = new TunnelMux(socket);
        _tunnels[workerId] = mux;
        try
        {
            await mux.Run(ct);
        }
        finally
        {
            _tunnels.TryRemove(new KeyValuePair<Guid, TunnelMux>(workerId, mux));
        }
    }
}
