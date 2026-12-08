using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Endpoints;
using Foreman.Api.Mcp;
using Foreman.Api.Telemetry;
using Foreman.Api.Workers;

namespace Foreman.Api.Security;

/// <summary>
/// Cross-site request forgery guard for every state-changing request
/// (anything but GET, HEAD, OPTIONS, TRACE). Defence in depth on top of the
/// SameSite=Strict session cookie:
/// <list type="bullet">
/// <item>the request must carry the <see cref="HeaderName"/> header, which a
///   cross-site form cannot send and a cross-site fetch cannot send without a
///   CORS preflight that this API never allows;</item>
/// <item>an Origin header, when present, must be our own public origin;</item>
/// <item>Sec-Fetch-Site, when present, must be "same-origin".</item>
/// </list>
/// GET requests must therefore never change state.
/// <para>
/// Exempt: the MCP endpoint and the OAuth register and token endpoints, and the
/// daemon's API (/api/worker/…, not the UI's /api/workers), and an AI's upload
/// links (/api/attachments/upload/…), and Claude Code's telemetry (/api/telemetry/…,
/// each record signed per turn). AI clients and daemons call them
/// directly, not from a page; they never read the session cookie (they take
/// only a bearer token, the signed link, or none), so a cross-site request has
/// nothing to ride on.
/// </para>
/// </summary>
public sealed class CsrfProtectionMiddleware(RequestDelegate next, IOptions<AuthSettings> settings, ILogger<CsrfProtectionMiddleware> logger)
{
    public const string HeaderName = "X-Foreman-Csrf";

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!IsSafeMethod(request.Method) && !IsExempt(request.Path))
        {
            var reason = Check(request, settings.Value.PublicOrigin);
            if (reason is not null)
            {
                logger.LogWarning("Blocked {Method} {Path}: {Reason}", request.Method, request.Path, reason);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        await next(context);
    }

    private static string? Check(HttpRequest request, string publicOrigin)
    {
        if (request.Headers[HeaderName] != "1") return "missing CSRF header";

        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && !string.Equals(origin, publicOrigin, StringComparison.OrdinalIgnoreCase))
            return $"foreign origin {origin}";

        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site != "same-origin")
            return $"Sec-Fetch-Site {site}";

        return null;
    }

    private static bool IsExempt(PathString path) =>
        path.StartsWithSegments(McpOAuthEndpoints.McpPath)
        || path.Equals(McpOAuthEndpoints.RegisterPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(McpOAuthEndpoints.TokenPath, StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments(WorkerEndpoints.DaemonPath)
        || path.StartsWithSegments(UploadLinks.Path)
        || path.StartsWithSegments(TelemetryEndpoints.Path);

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);
}
