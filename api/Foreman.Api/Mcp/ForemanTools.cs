using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Mcp;

/// <summary>Who the AI acts for: the user who allowed the connection.</summary>
public sealed record WhoAmIInfo(Guid Id, string Email, string Name, bool IsAdmin);

/// <summary>
/// The MCP tools on /api/mcp, with the rights of the signed-in user. An AI
/// finds sessions, starts them, passes on work and reads progress; the
/// orchestration itself stays with the AI.
/// </summary>
[McpServerToolType]
public sealed class ForemanTools(IHttpContextAccessor http, WorkspaceService workspace)
{
    public const string ServerInstructions =
        "Foreman runs coding-agent sessions in projects, on workers (machines). " +
        "Find work with list_projects and list_sessions, read a session with get_session, " +
        "start one with start_session, and pass on work with send_message. " +
        "A session in status 'waiting' needs an answer: answer_session. " +
        "The tools act with the rights of the person who connected you, and everything you do shows as done by you on their behalf.";

    private Acting Acting => Acting.From(http.HttpContext!.User);

    /// <summary>Turns a refusal into a tool error the AI can read, with the code.</summary>
    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (WorkspaceException e)
        {
            throw new McpException(e.Code);
        }
    }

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

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description("The user's projects.")]
    public Task<List<ProjectDto>> ListProjects(CancellationToken ct) => workspace.ListProjects(Acting, ct);

    [McpServerTool(Name = "list_sessions", ReadOnly = true),
     Description("Sessions, most recently changed first, optionally of one project and in one status.")]
    public Task<List<SessionDto>> ListSessions(
        [Description("Project id or name. Leave out for all projects.")] string? project = null,
        [Description("Only sessions in this status.")] AgentSessionStatus? status = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.ListSessions(
            Acting, project is null ? null : await workspace.ResolveProject(Acting, project, ct), status, ct));

    [McpServerTool(Name = "get_session", ReadOnly = true),
     Description("A session with its conversation. Pass afterMessageId to get only the messages since that one.")]
    public Task<SessionDetailDto> GetSession(
        Guid sessionId,
        [Description("The id of the last message you already have.")] long? afterMessageId = null,
        CancellationToken ct = default) =>
        Run(async () => new SessionDetailDto(
            await workspace.GetSession(Acting, sessionId, ct),
            await workspace.GetMessages(Acting, sessionId, afterMessageId, ct)));

    [McpServerTool(Name = "start_session", Destructive = false),
     Description("Starts a coding-agent session in a project with a first instruction. It is queued until a worker takes it up.")]
    public Task<SessionDto> StartSession(
        [Description("Project id or name.")] string project,
        [Description("What the agent should do.")] string message,
        [Description("A short title. Leave out to use the start of the message.")] string? title = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.StartSession(
            Acting, await workspace.ResolveProject(Acting, project, ct), null, title, message, ct));

    [McpServerTool(Name = "send_message", Destructive = false),
     Description("Sends the agent in a session a message: more work, a correction, a follow-up.")]
    public Task<MessageDto> SendMessage(Guid sessionId, string text, CancellationToken ct = default) =>
        Run(() => workspace.Send(Acting, sessionId, text, ct));

    [McpServerTool(Name = "answer_session", Destructive = false),
     Description("Answers what a waiting session waits for: approve (true or false) for an approval, answer (text) for a question.")]
    public Task<SessionDto> AnswerSession(
        Guid sessionId,
        [Description("For an approval: allow (true) or deny (false).")] bool? approve = null,
        [Description("For a question: the answer.")] string? answer = null,
        CancellationToken ct = default) =>
        Run(() => workspace.Answer(Acting, sessionId, approve, answer, ct));
}
