using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Endpoints;

public sealed record UserDto(Guid Id, string Email, string? DisplayName, bool IsAdmin, DateTime CreatedAt, DateTime? LastLoginAt, bool Disabled);

public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users").WithTags("Users").RequireAuthorization(AuthSetup.AdminPolicy);

        group.MapGet("/", async (ForemanDbContext db, CancellationToken ct) =>
            {
                var users = await db.Users
                    .OrderBy(u => u.Email)
                    .Select(u => new UserDto(u.Id, u.Email, u.DisplayName, u.IsAdmin, u.CreatedAt, u.LastLoginAt, u.DisabledAt != null))
                    .ToListAsync(ct);
                return Results.Ok(users);
            })
            .WithName("User_GetAll")
            .Produces<List<UserDto>>();

        // Blocks the account and ends all its sessions at once. An admin cannot
        // block themselves, so at least one admin always remains.
        group.MapPost("/{id:guid}/disable", async (Guid id, HttpContext http, ForemanDbContext db, AuditLog audit, TimeProvider clock, CancellationToken ct) =>
            {
                if (http.User.GetUserId() == id)
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "cannot_disable_self");

                var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
                if (user is null) return Results.NotFound();
                if (user.DisabledAt is not null) return Results.NoContent();

                user.DisabledAt = clock.GetUtcNow().UtcDateTime;
                audit.Add(AuditTypes.UserDisabled, http.User.GetUserId(), user.Email, $"target={user.Id}");
                await db.SaveChangesAsync(ct);
                await DbTicketStore.RevokeAllAsync(db, user.Id, ct);
                return Results.NoContent();
            })
            .WithName("User_Disable")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/enable", async (Guid id, HttpContext http, ForemanDbContext db, AuditLog audit, CancellationToken ct) =>
            {
                var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
                if (user is null) return Results.NotFound();
                if (user.DisabledAt is null) return Results.NoContent();

                user.DisabledAt = null;
                audit.Add(AuditTypes.UserEnabled, http.User.GetUserId(), user.Email, $"target={user.Id}");
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            })
            .WithName("User_Enable")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        // The user is reloaded on every request (DbTicketStore), so a change of
        // role applies at once, also to their AI connections.
        group.MapPost("/{id:guid}/admin", async (Guid id, HttpContext http, ForemanDbContext db, AuditLog audit, CancellationToken ct) =>
            {
                var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
                if (user is null) return Results.NotFound();
                if (user.IsAdmin) return Results.NoContent();

                user.IsAdmin = true;
                audit.Add(AuditTypes.AdminGranted, http.User.GetUserId(), user.Email, $"target={user.Id}");
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            })
            .WithName("User_GrantAdmin")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        // An admin cannot revoke their own rights, so at least one admin always remains.
        group.MapDelete("/{id:guid}/admin", async (Guid id, HttpContext http, ForemanDbContext db, AuditLog audit, CancellationToken ct) =>
            {
                if (http.User.GetUserId() == id)
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "cannot_revoke_self");

                var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
                if (user is null) return Results.NotFound();
                if (!user.IsAdmin) return Results.NoContent();

                user.IsAdmin = false;
                audit.Add(AuditTypes.AdminRevoked, http.User.GetUserId(), user.Email, $"target={user.Id}");
                await db.SaveChangesAsync(ct);
                return Results.NoContent();
            })
            .WithName("User_RevokeAdmin")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        return app;
    }
}
