using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Forwarding;

/// <summary>
/// Requests to an app's host ("5173-{worker}.foreman.example.nl") go through
/// the worker's tunnel to localhost:5173 there; every other request passes on
/// to Foreman itself. The app's host has its own access cookie, set from a
/// one-time ticket that Foreman hands out to the worker's owner
/// (GET /api/forward/open).
/// </summary>
public sealed partial class ForwardingMiddleware(
    RequestDelegate next,
    Forwarding forwarding,
    IOptions<AuthSettings> auth,
    TimeProvider clock,
    ILogger<ForwardingMiddleware> logger)
{
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(60);

    public Task InvokeAsync(HttpContext context) =>
        forwarding.Parse(context.Request.Host) is { } app ? Handle(context, app) : next(context);

    private async Task Handle(HttpContext context, AppAddress app)
    {
        var request = context.Request;
        Guid? signedIn = null;
        if (request.Path == Forwarding.SignInPath)
        {
            if (forwarding.TakeTicket(request.Query["ticket"], app) is not { } taken)
            {
                await Page(context, StatusCodes.Status403Forbidden, "This link has expired or was used already. Open the app again from Foreman.");
                return;
            }
            context.Response.Cookies.Append(forwarding.CookieName, forwarding.Protect(taken.UserId, app, taken.Direct ? Forwarding.AppLinkLifetime : null), new CookieOptions
            {
                HttpOnly = true,
                Secure = forwarding.Secure,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                MaxAge = taken.Direct ? Forwarding.AppLinkLifetime : Forwarding.AccessLifetime,
            });
            context.Response.Headers.CacheControl = "no-store";
            if (!taken.Direct)
            {
                context.Response.Redirect(taken.Path);
                return;
            }
            // An AI's link: the page itself, here and now.
            (request.Path, request.QueryString) = Forwarding.SplitPath(taken.Path);
            signedIn = taken.UserId;
        }

        if ((signedIn ?? forwarding.Unprotect(request.Cookies[forwarding.CookieName], app)) is not { } userId
            || !await Allowed(context, userId, app))
        {
            // A page opened without access (a bookmark, an expired cookie): Foreman hands out a new ticket.
            if (HttpMethods.IsGet(request.Method) && !context.WebSockets.IsWebSocketRequest)
            {
                var path = Uri.EscapeDataString(request.Path + request.QueryString);
                context.Response.Redirect($"{auth.Value.PublicOrigin}/api/forward/open?worker={app.WorkerId}&port={app.Port}&path={path}");
            }
            else
            {
                await Page(context, StatusCodes.Status401Unauthorized, "Not signed in for this app. Open it from Foreman.");
            }
            return;
        }

        if (forwarding.Tunnel(app.WorkerId) is not { } tunnel)
        {
            await Page(context, StatusCodes.Status502BadGateway, "The worker is offline, or its daemon does not forward apps.");
            return;
        }

        if (context.WebSockets.IsWebSocketRequest) await ProxyWebSocket(context, app, tunnel, userId);
        else await ProxyHttp(context, app, tunnel, userId);
    }

    /// <summary>
    /// Whether the user is not blocked and may still open the app: on their own
    /// worker, or as a port of a session in a project they are in (see
    /// WorkspaceService.MayOpenApp). Positive answers hold for <see cref="Forwarding.OwnerCheck"/>.
    /// </summary>
    private async Task<bool> Allowed(HttpContext context, Guid userId, AppAddress app, CancellationToken ct = default)
    {
        if (forwarding.AllowedRecently(userId, app)) return true;

        // A scope of its own: also asked from a WebSocket's watch, beside the request's other work.
        await using var scope = context.RequestServices.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var cancel = ct.CanBeCanceled ? ct : context.RequestAborted;
        var allowed = await db.Users.AnyAsync(u => u.Id == userId && u.DisabledAt == null, cancel)
            && await scope.ServiceProvider.GetRequiredService<WorkspaceService>().MayOpenApp(new Acting(userId, null), app.WorkerId, app.Port, cancel);
        forwarding.Remember(userId, app, allowed);
        return allowed;
    }

    /* -------------------------------- HTTP -------------------------------- */

    private async Task ProxyHttp(HttpContext context, AppAddress app, TunnelMux tunnel, Guid userId)
    {
        var id = Guid.NewGuid();
        var reader = tunnel.Register(id);
        var ct = context.RequestAborted;
        var ended = false;
        try
        {
            await tunnel.SendJson(id, FrameKind.Open, Head(context, app, null), ct);
            var buffer = new byte[TunnelMux.Chunk];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, ct)) > 0)
                await tunnel.Send(id, FrameKind.Body, buffer.AsMemory(0, read), ct);
            await tunnel.Send(id, FrameKind.End, ct);

            if (await FirstFrame(reader, ct) is not { Kind: FrameKind.Head } first)
            {
                ended = true;
                await Page(context, StatusCodes.Status504GatewayTimeout, "The worker did not answer.");
                return;
            }
            var head = first.Json<ResponseHead>();
            context.Response.StatusCode = head.Status;
            await CopyHeaders(context, head, app, userId);

            while (await TunnelMux.Next(reader, ct) is { } frame)
            {
                if (frame.Kind == FrameKind.Body)
                {
                    await context.Response.Body.WriteAsync(frame.Payload, ct);
                    await context.Response.Body.FlushAsync(ct);
                    continue;
                }
                ended = frame.Kind == FrameKind.End;
                break;
            }
            // Aborted by the worker, or the tunnel went: the response cannot be completed.
            if (!ended) context.Abort();
            ended = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The browser went away.
        }
        finally
        {
            if (ended) tunnel.Unregister(id);
            else await tunnel.Abort(id);
        }
    }

    private static async Task<Frame?> FirstFrame(System.Threading.Channels.ChannelReader<Frame> reader, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HeadTimeout);
        try
        {
            return await TunnelMux.Next(reader, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The request as the app should see it: without Foreman's cookie, with where it came from.</summary>
    private OpenHead Head(HttpContext context, AppAddress app, string[]? protocols)
    {
        var request = context.Request;
        var headers = new List<string[]>();
        foreach (var (name, values) in request.Headers)
        {
            if (TunnelMux.HopByHop.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in values)
            {
                if (value is null) continue;
                if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = string.Join("; ", value.Split(';').Select(c => c.Trim())
                        .Where(c => c.Length > 0 && !c.StartsWith(forwarding.CookieName + "=", StringComparison.Ordinal)));
                    if (rest.Length > 0) headers.Add([name, rest]);
                }
                else
                {
                    headers.Add([name, value]);
                }
            }
        }
        headers.Add(["X-Forwarded-Host", request.Host.Value ?? ""]);
        headers.Add(["X-Forwarded-Proto", request.Scheme]);
        var path = context.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } raw && raw.StartsWith('/')
            ? raw
            : request.Path + request.QueryString;
        return new OpenHead(app.Port, request.Method, path, headers, protocols is not null, protocols);
    }

    private async Task CopyHeaders(HttpContext context, ResponseHead head, AppAddress app, Guid userId)
    {
        foreach (var header in head.Headers)
        {
            if (header.Length != 2 || TunnelMux.HopByHop.Contains(header[0])) continue;
            var (name, value) = (header[0], header[1]);
            if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                // An app's cookies stay on its own host: none for Foreman's domain, none in place of the access cookie.
                if (value.StartsWith(forwarding.CookieName + "=", StringComparison.Ordinal)) continue;
                value = CookieDomain().Replace(value, "");
            }
            else if (name.Equals("Location", StringComparison.OrdinalIgnoreCase))
            {
                value = await Relocate(context, value, app, userId);
            }
            context.Response.Headers.Append(name, value);
        }
    }

    /// <summary>
    /// A redirect to a localhost port of this worker goes to that app's
    /// address here: the app's own port, or another the user may open (a UI
    /// sending its sign-in to its API, say). Any other redirect stays as it is:
    /// no app address for a port the user may not open.
    /// </summary>
    private async Task<string> Relocate(HttpContext context, string location, AppAddress app, Guid userId)
    {
        var local = LocalAddress().Match(location);
        if (!local.Success) return location;
        var port = int.Parse(local.Groups[1].Value);
        if (port is < 1 or > 65535) return location;
        var target = app with { Port = port };
        if (target != app && !await Allowed(context, userId, target)) return location;
        return forwarding.Origin(target) + location[local.Length..];
    }

    [GeneratedRegex(@"^http://(?:localhost|127\.0\.0\.1|\[::1\]):([0-9]{1,5})(?=[/?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalAddress();

    [GeneratedRegex(@";\s*domain=[^;]*", RegexOptions.IgnoreCase)]
    private static partial Regex CookieDomain();

    /* ------------------------------ WebSocket ----------------------------- */

    private async Task ProxyWebSocket(HttpContext context, AppAddress app, TunnelMux tunnel, Guid userId)
    {
        var id = Guid.NewGuid();
        var reader = tunnel.Register(id);
        var ct = context.RequestAborted;
        try
        {
            var protocols = context.WebSockets.WebSocketRequestedProtocols.ToArray();
            await tunnel.SendJson(id, FrameKind.Open, Head(context, app, protocols), ct);
            if (await FirstFrame(reader, ct) is not { Kind: FrameKind.Head } first
                || first.Json<ResponseHead>() is not { Status: StatusCodes.Status101SwitchingProtocols } head)
            {
                await Page(context, StatusCodes.Status502BadGateway, "The app refused the WebSocket.");
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { SubProtocol = head.Protocol });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var up = Task.Run(async () =>
            {
                while (await TunnelMux.ReceiveMessage(socket, stop.Token) is { } message)
                    await tunnel.Send(id, FrameKind.WsMessage, TunnelMux.WsPayload(message.Type, message.Data), stop.Token);
                await tunnel.Send(id, FrameKind.WsClose, stop.Token);
            }, stop.Token);
            var down = Task.Run(async () =>
            {
                while (await TunnelMux.Next(reader, stop.Token) is { Kind: FrameKind.WsMessage } frame)
                {
                    var (type, data) = TunnelMux.WsData(frame.Payload);
                    await socket.SendAsync(data, type, true, stop.Token);
                }
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token);
            }, stop.Token);
            // A WebSocket (hot reload) stays open for hours: it ends once its user
            // may no longer open the app (worker removed, user blocked).
            var revoked = false;
            var watch = Task.Run(async () =>
            {
                while (await Allowed(context, userId, app, stop.Token))
                    await Task.Delay(Forwarding.OwnerCheck, clock, stop.Token);
                revoked = true;
            }, stop.Token);
            await Task.WhenAny(up, down, watch);
            await stop.CancelAsync();
            await Task.WhenAll(up, down, watch).ContinueWith(_ => { }, TaskScheduler.Default);
            if (revoked && socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Access to this app ended.", CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException)
        {
            logger.LogDebug("WebSocket to {App} ended: {Error}", app.Label, e.Message);
        }
        finally
        {
            await tunnel.Abort(id);
        }
    }

    private static async Task Page(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(text, Encoding.UTF8);
    }
}
