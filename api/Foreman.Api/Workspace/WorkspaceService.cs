using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Mcp;
using Foreman.Api.Storage;
using Foreman.Api.Workers;

namespace Foreman.Api.Workspace;

/* -------------------------------------------------------------------------- */
/*  What the UI and AI clients see of the workspace. The same shapes go to    */
/*  both: the UI over /api, an AI over MCP.                                   */
/* -------------------------------------------------------------------------- */

public sealed record RepositoryDto(Guid Id, string Name, string Url);

/// <summary>Someone in a project: its owner or a member.</summary>
public sealed record MemberDto(Guid Id, string Name, string Email);

/// <param name="Mine">Whether the user owns it: only the owner renames or deletes it and says who is in it.</param>
/// <param name="Members">Who the owner shared it with.</param>
/// <param name="SharedWorkers">Workers their owners shared in it, and with whom.</param>
/// <param name="UsableWorkers">The workers the user may run its sessions on: their own, and those shared with them in it.</param>
public sealed record ProjectDto(
    Guid Id,
    string Name,
    IReadOnlyList<RepositoryDto> Repositories,
    MemberDto Owner,
    IReadOnlyList<MemberDto> Members,
    bool Mine,
    IReadOnlyList<WorkerShareDto> SharedWorkers,
    IReadOnlyList<Guid> UsableWorkers);

/// <summary>A worker its owner shared in a project (see <see cref="RunnerAccess"/>).</summary>
/// <param name="AllMembers">Everyone in the project may use it, also who joins later.</param>
/// <param name="Members">Otherwise, who in the project may (user ids, of <see cref="ProjectDto.Members"/> or its owner).</param>
public sealed record WorkerShareDto(
    Guid WorkerId,
    string WorkerName,
    MemberDto Owner,
    bool AllMembers,
    IReadOnlyList<Guid> Members,
    DateTime SharedAt);

/// <param name="Mine">The user's own. Otherwise it is someone's in a shared project (<see cref="Owner"/>): lent to it, or running a session of it.</param>
/// <param name="MaxSessions">How many sessions may run on it at once, as its owner set it; null: as many as the worker itself asks for (<see cref="WorkerCapacity"/>).</param>
/// <param name="WorkerCapacity">What the worker's own setting asks for (its Capacity); null until it has polled.</param>
/// <param name="ActiveSessions">Sessions running (or waiting) on it now.</param>
/// <param name="DaemonVersion">The version of its daemon at its last request; null before the first.</param>
public sealed record WorkerDto(
    Guid Id,
    string Name,
    bool Online,
    bool Mine = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Owner = null,
    int? MaxSessions = null,
    int? WorkerCapacity = null,
    int ActiveSessions = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DaemonVersion = null);

/// <summary>A session's working folder on a worker; <see cref="Branch"/> is the session's own branch in every repository.</summary>
public sealed record CheckoutDto(Guid Id, Guid ProjectId, Guid WorkerId, string Branch, string Path);

/// <summary>
/// Who acts: a person (Name), an AI on a person's behalf (Client, OnBehalfOf),
/// or the coding agent (Name). Fields that do not apply are left out.
/// </summary>
public sealed record ActorDto(
    ActorKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Client = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OnBehalfOf = null);

/// <summary>What a session waits for: an action to allow, or a question to answer.</summary>
public sealed record WaitDto(WaitKind Kind, string Text);

/// <param name="ContextTokens">How much of its context the agent's conversation fills; null until a worker reports it.</param>
/// <param name="ContextWindow">How many tokens the agent's context holds: the model's window, or the session's context limit when that is smaller.</param>
/// <param name="Model">The model the agent runs on.</param>
/// <param name="ContextLimit">How many tokens the agent's conversation may grow to before it is compacted.</param>
/// <param name="Effort">How thoroughly the agent works: low, medium, high, xhigh or max.</param>
/// <param name="Usage">What the agent has used so far, over all its turns.</param>
/// <param name="DoneReported">
/// Since people last wrote, the agent has reported the work done (report_done). Only a signal: the session
/// is <see cref="AgentSessionStatus.Completed"/> once an orchestrator says so (complete_session), not before.
/// </param>
/// <param name="Integration">The last integration of its branch (integrate_session); apart from <see cref="Status"/>, and null when none was asked for.</param>
public sealed record SessionDto(
    Guid Id,
    Guid ProjectId,
    Guid? CheckoutId,
    Guid? WorkerId,
    string Title,
    AgentSessionStatus Status,
    WaitDto? Waiting,
    ActorDto StartedBy,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    int? ContextTokens = null,
    int? ContextWindow = null,
    Guid? GoalId = null,
    string Model = AgentModels.DefaultModel,
    int ContextLimit = AgentModels.DefaultContextLimit,
    string Effort = AgentModels.DefaultEffort,
    SessionUsageDto? Usage = null,
    bool Stopping = false,
    bool DoneReported = false,
    IntegrationStatusDto? Integration = null);

/// <summary>
/// What a session's agent has used, over all its turns, as Claude Code reports it.
/// Every call reads the whole conversation again, mostly from the prompt cache:
/// <see cref="CacheReadTokens"/> grows with the number of calls times the context's size.
/// </summary>
/// <param name="Calls">Model calls, its subagents' included.</param>
/// <param name="InputTokens">Input that was neither read from nor written to the prompt cache.</param>
/// <param name="PeakContextTokens">The most the context has held at one call.</param>
public sealed record SessionUsageDto(
    int Calls,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    int? PeakContextTokens);

/// <param name="Attachments">The files that went with it; left out when none did.</param>
public sealed record MessageDto(
    long Id,
    ActorDto Author,
    string Text,
    IReadOnlyList<string> Steps,
    DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AttachmentDto>? Attachments = null);

public sealed record SessionDetailDto(SessionDto Session, IReadOnlyList<MessageDto> Messages);

public sealed record WorkspaceDto(
    IReadOnlyList<ProjectDto> Projects,
    IReadOnlyList<WorkerDto> Workers,
    IReadOnlyList<CheckoutDto> Checkouts,
    IReadOnlyList<SessionDto> Sessions,
    IReadOnlyList<ProcessDto> Processes,
    IReadOnlyList<GoalDto> Goals,
    IReadOnlyList<EnvironmentDto> Environments);

/// <summary>
/// A request the workspace refuses. <see cref="Code"/> is the machine code the
/// UI shows a text for (ProblemDetails title), and what an AI client reads.
/// </summary>
public sealed class WorkspaceException(int status, string code, string? detail = null)
    : Exception(detail ?? code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static WorkspaceException NotFound(string what) =>
        new(StatusCodes.Status404NotFound, $"{what}_not_found");

    public static WorkspaceException Invalid(string code, string? detail = null) =>
        new(StatusCodes.Status400BadRequest, code, detail);

    public static WorkspaceException Conflict(string code, string? detail = null) =>
        new(StatusCodes.Status409Conflict, code, detail);

    /// <summary>Stored in the object store, which this API has not been configured with.</summary>
    public static WorkspaceException ObjectStoreUnavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "object_store_unavailable");

    /// <summary>Seen, but not the user's to change: only a project's owner manages it.</summary>
    public static WorkspaceException OwnerOnly() =>
        new(StatusCodes.Status403Forbidden, "owner_only");

    /// <summary>Only an orchestrator (an AI over MCP) decides this, not a person in the UI.</summary>
    public static WorkspaceException OrchestratorOnly() =>
        new(StatusCodes.Status403Forbidden, "orchestrator_only");
}

/// <summary>
/// Who does what is asked: the signed-in person, and the AI client when it
/// comes in over MCP (its token carries the client's name).
/// </summary>
public sealed record Acting(Guid UserId, string? Client)
{
    public static Acting From(ClaimsPrincipal user) => new(
        user.GetUserId() ?? throw new InvalidOperationException("No signed-in user."),
        user.FindFirstValue(McpTokenHandler.ConnectionNameClaim));

    public ActorKind Kind => Client is null ? ActorKind.User : ActorKind.Ai;
}

/// <summary>
/// Projects, workers, checkouts and sessions. Nothing executes here: a worker
/// (the daemon, still to come) takes queued sessions up and writes the agent's
/// side of the conversation.
///
/// Every call takes who acts, and sees only the projects that user owns or is
/// a member of, and what is in them. Workers stay their owner's: others see
/// one only when it is shared in a project of theirs or runs a session of it,
/// and open its apps; they run sessions on it only as <see cref="RunnerAccess"/>
/// allows, and never manage it. What a user may not see is answered as not found, so its
/// existence does not leak.
/// </summary>
public sealed partial class WorkspaceService(
    ForemanDbContext db,
    TimeProvider clock,
    AuditLog audit,
    WorkerProcesses processes,
    WorkerUsage usage,
    Forwarding.Forwarding forwarding,
    SessionStops stops,
    EnvironmentStore environments,
    WorkerSlots slots,
    IObjectStore? objects = null)
{
    /// <summary>A worker counts as online this long after its last sign of life.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(60);

    /// <summary>A title made from the first message is cut to this length.</summary>
    public const int DerivedTitleLength = 60;

    public const int MessagesPageSize = 500;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The projects the user owns or is a member of.</summary>
    private IQueryable<Project> Projects(Acting acting) =>
        db.Projects.Where(p => p.OwnerUserId == acting.UserId || p.Members.Any(m => m.UserId == acting.UserId));

    /// <summary>A project the user is in, for what only its owner may do.</summary>
    private async Task<Project> OwnedProject(Acting acting, Guid id, CancellationToken ct)
    {
        var project = await Projects(acting).SingleOrDefaultAsync(p => p.Id == id, ct)
            ?? throw WorkspaceException.NotFound("project");
        return project.OwnerUserId == acting.UserId ? project : throw WorkspaceException.OwnerOnly();
    }

    /// <summary>The user's own workers: the ones they manage.</summary>
    private IQueryable<Worker> Workers(Acting acting) =>
        db.Workers.Where(w => w.OwnerUserId == acting.UserId);

    /// <summary>The user's own workers, and others' shared in a project of theirs (with whomever) or running a session of it.</summary>
    private IQueryable<Worker> VisibleWorkers(Acting acting)
    {
        var projects = Projects(acting).Select(p => p.Id);
        return db.Workers.Where(w => w.OwnerUserId == acting.UserId
            || db.ProjectWorkers.Any(pw => pw.WorkerId == w.Id && projects.Contains(pw.ProjectId))
            || db.AgentSessions.Any(s => s.WorkerId == w.Id && projects.Contains(s.ProjectId)));
    }

    /// <summary>Working folders of the user's projects, on whichever worker.</summary>
    private IQueryable<Checkout> Checkouts(Acting acting)
    {
        var projects = Projects(acting).Select(p => p.Id);
        return db.Checkouts.Where(c => projects.Contains(c.ProjectId));
    }

    private IQueryable<AgentSession> Sessions(Acting acting)
    {
        var projects = Projects(acting).Select(p => p.Id);
        return db.AgentSessions.Where(s => projects.Contains(s.ProjectId));
    }

    /* -------------------------------- reading ------------------------------- */

    public async Task<WorkspaceDto> GetWorkspace(Acting acting, CancellationToken ct)
    {
        var projects = await ListProjects(acting, ct);
        var workers = await ListWorkers(acting, ct);
        var checkouts = await ListCheckouts(acting, null, ct);
        var sessions = await ListSessions(acting, null, null, ct);
        var processes = await ListProcesses(acting, null, null, null, ct);
        return new WorkspaceDto(projects, workers, checkouts, sessions, processes, await ListGoals(acting, null, null, null, ct),
            await environments.Dtos(projects.Select(p => p.Id).ToList(), ct));
    }

    /// <summary>The user's workers first, then others' they see through a shared project.</summary>
    public async Task<List<WorkerDto>> ListWorkers(Acting acting, CancellationToken ct)
    {
        var online = Now - OnlineWindow;
        var workers = await VisibleWorkers(acting)
            .Select(w => new
            {
                w.Id,
                w.Name,
                w.OwnerUserId,
                w.MaxSessions,
                w.ReportedCapacity,
                w.DaemonVersion,
                Online = w.LastSeenAt != null && w.LastSeenAt >= online,
                Active = db.AgentSessions.Count(s => s.WorkerId == w.Id
                    && (s.Status == AgentSessionStatus.Running || s.Status == AgentSessionStatus.Waiting)),
            })
            .ToListAsync(ct);
        var owners = await UserNames(workers.Where(w => w.OwnerUserId != acting.UserId).Select(w => w.OwnerUserId), ct);
        return workers
            .OrderBy(w => w.OwnerUserId != acting.UserId).ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(w => new WorkerDto(
                w.Id,
                w.Name,
                w.Online,
                Mine: w.OwnerUserId == acting.UserId,
                Owner: w.OwnerUserId == acting.UserId ? null : owners.GetValueOrDefault(w.OwnerUserId, "?"),
                MaxSessions: w.MaxSessions,
                WorkerCapacity: w.ReportedCapacity,
                ActiveSessions: w.Active,
                DaemonVersion: w.DaemonVersion))
            .ToList();
    }

    /// <summary>
    /// The Claude subscription usage of the user's own workers, as their daemons
    /// last reported it. Only their own: a worker lent to a project runs on its
    /// owner's account, which is no business of the project's people.
    /// </summary>
    public async Task<List<WorkerUsageDto>> ListUsage(Acting acting, CancellationToken ct)
    {
        var online = Now - OnlineWindow;
        var workers = await Workers(acting)
            .Select(w => new { w.Id, w.Name, Online = w.LastSeenAt != null && w.LastSeenAt >= online })
            .ToListAsync(ct);
        return workers
            .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(w => new WorkerUsageDto(w.Id, w.Name, w.Online, usage.Of(w.Id)))
            .ToList();
    }

    /// <summary>The user's working folders, optionally only those on one worker.</summary>
    public async Task<List<CheckoutDto>> ListCheckouts(Acting acting, Guid? workerId, CancellationToken ct)
    {
        var query = Checkouts(acting);
        if (workerId is { } w) query = query.Where(c => c.WorkerId == w);
        return await query.OrderBy(c => c.Branch)
            .Select(c => new CheckoutDto(c.Id, c.ProjectId, c.WorkerId, c.Branch, c.Path)).ToListAsync(ct);
    }

    /// <summary>A worker by id, or by its name (ignoring case).</summary>
    public async Task<WorkerDto> ResolveWorker(Acting acting, string idOrName, CancellationToken ct)
    {
        var workers = await ListWorkers(acting, ct);
        var name = idOrName.Trim();
        return workers.FirstOrDefault(w => Guid.TryParse(name, out var id) && w.Id == id)
            ?? workers.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw WorkspaceException.NotFound("worker");
    }

    /// <summary>
    /// The processes as their daemons last reported them: all on the user's own
    /// workers, and on others' those of the user's projects. Optionally of one
    /// project, session (its folder) or worker.
    /// </summary>
    public async Task<List<ProcessDto>> ListProcesses(Acting acting, Guid? projectId, Guid? sessionId, Guid? workerId, CancellationToken ct)
    {
        var workers = await VisibleWorkers(acting).Select(w => new { w.Id, Mine = w.OwnerUserId == acting.UserId }).ToListAsync(ct);
        var own = workers.Where(w => w.Mine).Select(w => w.Id).ToHashSet();
        var reported = processes.Of(workers.Select(w => w.Id))
            .Where(p => (projectId is null || p.ProjectId == projectId)
                && (sessionId is null || p.SessionId == sessionId)
                && (workerId is null || p.WorkerId == workerId))
            .ToList();
        var asked = reported.Where(p => !own.Contains(p.WorkerId)).Select(p => p.ProjectId).Distinct().ToList();
        var seen = asked.Count == 0
            ? []
            : (await Projects(acting).Where(p => asked.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct)).ToHashSet();
        return reported.Where(p => own.Contains(p.WorkerId) || seen.Contains(p.ProjectId)).ToList();
    }

    /// <summary>
    /// Whether the user may open what listens on this port of the worker: on
    /// their own worker anything, on someone else's only the port of a running
    /// process of one of their projects.
    /// </summary>
    public async Task<bool> MayOpenApp(Acting acting, Guid workerId, int port, CancellationToken ct) =>
        await Workers(acting).AnyAsync(w => w.Id == workerId, ct)
        || (await ListProcesses(acting, null, null, workerId, ct)).Any(p => p.Status == ProcessStatus.Running && p.Ports.Contains(port));

    public async Task<ProcessDto> FindProcess(Acting acting, Guid processId, CancellationToken ct) =>
        (await ListProcesses(acting, null, null, null, ct)).FirstOrDefault(p => p.Id == processId)
        ?? throw WorkspaceException.NotFound("process");

    /// <summary>
    /// Asks a worker's daemon to stop, restart or remove one of its processes (at
    /// its next poll). Removing one of a project's environment takes it out of
    /// the environment too; stopping or restarting it lasts until the
    /// environment's next change.
    /// </summary>
    public async Task AskProcess(Acting acting, Guid workerId, Guid processId, string? action, CancellationToken ct)
    {
        var process = (await ListProcesses(acting, null, null, workerId, ct)).FirstOrDefault(p => p.Id == processId)
            ?? throw WorkspaceException.NotFound("process");
        if (action is null || !WorkerProcesses.Actions.Contains(action)) throw WorkspaceException.Invalid("action_invalid");
        if (action == "remove" && process.SessionId is null
            && await environments.RemoveProcess(process.ProjectId, null, process.Name, ct))
            return;
        processes.Ask(workerId, processId, action);
    }

    public async Task<List<ProjectDto>> ListProjects(Acting acting, CancellationToken ct)
    {
        var projects = await WithDetails(Projects(acting)).ToListAsync(ct);
        return (await ToDtos(acting, projects, ct)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<ProjectDto> GetProject(Acting acting, Guid id, CancellationToken ct)
    {
        var project = await WithDetails(Projects(acting)).SingleOrDefaultAsync(p => p.Id == id, ct)
            ?? throw WorkspaceException.NotFound("project");
        return (await ToDtos(acting, [project], ct))[0];
    }

    private static IQueryable<Project> WithDetails(IQueryable<Project> projects) =>
        projects.Include(p => p.Repositories).Include(p => p.Members)
            .Include(p => p.WorkerShares).ThenInclude(s => s.Users).AsSplitQuery();

    private async Task<List<ProjectDto>> ToDtos(Acting acting, List<Project> projects, CancellationToken ct)
    {
        var ids = projects.SelectMany(p => p.Members.Select(m => m.UserId).Append(p.OwnerUserId)).Distinct().ToList();
        var people = await db.Users.Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new MemberDto(u.Id, u.DisplayName ?? u.Email, u.Email), ct);
        MemberDto Person(Guid id) => people.GetValueOrDefault(id) ?? new MemberDto(id, "?", "");
        var sharedIds = projects.SelectMany(p => p.WorkerShares.Select(s => s.WorkerId)).Distinct().ToList();
        var shared = await db.Workers.Where(w => sharedIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => new { w.Name, w.OwnerUserId }, ct);
        var own = await Workers(acting).Select(w => w.Id).ToListAsync(ct);
        return projects.Select(p =>
        {
            bool InProject(Guid userId) => p.OwnerUserId == userId || p.Members.Any(m => m.UserId == userId);
            // A share whose owner left is taken back with them; skipped here all the same.
            var shares = p.WorkerShares.Where(s => shared.ContainsKey(s.WorkerId) && InProject(shared[s.WorkerId].OwnerUserId)).ToList();
            // RunnerAccess.UsableBy, for the user, on what is loaded already.
            var usable = own.Concat(shares
                    .Where(s => s.AllMembers || s.Users.Any(u => u.UserId == acting.UserId))
                    .Select(s => s.WorkerId))
                .Distinct().ToList();
            return new ProjectDto(
                p.Id,
                p.Name,
                p.Repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new RepositoryDto(r.Id, r.Name, r.Url)).ToList(),
                Person(p.OwnerUserId),
                p.Members.OrderBy(m => m.AddedAt).Select(m => Person(m.UserId)).ToList(),
                p.OwnerUserId == acting.UserId,
                shares.OrderBy(s => shared[s.WorkerId].Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(s => new WorkerShareDto(
                        s.WorkerId,
                        shared[s.WorkerId].Name,
                        Person(shared[s.WorkerId].OwnerUserId),
                        s.AllMembers,
                        s.AllMembers ? [] : s.Users.OrderBy(u => u.AddedAt).Select(u => u.UserId).ToList(),
                        s.LentAt))
                    .ToList(),
                usable);
        }).ToList();
    }

    /// <summary>Newest change first.</summary>
    public async Task<List<SessionDto>> ListSessions(Acting acting, Guid? projectId, AgentSessionStatus? status, CancellationToken ct)
    {
        var query = Sessions(acting);
        if (projectId is { } p) query = query.Where(s => s.ProjectId == p);
        if (status is { } st) query = query.Where(s => s.Status == st);
        var sessions = await query.ToListAsync(ct);
        var names = await UserNames(sessions.Select(s => s.StartedByUserId), ct);
        // Sorted here: SQLite (the tests) cannot order on a DateTime column.
        var ids = sessions.Select(s => s.Id).ToList();
        var reported = await ReportedDone(ids, ct);
        var integrations = await LastIntegrations(ids, ct);
        return sessions.OrderByDescending(s => s.UpdatedAt).Select(s => ToDto(s, names, reported.Contains(s.Id), integrations.GetValueOrDefault(s.Id))).ToList();
    }

    public async Task<SessionDto> GetSession(Acting acting, Guid id, CancellationToken ct)
    {
        var session = await FindSession(acting, id, ct);
        return ToDto(session, await UserNames([session.StartedByUserId], ct), (await ReportedDone([session.Id], ct)).Count > 0,
            (await LastIntegrations([session.Id], ct)).GetValueOrDefault(session.Id));
    }

    /// <summary>The conversation in order; with <paramref name="after"/>, only what came after that message.</summary>
    public async Task<List<MessageDto>> GetMessages(Acting acting, Guid sessionId, long? after, CancellationToken ct)
    {
        if (!await Sessions(acting).AnyAsync(s => s.Id == sessionId, ct))
            throw WorkspaceException.NotFound("session");

        var query = db.SessionMessages.Where(m => m.SessionId == sessionId);
        if (after is { } a) query = query.Where(m => m.Id > a);
        var messages = await query.OrderBy(m => m.Id).Take(MessagesPageSize).ToListAsync(ct);
        var names = await UserNames(messages.Where(m => m.AuthorUserId != null).Select(m => m.AuthorUserId!.Value), ct);
        var attachments = await AttachmentsOf(messages.Where(m => m.AuthorKind != ActorKind.Agent).Select(m => m.Id).ToList(), ct);
        return messages.Select(m => ToDto(m, names, attachments.GetValueOrDefault(m.Id))).ToList();
    }

    /* ------------------------------- projects ------------------------------- */

    public async Task<ProjectDto> CreateProject(Acting acting, string? name, CancellationToken ct)
    {
        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = acting.UserId,
            Name = await ValidProjectName(acting, name, null, ct),
            CreatedAt = Now,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        return await GetProject(acting, project.Id, ct);
    }

    public async Task<ProjectDto> RenameProject(Acting acting, Guid id, string? name, CancellationToken ct)
    {
        var project = await OwnedProject(acting, id, ct);
        project.Name = await ValidProjectName(acting, name, id, ct);
        await db.SaveChangesAsync(ct);
        return await GetProject(acting, id, ct);
    }

    /// <summary>Deletes the project with its sessions and checkouts, for everyone in it.</summary>
    public async Task DeleteProject(Acting acting, Guid id, CancellationToken ct)
    {
        db.Projects.Remove(await OwnedProject(acting, id, ct));
        await db.SaveChangesAsync(ct);
    }

    /* ------------------------------- sharing -------------------------------- */

    /// <summary>The owner shares the project with someone who already signs in to Foreman.</summary>
    public async Task<ProjectDto> AddMember(Acting acting, Guid projectId, string? email, CancellationToken ct)
    {
        var project = await OwnedProject(acting, projectId, ct);
        if (!EmailAddress.IsValid(email)) throw WorkspaceException.Invalid("email_invalid");
        var normalized = EmailAddress.Normalize(email!);
        var user = await db.Users.SingleOrDefaultAsync(u => u.NormalizedEmail == normalized && u.DisabledAt == null, ct)
            ?? throw WorkspaceException.NotFound("user");
        if (user.Id == project.OwnerUserId || await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == user.Id, ct))
            throw WorkspaceException.Conflict("already_member");

        db.ProjectMembers.Add(new ProjectMember { ProjectId = projectId, UserId = user.Id, AddedAt = Now });
        audit.Add(AuditTypes.ProjectShared, acting.UserId, detail: $"project={projectId} member={user.Id}");
        await db.SaveChangesAsync(ct);
        return await GetProject(acting, projectId, ct);
    }

    /// <summary>
    /// The owner takes a member out, or a member leaves. Their workers leave the
    /// project with them, and so do they from the workers shared with them by
    /// name. The project's sessions on their workers, and theirs on anyone's,
    /// let go of the worker: they go on elsewhere at their next message, as far
    /// as <see cref="RunnerAccess"/> lets them.
    /// </summary>
    public async Task RemoveMember(Acting acting, Guid projectId, Guid userId, CancellationToken ct)
    {
        var project = await Projects(acting).SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw WorkspaceException.NotFound("project");
        if (project.OwnerUserId != acting.UserId && userId != acting.UserId) throw WorkspaceException.OwnerOnly();
        var member = await db.ProjectMembers.SingleOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == userId, ct)
            ?? throw WorkspaceException.NotFound("member");

        var theirs = await db.Workers.Where(w => w.OwnerUserId == userId).Select(w => w.Id).ToListAsync(ct);
        await db.ProjectWorkers.Where(pw => pw.ProjectId == projectId && theirs.Contains(pw.WorkerId)).ExecuteDeleteAsync(ct);
        await db.ProjectWorkerUsers.Where(u => u.ProjectId == projectId && u.UserId == userId).ExecuteDeleteAsync(ct);
        // A share with them alone would now be with no one.
        await db.ProjectWorkers.Where(pw => pw.ProjectId == projectId && !pw.AllMembers && !pw.Users.Any()).ExecuteDeleteAsync(ct);
        var workers = await db.AgentSessions
            .Where(s => s.ProjectId == projectId && s.StartedByUserId == userId && s.WorkerId != null)
            .Select(s => s.WorkerId!.Value).Distinct().ToListAsync(ct);
        await Release(projectId, theirs.Union(workers).ToList(), s => s.StartedByUserId == userId || theirs.Contains(s.WorkerId!.Value), ct);
        db.ProjectMembers.Remove(member);
        audit.Add(AuditTypes.ProjectUnshared, acting.UserId, detail: $"project={projectId} member={userId}");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The owner of a worker shares it in a project they are in: with everyone
    /// in it, or with <paramref name="memberIds"/> of it alone. Again for a
    /// worker shared there already, it replaces with whom. Sessions on it
    /// whose starter may no longer use it let go of it, as with <see cref="TakeBackWorker"/>.
    /// </summary>
    public async Task<ProjectDto> ShareWorker(Acting acting, Guid projectId, Guid workerId, bool allMembers, IReadOnlyCollection<Guid>? memberIds,
        CancellationToken ct)
    {
        await CheckSharing(acting, projectId, workerId, ct);
        var users = allMembers ? [] : await ValidShareMembers(acting, projectId, memberIds, ct);
        var share = await db.ProjectWorkers.Include(pw => pw.Users)
            .SingleOrDefaultAsync(pw => pw.ProjectId == projectId && pw.WorkerId == workerId, ct);
        if (share is null)
        {
            share = new ProjectWorker { ProjectId = projectId, WorkerId = workerId, LentAt = Now };
            db.ProjectWorkers.Add(share);
        }
        share.AllMembers = allMembers;
        share.Users.RemoveAll(u => !users.Contains(u.UserId));
        foreach (var id in users.Where(id => share.Users.All(u => u.UserId != id)))
            share.Users.Add(new ProjectWorkerUser { ProjectId = projectId, WorkerId = workerId, UserId = id, AddedAt = Now });
        audit.Add(AuditTypes.WorkerShared, acting.UserId,
            detail: $"project={projectId} worker={workerId} with={(allMembers ? "everyone" : string.Join(',', users))}");
        await db.SaveChangesAsync(ct);

        var mayStay = db.AgentSessions.Where(RunnerAccess.MayRunOn(db, workerId, acting.UserId)).Select(s => s.Id);
        await Release(projectId, [workerId], s => !mayStay.Contains(s.Id), ct);
        return await GetProject(acting, projectId, ct);
    }

    /// <summary>Takes a shared worker back: others' sessions of the project on it go on elsewhere at their next message.</summary>
    public async Task<ProjectDto> TakeBackWorker(Acting acting, Guid projectId, Guid workerId, CancellationToken ct)
    {
        await CheckSharing(acting, projectId, workerId, ct);
        if (await db.ProjectWorkers.Where(pw => pw.ProjectId == projectId && pw.WorkerId == workerId).ExecuteDeleteAsync(ct) > 0)
        {
            audit.Add(AuditTypes.WorkerUnshared, acting.UserId, detail: $"project={projectId} worker={workerId}");
            await db.SaveChangesAsync(ct);
        }
        var owner = acting.UserId;
        await Release(projectId, [workerId], s => s.StartedByUserId != owner, ct);
        return await GetProject(acting, projectId, ct);
    }

    /// <summary>Only a worker's owner shares it, and only in a project they are in themselves.</summary>
    private async Task CheckSharing(Acting acting, Guid projectId, Guid workerId, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct)) throw WorkspaceException.NotFound("project");
        if (!await Workers(acting).AnyAsync(w => w.Id == workerId, ct)) throw WorkspaceException.NotFound("worker");
    }

    /// <summary>People of the project other than the worker's owner (who uses it anyway); at least one.</summary>
    private async Task<HashSet<Guid>> ValidShareMembers(Acting acting, Guid projectId, IReadOnlyCollection<Guid>? memberIds, CancellationToken ct)
    {
        var ids = (memberIds ?? []).Where(id => id != acting.UserId).ToHashSet();
        if (ids.Count == 0) throw WorkspaceException.Invalid("share_members_required");
        var owner = await db.Projects.Where(p => p.Id == projectId).Select(p => p.OwnerUserId).SingleAsync(ct);
        var members = await db.ProjectMembers.Where(m => m.ProjectId == projectId && ids.Contains(m.UserId)).CountAsync(ct);
        if (members + (ids.Contains(owner) ? 1 : 0) != ids.Count) throw WorkspaceException.Invalid("share_member_not_in_project");
        return ids;
    }

    /// <summary>
    /// Sessions of the project on these workers that <paramref name="letGo"/>
    /// picks lose them, and their folders there: a new message queues them for
    /// another worker. One that was running fails. Folders on these workers no
    /// session uses any more are forgotten. The agent's conversation goes on on
    /// the other worker when Foreman kept it (Transcripts); else that worker
    /// starts a new one.
    /// </summary>
    private async Task Release(Guid projectId, List<Guid> workerIds, Expression<Func<AgentSession, bool>> letGo, CancellationToken ct)
    {
        if (workerIds.Count == 0) return;
        var sessions = db.AgentSessions
            .Where(s => s.ProjectId == projectId && s.WorkerId != null && workerIds.Contains(s.WorkerId.Value))
            .Where(letGo);
        await sessions.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.WorkerId, (Guid?)null)
            .SetProperty(s => s.CheckoutId, (Guid?)null)
            .SetProperty(s => s.AgentSessionId, s => db.SessionTranscriptFiles.Any(f =>
                f.SessionId == s.Id && f.AgentSessionId == s.AgentSessionId && f.Path == s.AgentSessionId + ".jsonl") ? s.AgentSessionId : null)
            .SetProperty(s => s.Status, s => s.Status == AgentSessionStatus.Running ? AgentSessionStatus.Failed : s.Status), ct);
        await db.Checkouts
            .Where(c => c.ProjectId == projectId && workerIds.Contains(c.WorkerId) && !db.AgentSessions.Any(s => s.CheckoutId == c.Id))
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>A project by id, or by its name (ignoring case): an AI client usually knows the name.</summary>
    public async Task<Guid> ResolveProject(Acting acting, string idOrName, CancellationToken ct)
    {
        if (Guid.TryParse(idOrName, out var id) && await Projects(acting).AnyAsync(p => p.Id == id, ct))
            return id;
        var name = idOrName.Trim().ToLowerInvariant();
        // Two can share a name, one owned and one shared: the user's own comes first.
        var match = await Projects(acting).Where(p => p.Name.ToLower() == name)
            .OrderBy(p => p.OwnerUserId == acting.UserId ? 0 : 1).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
        return match ?? throw WorkspaceException.NotFound("project");
    }

    private async Task<string> ValidProjectName(Acting acting, string? raw, Guid? self, CancellationToken ct)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0) throw WorkspaceException.Invalid("name_required");
        if (name.Length > Project.NameMaxLength) throw WorkspaceException.Invalid("name_too_long");
        var lower = name.ToLowerInvariant();
        // Unique among the projects the user owns; a shared one may carry the same name.
        if (await db.Projects.AnyAsync(p => p.OwnerUserId == acting.UserId && p.Id != self && p.Name.ToLower() == lower, ct))
            throw WorkspaceException.Conflict("name_in_use");
        return name;
    }

    /* ----------------------------- repositories ----------------------------- */

    /// <summary>Adds a repository to a project. Without a name, the last part of the URL is the name ("foreman" for ".../foreman.git").</summary>
    public async Task<RepositoryDto> AddRepository(Acting acting, Guid projectId, string? name, string? url, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct))
            throw WorkspaceException.NotFound("project");
        var validUrl = ValidRepositoryUrl(url);
        var repository = new Repository
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Name = await ValidRepositoryName(projectId, name, validUrl, null, ct),
            Url = validUrl,
            CreatedAt = Now,
        };
        db.Repositories.Add(repository);
        await db.SaveChangesAsync(ct);
        return new RepositoryDto(repository.Id, repository.Name, repository.Url);
    }

    public async Task<RepositoryDto> GetRepository(Acting acting, Guid id, CancellationToken ct) =>
        await Repositories(acting).Where(r => r.Id == id).Select(r => new RepositoryDto(r.Id, r.Name, r.Url)).SingleOrDefaultAsync(ct)
        ?? throw WorkspaceException.NotFound("repository");

    public async Task<RepositoryDto> UpdateRepository(Acting acting, Guid id, string? name, string? url, CancellationToken ct)
    {
        var repository = await Repositories(acting).SingleOrDefaultAsync(r => r.Id == id, ct)
            ?? throw WorkspaceException.NotFound("repository");
        repository.Url = ValidRepositoryUrl(url);
        repository.Name = await ValidRepositoryName(repository.ProjectId, name, repository.Url, id, ct);
        await db.SaveChangesAsync(ct);
        return new RepositoryDto(repository.Id, repository.Name, repository.Url);
    }

    /// <summary>Takes the repository out of the project. Existing working folders on workers keep their copy.</summary>
    public async Task DeleteRepository(Acting acting, Guid id, CancellationToken ct)
    {
        var repository = await Repositories(acting).SingleOrDefaultAsync(r => r.Id == id, ct)
            ?? throw WorkspaceException.NotFound("repository");
        db.Repositories.Remove(repository);
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<Repository> Repositories(Acting acting)
    {
        var projects = Projects(acting).Select(p => p.Id);
        return db.Repositories.Where(r => projects.Contains(r.ProjectId));
    }

    private static string ValidRepositoryUrl(string? raw)
    {
        var url = raw?.Trim() ?? "";
        if (url.Length == 0) throw WorkspaceException.Invalid("url_required");
        if (url.Length > Repository.UrlMaxLength) throw WorkspaceException.Invalid("url_too_long");
        // Git would read a leading dash as an option.
        if (url.StartsWith('-') || url.Any(char.IsControl)) throw WorkspaceException.Invalid("url_invalid");
        return url;
    }

    /// <summary>A folder name: letters, digits, '.', '-' and '_', unique in the project.</summary>
    private async Task<string> ValidRepositoryName(Guid projectId, string? raw, string url, Guid? self, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(raw) ? NameFromUrl(url) : raw.Trim();
        if (name.Length == 0 || name.Length > Repository.NameMaxLength || name is "." or ".."
            || name.StartsWith('.') || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw WorkspaceException.Invalid("repository_name_invalid");
        var lower = name.ToLowerInvariant();
        if (await db.Repositories.AnyAsync(r => r.ProjectId == projectId && r.Id != self && r.Name.ToLower() == lower, ct))
            throw WorkspaceException.Conflict("repository_name_in_use");
        return name;
    }

    /// <summary>"git@github.com:me/foreman.git" and "https://host/me/foreman" give "foreman".</summary>
    public static string NameFromUrl(string url)
    {
        var last = url.TrimEnd('/', '\\').Split('/', '\\', ':').LastOrDefault() ?? "";
        if (last.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) last = last[..^4];
        return new string(last.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').ToArray()).TrimStart('.');
    }

    /* -------------------------------- workers ------------------------------- */

    public async Task RenameWorker(Acting acting, Guid id, string? name, CancellationToken ct)
    {
        var worker = await Workers(acting).SingleOrDefaultAsync(w => w.Id == id, ct)
            ?? throw WorkspaceException.NotFound("worker");
        worker.Name = ValidWorkerName(name);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Removes the worker: its token stops working at once. Its sessions stay;
    /// their working folders on it are gone for Foreman, so a new message starts
    /// them over elsewhere: with the agent's conversation when Foreman kept it
    /// (Transcripts), else with a new one.
    /// </summary>
    public async Task DeleteWorker(Acting acting, Guid id, CancellationToken ct)
    {
        var worker = await Workers(acting).SingleOrDefaultAsync(w => w.Id == id, ct)
            ?? throw WorkspaceException.NotFound("worker");
        await db.AgentSessions.Where(s => s.WorkerId == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.AgentSessionId, s => db.SessionTranscriptFiles.Any(f =>
                    f.SessionId == s.Id && f.AgentSessionId == s.AgentSessionId && f.Path == s.AgentSessionId + ".jsonl") ? s.AgentSessionId : null)
                .SetProperty(s => s.Status, s => s.Status == AgentSessionStatus.Running ? AgentSessionStatus.Failed : s.Status), ct);
        db.Workers.Remove(worker);
        audit.Add(AuditTypes.WorkerRemoved, acting.UserId, detail: $"worker={worker.Id} name={worker.Name}");
        await db.SaveChangesAsync(ct);
        // Its token no longer counts, but a tunnel it opened before would stay
        // open, and with it the apps and their WebSockets: close it now.
        forwarding.Revoke(worker.Id);
        processes.Forget(worker.Id);
        usage.Forget(worker.Id);
        environments.Forget(worker.Id);
        slots.Forget(worker.Id);
    }

    /// <summary>
    /// The owner sets how many sessions may run on the worker at once; null
    /// goes back to what the worker itself asks for. It counts from the
    /// worker's next poll: sessions already running finish, a higher limit
    /// lets more in.
    /// </summary>
    public async Task<WorkerDto> SetWorkerMaxSessions(Acting acting, Guid id, int? maxSessions, CancellationToken ct)
    {
        var worker = await VisibleWorkers(acting).SingleOrDefaultAsync(w => w.Id == id, ct)
            ?? throw WorkspaceException.NotFound("worker");
        // Someone's worker lent to a shared project: theirs to manage.
        if (worker.OwnerUserId != acting.UserId) throw WorkspaceException.OwnerOnly();
        if (maxSessions is < 1 or > WorkerService.MaxCapacity) throw WorkspaceException.Invalid("max_sessions_invalid");
        worker.MaxSessions = maxSessions;
        await db.SaveChangesAsync(ct);
        return (await ListWorkers(acting, ct)).Single(w => w.Id == id);
    }

    public static string ValidWorkerName(string? raw)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0) throw WorkspaceException.Invalid("name_required");
        if (name.Length > Worker.NameMaxLength) throw WorkspaceException.Invalid("name_too_long");
        return name;
    }

    /* ------------------------------- sessions ------------------------------- */

    /// <summary>
    /// Starts a session with its first message. It is queued until a worker takes
    /// it up. Without a title, the first line of the message becomes the title.
    /// </summary>
    /// <param name="workerId">The worker that must do it; null for whichever comes first of the user's own and those shared with them in the project.</param>
    /// <param name="goalId">A goal of the project the session works towards; null for none.</param>
    /// <param name="attachmentIds">The user's uploads to this project that go with the message; with any, the text may be empty.</param>
    public async Task<SessionDto> StartSession(Acting acting, Guid projectId, Guid? workerId, string? title, string? message, CancellationToken ct,
        Guid? goalId = null, string? model = null, int? contextLimit = null, string? effort = null,
        IReadOnlyCollection<Guid>? attachmentIds = null)
    {
        var chosenModel = AgentModels.ParseModel(model);
        var chosenLimit = AgentModels.ParseContextLimit(contextLimit);
        var chosenEffort = AgentModels.ParseEffort(effort);
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct))
            throw WorkspaceException.NotFound("project");
        if (workerId is { } w && !await RunnerAccess.UsableBy(db, projectId, acting.UserId).AnyAsync(x => x.Id == w, ct))
            throw WorkspaceException.NotFound("worker");
        if (goalId is { } g && !await db.Goals.AnyAsync(x => x.Id == g && x.ProjectId == projectId, ct))
            throw WorkspaceException.NotFound("goal");

        var attachments = await PendingAttachments(acting, projectId, attachmentIds, ct);
        var text = ValidMessage(message, attachments.Count > 0);
        var now = Now;
        var session = new AgentSession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            WorkerId = workerId,
            Title = ValidTitle(title) ?? DeriveTitle(text.Length > 0 ? text : attachments[0].Name),
            Status = AgentSessionStatus.Queued,
            StartedByUserId = acting.UserId,
            StartedByClient = acting.Client,
            CreatedAt = now,
            UpdatedAt = now,
            GoalId = goalId,
            // Left out: the default, as it is when the session runs.
            Model = chosenModel,
            ContextLimit = chosenLimit,
            Effort = chosenEffort,
        };
        var first = NewMessage(acting, text, now);
        session.Messages.Add(first);
        Attach(attachments, session.Id, first);
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>
    /// Sets the model, effort and context limit a session's agent runs with,
    /// from its next turn on. What is left out stays as it is.
    /// </summary>
    public async Task<SessionDto> SetSessionModel(Acting acting, Guid sessionId, string? model, int? contextLimit, CancellationToken ct,
        string? effort = null)
    {
        var chosenModel = AgentModels.ParseModel(model);
        var chosenLimit = AgentModels.ParseContextLimit(contextLimit);
        var chosenEffort = AgentModels.ParseEffort(effort);
        var session = await FindSession(acting, sessionId, ct);
        if (chosenModel is not null) session.Model = chosenModel;
        if (chosenLimit is not null) session.ContextLimit = chosenLimit;
        if (chosenEffort is not null) session.Effort = chosenEffort;
        session.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>Gives a session a new title. Anyone in the project may, as they may stop it.</summary>
    public async Task<SessionDto> RenameSession(Acting acting, Guid sessionId, string? title, CancellationToken ct)
    {
        var validTitle = ValidTitle(title) ?? throw WorkspaceException.Invalid("title_required");
        var session = await FindSession(acting, sessionId, ct);
        session.Title = validTitle;
        session.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>
    /// Deletes a session with its conversation. Whoever started it may, and the
    /// project's owner; not while its agent runs. Its folder stays on the worker.
    /// </summary>
    public async Task DeleteSession(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        if (session.StartedByUserId != acting.UserId
            && !await db.Projects.AnyAsync(p => p.Id == session.ProjectId && p.OwnerUserId == acting.UserId, ct))
            throw WorkspaceException.OwnerOnly();
        if (session.Status == AgentSessionStatus.Running) throw WorkspaceException.Conflict("session_running");
        db.AgentSessions.Remove(session);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Stops a session's agent. A running one: its worker ends the agent at its
    /// next poll and the session goes idle (<see cref="SessionDto.Stopping"/> until then).
    /// A queued or waiting one goes idle at once. Either way, what was asked of it
    /// until now will not run. Anyone in the project may.
    /// </summary>
    public async Task<SessionDto> StopSession(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        switch (session.Status)
        {
            case AgentSessionStatus.Running:
                stops.Ask(session.Id);
                break;
            case AgentSessionStatus.Queued or AgentSessionStatus.Waiting:
                var last = await db.SessionMessages.Where(m => m.SessionId == sessionId).MaxAsync(m => (long?)m.Id, ct) ?? 0;
                var was = session.Status;
                // Conditional, so a worker that takes the session at this moment never runs what was stopped:
                // either the stop wins, or the session is running and the worker is asked to stop it.
                var stopped = await db.AgentSessions
                    .Where(s => s.Id == sessionId && s.Status == was)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(s => s.HandledThroughMessageId, Math.Max(session.HandledThroughMessageId, last))
                        .SetProperty(s => s.Status, AgentSessionStatus.Idle)
                        .SetProperty(s => s.WaitKind, (WaitKind?)null)
                        .SetProperty(s => s.WaitText, (string?)null)
                        .SetProperty(s => s.UpdatedAt, Now), ct);
                if (stopped == 0) stops.Ask(session.Id);
                await db.Entry(session).ReloadAsync(ct);
                break;
            default:
                throw WorkspaceException.Conflict("not_running");
        }
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>
    /// Declares an idle session done. Only an orchestrator may: an AI a person in the project connected over MCP,
    /// never the person in the UI and never the session's own agent (which only reports done, see
    /// <see cref="WorkerService.ReportDone"/>). Only from idle: an agent acts on its session only while it runs,
    /// so it cannot complete itself. Nothing is cleaned up: folder, branch and conversation stay.
    /// </summary>
    public async Task<SessionDto> CompleteSession(Acting acting, Guid sessionId, CancellationToken ct)
    {
        if (acting.Kind != ActorKind.Ai) throw WorkspaceException.OrchestratorOnly();
        var session = await FindSession(acting, sessionId, ct);
        if (session.Status == AgentSessionStatus.Completed) throw WorkspaceException.Conflict("already_completed");
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await ChangeStatus(session, from: AgentSessionStatus.Idle, to: AgentSessionStatus.Completed, "not_idle", ct);
            audit.Add(AuditTypes.SessionCompleted, acting.UserId, detail: $"session={session.Id} client={acting.Client}");
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>A completed session becomes idle again, so it takes messages. Only an orchestrator may, as with completing.</summary>
    public async Task<SessionDto> ReopenSession(Acting acting, Guid sessionId, CancellationToken ct)
    {
        if (acting.Kind != ActorKind.Ai) throw WorkspaceException.OrchestratorOnly();
        var session = await FindSession(acting, sessionId, ct);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await ChangeStatus(session, from: AgentSessionStatus.Completed, to: AgentSessionStatus.Idle, "not_completed", ct);
            audit.Add(AuditTypes.SessionReopened, acting.UserId, detail: $"session={session.Id} client={acting.Client}");
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>
    /// Conditional, so that a message that queues the session at this moment is never lost under the new status:
    /// either this change wins, or the session has moved on and the change is refused.
    /// </summary>
    private async Task ChangeStatus(AgentSession session, AgentSessionStatus from, AgentSessionStatus to, string refusal, CancellationToken ct)
    {
        var changed = await db.AgentSessions
            .Where(s => s.Id == session.Id && s.Status == from)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, to)
                .SetProperty(s => s.UpdatedAt, Now), ct);
        if (changed == 0) throw WorkspaceException.Conflict(refusal);
        await db.Entry(session).ReloadAsync(ct);
    }

    /// <summary>
    /// Adds a message from the person or their AI. A session that had stopped
    /// (idle or failed) is queued again, for a worker to go on with it.
    /// </summary>
    /// <param name="attachmentIds">The user's uploads to the session's project that go with it; with any, the text may be empty.</param>
    public async Task<MessageDto> Send(Acting acting, Guid sessionId, string? text, CancellationToken ct, IReadOnlyCollection<Guid>? attachmentIds = null)
    {
        var session = await FindSession(acting, sessionId, ct);
        if (session.Status == AgentSessionStatus.Completed) throw WorkspaceException.Conflict("session_completed");
        var attachments = await PendingAttachments(acting, session.ProjectId, attachmentIds, ct);
        var message = NewMessage(acting, ValidMessage(text, attachments.Count > 0), Now);
        message.SessionId = session.Id;
        Attach(attachments, session.Id, message);

        // Conditional, and committed with the message: a session completed since it was read above
        // (complete_session at this moment) refuses the message, instead of being queued again from under it.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var accepted = await db.AgentSessions
            .Where(s => s.Id == session.Id && s.Status != AgentSessionStatus.Completed)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, s => s.Status == AgentSessionStatus.Idle || s.Status == AgentSessionStatus.Failed
                    ? AgentSessionStatus.Queued
                    : s.Status)
                .SetProperty(s => s.UpdatedAt, message.CreatedAt), ct);
        if (accepted == 0) throw WorkspaceException.Conflict("session_completed");
        db.SessionMessages.Add(message);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToDto(message, await UserNames([acting.UserId], ct), attachments.Count > 0 ? attachments.Select(Attachments.ToDto).ToList() : null);
    }

    /// <summary>
    /// Answers what the session waits for: <paramref name="approve"/> for an
    /// approval, <paramref name="answer"/> for a question. The answer becomes a
    /// message, and the agent goes on.
    /// </summary>
    public async Task<SessionDto> Answer(Acting acting, Guid sessionId, bool? approve, string? answer, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        if (session.Status != AgentSessionStatus.Waiting || session.WaitKind is null)
            throw WorkspaceException.Conflict("not_waiting");

        string text = session.WaitKind switch
        {
            WaitKind.Approval => approve switch
            {
                true => "Approved.",
                false => "Denied.",
                null => throw WorkspaceException.Invalid("approve_required"),
            },
            _ => ValidMessage(answer),
        };

        var message = NewMessage(acting, text, Now);
        message.SessionId = session.Id;
        db.SessionMessages.Add(message);
        session.Status = AgentSessionStatus.Running;
        session.WaitKind = null;
        session.WaitText = null;
        session.UpdatedAt = message.CreatedAt;
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>Of these sessions, those whose agent reported the work done since people last wrote (<see cref="SessionDto.DoneReported"/>).</summary>
    private async Task<HashSet<Guid>> ReportedDone(List<Guid> sessionIds, CancellationToken ct)
    {
        if (sessionIds.Count == 0) return [];
        var reported = await db.SessionMessages
            .Where(m => sessionIds.Contains(m.SessionId)
                && m.AuthorKind == ActorKind.Agent
                && m.Text.StartsWith(WorkerService.DoneReportPrefix)
                && !db.SessionMessages.Any(later => later.SessionId == m.SessionId && later.Id > m.Id && later.AuthorKind != ActorKind.Agent))
            .Select(m => m.SessionId)
            .Distinct()
            .ToListAsync(ct);
        return reported.ToHashSet();
    }

    private async Task<AgentSession> FindSession(Acting acting, Guid id, CancellationToken ct) =>
        await Sessions(acting).SingleOrDefaultAsync(s => s.Id == id, ct)
        ?? throw WorkspaceException.NotFound("session");

    private static SessionMessage NewMessage(Acting acting, string text, DateTime at) => new()
    {
        AuthorKind = acting.Kind,
        AuthorUserId = acting.UserId,
        AuthorName = acting.Client,
        Text = text,
        CreatedAt = at,
    };

    /// <param name="attached">Files go with it: they may say it all.</param>
    private static string ValidMessage(string? raw, bool attached = false)
    {
        var text = raw?.Trim() ?? "";
        if (text.Length == 0 && !attached) throw WorkspaceException.Invalid("message_required");
        if (text.Length > SessionMessage.TextMaxLength) throw WorkspaceException.Invalid("message_too_long");
        return text;
    }

    public static string? ValidTitle(string? raw)
    {
        var title = raw?.Trim();
        if (string.IsNullOrEmpty(title)) return null;
        if (title.Length > AgentSession.TitleMaxLength) throw WorkspaceException.Invalid("title_too_long");
        return title;
    }

    /// <summary>The first line of the message, cut at a word where it is too long.</summary>
    public static string DeriveTitle(string message)
    {
        var line = message.Split('\n', 2)[0].Trim();
        if (line.Length <= DerivedTitleLength) return line;
        var cut = line[..DerivedTitleLength];
        var space = cut.LastIndexOf(' ');
        return (space > DerivedTitleLength / 2 ? cut[..space] : cut).TrimEnd() + "…";
    }

    /* -------------------------------- mapping ------------------------------- */

    private async Task<Dictionary<Guid, string>> UserNames(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        return await db.Users.Where(u => wanted.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.Email, ct);
    }

    private static ActorDto Person(Guid userId, string? client, Dictionary<Guid, string> names)
    {
        var name = names.GetValueOrDefault(userId, "?");
        return client is null
            ? new ActorDto(ActorKind.User, Name: name)
            : new ActorDto(ActorKind.Ai, Client: client, OnBehalfOf: name);
    }

    private SessionDto ToDto(AgentSession s, Dictionary<Guid, string> names, bool doneReported, IntegrationStatusDto? integration = null) => new(
        s.Id,
        s.ProjectId,
        s.CheckoutId,
        s.WorkerId,
        s.Title,
        s.Status,
        s.Status == AgentSessionStatus.Waiting && s.WaitKind is { } kind ? new WaitDto(kind, s.WaitText ?? "") : null,
        Person(s.StartedByUserId, s.StartedByClient, names),
        s.CreatedAt,
        s.UpdatedAt,
        s.ContextTokens,
        s.ContextWindow is { } window ? Math.Min(window, AgentModels.ContextLimitOf(s.ContextLimit)) : null,
        s.GoalId,
        AgentModels.ModelOf(s.Model),
        AgentModels.ContextLimitOf(s.ContextLimit),
        AgentModels.EffortOf(s.Effort),
        new SessionUsageDto(s.UsageCalls, s.UsageInputTokens, s.UsageOutputTokens, s.UsageCacheReadTokens, s.UsageCacheWriteTokens, s.PeakContextTokens),
        s.Status == AgentSessionStatus.Running && stops.Asked(s.Id),
        doneReported,
        integration);

    private static MessageDto ToDto(SessionMessage m, Dictionary<Guid, string> names, IReadOnlyList<AttachmentDto>? attachments = null) => new(
        m.Id,
        m.AuthorKind == ActorKind.Agent
            ? new ActorDto(ActorKind.Agent, Name: m.AuthorName ?? "Agent")
            : Person(m.AuthorUserId ?? Guid.Empty, m.AuthorKind == ActorKind.Ai ? m.AuthorName ?? "AI" : null, names),
        m.Text,
        m.Steps,
        m.CreatedAt,
        attachments is { Count: > 0 } ? attachments : null);
}
