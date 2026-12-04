using System.ComponentModel;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Forwarding;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Mcp;

/// <summary>Who the AI acts for: the user who allowed the connection.</summary>
public sealed record WhoAmIInfo(Guid Id, string Email, string Name, bool IsAdmin);

/// <summary>A port a process listens on, and the link that opens it in the user's browser through Foreman.</summary>
public sealed record AppDto(int Port, string Url);

/// <summary>
/// A process of a project without its output (process_output reads that).
/// <see cref="SessionId"/>: the session whose folder it runs in; null for the
/// project's own folder on the worker.
/// </summary>
public sealed record ProcessInfoDto(
    Guid Id,
    Guid WorkerId,
    Guid ProjectId,
    Guid? SessionId,
    string Name,
    string Command,
    string Directory,
    ProcessStatus Status,
    int? ExitCode,
    IReadOnlyList<AppDto> Apps);

/// <summary>A link that opens a running app for whoever has it, until <see cref="ExpiresAt"/>.</summary>
public sealed record AppLinkDto(string Url, int Port, DateTimeOffset ExpiresAt);

public sealed record ProcessOutputDto(Guid Id, string Name, ProcessStatus Status, IReadOnlyList<string> Lines);

/// <summary>
/// A worker with what is on it: working folders, processes, the sessions not
/// yet done, and its slots (how many sessions it runs at once, and runs now).
/// </summary>
public sealed record WorkerDetailDto(
    WorkerDto Worker,
    IReadOnlyList<CheckoutDto> Checkouts,
    IReadOnlyList<ProcessInfoDto> Processes,
    IReadOnlyList<SessionDto> ActiveSessions,
    WorkerSlotsDto? Slots = null);

/// <summary>
/// The MCP tools on /api/mcp, with the rights of the signed-in user: what the
/// user can do in the UI, an AI can do here. The orchestration itself stays
/// with the AI. Pairing a new worker is the exception: it takes the person at
/// the machine.
/// </summary>
[McpServerToolType]
public sealed class ForemanTools(
    IHttpContextAccessor http,
    WorkspaceService workspace,
    QueueDiagnostics queue,
    IOptions<AuthSettings> auth,
    Forwarding.Forwarding forwarding)
{
    public const string ServerInstructions =
        "Foreman runs coding-agent sessions in projects, on workers (machines). " +
        "A project holds git repositories; a session gets its own branch in each. " +
        "A project can be shared with other people (share_project), and a worker lent to it (lend_worker). " +
        "Set up with create_project and add_repository; see the machines with list_workers. " +
        "Find work with list_projects and list_sessions, read a session with get_session, " +
        "start one with start_session, and pass on work with send_message (it also resumes an idle or failed session). " +
        "A session in status 'waiting' needs an answer: answer_session. " +
        "A session that stays queued: queue_status says why (a full or offline worker, its place in line). " +
        "Keep sessions focused: a session's agent carries its whole conversation along, and contextTokens of contextWindow says how full it is. " +
        "Start a new session (start_session, with a short summary of what it needs to know) for a new piece of work, " +
        "and when a session's context is more than about half full; send_message only for follow-ups on the same work. " +
        "Agents run dev servers as processes: list_processes gives them with links for the user's browser, process_output their output, " +
        "and app_link a link you can fetch or browse yourself to test an app. " +
        "The tools act with the rights of the person who connected you, and everything you do shows as done by you on their behalf.";

    /// <summary>Lines process_output returns when not asked for a number.</summary>
    public const int DefaultOutputLines = 100;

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

    private static async Task<string> Run(Func<Task> action)
    {
        await Run(async () => { await action(); return 0; });
        return "ok";
    }

    private ProcessInfoDto ToInfo(ProcessDto p) => new(
        p.Id, p.WorkerId, p.ProjectId, p.SessionId, p.Name, p.Command, p.Directory, p.Status, p.ExitCode,
        p.Ports.Select(port => new AppDto(port, AppUrl(p.WorkerId, port))).ToList());

    /// <summary>The link the UI opens an app with (see ForwardingEndpoints): it signs the browser in on the app's host.</summary>
    private string AppUrl(Guid workerId, int port) =>
        $"{auth.Value.PublicOrigin}/api/forward/open?worker={workerId}&port={port}";

    /* --------------------------------- user --------------------------------- */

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

    /* ------------------------------- projects ------------------------------- */

    [McpServerTool(Name = "list_projects", ReadOnly = true), Description("The user's projects, with their repositories.")]
    public Task<List<ProjectDto>> ListProjects(CancellationToken ct) => workspace.ListProjects(Acting, ct);

    [McpServerTool(Name = "get_project", ReadOnly = true), Description("One project with its repositories.")]
    public Task<ProjectDto> GetProject(
        [Description("Project id or name.")] string project,
        CancellationToken ct = default) =>
        Run(async () => await workspace.GetProject(Acting, await workspace.ResolveProject(Acting, project, ct), ct));

    [McpServerTool(Name = "create_project", Destructive = false),
     Description("Creates a project. Add its git repositories with add_repository before starting sessions in it.")]
    public Task<ProjectDto> CreateProject(
        [Description("A name, unique among the user's projects.")] string name,
        CancellationToken ct = default) =>
        Run(() => workspace.CreateProject(Acting, name, ct));

    [McpServerTool(Name = "rename_project", Destructive = false), Description("Gives a project a new name.")]
    public Task<ProjectDto> RenameProject(
        [Description("Project id or name.")] string project,
        [Description("The new name.")] string name,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RenameProject(Acting, await workspace.ResolveProject(Acting, project, ct), name, ct));

    [McpServerTool(Name = "delete_project", Destructive = true),
     Description("Deletes a project the user owns with all its sessions and their conversations, for everyone in it. This cannot be undone.")]
    public Task<string> DeleteProject(
        [Description("Project id or name.")] string project,
        CancellationToken ct = default) =>
        Run(async () => await workspace.DeleteProject(Acting, await workspace.ResolveProject(Acting, project, ct), ct));

    [McpServerTool(Name = "share_project", Destructive = false),
     Description("Shares a project the user owns with someone who signs in to Foreman: they see and do everything in it but manage it.")]
    public Task<ProjectDto> ShareProject(
        [Description("Project id or name.")] string project,
        [Description("The other person's e-mail address, as they sign in to Foreman.")] string email,
        CancellationToken ct = default) =>
        Run(async () => await workspace.AddMember(Acting, await workspace.ResolveProject(Acting, project, ct), email, ct));

    [McpServerTool(Name = "remove_member", Destructive = true),
     Description("Takes someone out of a project the user owns, or, with the user's own e-mail, leaves a project shared with them. " +
                 "Their workers leave the project with them.")]
    public Task<string> RemoveMember(
        [Description("Project id or name.")] string project,
        [Description("The member's e-mail address or id.")] string member,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var found = await workspace.GetProject(acting, await workspace.ResolveProject(acting, project, ct), ct);
            var who = found.Members.FirstOrDefault(m =>
                    string.Equals(m.Email, member.Trim(), StringComparison.OrdinalIgnoreCase) || m.Id.ToString() == member.Trim().ToLowerInvariant())
                ?? throw WorkspaceException.NotFound("member");
            await workspace.RemoveMember(acting, found.Id, who.Id, ct);
        });

    [McpServerTool(Name = "lend_worker", Destructive = false),
     Description("Lends one of the user's workers to a project they are in: anyone in the project can then run its sessions on it, " +
                 "each session in its own folder and branch.")]
    public Task<ProjectDto> LendWorker(
        [Description("Project id or name.")] string project,
        [Description("Worker id or name.")] string worker,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            return await workspace.LendWorker(acting, await workspace.ResolveProject(acting, project, ct),
                (await workspace.ResolveWorker(acting, worker, ct)).Id, ct);
        });

    [McpServerTool(Name = "take_back_worker", Destructive = true),
     Description("Takes a lent worker back from a project. Others' sessions on it go on elsewhere at their next message.")]
    public Task<ProjectDto> TakeBackWorker(
        [Description("Project id or name.")] string project,
        [Description("Worker id or name.")] string worker,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            return await workspace.TakeBackWorker(acting, await workspace.ResolveProject(acting, project, ct),
                (await workspace.ResolveWorker(acting, worker, ct)).Id, ct);
        });

    /* ----------------------------- repositories ----------------------------- */

    [McpServerTool(Name = "add_repository", Destructive = false),
     Description("Adds a git repository to a project. Sessions started after this clone it on their worker.")]
    public Task<RepositoryDto> AddRepository(
        [Description("Project id or name.")] string project,
        [Description("The URL git clones from, as the worker can reach it (https or ssh).")] string url,
        [Description("The folder name in the session's working folder. Leave out to use the last part of the URL.")] string? name = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.AddRepository(Acting, await workspace.ResolveProject(Acting, project, ct), name, url, ct));

    [McpServerTool(Name = "update_repository", Destructive = false),
     Description("Changes a repository's URL or folder name. Leave out what stays the same.")]
    public Task<RepositoryDto> UpdateRepository(
        Guid repositoryId,
        [Description("The new URL.")] string? url = null,
        [Description("The new folder name; empty to use the last part of the URL.")] string? name = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var current = await workspace.GetRepository(Acting, repositoryId, ct);
            return await workspace.UpdateRepository(Acting, repositoryId, name ?? current.Name, url ?? current.Url, ct);
        });

    [McpServerTool(Name = "remove_repository", Destructive = true),
     Description("Takes a repository out of its project. Existing working folders on workers keep their copy.")]
    public Task<string> RemoveRepository(Guid repositoryId, CancellationToken ct = default) =>
        Run(() => workspace.DeleteRepository(Acting, repositoryId, ct));

    /* -------------------------------- workers ------------------------------- */

    [McpServerTool(Name = "list_workers", ReadOnly = true),
     Description("The user's workers: the machines that run sessions, and whether each is online.")]
    public Task<List<WorkerDto>> ListWorkers(CancellationToken ct) => workspace.ListWorkers(Acting, ct);

    [McpServerTool(Name = "get_worker", ReadOnly = true),
     Description("A worker with its working folders, its processes, the sessions on it that are not done, " +
                 "and its slots: how many sessions it runs at once (capacity, as its daemon reported it at its last poll), how many run now, and how many are free.")]
    public Task<WorkerDetailDto> GetWorker(
        [Description("Worker id or name.")] string worker,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var found = await workspace.ResolveWorker(acting, worker, ct);
            var sessions = await workspace.ListSessions(acting, null, null, ct);
            return new WorkerDetailDto(
                found,
                await workspace.ListCheckouts(acting, found.Id, ct),
                (await workspace.ListProcesses(acting, null, null, found.Id, ct)).Select(ToInfo).ToList(),
                sessions.Where(s => s.WorkerId == found.Id && s.Status is not (AgentSessionStatus.Idle or AgentSessionStatus.Failed)).ToList(),
                queue.Slots(found.Id, sessions.Select(s => s.Id).ToHashSet()));
        });

    [McpServerTool(Name = "queue_status", ReadOnly = true),
     Description("Why queued sessions wait, without changing anything. Per worker: its slots (capacity: how many sessions its daemon runs at once, " +
                 "its Foreman:Capacity setting, 2 unless set, at most 8; running and free, as of its last poll every few seconds), " +
                 "how many queued sessions it may take, and the scheduler's recent events there (sessions taken up, slots freed, sessions queued again). " +
                 "Per queued session: the worker most likely to take it, its place in line there (1 is next; a worker takes the longest unchanged first, " +
                 "so a message to a queued session puts it at the back), and the reason it waits: next_up (a slot is free, taken within seconds), " +
                 "behind_others, worker_full (wait for a running session to end its turn), no_slot_report (the daemon has not polled lately), " +
                 "worker_offline, or no_worker. The worker's own console log is not sent to Foreman.")]
    public Task<QueueStatusDto> QueueStatus(
        [Description("Worker id or name. Leave out for all the user's workers.")] string? worker = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            Guid? workerId = worker is null ? null : (await workspace.ResolveWorker(acting, worker, ct)).Id;
            return await queue.Status(acting, workerId, ct);
        });

    [McpServerTool(Name = "rename_worker", Destructive = false), Description("Gives a worker a new name.")]
    public Task<WorkerDto> RenameWorker(
        [Description("Worker id or name.")] string worker,
        [Description("The new name.")] string name,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var found = await workspace.ResolveWorker(acting, worker, ct);
            await workspace.RenameWorker(acting, found.Id, name, ct);
            return await workspace.ResolveWorker(acting, found.Id.ToString(), ct);
        });

    [McpServerTool(Name = "remove_worker", Destructive = true),
     Description("Removes a worker: its daemon is signed out at once and must be paired again by someone at the machine. " +
                 "Its sessions stay; a new message starts them over on another worker.")]
    public Task<string> RemoveWorker(
        [Description("Worker id or name.")] string worker,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            await workspace.DeleteWorker(acting, (await workspace.ResolveWorker(acting, worker, ct)).Id, ct);
        });

    /* ------------------------------- sessions ------------------------------- */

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
     Description("Starts a coding-agent session in a project with a first instruction. It is queued until a worker takes it up. " +
                 "Start one for each new piece of work, rather than piling work onto a long session: give it what it needs to know, as it knows nothing of other sessions.")]
    public Task<SessionDto> StartSession(
        [Description("Project id or name.")] string project,
        [Description("What the agent should do.")] string message,
        [Description("A short title. Leave out to use the start of the message.")] string? title = null,
        [Description("Worker id or name that must run it. Leave out for whichever of the user's workers comes first.")] string? worker = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            Guid? workerId = worker is null ? null : (await workspace.ResolveWorker(acting, worker, ct)).Id;
            return await workspace.StartSession(acting, projectId, workerId, title, message, ct);
        });

    [McpServerTool(Name = "send_message", Destructive = false),
     Description("Sends the agent in a session a message: more work, a correction, a follow-up on the same work. An idle or failed session is queued again. " +
                 "For unrelated work, or when the session's context is more than about half full (contextTokens of contextWindow), start a new session instead.")]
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

    /* ------------------------------- processes ------------------------------ */

    [McpServerTool(Name = "list_processes", ReadOnly = true),
     Description("The processes agents run for projects on workers (dev servers, APIs, tools), with a link per port that opens the app in the user's browser. " +
                 "They belong to a project, not to a session: every session of the project sees and manages them. " +
                 "Most run in the project's own folder on the worker (main); one with a sessionId runs in that session's folder, on its branch. " +
                 "Agents start them; ask one with send_message for a new one.")]
    public Task<List<ProcessInfoDto>> ListProcesses(
        [Description("Only the processes of this project (id or name).")] string? project = null,
        [Description("Only the processes running in this session's folder.")] Guid? sessionId = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            Guid? projectId = project is null ? null : await workspace.ResolveProject(acting, project, ct);
            return (await workspace.ListProcesses(acting, projectId, sessionId, null, ct)).Select(ToInfo).ToList();
        });

    [McpServerTool(Name = "app_link", Destructive = false),
     Description("A link to a running app (a dev server of a process) that you can fetch or open in a browser yourself, to test it. " +
                 "It needs no sign-in: it works for whoever has it, for 15 minutes, for this app only. " +
                 "The links in list_processes are for the user's own browser.")]
    public Task<AppLinkDto> AppLink(
        Guid processId,
        [Description("The port; leave out for the process's first.")] int? port = null,
        [Description("The page to open, e.g. /about. Leave out for /.")] string? path = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var p = await workspace.FindProcess(Acting, processId, ct);
            if (p.Status != ProcessStatus.Running) throw WorkspaceException.Conflict("process_not_running");
            var chosen = port ?? (p.Ports.Count > 0 ? p.Ports[0] : 0);
            if (!p.Ports.Contains(chosen)) throw WorkspaceException.Invalid("port_not_listening");
            var target = path is { Length: > 0 } x && x[0] == '/' && !x.StartsWith("//") && !x.StartsWith("/\\") ? x : "/";
            var (url, expires) = forwarding.NewAppLink(Acting.UserId, new AppAddress(p.WorkerId, chosen), target);
            return new AppLinkDto(url, chosen, expires);
        });

    [McpServerTool(Name = "process_output", ReadOnly = true),
     Description("The last lines a process printed (stdout and stderr together).")]
    public Task<ProcessOutputDto> ProcessOutput(
        Guid processId,
        [Description("How many of the last lines; at most 200.")] int lines = DefaultOutputLines,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var p = await workspace.FindProcess(Acting, processId, ct);
            return new ProcessOutputDto(p.Id, p.Name, p.Status, p.Output.TakeLast(Math.Clamp(lines, 1, WorkerProcesses.MaxOutputLines)).ToList());
        });

    [McpServerTool(Name = "stop_process", Destructive = true),
     Description("Stops a process. Its worker does it within a few seconds.")]
    public Task<string> StopProcess(Guid processId, CancellationToken ct = default) => AskProcess(processId, "stop", ct);

    [McpServerTool(Name = "restart_process", Destructive = false),
     Description("Restarts a process. Its worker does it within a few seconds.")]
    public Task<string> RestartProcess(Guid processId, CancellationToken ct = default) => AskProcess(processId, "restart", ct);

    [McpServerTool(Name = "remove_process", Destructive = true),
     Description("Stops a process if it runs and takes it off the list. Its worker does it within a few seconds.")]
    public Task<string> RemoveProcess(Guid processId, CancellationToken ct = default) => AskProcess(processId, "remove", ct);

    private Task<string> AskProcess(Guid processId, string action, CancellationToken ct) =>
        Run(async () =>
        {
            var acting = Acting;
            var p = await workspace.FindProcess(acting, processId, ct);
            await workspace.AskProcess(acting, p.WorkerId, p.Id, action, ct);
        });
}
