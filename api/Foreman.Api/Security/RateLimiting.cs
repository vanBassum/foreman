using System.Threading.RateLimiting;

namespace Foreman.Api.Security;

public static class RateLimiting
{
    public const string AuthPolicy = "auth";

    /// <summary>
    /// Per client IP: a broad global limit, and a tight one for the sign-in
    /// endpoints. Behind a reverse proxy the client IP comes from
    /// X-Forwarded-For, which is only trusted from the configured proxies.
    /// </summary>
    public static IServiceCollection AddForemanRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 6000,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));

            o.AddPolicy(AuthPolicy, ctx =>
                RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
        });
        return services;
    }

    private static string ClientKey(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
