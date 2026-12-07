using Foreman.Api.Auth;
using Foreman.Api.Workspace;

namespace Foreman.Api.Endpoints;

/// <summary>
/// The agent's full conversations of a session (see <see cref="Transcripts"/>),
/// for the people in its project: what is kept, and each file as a download.
/// </summary>
public static class TranscriptEndpoints
{
    public static IEndpointRouteBuilder MapTranscriptEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/sessions/{id:guid}/transcripts").WithTags("Transcripts").RequireAuthorization()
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

        group.MapGet("/", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Results.Ok(await ws.ListTranscripts(Acting.From(http.User), id, ct)))
            .WithName("Transcript_List")
            .Produces<List<SessionTranscriptDto>>();

        // Always a download, never shown: a transcript holds whatever the agent read.
        group.MapGet("/{agentSessionId}/file", async (Guid id, string agentSessionId, string? path, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                var file = await ws.ReadTranscript(Acting.From(http.User), id, agentSessionId, path, ct);
                http.Response.Headers.CacheControl = "private, no-store";
                return Results.Stream(file.Content, file.ContentType, file.Name);
            })
            .WithName("Transcript_Get");

        return app;
    }
}
