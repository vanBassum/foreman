using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Mcp;

public sealed record AiConnectionDto(Guid Id, string Name, DateTime CreatedAt, DateTime ExpiresAt, DateTime? LastUsedAt);

/// <summary>
/// Your AI connections: the clients you allowed, and revoking one. Session
/// only, like every endpoint but MCP: a token cannot manage tokens.
/// </summary>
public static class McpConnectionEndpoints
{
    public static IEndpointRouteBuilder MapMcpConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var connections = app.MapGroup("/api/ai-connections").WithTags("AI");

        connections.MapGet("/", async (HttpContext http, ForemanDbContext db, TimeProvider clock, CancellationToken ct) =>
            {
                var userId = http.User.GetUserId()!.Value;
                var now = clock.GetUtcNow().UtcDateTime;
                // Expired ones are of no use to show: connecting again makes a new one.
                return await db.McpTokens.AsNoTracking()
                    .Where(t => t.UserId == userId && t.ExpiresAt > now)
                    .OrderByDescending(t => t.CreatedAt)
                    .Select(t => new AiConnectionDto(t.Id, t.Name, t.CreatedAt, t.ExpiresAt, t.LastUsedAt))
                    .ToListAsync(ct);
            })
            .WithName("AiConnections_List");

        connections.MapDelete("/{id:guid}", async (Guid id, HttpContext http, ForemanDbContext db, AuditLog audit, CancellationToken ct) =>
            {
                var userId = http.User.GetUserId()!.Value;
                var token = await db.McpTokens.SingleOrDefaultAsync(t => t.Id == id && t.UserId == userId, ct);
                if (token is null) return Results.NotFound();
                db.McpTokens.Remove(token);
                audit.Add(AuditTypes.AiRevoked, userId, http.User.FindFirst(ForemanClaims.Email)?.Value, token.Name);
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            })
            .WithName("AiConnections_Revoke");

        return app;
    }
}
