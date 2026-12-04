using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace Foreman.Api.Mcp;

/// <summary>
/// AI clients (Claude, ChatGPT, an editor) on /api/mcp: the MCP server, its
/// OAuth sign-in and the token scheme. Only /api/mcp takes a token; the session
/// cookie does not count there, so its 401 always tells the client how to sign
/// in, also when a browser session rides along.
/// </summary>
public static class McpSetup
{
    public const string Policy = "Mcp";

    public static IServiceCollection AddForemanMcp(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<McpOptions>(config.GetSection(McpOptions.Section));
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpTokenHandler>(McpTokenHandler.SchemeName, _ => { });
        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, p => p.AddAuthenticationSchemes(McpTokenHandler.SchemeName).RequireAuthenticatedUser());

        services.AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "Foreman", Version = "1.0" };
                o.ServerInstructions = ForemanTools.ServerInstructions;
            })
            // Stateless: every request carries its token, any instance answers.
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<ForemanTools>();
        return services;
    }

    public static IEndpointRouteBuilder MapForemanMcp(this IEndpointRouteBuilder app)
    {
        app.MapMcpOAuthEndpoints();
        app.MapMcpConnectionEndpoints();
        app.MapMcp(McpOAuthEndpoints.McpPath).RequireAuthorization(Policy).ExcludeFromDescription();
        return app;
    }
}
