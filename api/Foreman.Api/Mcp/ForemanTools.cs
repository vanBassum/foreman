using System.ComponentModel;
using ModelContextProtocol.Server;
using Foreman.Api.Auth;

namespace Foreman.Api.Mcp;

/// <summary>Who the AI acts for: the user who allowed the connection.</summary>
public sealed record WhoAmIInfo(Guid Id, string Email, string Name, bool IsAdmin);

/// <summary>
/// The MCP tools on /api/mcp, with the rights of the signed-in user. Foreman's
/// own tools are added here as its features arrive.
/// </summary>
[McpServerToolType]
public sealed class ForemanTools(IHttpContextAccessor http)
{
    public const string ServerInstructions =
        "Foreman. The tools act with the rights of the person who connected you.";

    [McpServerTool(Name = "who_am_i", ReadOnly = true), Description("The Foreman user you act for.")]
    public WhoAmIInfo WhoAmI()
    {
        var user = http.HttpContext!.User;
        return new WhoAmIInfo(
            user.GetUserId()!.Value,
            user.FindFirst(ForemanClaims.Email)!.Value,
            user.FindFirst(ForemanClaims.Name)!.Value,
            user.IsInRole(ForemanClaims.AdminRole));
    }
}
