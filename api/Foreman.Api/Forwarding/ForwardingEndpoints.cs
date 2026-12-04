using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Forwarding;

public static class ForwardingEndpoints
{
    /// <summary>Where a daemon opens its tunnel: under the daemon's path, with its worker token.</summary>
    public const string TunnelPath = WorkerEndpoints.DaemonPath + "/tunnel";

    public static IServiceCollection AddForemanForwarding(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<ForwardingSettings>()
            .Bind(config.GetSection("Forwarding"))
            .Validate(s => s.BaseUrl.Length == 0 || AuthSettings.IsValidOrigin(s.BaseUrl, requireHttps: false),
                "Forwarding:BaseUrl must be scheme://host[:port] without a path.");
        services.AddSingleton<Forwarding>();
        return services;
    }

    public static IEndpointRouteBuilder MapForwardingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(TunnelPath, async (HttpContext context, Forwarding forwarding) =>
            {
                if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest();
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await forwarding.Serve(WorkerTokenHandler.GetWorkerId(context.User), socket, context.RequestAborted);
                return Results.Empty;
            })
            .RequireAuthorization(WorkerTokenHandler.Policy)
            .ExcludeFromDescription();

        // Opens an app on one of the user's workers in the browser: a ticket
        // for the app's host, which turns it into that host's access cookie.
        app.MapGet("/api/forward/open", async (Guid worker, int port, string? path, HttpContext context,
                Forwarding forwarding, WorkspaceService workspace, IOptions<AuthSettings> auth) =>
            {
                if (context.User.GetUserId() is not { } userId)
                    return Results.Redirect($"{auth.Value.PublicOrigin}/login");
                if (port is < 1 or > 65535) return Results.BadRequest();
                if (!await workspace.MayOpenApp(new Acting(userId, null), worker, port, context.RequestAborted))
                    return Results.NotFound();

                var app = new AppAddress(worker, port);
                var target = path is { Length: > 0 } p && p[0] == '/' && !p.StartsWith("//") && !p.StartsWith("/\\") ? p : "/";
                var ticket = forwarding.NewTicket(userId, app, target);
                return Results.Redirect($"{forwarding.Origin(app)}{Forwarding.SignInPath}?ticket={ticket}");
            })
            .AllowAnonymous()
            .WithTags("Workers");

        // Asked by the TLS proxy in front of the app hosts before it gets a
        // certificate for one on demand: only an app host of a worker that
        // exists, so nobody can burn the domain's certificate limit with
        // made-up names. Says no more than whether that worker exists.
        app.MapGet("/api/forward/certificate", async (string? domain, Forwarding forwarding,
                ForemanDbContext db, CancellationToken ct) =>
            {
                if (forwarding.Parse(new HostString(domain ?? "")) is not { } address) return Results.NotFound();
                return await db.Workers.AnyAsync(w => w.Id == address.WorkerId, ct) ? Results.Ok() : Results.NotFound();
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
