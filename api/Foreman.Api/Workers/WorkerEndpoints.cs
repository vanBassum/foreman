using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Security;
using Foreman.Api.Workspace;

namespace Foreman.Api.Workers;

public sealed record PairingStartInput(string? Name);

public sealed record PairingTokenInput(string? DeviceCode);

public sealed record PairingAllowInput(string? Name);

/// <param name="Usage">The Claude subscription's usage limits as the daemon knows them; for the worker's owner alone.</param>
/// <param name="Features">What the daemon can do, e.g. "attachments"; an older daemon sends none.</param>
/// <param name="Environments">The projects' environments it runs, and how far it got with the latest change.</param>
public sealed record PollInput(int Capacity, Guid[]? Running, ProcessReportInput[]? Processes = null, UsageReportInput? Usage = null, string[]? Features = null,
    EnvironmentReportInput[]? Environments = null);

/// <summary>A process of the project's environment, as the session's agent starts it.</summary>
public sealed record EnvironmentProcessInput(string? Name, string? Command, string? Directory);

/// <summary>Null: the session's own branch.</summary>
public sealed record EnvironmentRunInput(string? Ref);

public sealed record ProcessActionInput(string? Action);

/// <summary>Null: as many as the worker itself asks for.</summary>
public sealed record MaxSessionsInput(int? MaxSessions);

public sealed record CheckoutInput(string? Path, string? Branch);

/// <param name="ContextTokens">How much of its context the agent's conversation fills now.</param>
public sealed record AgentMessageInput(string? Text, string[]? Steps, int? ContextTokens = null);

public sealed record TitleInput(string? Title);

public sealed record DoneInput(string? Summary);

/// <summary>How an integration went in one repository (the daemon's SessionIntegrator).</summary>
public sealed record IntegrationRepositoryInput(Guid Id, IntegrationRepositoryState State, string? SessionCommit = null, string? TargetCommit = null,
    string[]? Files = null, string? Error = null);

public sealed record IntegrationReportInput(IntegrationRepositoryInput[]? Repositories);

public sealed record AgentMessageResultDto(long Id);

public sealed record FinishInput(
    long HandledThrough,
    string? AgentSessionId,
    bool Failed,
    string? Error,
    int? ContextTokens = null,
    int? ContextWindow = null,
    TurnUsageInput? Usage = null,
    bool Stopped = false,
    long? AgentMs = null);

/// <summary>What the agent used in one turn, its subagents included.</summary>
/// <param name="PeakContextTokens">The most its context held at one call of the turn.</param>
public sealed record TurnUsageInput(
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    int? PeakContextTokens = null);

/// <summary>An RFC 8628 style error for the daemon's pairing poll.</summary>
public sealed record PairingErrorDto([property: JsonPropertyName("error")] string Error);

/// <summary>
/// The daemon's API. Pairing (<see cref="PairingPath"/>) is open: the daemon has
/// no token yet; the user allows it on /pair in the UI, signed in as always.
/// Everything else under <see cref="DaemonPath"/> takes only a worker token.
/// Both take no cookie, so they are exempt from the CSRF check.
/// </summary>
public static class WorkerEndpoints
{
    public const string DaemonPath = "/api/worker";
    public const string PairingPath = "/api/worker/pair";

    public static IServiceCollection AddForemanWorkers(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, WorkerTokenHandler>(WorkerTokenHandler.SchemeName, _ => { });
        services.AddAuthorizationBuilder()
            .AddPolicy(WorkerTokenHandler.Policy, p => p.AddAuthenticationSchemes(WorkerTokenHandler.SchemeName).RequireAuthenticatedUser());
        services.AddScoped<WorkerService>();
        services.AddSingleton<WorkerProcesses>();
        services.AddSingleton<WorkerEnvironments>();
        services.AddSingleton<WorkerSlots>();
        services.AddScoped<QueueDiagnostics>();
        services.AddSingleton<WorkerReleases>();
        services.AddSingleton<WorkerUsage>();
        services.AddSingleton<SessionStops>();
        return services;
    }

    private static readonly Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Refusals =
        async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (WorkspaceException e)
            {
                return Results.Problem(statusCode: e.Status, title: e.Code);
            }
        };

    public static IEndpointRouteBuilder MapWorkerEndpoints(this IEndpointRouteBuilder app)
    {
        /* ---------------- pairing: the daemon, without a token ---------------- */

        var pairing = app.MapGroup(PairingPath).WithTags("Worker pairing").AllowAnonymous();

        pairing.MapPost("/", async (PairingStartInput input, WorkerService workers, IOptions<AuthSettings> settings, CancellationToken ct) =>
                Results.Ok(await workers.StartPairing(input.Name, settings.Value.PublicOrigin, ct)))
            .WithName("WorkerPairing_Start")
            // Starting is limited like signing in; the poll that follows every few
            // seconds is not: it needs the 256-bit device code to mean anything.
            .RequireRateLimiting(RateLimiting.AuthPolicy)
            .Produces<PairingStartDto>();

        pairing.MapPost("/token", async (PairingTokenInput input, WorkerService workers, CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(await workers.PollPairing(input.DeviceCode, ct));
                }
                catch (WorkspaceException e)
                {
                    return Results.Json(new PairingErrorDto(e.Code), statusCode: StatusCodes.Status400BadRequest);
                }
            })
            .WithName("WorkerPairing_Token")
            .Produces<PairingTokenDto>()
            .Produces<PairingErrorDto>(StatusCodes.Status400BadRequest);

        /* ------------- pairing and workers: the user, in the UI --------------- */

        var ui = app.MapGroup("/api/workers").WithTags("Workers").RequireAuthorization().AddEndpointFilter(Refusals);

        ui.MapGet("/pairing/{code}", async (string code, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.GetPairing(code, ct)))
            .WithName("WorkerPairing_Get")
            .Produces<PairingInfoDto>();

        ui.MapPost("/pairing/{code}/allow", async (string code, PairingAllowInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
            {
                await workers.Allow(Acting.From(http.User), code, input.Name, ct);
                return Results.NoContent();
            })
            .WithName("WorkerPairing_Allow");

        ui.MapPost("/pairing/{code}/deny", async (string code, WorkerService workers, CancellationToken ct) =>
            {
                await workers.Deny(code, ct);
                return Results.NoContent();
            })
            .WithName("WorkerPairing_Deny");

        // The Claude subscription usage of the user's own workers: their own account, so never anyone else's.
        ui.MapGet("/usage", async (HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.ListUsage(Acting.From(http.User), ct)))
            .WithName("Worker_Usage")
            .Produces<List<WorkerUsageDto>>();

        ui.MapPut("/{id:guid}", async (Guid id, PairingAllowInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.RenameWorker(Acting.From(http.User), id, input.Name, ct);
                return Results.NoContent();
            })
            .WithName("Worker_Rename");

        // How many sessions may run on the worker at once; null: the worker's own setting.
        ui.MapPut("/{id:guid}/max-sessions", async (Guid id, MaxSessionsInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.SetWorkerMaxSessions(Acting.From(http.User), id, input.MaxSessions, ct)))
            .WithName("Worker_SetMaxSessions")
            .Produces<WorkerDto>();

        ui.MapDelete("/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeleteWorker(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Worker_Delete");

        // Stop, restart or remove a process on the worker; the daemon does it at its next poll.
        ui.MapPost("/{id:guid}/processes/{processId:guid}", async (Guid id, Guid processId, ProcessActionInput input, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.AskProcess(Acting.From(http.User), id, processId, input.Action, ct);
                return Results.Accepted();
            })
            .WithName("Worker_ProcessAction");

        /* ------------- the worker for download: open, like pairing ------------- */

        // What the Workers page offers, and what workers update themselves to.
        // No secret in it: the same builds for everyone.
        app.MapGet($"{DaemonPath}/release", (WorkerReleases releases) => Results.Ok(releases.Release()))
            .WithTags("Worker download")
            .WithName("Worker_Release")
            .AllowAnonymous()
            .Produces<WorkerReleaseDto>();

        app.MapGet($"{DaemonPath}/download/{{rid}}", (string rid, WorkerReleases releases) =>
                releases.Find(rid) is { } file
                    ? Results.File(file.Path, "application/octet-stream", file.Name)
                    : Results.NotFound())
            .WithTags("Worker download")
            .WithName("Worker_Download")
            .AllowAnonymous()
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream");

        /* ---------------------- the daemon, with its token --------------------- */

        var daemon = app.MapGroup(DaemonPath).WithTags("Worker").RequireAuthorization(WorkerTokenHandler.Policy).AddEndpointFilter(Refusals);

        daemon.MapPost("/poll", async (PollInput input, HttpContext http, WorkerService workers, WorkerProcesses processes, WorkerUsage usage, SessionStops stops, CancellationToken ct) =>
            {
                var workerId = WorkerTokenHandler.GetWorkerId(http.User);
                usage.Reported(workerId, input.Usage);
                var result = await workers.Poll(workerId, input.Capacity, input.Running ?? [], ct, input.Features);
                var reported = input.Processes ?? [];
                var projectOf = await workers.ProjectsOf(reported.Where(p => p.ProjectId is null && p.SessionId is not null).Select(p => p.SessionId!.Value), ct);
                return Results.Ok(result with
                {
                    Commands = processes.Reported(workerId, reported, projectOf),
                    Stops = stops.Among(input.Running ?? []),
                    Environments = await workers.Environments(workerId, input.Environments, ct),
                    Integrations = await workers.Integrations(workerId, input.Features, ct),
                });
            })
            .WithName("Worker_Poll")
            .Produces<PollResultDto>();

        daemon.MapPost("/sessions/{id:guid}/checkout", async (Guid id, CheckoutInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.ReportCheckout(WorkerTokenHandler.GetWorkerId(http.User), id, input.Path, input.Branch, ct)))
            .WithName("Worker_ReportCheckout")
            .Produces<CheckoutDto>();

        daemon.MapPost("/sessions/{id:guid}/messages", async (Guid id, AgentMessageInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(new AgentMessageResultDto(await workers.AddAgentMessage(WorkerTokenHandler.GetWorkerId(http.User), id, input.Text, input.Steps, ct, input.ContextTokens))))
            .WithName("Worker_AddMessage")
            .Produces<AgentMessageResultDto>();

        daemon.MapPost("/sessions/{id:guid}/finish", async (Guid id, FinishInput input, HttpContext http, WorkerService workers, SessionStops stops, CancellationToken ct) =>
            {
                await workers.Finish(WorkerTokenHandler.GetWorkerId(http.User), id, input.HandledThrough, input.AgentSessionId, input.Failed, input.Error, ct,
                    input.Stopped, input.Usage, input.AgentMs);
                stops.Done(id);
                await workers.ReportContext(WorkerTokenHandler.GetWorkerId(http.User), id, input.ContextTokens, input.ContextWindow, ct, input.Usage);
                return Results.NoContent();
            })
            .WithName("Worker_Finish");

        // A file that goes with a message of a session the worker runs now.
        daemon.MapGet("/attachments/{id:guid}", async (Guid id, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Bytes((await workers.ReadAttachment(WorkerTokenHandler.GetWorkerId(http.User), id, ct)).Data, "application/octet-stream"))
            .WithName("Worker_GetAttachment");

        // The agent's conversation, kept after each turn and got back by another worker (Transcripts).
        daemon.MapGet("/sessions/{id:guid}/transcripts/{agentSessionId}", async (Guid id, string agentSessionId, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.TranscriptFiles(WorkerTokenHandler.GetWorkerId(http.User), id, agentSessionId, ct)))
            .WithName("Worker_ListTranscriptFiles")
            .Produces<List<TranscriptFileDto>>();

        daemon.MapGet("/sessions/{id:guid}/transcripts/{agentSessionId}/file", async (Guid id, string agentSessionId, string? path, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Stream(await workers.ReadTranscriptFile(WorkerTokenHandler.GetWorkerId(http.User), id, agentSessionId, path, ct), "application/gzip"))
            .WithName("Worker_GetTranscriptFile");

        // The body is the file, gzipped.
        daemon.MapPut("/sessions/{id:guid}/transcripts/{agentSessionId}/file", async (Guid id, string agentSessionId, string? path, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.SaveTranscriptFile(WorkerTokenHandler.GetWorkerId(http.User), id, agentSessionId, path, http.Request.Body, ct)))
            .WithName("Worker_SaveTranscriptFile")
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(Transcripts.MaxUploadSize))
            .Produces<TranscriptFileDto>();

        // The agent starts a process in its project's environment: it stays there, and starts again after every change.
        daemon.MapPost("/sessions/{id:guid}/environment/processes", async (Guid id, EnvironmentProcessInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.SetEnvironmentProcess(WorkerTokenHandler.GetWorkerId(http.User), id, input.Name, input.Command, input.Directory, ct)))
            .WithName("Worker_SetEnvironmentProcess")
            .Produces<EnvironmentHostDto>();

        // The agent has its project's environment run its branch, or another ref.
        daemon.MapPost("/sessions/{id:guid}/environment/run", async (Guid id, EnvironmentRunInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(await workers.RunInEnvironment(WorkerTokenHandler.GetWorkerId(http.User), id, input.Ref, ct)))
            .WithName("Worker_RunInEnvironment")
            .Produces<EnvironmentHostDto>();

        // The agent names its session anew when the work has moved on.
        daemon.MapPost("/sessions/{id:guid}/title", async (Guid id, TitleInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
            {
                await workers.SetTitle(WorkerTokenHandler.GetWorkerId(http.User), id, input.Title, ct);
                return Results.NoContent();
            })
            .WithName("Worker_SetTitle");

        // The agent reports the work done: a signal in the conversation, not a status. Only an orchestrator completes a session.
        daemon.MapPost("/sessions/{id:guid}/done", async (Guid id, DoneInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
                Results.Ok(new AgentMessageResultDto(await workers.ReportDone(WorkerTokenHandler.GetWorkerId(http.User), id, input.Summary, ct))))
            .WithName("Worker_ReportDone")
            .Produces<AgentMessageResultDto>();

        // How an integration of a session went: per repository merged, conflicting, held back or refused.
        daemon.MapPost("/integrations/{id:guid}", async (Guid id, IntegrationReportInput input, HttpContext http, WorkerService workers, CancellationToken ct) =>
            {
                await workers.ReportIntegration(WorkerTokenHandler.GetWorkerId(http.User), id, input.Repositories, ct);
                return Results.NoContent();
            })
            .WithName("Worker_ReportIntegration");

        return app;
    }
}
