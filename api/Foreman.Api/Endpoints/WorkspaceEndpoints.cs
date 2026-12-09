using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Endpoints;

public sealed record ProjectInput(string? Name);

public sealed record MemberInput(string? Email);

/// <summary>Without a name, the last part of the URL.</summary>
public sealed record RepositoryInput(string? Name, string? Url);

/// <summary>
/// Without a worker, whichever of the user's workers comes first. Without a goal, none.
/// <see cref="AttachmentIds"/>: uploads to the project (POST /api/projects/{id}/attachments) that go with the message.
/// </summary>
public sealed record StartSessionInput(Guid ProjectId, Guid? WorkerId, string? Title, string? Message, Guid? GoalId = null, Guid[]? AttachmentIds = null);

/// <summary>Null: unlinked from its goal.</summary>
public sealed record SessionGoalInput(Guid? GoalId);

/// <summary>On a change, null leaves a field as it is; an empty description clears it.</summary>
public sealed record GoalInput(string? Title, string? Description, GoalStatus? Status);

/// <summary><see cref="AttachmentIds"/>: uploads to the session's project that go with it; with any, the text may be empty.</summary>
public sealed record SendInput(string? Text, Guid[]? AttachmentIds = null);

/// <summary>
/// With whom a worker is shared in a project: everyone in it (also without a
/// body), or only <see cref="Members"/>, by user id.
/// </summary>
public sealed record WorkerShareInput(bool? AllMembers, Guid[]? Members);

/// <summary>Null: the environment runs nowhere.</summary>
public sealed record EnvironmentWorkerInput(Guid? WorkerId);

/// <summary>
/// What the environment is to run: <see cref="Ref"/>, or the branch of
/// <see cref="SessionId"/>; neither: the default branch. Of one repository, or all.
/// </summary>
public sealed record EnvironmentRefInput(string? Ref, Guid? RepositoryId = null, Guid? SessionId = null);

public sealed record EnvironmentProcessInput(string? Name, string? Command, string? Directory);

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

        // Shares one of the user's workers in the project, or changes with whom.
        group.MapPut("/projects/{id:guid}/workers/{workerId:guid}", async (Guid id, Guid workerId, WorkerShareInput? input, HttpContext http,
                    WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.ShareWorker(Acting.From(http.User), id, workerId, input?.AllMembers ?? true, input?.Members, ct)))
            .WithName("Project_ShareWorker")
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
                Results.Ok(await ws.StartSession(Acting.From(http.User), input.ProjectId, input.WorkerId, input.Title, input.Message, ct, input.GoalId,
                    attachmentIds: input.AttachmentIds)))
            .WithName("Session_Start")
            .Produces<SessionDto>();

        group.MapPut("/sessions/{id:guid}/goal", async (Guid id, SessionGoalInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SetSessionGoal(Acting.From(http.User), id, input.GoalId, ct)))
            .WithName("Session_SetGoal")
            .Produces<SessionDto>();

        group.MapDelete("/sessions/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeleteSession(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Session_Delete");

        group.MapPost("/sessions/{id:guid}/stop", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.StopSession(Acting.From(http.User), id, ct)))
            .WithName("Session_Stop")
            .Produces<SessionDto>();

        group.MapPost("/projects/{id:guid}/goals", async (Guid id, GoalInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.CreateGoal(Acting.From(http.User), id, input.Title, input.Description, input.Status, ct)))
            .WithName("Goal_Create")
            .Produces<GoalDto>();

        group.MapGet("/goals/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.GetGoal(Acting.From(http.User), id, ct)))
            .WithName("Goal_Get")
            .Produces<GoalDetailDto>();

        group.MapPut("/goals/{id:guid}", async (Guid id, GoalInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.UpdateGoal(Acting.From(http.User), id, input.Title, input.Description, input.Status, ct)))
            .WithName("Goal_Update")
            .Produces<GoalDto>();

        group.MapDelete("/goals/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeleteGoal(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Goal_Delete");

        group.MapGet("/sessions/{id:guid}/messages", async (Guid id, long? after, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.GetMessages(Acting.From(http.User), id, after, ct)))
            .WithName("Session_GetMessages")
            .Produces<List<MessageDto>>();

        group.MapPost("/sessions/{id:guid}/messages", async (Guid id, SendInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.Send(Acting.From(http.User), id, input.Text, ct, input.AttachmentIds)))
            .WithName("Session_Send")
            .Produces<MessageDto>();

        group.MapPost("/sessions/{id:guid}/answer", async (Guid id, AnswerInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.Answer(Acting.From(http.User), id, input.Approve, input.Answer, ct)))
            .WithName("Session_Answer")
            .Produces<SessionDto>();

        // The session's project in a personal checkout on the person's own computer, never on the worker.
        group.MapGet("/sessions/{id:guid}/local-checkout", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SessionLocalCheckout(Acting.From(http.User), id, ct)))
            .WithName("Session_LocalCheckout")
            .Produces<LocalCheckoutDto>();

        /* ------------------- the project's development environment ------------------- */

        group.MapGet("/projects/{id:guid}/environment", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.GetEnvironment(Acting.From(http.User), id, ct)))
            .WithName("Environment_Get")
            .Produces<EnvironmentDto>();

        group.MapGet("/projects/{id:guid}/local-checkout", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.ProjectLocalCheckout(Acting.From(http.User), id, ct)))
            .WithName("Project_LocalCheckout")
            .Produces<LocalCheckoutDto>();

        group.MapPut("/projects/{id:guid}/environment/worker", async (Guid id, EnvironmentWorkerInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SetEnvironmentWorker(Acting.From(http.User), id, input.WorkerId, ct)))
            .WithName("Environment_SetWorker")
            .Produces<EnvironmentDto>();

        group.MapPost("/projects/{id:guid}/environment/run", async (Guid id, EnvironmentRefInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.RunInEnvironment(Acting.From(http.User), id, input.Ref, input.RepositoryId, input.SessionId, ct)))
            .WithName("Environment_Run")
            .Produces<EnvironmentDto>();

        group.MapPost("/projects/{id:guid}/environment/refresh", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.RefreshEnvironment(Acting.From(http.User), id, ct)))
            .WithName("Environment_Refresh")
            .Produces<EnvironmentDto>();

        group.MapPost("/projects/{id:guid}/environment/processes", async (Guid id, EnvironmentProcessInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SetEnvironmentProcess(Acting.From(http.User), id, null, input.Name, input.Command, input.Directory, ct)))
            .WithName("Environment_AddProcess")
            .Produces<EnvironmentDto>();

        group.MapPut("/projects/{id:guid}/environment/processes/{processId:guid}", async (Guid id, Guid processId, EnvironmentProcessInput input, HttpContext http,
                WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SetEnvironmentProcess(Acting.From(http.User), id, processId, input.Name, input.Command, input.Directory, ct)))
            .WithName("Environment_UpdateProcess")
            .Produces<EnvironmentDto>();

        group.MapDelete("/projects/{id:guid}/environment/processes/{processId:guid}", async (Guid id, Guid processId, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.RemoveEnvironmentProcess(Acting.From(http.User), id, processId.ToString(), ct)))
            .WithName("Environment_RemoveProcess")
            .Produces<EnvironmentDto>();

        return app;
    }
}
