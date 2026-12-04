using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Foreman.Api.Security;

public static class ReverseProxy
{
    /// <summary>
    /// Trust X-Forwarded-For/Proto only from the proxies listed under
    /// "ReverseProxy:KnownProxies" (IP addresses) and "ReverseProxy:KnownNetworks"
    /// (CIDR). Without them nothing is trusted, so a client cannot fake its IP
    /// (rate limiting, audit log) or the scheme.
    /// </summary>
    public static IServiceCollection AddForemanForwardedHeaders(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();

            foreach (var proxy in config.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
                o.KnownProxies.Add(IPAddress.Parse(proxy));
            foreach (var network in config.GetSection("ReverseProxy:KnownNetworks").Get<string[]>() ?? [])
                o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        });
        return services;
    }
}
