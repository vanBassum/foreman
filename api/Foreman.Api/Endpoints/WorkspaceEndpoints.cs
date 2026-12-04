using Foreman.Api.Workspace;

namespace Foreman.Api.Endpoints;

public sealed record ProjectInput(string? Name);

public sealed record MemberInput(string? Email);

/// <summary>Without a name, the last part of the URL.</summary>
public sealed record RepositoryInput(string? Name, string? Url);

/// <summary>Without a worker, whichever of the user's workers comes first.</summary>
public sealed record StartSessionInput(Guid ProjectId, Guid? WorkerId, string? Title, string? Message);

public sealed record SendInput(string? Text);

/// <summary>Approve for an approval, Answer for a question.</summary>
public sealed record AnswerInput(bool? Approve, string? Answer);

/// <summary>
/// The workspace for the UI: each user sees and works in only their own
/// projects and sessions. The UI asks again every few seconds for changes.
/// </summary>
public static class WorkspaceEndpoints
{
    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Workspace").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (WorkspaceException e)
                {
                    return Results.Problem(statusCode: e.Status, title: e.Code);
                }
            });

        group.MapGet("/workspace", (HttpContext http, WorkspaceService ws, CancellationToken ct) => ws.GetWorkspace(Acting.From(http.User), ct))
            .WithName("Workspace_Get");

        group.MapPost("/projects", async (ProjectInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.CreateProject(Acting.From(http.User), input.Name, ct)))
            .WithName("Project_Create")
            .Produces<ProjectDto>();

        group.MapPut("/projects/{id:guid}", async (Guid id, ProjectInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.RenameProject(Acting.From(http.User), id, input.Name, ct)))
            .WithName("Project_Update")
            .Produces<ProjectDto>();

        group.MapDelete("/projects/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeleteProject(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Project_Delete");

        group.MapPost("/projects/{id:guid}/members", async (Guid id, MemberInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.AddMember(Acting.From(http.User), id, input.Email, ct)))
            .WithName("Project_AddMember")
            .Produces<ProjectDto>();

        // The owner takes someone out, or a member leaves (their own id).
        group.MapDelete("/projects/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.RemoveMember(Acting.From(http.User), id, userId, ct);
                return Results.NoContent();
            })
            .WithName("Project_RemoveMember");

        group.MapPut("/projects/{id:guid}/workers/{workerId:guid}", async (Guid id, Guid workerId, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.LendWorker(Acting.From(http.User), id, workerId, ct)))
            .WithName("Project_LendWorker")
            .Produces<ProjectDto>();

        group.MapDelete("/projects/{id:guid}/workers/{workerId:guid}", async (Guid id, Guid workerId, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.TakeBackWorker(Acting.From(http.User), id, workerId, ct)))
            .WithName("Project_TakeBackWorker")
            .Produces<ProjectDto>();

        group.MapPost("/projects/{id:guid}/repositories", async (Guid id, RepositoryInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.AddRepository(Acting.From(http.User), id, input.Name, input.Url, ct)))
            .WithName("Repository_Add")
            .Produces<RepositoryDto>();

        group.MapPut("/repositories/{id:guid}", async (Guid id, RepositoryInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.UpdateRepository(Acting.From(http.User), id, input.Name, input.Url, ct)))
            .WithName("Repository_Update")
            .Produces<RepositoryDto>();

        group.MapDelete("/repositories/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeleteRepository(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Repository_Delete");

        group.MapPost("/sessions", async (StartSessionInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.StartSession(Acting.From(http.User), input.ProjectId, input.WorkerId, input.Title, input.Message, ct)))
            .WithName("Session_Start")
            .Produces<SessionDto>();

        group.MapGet("/sessions/{id:guid}/messages", async (Guid id, long? after, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.GetMessages(Acting.From(http.User), id, after, ct)))
            .WithName("Session_GetMessages")
            .Produces<List<MessageDto>>();

        group.MapPost("/sessions/{id:guid}/messages", async (Guid id, SendInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.Send(Acting.From(http.User), id, input.Text, ct)))
            .WithName("Session_Send")
            .Produces<MessageDto>();

        group.MapPost("/sessions/{id:guid}/answer", async (Guid id, AnswerInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.Answer(Acting.From(http.User), id, input.Approve, input.Answer, ct)))
            .WithName("Session_Answer")
            .Produces<SessionDto>();

        return app;
    }
}
