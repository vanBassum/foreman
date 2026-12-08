using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Endpoints;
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
/// A file for start_session or send_message: exactly one of an upload's id
/// (from upload_link), a URL Foreman fetches, or the content inline.
/// </summary>
public sealed record AttachmentInput(
    [property: Description("An attachment's id from import_file or an upload through upload_link, not sent yet.")] Guid? AttachmentId = null,
    [property: Description("An https URL Foreman fetches the file from (public internet only, port 443, at most 20 MB). Never a path on your own machine or sandbox.")] string? Url = null,
    [property: Description("The file's name, e.g. \"error.log\". With url: instead of the name the server gives. With contentBase64: required.")] string? Name = null,
    [property: Description("The file's bytes, base64 encoded: for a small file you have the content of (a log, a snippet). At most 5 MB.")] string? ContentBase64 = null,
    [property: Description("Its media type, e.g. \"text/plain\"; images are recognised by their bytes.")] string? ContentType = null);

/// <summary>
/// A file the user gave ChatGPT, as ChatGPT passes it to a tool parameter
/// listed in the tool's _meta "openai/fileParams": a temporary download URL.
/// </summary>
public sealed record ChatGptFile(
    [property: JsonPropertyName("download_url"), JsonRequired] string DownloadUrl,
    [property: JsonPropertyName("file_id"), JsonRequired] string FileId,
    [property: JsonPropertyName("mime_type")] string? MimeType = null,
    [property: JsonPropertyName("file_name")] string? FileName = null);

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
    Forwarding.Forwarding forwarding,
    UploadLinks uploadLinks,
    IAttachmentFetcher fetcher)
{
    public const string ServerInstructions =
        "Foreman runs coding-agent sessions in projects, on workers (machines). " +
        "A project holds git repositories; a session gets its own branch in each. " +
        "A project can be shared with other people (share_project), and a worker shared in it, with everyone or with members named (lend_worker); by default a worker serves only its owner. " +
        "Set up with create_project and add_repository; see the machines with list_workers. " +
        "Find work with list_projects and list_sessions, read a session with get_session, " +
        "start one with start_session, and pass on work with send_message (it also resumes an idle or failed session). " +
        "A session in status 'waiting' needs an answer: answer_session. stop_session ends a session's agent; " +
        "delete_session deletes one, rename_session gives it a new title. " +
        "Idle is not done: an idle session only waits for more work. A session's agent may report it done (doneReported, and a \"Reported done: …\" message), " +
        "but only you decide: complete_session marks an idle session completed, after checking its work; reopen_session takes it back to idle. " +
        "A completed session takes no messages until it is reopened. " +
        "Integrating is apart from completing: integrate_session merges an idle or completed session's branch into a branch you name, " +
        "in every repository of the project, and pushes the merges, never forced; nothing is pushed unless every repository merges cleanly. " +
        "The session's worker carries it out: get_integration (or a session's integration) says how it went, per repository. " +
        "On a conflict nothing changes anywhere; with askAgentOnConflict the session's agent is asked to resolve it in its own branch, " +
        "and you check its resolution and call integrate_session again: it is never integrated by itself. " +
        "A project has goals (list_goals, create_goal, update_goal): what it means to reach, with a status you set " +
        "(open, inProgress, done, cancelled); a session can work towards one goal (start_session with goalId, link_session_to_goal), " +
        "and a goal shows how many of its sessions are queued, running, waiting, idle, failed or completed. " +
        "A session's agent runs on a model, at an effort level, within a context limit: Claude Opus 5.5, medium effort and 200k tokens unless chosen otherwise; " +
        "Claude Code compacts the conversation when it reaches the limit. " +
        "list_models gives the choices; pick them in start_session (model, effort, contextLimit) or change them for a session's next turn with set_session_model. " +
        "How many sessions run at once on a worker is its limit (get_worker_limit, set_worker_limit); more stay queued until a place frees up. " +
        "A session that stays queued: queue_status says why (a full or offline worker, its place in line). " +
        "A project has one development environment (get_environment): its own folder on one worker, with each repository on a ref " +
        "and the project's apps running there as processes. It runs apart from the sessions and needs no agent: " +
        "run_in_environment has it run a session's branch, another branch or a commit, and the worker switches and restarts the processes itself; " +
        "if the switch fails, it goes back to what ran before and get_environment says why. refresh_environment runs the latest of the same refs again. " +
        "set_environment_process, rename_environment_process and remove_environment_process change which processes it runs, set_environment_worker where. " +
        "list_processes gives the processes (the environment's, and a session's own test ones) with links for the user's browser, " +
        "process_output their output, and app_link a link you can fetch or browse yourself to test an app. " +
        "Files (screenshots, logs, documents) go with start_session and send_message: in ChatGPT, the user's files through 'files'; " +
        "otherwise 'attachments', by an https URL Foreman fetches, inline base64 for small ones, or an id from upload_link. " +
        "import_file takes them in ahead (an attachment id to send later, read_attachment to check it, delete_attachment to drop it unsent). " +
        "The agent gets them in its session's folder and looks at images itself; list_attachments gives where each is on the worker, " +
        "read_attachment shows one. " +
        "Foreman cannot read paths on your machine or in your sandbox. " +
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
            throw new McpException(e.Message == e.Code ? e.Code : $"{e.Code}: {e.Message}");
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
     Description("Shares one of the user's workers in a project they are in, and in that project alone: with everyone in it, " +
                 "or with the members named. They can then run their sessions of the project on it, each in its own folder and branch. " +
                 "Again for a worker shared there already, it replaces with whom; sessions of those left out go on elsewhere at their next message. " +
                 "By default a worker serves only its owner.")]
    public Task<ProjectDto> LendWorker(
        [Description("Project id or name.")] string project,
        [Description("Worker id or name.")] string worker,
        [Description("E-mail addresses or ids of the members who may use it. Leave out to share it with everyone in the project.")]
        string[]? members = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var found = await workspace.GetProject(acting, await workspace.ResolveProject(acting, project, ct), ct);
            var workerId = (await workspace.ResolveWorker(acting, worker, ct)).Id;
            if (members is not { Length: > 0 })
                return await workspace.ShareWorker(acting, found.Id, workerId, allMembers: true, null, ct);
            var people = found.Members.Append(found.Owner).ToList();
            var ids = members.Select(m => people.FirstOrDefault(p =>
                    string.Equals(p.Email, m.Trim(), StringComparison.OrdinalIgnoreCase) || p.Id.ToString() == m.Trim().ToLowerInvariant())?.Id
                ?? throw WorkspaceException.NotFound("member")).ToList();
            return await workspace.ShareWorker(acting, found.Id, workerId, allMembers: false, ids, ct);
        });

    [McpServerTool(Name = "take_back_worker", Destructive = true),
     Description("Stops sharing a worker in a project. Others' sessions on it go on elsewhere at their next message.")]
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
                sessions.Where(s => s.WorkerId == found.Id && s.Status is not (AgentSessionStatus.Idle or AgentSessionStatus.Failed or AgentSessionStatus.Completed)).ToList(),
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

    private const string AttachmentsText =
        "Files that go with the message, at most 10 (20 MB each, 50 MB together). Each one of: {\"attachmentId\": an id from upload_link}, " +
        "{\"url\": \"https://…\", \"name\"?: …} for Foreman to fetch, or {\"name\": …, \"contentBase64\": …} for a small file. " +
        "Not for files the user gave you in ChatGPT: those go in files.";

    private const string FilesText =
        "Files the user gave you in this chat (ChatGPT fills this itself): Foreman downloads each, and the agent gets it.";

    /// <summary>The value of _meta "openai/fileParams": the parameters ChatGPT fills with the user's files.</summary>
    private const string ChatGptFileParams = "[\"files\"]";

    /// <summary>
    /// Turns what an AI attached into uploads of the project and gives their
    /// ids: fetched, decoded, or as uploaded through upload_link.
    /// </summary>
    private async Task<List<Guid>> Attach(Acting acting, Guid projectId, AttachmentInput[]? attachments, ChatGptFile[]? files, CancellationToken ct)
    {
        if ((attachments?.Length ?? 0) + (files?.Length ?? 0) > Attachments.MaxPerMessage)
            throw WorkspaceException.Invalid("too_many_attachments");
        var ids = new List<Guid>();
        // The user's own files from the chat first.
        foreach (var f in files ?? [])
        {
            if (string.IsNullOrWhiteSpace(f.DownloadUrl)) throw WorkspaceException.Invalid("attachment_invalid", "download_url is required");
            ids.Add((await Import(acting, projectId, f.DownloadUrl, f.FileName, f.MimeType, ct)).Id);
        }
        foreach (var a in attachments ?? [])
        {
            var given = (a.AttachmentId is not null ? 1 : 0) + (string.IsNullOrWhiteSpace(a.Url) ? 0 : 1) + (string.IsNullOrEmpty(a.ContentBase64) ? 0 : 1);
            if (given != 1) throw WorkspaceException.Invalid("attachment_invalid", "give exactly one of attachmentId, url or contentBase64");
            if (a.AttachmentId is { } id) ids.Add(id);
            else if (!string.IsNullOrWhiteSpace(a.Url)) ids.Add((await Import(acting, projectId, a.Url, a.Name, a.ContentType, ct)).Id);
            else ids.Add((await Inline(acting, projectId, a, ct)).Id);
        }
        return ids;
    }

    private async Task<AttachmentDto> Import(Acting acting, Guid projectId, string url, string? name, string? contentType, CancellationToken ct)
    {
        var trimmed = url.Trim();
        // "/mnt/data/x.png", "C:\x.png", "file:///…", "sandbox:/…": on the AI's side, out of Foreman's reach.
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || (trimmed.Length > 1 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase))
            throw WorkspaceException.Invalid("local_path_not_supported",
                "Foreman cannot read files on your machine or in your sandbox; pass an https URL, contentBase64, or upload through upload_link. " +
                "In ChatGPT, an image you generated reaches Foreman only as a file ChatGPT hands over in files; when it gives a sandbox path instead, " +
                "ask the user to download the image and attach it to the chat (or upload it in Foreman), then pass it in files");
        var file = await fetcher.Fetch(trimmed, ct);
        return await workspace.Upload(acting, projectId, string.IsNullOrWhiteSpace(name) ? file.Name : name, contentType ?? file.ContentType, file.Data, ct);
    }

    private const int MaxInlineBytes = 5 * 1024 * 1024;

    private async Task<AttachmentDto> Inline(Acting acting, Guid projectId, AttachmentInput a, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(a.Name)) throw WorkspaceException.Invalid("attachment_invalid", "name is required with contentBase64");
        var base64 = a.ContentBase64!.Trim();
        if (base64.Length > (MaxInlineBytes + 2) / 3 * 4) throw Attachments.TooLarge();
        var data = new byte[base64.Length * 3 / 4 + 3];
        if (!Convert.TryFromBase64String(base64, data, out var length))
            throw WorkspaceException.Invalid("attachment_invalid", "contentBase64 is not valid base64");
        return await workspace.Upload(acting, projectId, a.Name, a.ContentType, data[..length], ct);
    }

    [McpServerTool(Name = "start_session", Destructive = false),
     McpMeta("openai/fileParams", JsonValue = ChatGptFileParams),
     Description("Starts a coding-agent session in a project with a first instruction. It is queued until a worker takes it up. " +
                 "Start one for each new piece of work, rather than piling work onto a long session: give it what it needs to know, as it knows nothing of other sessions. " +
                 "Files (screenshots, logs) go along in files or attachments; the agent gets them in its folder and can look at images.")]
    public Task<SessionDto> StartSession(
        [Description("Project id or name.")] string project,
        [Description("What the agent should do. May be empty when files go along.")] string message,
        [Description("A short title. Leave out to use the start of the message.")] string? title = null,
        [Description("Worker id or name that must run it. Leave out for whichever of the user's workers comes first.")] string? worker = null,
        [Description("A goal of the project the session works towards. Leave out for none.")] Guid? goalId = null,
        [Description(ModelParameter + " Leave out for the default.")] string? model = null,
        [Description(ContextLimitParameter + " Leave out for the default.")] int? contextLimit = null,
        [Description(EffortParameter + " Leave out for the default.")] string? effort = null,
        [Description(AttachmentsText)] AttachmentInput[]? attachments = null,
        [Description(FilesText)] ChatGptFile[]? files = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            Guid? workerId = worker is null ? null : (await workspace.ResolveWorker(acting, worker, ct)).Id;
            var attached = await Attach(acting, projectId, attachments, files, ct);
            return await workspace.StartSession(acting, projectId, workerId, title, message, ct, goalId, model, contextLimit, effort, attached);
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

    [McpServerTool(Name = "rename_session", Destructive = false),
     Description("Gives a session a new title, when the work has moved on from what it says. Anyone in the project can.")]
    public Task<SessionDto> RenameSession(
        Guid sessionId,
        [Description("The new title, short.")] string title,
        CancellationToken ct = default) =>
        Run(() => workspace.RenameSession(Acting, sessionId, title, ct));

    [McpServerTool(Name = "stop_session", Destructive = false),
     Description("Stops a session's agent: a running one within a few seconds (stopping is true until then), a queued or waiting one at once. " +
                 "The session goes idle; what was asked of it until now will not run, and what the agent already changed stays on its branch. " +
                 "Send a message to go on. Anyone in the project can stop a session.")]
    public Task<SessionDto> StopSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.StopSession(Acting, sessionId, ct));

    [McpServerTool(Name = "complete_session", Destructive = false, Idempotent = false),
     Description("Marks an idle session completed: its work is done, as you decide after checking it. Idle alone does not mean done, " +
                 "and the agent's own report (doneReported) is only a signal. Only from idle: not while it is queued, running or waiting. " +
                 "A completed session takes no messages until reopen_session. Nothing is cleaned up: its folder, branch and conversation stay. " +
                 "Only an AI can complete a session, not the person in the UI; anyone in the project can, through their AI.")]
    public Task<SessionDto> CompleteSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.CompleteSession(Acting, sessionId, ct));

    [McpServerTool(Name = "reopen_session", Destructive = false, Idempotent = false),
     Description("Takes a completed session back to idle, so it takes messages again (send_message).")]
    public Task<SessionDto> ReopenSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.ReopenSession(Acting, sessionId, ct));

    [McpServerTool(Name = "integrate_session", Destructive = false, Idempotent = false),
     Description("Merges a session's branch into the target branch you name (such as main), in every repository of its project, and pushes " +
                 "the merges to origin, never forced: a target that moved meanwhile refuses the push, and nothing on it is overwritten. " +
                 "Nothing is pushed anywhere unless every repository merges cleanly; a conflict, or changes the session did not commit, hold " +
                 "every repository back. Only of an idle or completed session; its status stays as it is. The session's worker carries it out " +
                 "shortly after: get_integration says how it went (pending, integrated, conflict or failed, and per repository). " +
                 "askAgentOnConflict: on a conflict, the session's agent is asked, in your name, to merge the target into its own branch and " +
                 "resolve it; its resolution is never integrated by itself: check it, then call integrate_session again. " +
                 "Nothing is cleaned up: the session's folder and branch stay. Only an AI can integrate, not the person in the UI.")]
    public Task<IntegrationDto> IntegrateSession(Guid sessionId,
        [Description("The branch to merge into, as on origin: \"main\", \"release/1.2\". Not a session's own foreman/… branch.")] string target,
        [Description("On a conflict, ask the session's agent to resolve it in its own branch. Not for a completed session, which takes no messages.")] bool askAgentOnConflict = false,
        CancellationToken ct = default) =>
        Run(() => workspace.IntegrateSession(Acting, sessionId, target, askAgentOnConflict, ct));

    [McpServerTool(Name = "get_integration", ReadOnly = true),
     Description("The session's last integration (integrate_session) and how it went per repository: merged, upToDate, conflict (with the files), " +
                 "uncommitted (with the files), heldBack (merges cleanly, not pushed because another repository could not), rejected (origin " +
                 "refused the push: the target moved, or is protected) or failed. Null when none was asked for.")]
    public Task<IntegrationDto?> GetIntegration(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.GetIntegration(Acting, sessionId, ct));

    [McpServerTool(Name = "delete_session", Destructive = true),
     Description("Deletes a session with its whole conversation, for everyone in the project. This cannot be undone. " +
                 "Only whoever started it, or the project's owner, can; not while its agent is running. Its folder and branch stay on the worker.")]
    public Task<string> DeleteSession(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.DeleteSession(Acting, sessionId, ct));

    [McpServerTool(Name = "send_message", Destructive = false),
     McpMeta("openai/fileParams", JsonValue = ChatGptFileParams),
     Description("Sends the agent in a session a message: more work, a correction, a follow-up on the same work. An idle or failed session is queued again; a completed one refuses until reopen_session. " +
                 "For unrelated work, or when the session's context is more than about half full (contextTokens of contextWindow), start a new session instead. " +
                 "Files (screenshots, logs) go along in files or attachments.")]
    public Task<MessageDto> SendMessage(
        Guid sessionId,
        [Description("The message. May be empty when files go along.")] string text,
        [Description(AttachmentsText)] AttachmentInput[]? attachments = null,
        [Description(FilesText)] ChatGptFile[]? files = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            var session = await workspace.GetSession(acting, sessionId, ct);
            var attached = await Attach(acting, session.ProjectId, attachments, files, ct);
            return await workspace.Send(acting, sessionId, text, ct, attached);
        });

    [McpServerTool(Name = "upload_link", Destructive = false),
     Description("A link to upload files to a project over HTTP yourself, for an AI that can send a file (curl, a script): " +
                 "POST it as multipart form data, or as the raw body with ?name=<file name>. Each upload answers with an attachment id " +
                 "to pass in attachments ([{\"attachmentId\": …}]) to start_session or send_message. " +
                 "The link works for 15 minutes, needs no other sign-in, and only adds uploads that stay yours until sent; unsent ones go after a day. " +
                 "In ChatGPT, pass the user's files in files instead.")]
    public Task<UploadLinkDto> UploadLink(
        [Description("Project id or name.")] string project,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            var acting = Acting;
            return uploadLinks.Create(acting, await workspace.ResolveProject(acting, project, ct));
        });

    [McpServerTool(Name = "import_file", Destructive = false),
     McpMeta("openai/fileParams", JsonValue = ChatGptFileParams),
     Description("Takes files into a project ahead of a message, without sending anything: in ChatGPT the user's files (or an image you made) through files, " +
                 "otherwise attachments by https URL or inline base64. Answers each with an attachment id: check it with read_attachment, " +
                 "then send it with send_message or start_session in attachments ([{\"attachmentId\": …}]); the agent then finds it in its folder " +
                 "(list_attachments gives where). Unsent imports stay yours alone and go after a day.")]
    public Task<List<AttachmentDto>> ImportFile(
        [Description("Project id or name.")] string project,
        [Description(AttachmentsText)] AttachmentInput[]? attachments = null,
        [Description(FilesText)] ChatGptFile[]? files = null,
        CancellationToken ct = default) =>
        Run(async () =>
        {
            if ((attachments?.Length ?? 0) + (files?.Length ?? 0) == 0)
                throw WorkspaceException.Invalid("attachment_invalid", "give files or attachments");
            if ((attachments?.Length ?? 0) + (files?.Length ?? 0) > Attachments.MaxPerMessage)
                throw WorkspaceException.Invalid("too_many_attachments");
            var acting = Acting;
            var projectId = await workspace.ResolveProject(acting, project, ct);
            var imported = new List<AttachmentDto>();
            foreach (var f in files ?? [])
            {
                if (string.IsNullOrWhiteSpace(f.DownloadUrl)) throw WorkspaceException.Invalid("attachment_invalid", "download_url is required");
                imported.Add(await Import(acting, projectId, f.DownloadUrl, f.FileName, f.MimeType, ct));
            }
            foreach (var a in attachments ?? [])
            {
                var given = (string.IsNullOrWhiteSpace(a.Url) ? 0 : 1) + (string.IsNullOrEmpty(a.ContentBase64) ? 0 : 1);
                if (a.AttachmentId is not null || given != 1) throw WorkspaceException.Invalid("attachment_invalid", "give exactly one of url or contentBase64");
                imported.Add(!string.IsNullOrWhiteSpace(a.Url) ? await Import(acting, projectId, a.Url, a.Name, a.ContentType, ct) : await Inline(acting, projectId, a, ct));
            }
            return imported;
        });

    [McpServerTool(Name = "delete_attachment", Destructive = true),
     Description("Deletes a file the user imported or uploaded (import_file, upload_link) but has not sent yet. " +
                 "A file that went with a message stays with it.")]
    public Task<string> DeleteAttachment(Guid attachmentId, CancellationToken ct = default) =>
        Run(() => workspace.DeletePendingAttachment(Acting, attachmentId, ct));

    [McpServerTool(Name = "list_attachments", ReadOnly = true),
     Description("The files of a session's messages, oldest first, with where each is on the worker: relativePath in the session's folder " +
                 "(the agent's working folder) and workerPath, the full path once the worker has a folder for the session. " +
                 "The worker saves a message's files there when its turn starts (handledByAgent: that turn has run), checked against sha256. " +
                 "Tell the agent the path when you ask it to use a file.")]
    public Task<List<SessionAttachmentDto>> ListAttachments(Guid sessionId, CancellationToken ct = default) =>
        Run(() => workspace.ListSessionAttachments(Acting, sessionId, ct));

    /// <summary>An image up to this size comes back as an image; a larger one is described only.</summary>
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private const int MaxTextBytes = 256 * 1024;

    [McpServerTool(Name = "read_attachment", ReadOnly = true),
     Description("A file that went with a message of a session (get_session lists them per message): an image as an image you can look at, " +
                 "text as text (up to 256 KB), anything else described only.")]
    public Task<CallToolResult> ReadAttachment(Guid attachmentId, CancellationToken ct = default) =>
        Run(async () =>
        {
            var file = await workspace.ReadAttachment(Acting, attachmentId, ct);
            var a = file.Attachment;
            var about = $"{a.Name} ({a.ContentType}, {a.Size} bytes)";
            if (a.Image && a.Size <= MaxImageBytes)
                return new CallToolResult { Content = [new TextContentBlock { Text = about }, ImageContentBlock.FromBytes(file.Data, a.ContentType)] };
            if (a.Size <= MaxTextBytes && AsText(file.Data) is { } text)
                return new CallToolResult { Content = [new TextContentBlock { Text = about }, new TextContentBlock { Text = text }] };
            return new CallToolResult { Content = [new TextContentBlock { Text = about + ": not shown here; the person sees it in Foreman, the agent in its folder." }] };
        });

    /// <summary>The bytes as text when they are: valid UTF-8 without NUL bytes.</summary>
    private static string? AsText(byte[] data)
    {
        if (data.Contains((byte)0)) return null;
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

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

    [McpServerTool(Name = "refresh_environment", Destructive = false),
     Description("Has a project's environment run the latest of the refs it is set to: the worker fetches again and restarts its processes. " +
                 "For when a branch it runs got new commits. Read get_environment for the outcome.")]
    public Task<EnvironmentDto> RefreshEnvironment(
        [Description("The project (id or name).")] string project,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RefreshEnvironment(Acting, await workspace.ResolveProject(Acting, project, ct), ct));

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

    [McpServerTool(Name = "rename_environment_process", Destructive = false),
     Description("Gives a process of a project's environment a new name; its command and folder stay.")]
    public Task<EnvironmentDto> RenameEnvironmentProcess(
        [Description("The project (id or name).")] string project,
        [Description("The process's name or id.")] string process,
        [Description("The new name, unique in the environment.")] string name,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RenameEnvironmentProcess(Acting, await workspace.ResolveProject(Acting, project, ct), process, name, ct));

    [McpServerTool(Name = "remove_environment_process", Destructive = true),
     Description("Takes a process out of a project's environment: the worker stops it.")]
    public Task<EnvironmentDto> RemoveEnvironmentProcess(
        [Description("The project (id or name).")] string project,
        [Description("The process's name or id.")] string process,
        CancellationToken ct = default) =>
        Run(async () => await workspace.RemoveEnvironmentProcess(Acting, await workspace.ResolveProject(Acting, project, ct), process, ct));

    [McpServerTool(Name = "set_environment_worker", Destructive = false),
     Description("Sets the worker a project's environment runs on: one of the user's own, or one shared with them in the project. " +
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
