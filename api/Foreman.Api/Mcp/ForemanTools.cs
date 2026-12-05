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

/// <summary>A worker with what is on it: working folders, processes, and the sessions not yet done.</summary>
public sealed record WorkerDetailDto(
    WorkerDto Worker,
    IReadOnlyList<CheckoutDto> Checkouts,
    IReadOnlyList<ProcessInfoDto> Processes,
    IReadOnlyList<SessionDto> ActiveSessions);

/// <summary>
/// How many sessions may run on a worker at once. <see cref="Limit"/> is what
/// holds: <see cref="MaxSessions"/> as its owner set it in Foreman, or else
/// <see cref="WorkerCapacity"/>, what the worker's own setting asks for (null
/// until it has polled; workers ask for 2 unless configured otherwise).
/// </summary>
public sealed record WorkerLimitDto(
    Guid WorkerId,
    string Name,
    int? MaxSessions,
    int? WorkerCapacity,
    int? Limit,
    int ActiveSessions,
    bool Mine);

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
        "A session in status 'waiting' needs an answer: answer_session. stop_session ends a session's agent; " +
        "archive_session puts a finished session out of the active list (restore_session brings it back), delete_session deletes it. " +
        "A project has goals (list_goals, create_goal, update_goal): what it means to reach, with a status you set " +
        "(open, inProgress, done, cancelled); a session can work towards one goal (start_session with goalId, link_session_to_goal), " +
        "and a goal shows how many of its sessions are queued, running, waiting, idle or failed. " +
        "A session's agent runs on a model, at an effort level, within a context limit: Claude Opus 5.5, medium effort and 200k tokens unless chosen otherwise; " +
        "Claude Code compacts the conversation when it reaches the limit. " +
        "list_models gives the choices; pick them in start_session (model, effort, contextLimit) or change them for a session's next turn with set_session_model. " +
        "How many sessions run at once on a worker is its limit (get_worker_limit, set_worker_limit); more stay queued until a place frees up. " +
        "A project has one development environment (get_environment): its own folder on one worker, with each repository on a ref " +
        "and the project's apps running there as processes. It runs apart from the sessions and needs no agent: " +
        "run_in_environment has it run a session's branch, another branch or a commit, and the worker switches and restarts the processes itself; " +
        "if the switch fails, it goes back to what ran before and get_environment says why. " +
        "set_environment_process and remove_environment_process change which processes it runs, set_environment_worker where. " +
        "list_processes gives the processes (the environment's, and a session's own test ones) with links for the user's browser, " +
        "process_output their output, and app_link a link you can fetch or browse yourself to test an app. " +
        "The tools act with the rights of the person who connected you, and everything you do shows as done by you on their behalf.\n\n" +
        "Sessions spend the user's Claude subscription, and its limits are easily reached. Every model call of an agent reads its whole conversation again, " +
        "so what a session costs grows with its number of calls times the size of its conversation, and sessions side by side multiply it. " +
        "A session's usage says what it spent; get_usage says how much of the subscription's limits is used. Work with it as follows:\n" +
        "- A question is not an order to build. Answer it yourself when you can; otherwise one session that only answers: no code changes, tests or commits unless the user asks for them.\n" +
        "- One session per request of the user. Run sessions side by side only when the user asks for it, or when the pieces are large and truly independent; never more than two at once.\n" +
        "- Gather follow-ups and send them in one message: each message is a new turn that reads the whole conversation again.\n" +
        "- Go on in a session that already knows the work (send_message) while its context is less than about half full (contextTokens of contextWindow); " +
        "a new session first spends tens of thousands of tokens reading the code again. Start a new one, with a short summary of what it needs to know, " +
        "for unrelated work or when the context is more than half full.\n" +
        "- Tell the agent where to look (files, functions, what was decided), so it does not explore the whole codebase.\n" +
        "- Choose the model for the task: claude-haiku-5-5 for simple inventories and status questions, claude-sonnet-5-5 for regular implementation, " +
        "UI changes and bug fixes, claude-opus-5-5 (the default) for complex architecture, hard bugs and fundamental design decisions. Medium effort unless the work is hard.\n" +
        "- Check get_usage before starting work. Its aheadPoints says whether a limit is spent faster than its window lasts: " +
        "ahead (above 0) means slow down, behind means there is room to go on. Above 50% of a limit, or more than 10 points ahead, be frugal: " +
        "nothing side by side, the smallest model that suffices. " +
        "Above 80%, start no new building work without the user's go-ahead.\n" +
        "- Stop a session (stop_session) that goes the wrong way or does more than asked, rather than letting it run on.";

    private const string ModelParameter =
        "The model the agent runs on: claude-opus-5-5 (default), claude-sonnet-5-5, claude-haiku-5-5 or claude-fable-5-2; " +
        "\"opus\", \"sonnet\", \"haiku\" and \"fable\" work too.";

    private const string ContextLimitParameter =
        "How many tokens the agent's conversation may grow to before it is compacted, 100000 to 1000000: " +
        "100000, 200000 (default), 400000, 600000, 800000 or 1000000.";

    private const string EffortParameter =
        "How thoroughly the agent works, and so how many tokens it spends: low, medium (default), high, xhigh or max.";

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

    [McpServerTool(Name = "get_usage", ReadOnly = true),
     Description("How much of the user's Claude subscription limits is used, per worker of theirs, as its Claude Code last read it: " +
                 "per limit (kind 'session' is the five-hour window, 'weekly_all' the week of all models, 'weekly_scoped' one model's week) " +
                 "the percent used, when it resets and when it was read, and its pace: evenPacePercent, where it would be had the limit been spent evenly " +
                 "over the window, and aheadPoints, how far it runs ahead of that (above 0: slow down) or behind (below 0: there is room). " +
                 "Workers signed in with the same account show the same limits: never add them up. " +
                 "Check it before starting work: above 50% or well ahead of pace be frugal, above 80% start no new building work without the user's go-ahead.")]
    public Task<List<WorkerUsageDto>> GetUsage(CancellationToken ct = default) =>
        Run(() => workspace.ListUsage(Acting, ct));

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
     Description("A worker with its working folders, its processes and the sessions on it that are not done.")]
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
                sessions.Where(s => s.WorkerId == found.Id && s.Status is not (AgentSessionStatus.Idle or AgentSessionStatus.Failed)).ToList());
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

    private static WorkerLimitDto ToLimit(WorkerDto w) =>
        new(w.Id, w.Name, w.MaxSessions, w.WorkerCapacity, w.MaxSessions ?? w.WorkerCapacity, w.ActiveSessions, w.Mine);

    [McpServerTool(Name = "get_worker_limit", ReadOnly = true),
     Description("How many sessions may run at once on a worker (limit), as its owner set it (maxSessions) or else as the worker itself asks for (workerCapacity), " +
                 "and how many run now. Sessions beyond the limit stay queued until one finishes.")]
    public Task<WorkerLimitDto> GetWorkerLimit(
        [Description("Worker id or name.")] string worker,
        CancellationToken ct = default) =>
        Run(async () => ToLimit(await workspace.ResolveWorker(Acting, worker, ct)));

    [McpServerTool(Name = "set_worker_limit", Destructive = false),
     Description("Sets how many sessions may run at once on one of the user's own workers, 1 to 8; leave maxSessions out to go back to the worker's own setting. " +
                 "It counts from the worker's next poll, within seconds: a lower limit lets sessions that run finish and keeps the rest queued, a higher one starts more.")]
    public Task<WorkerLimitDto> SetWorkerLimit(
        [Description("Worker id or name.")] string worker,
        [Description("At most this many sessions at once, 1 to 8. Leave out for the worker's own setting.")] int? maxSessions = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var found = await workspace.ResolveWorker(acting, worker, ct);
            return ToLimit(await workspace.SetWorkerMaxSessions(acting, found.Id, maxSessions, ct));
        });

    /* --------------------------------- goals -------------------------------- */

    /// <summary>"inProgress", "in_progress", "In progress": the status an AI means.</summary>
    private static GoalStatus? ParseGoalStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var key = new string(raw.Where(char.IsAsciiLetter).ToArray());
        if (key.Equals("canceled", StringComparison.OrdinalIgnoreCase)) return GoalStatus.Cancelled;
        return Enum.TryParse<GoalStatus>(key, ignoreCase: true, out var status) && Enum.IsDefined(status)
            ? status
            : throw WorkspaceException.Invalid("status_invalid");
    }

    private const string GoalStatusText = "open, inProgress, done or cancelled";

    [McpServerTool(Name = "list_goals", ReadOnly = true),
     Description("The goals of the user's projects: what each means to reach, its status, and how many sessions work towards it by their status. " +
                 "Those still to reach come first. Filter by project, status, or text in the title or description.")]
    public Task<List<GoalDto>> ListGoals(
        [Description("Project id or name. Leave out for all projects.")] string? project = null,
        [Description($"Only goals in this status: {GoalStatusText}.")] string? status = null,
        [Description("Only goals with this text in their title or description.")] string? search = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            Guid? projectId = project is null ? null : await workspace.ResolveProject(acting, project, ct);
            return await workspace.ListGoals(acting, projectId, ParseGoalStatus(status), search, ct);
        });

    [McpServerTool(Name = "get_goal", ReadOnly = true), Description("A goal with the sessions that work towards it.")]
    public Task<GoalDetailDto> GetGoal(Guid goalId, CancellationToken ct = default) =>
        Run(() => workspace.GetGoal(Acting, goalId, ct));

    [McpServerTool(Name = "create_goal", Destructive = false),
     Description("Adds a goal to a project: something it means to reach. Link sessions to it with start_session (goalId) or link_session_to_goal.")]
    public Task<GoalDto> CreateGoal(
        [Description("Project id or name.")] string project,
        [Description("A short title.")] string title,
        [Description("What it is about, in markdown.")] string? description = null,
        [Description($"{GoalStatusText}; open when left out.")] string? status = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            return await workspace.CreateGoal(acting, projectId, title, description, ParseGoalStatus(status), ct);
        });

    [McpServerTool(Name = "update_goal", Destructive = false),
     Description("Changes a goal's title, description or status. Leave out what stays the same; an empty description clears it. " +
                 "The status is never set for you: set it to done (or cancelled) when the goal is reached (or dropped).")]
    public Task<GoalDto> UpdateGoal(
        Guid goalId,
        [Description("The new title.")] string? title = null,
        [Description("The new description, in markdown.")] string? description = null,
        [Description($"The new status: {GoalStatusText}.")] string? status = null,
        CancellationToken ct = default) =>
        Run(() => workspace.UpdateGoal(Acting, goalId, title, description, ParseGoalStatus(status), ct));

    [McpServerTool(Name = "delete_goal", Destructive = true),
     Description("Deletes a goal. Its sessions stay, without a goal. To keep it on record, set its status to cancelled instead.")]
    public Task<string> DeleteGoal(Guid goalId, CancellationToken ct = default) =>
        Run(() => workspace.DeleteGoal(Acting, goalId, ct));

    [McpServerTool(Name = "link_session_to_goal", Destructive = false),
     Description("Links a session to a goal of its own project; a session works towards at most one goal, so this replaces an earlier link.")]
    public Task<SessionDto> LinkSessionToGoal(Guid sessionId, Guid goalId, CancellationToken ct = default) =>
        Run(() => workspace.SetSessionGoal(Acting, sessionId, goalId, ct));

    [McpServerTool(Name = "unlink_session_from_goal", Destructive = false),
     Description("Takes a session off its goal; the session itself stays as it is.")]
    public Task<SessionDto> UnlinkSessionFromGoal(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.SetSessionGoal(Acting, sessionId, null, ct));

    /* ------------------------------- sessions ------------------------------- */

    [McpServerTool(Name = "list_sessions", ReadOnly = true),
     Description("Sessions, most recently changed first, optionally of one project and in one status; the active ones unless you ask for the archived ones.")]
    public Task<List<SessionDto>> ListSessions(
        [Description("Project id or name. Leave out for all projects.")] string? project = null,
        [Description("Only sessions in this status.")] AgentSessionStatus? status = null,
        [Description("true for the archived sessions instead of the active ones.")] bool archived = false,
        CancellationToken ct = default) =>
        Run(async () => await workspace.ListSessions(
            Acting, project is null ? null : await workspace.ResolveProject(Acting, project, ct), status, ct, archived));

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
        [Description("A goal of the project the session works towards. Leave out for none.")] Guid? goalId = null,
        [Description(ModelParameter + " Leave out for the default.")] string? model = null,
        [Description(ContextLimitParameter + " Leave out for the default.")] int? contextLimit = null,
        [Description(EffortParameter + " Leave out for the default.")] string? effort = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            Guid? workerId = worker is null ? null : (await workspace.ResolveWorker(acting, worker, ct)).Id;
            return await workspace.StartSession(acting, projectId, workerId, title, message, ct, goalId, model, contextLimit, effort);
        });

    [McpServerTool(Name = "list_models", ReadOnly = true),
     Description("The models a session's agent can run on, the effort levels and the context limits to choose from, with the defaults " +
                 "(Claude Opus 5.5, medium effort, 200k tokens). Pass them to start_session or set_session_model.")]
    public AgentModelOptionsDto ListModels() => AgentModels.Options;

    [McpServerTool(Name = "set_session_model", Destructive = false),
     Description("Changes the model, effort and/or context limit a session's agent runs with, from its next turn on; what you leave out stays. " +
                 "The conversation goes on as it was. A context limit below what the conversation already holds makes the agent compact it at its next turn. " +
                 "See list_models for the choices.")]
    public Task<SessionDto> SetSessionModel(
        Guid sessionId,
        [Description(ModelParameter)] string? model = null,
        [Description(ContextLimitParameter)] int? contextLimit = null,
        [Description(EffortParameter)] string? effort = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.SetSessionModel(Acting, sessionId, model, contextLimit, ct, effort));

    [McpServerTool(Name = "stop_session", Destructive = false),
     Description("Stops a session's agent: a running one within a few seconds (stopping is true until then), a queued or waiting one at once. " +
                 "The session goes idle; what was asked of it until now will not run, and what the agent already changed stays on its branch. " +
                 "Send a message to go on. Anyone in the project can stop a session.")]
    public Task<SessionDto> StopSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.StopSession(Acting, sessionId, ct));

    [McpServerTool(Name = "archive_session", Destructive = false),
     Description("Puts a finished (idle or failed) session out of the active list. Its conversation and branch stay; " +
                 "list_sessions with archived true finds it, and restore_session or a new message brings it back.")]
    public Task<SessionDto> ArchiveSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.ArchiveSession(Acting, sessionId, ct));

    [McpServerTool(Name = "restore_session", Destructive = false),
     Description("Brings an archived session back into the active list, as it was.")]
    public Task<SessionDto> RestoreSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.RestoreSession(Acting, sessionId, ct));

    [McpServerTool(Name = "delete_session", Destructive = true),
     Description("Deletes a session with its whole conversation, for everyone in the project. This cannot be undone. " +
                 "Only whoever started it, or the project's owner, can; not while its agent is running. Its folder and branch stay on the worker.")]
    public Task<string> DeleteSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.DeleteSession(Acting, sessionId, ct));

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
     Description("The processes that run for projects on workers (dev servers, APIs, tools), with a link per port that opens the app in the user's browser. " +
                 "Those without a sessionId are the project's environment's (see get_environment): every session of the project sees them. " +
                 "One with a sessionId is a session's own, run in its folder on its branch to test something apart.")]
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

    /* ------------------------ development environment ------------------------ */

    [McpServerTool(Name = "get_environment", ReadOnly = true),
     Description("A project's development environment: the worker it runs on, per repository the ref it should run and the commit it runs, " +
                 "its processes, and its status: None (no worker), Waiting (the worker has not taken it up), Applying (switching), " +
                 "Running, or Failed (the last change failed and it went back to what ran before; error says why). " +
                 "The processes as they run, with links to their apps, are in list_processes.")]
    public Task<EnvironmentDto> GetEnvironment(
        [Description("The project (id or name).")] string project,
        CancellationToken ct = default) =>
        Run(async () => await workspace.GetEnvironment(Acting, await workspace.ResolveProject(Acting, project, ct), ct));

    [McpServerTool(Name = "run_in_environment", Destructive = false),
     Description("Has a project's environment run another version: a session's branch (sessionId), or a branch, tag or commit (ref); " +
                 "neither: the latest of the default branch. The worker fetches, checks it out and restarts the processes, without an agent; " +
                 "it takes a few seconds to a minute. Read get_environment for the outcome: if it failed it runs what ran before, and error says why. " +
                 "A session's branch is found on the worker that ran the session; on another worker only once the session has pushed it.")]
    public Task<EnvironmentDto> RunInEnvironment(
        [Description("The project (id or name).")] string project,
        [Description("A session of the project whose branch to run.")] Guid? sessionId = null,
        [Description("A branch, tag or commit; leave out (and sessionId too) for the default branch.")] string? @ref = null,
        [Description("Only this repository (id); leave out for all of them.")] Guid? repositoryId = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RunInEnvironment(Acting, await workspace.ResolveProject(Acting, project, ct), @ref, repositoryId, sessionId, ct));

    [McpServerTool(Name = "set_environment_process", Destructive = false),
     Description("Adds a process to a project's environment, or changes the one with this name: a dev server, an API. " +
                 "The worker starts it in the environment's folder, and again after every switch. " +
                 "Let it listen on localhost and print its address: that becomes a link to open the app.")]
    public Task<EnvironmentDto> SetEnvironmentProcess(
        [Description("The project (id or name).")] string project,
        [Description("A short name, unique in the environment, e.g. \"api\" or \"ui\".")] string name,
        [Description("The shell command line, e.g. \"npm install && npm run dev\".")] string command,
        [Description("Where it runs, relative to the environment's folder: a repository's folder such as \"ui\"; leave out for the folder itself.")] string? directory = null,
        CancellationToken ct = default) =>
        Run(async () => await workspace.SetEnvironmentProcess(Acting, await workspace.ResolveProject(Acting, project, ct), null, name, command, directory, ct));

    [McpServerTool(Name = "remove_environment_process", Destructive = true),
     Description("Takes a process out of a project's environment: the worker stops it.")]
    public Task<EnvironmentDto> RemoveEnvironmentProcess(
        [Description("The project (id or name).")] string project,
        [Description("The process's name or id.")] string process,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RemoveEnvironmentProcess(Acting, await workspace.ResolveProject(Acting, project, ct), process, ct));

    [McpServerTool(Name = "set_environment_worker", Destructive = false),
     Description("Sets the worker a project's environment runs on: one of the user's own, or one lent to the project. " +
                 "Its processes stop on the worker it ran on and start on the new one. Leave out worker to stop the environment.")]
    public Task<EnvironmentDto> SetEnvironmentWorker(
        [Description("The project (id or name).")] string project,
        [Description("The worker (id or name); leave out to run the environment nowhere.")] string? worker = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            Guid? workerId = worker is null ? null : (await workspace.ResolveWorker(acting, worker, ct)).Id;
            return await workspace.SetEnvironmentWorker(acting, projectId, workerId, ct);
        });

    private Task<string> AskProcess(Guid processId, string action, CancellationToken ct) =>
        Run(async () =>
        {
            var acting = Acting;
            var p = await workspace.FindProcess(acting, processId, ct);
            await workspace.AskProcess(acting, p.WorkerId, p.Id, action, ct);
        });
}
