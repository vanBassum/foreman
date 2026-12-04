using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Mcp;
using Foreman.Api.Workers;

namespace Foreman.Api.Workspace;

/* -------------------------------------------------------------------------- */
/*  What the UI and AI clients see of the workspace. The same shapes go to    */
/*  both: the UI over /api, an AI over MCP.                                   */
/* -------------------------------------------------------------------------- */

public sealed record RepositoryDto(Guid Id, string Name, string Url);

public sealed record ProjectDto(Guid Id, string Name, IReadOnlyList<RepositoryDto> Repositories);

public sealed record WorkerDto(Guid Id, string Name, bool Online);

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
    DateTime UpdatedAt);

public sealed record MessageDto(long Id, ActorDto Author, string Text, IReadOnlyList<string> Steps, DateTime CreatedAt);

public sealed record SessionDetailDto(SessionDto Session, IReadOnlyList<MessageDto> Messages);

public sealed record WorkspaceDto(
    IReadOnlyList<ProjectDto> Projects,
    IReadOnlyList<WorkerDto> Workers,
    IReadOnlyList<CheckoutDto> Checkouts,
    IReadOnlyList<SessionDto> Sessions,
    IReadOnlyList<ProcessDto> Processes);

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
/// Everything is private to its owner: every call takes who acts, and sees
/// only that user's projects and workers and what is in them. Someone else's
/// is answered as not found, so its existence does not leak.
/// </summary>
public sealed class WorkspaceService(
    ForemanDbContext db,
    TimeProvider clock,
    AuditLog audit,
    WorkerProcesses processes,
    Forwarding.Forwarding forwarding)
{
    /// <summary>A worker counts as online this long after its last sign of life.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(60);

    /// <summary>A title made from the first message is cut to this length.</summary>
    public const int DerivedTitleLength = 60;

    public const int MessagesPageSize = 500;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private IQueryable<Project> Projects(Acting acting) =>
        db.Projects.Where(p => p.OwnerUserId == acting.UserId);

    private IQueryable<Worker> Workers(Acting acting) =>
        db.Workers.Where(w => w.OwnerUserId == acting.UserId);

    /// <summary>Checkouts of the user's projects on the user's workers.</summary>
    private IQueryable<Checkout> Checkouts(Acting acting) =>
        db.Checkouts.Where(c =>
            db.Projects.Any(p => p.Id == c.ProjectId && p.OwnerUserId == acting.UserId) &&
            db.Workers.Any(w => w.Id == c.WorkerId && w.OwnerUserId == acting.UserId));

    private IQueryable<AgentSession> Sessions(Acting acting) =>
        db.AgentSessions.Where(s => db.Projects.Any(p => p.Id == s.ProjectId && p.OwnerUserId == acting.UserId));

    /* -------------------------------- reading ------------------------------- */

    public async Task<WorkspaceDto> GetWorkspace(Acting acting, CancellationToken ct)
    {
        var projects = await ListProjects(acting, ct);
        var workers = await ListWorkers(acting, ct);
        var checkouts = await ListCheckouts(acting, null, ct);
        var sessions = await ListSessions(acting, null, null, ct);
        return new WorkspaceDto(projects, workers, checkouts, sessions, processes.Of(workers.Select(w => w.Id)));
    }

    public async Task<List<WorkerDto>> ListWorkers(Acting acting, CancellationToken ct)
    {
        var online = Now - OnlineWindow;
        return await Workers(acting).OrderBy(w => w.Name)
            .Select(w => new WorkerDto(w.Id, w.Name, w.LastSeenAt != null && w.LastSeenAt >= online)).ToListAsync(ct);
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

    /// <summary>The processes on the user's workers, as their daemons last reported them; optionally of one session or worker.</summary>
    public async Task<List<ProcessDto>> ListProcesses(Acting acting, Guid? sessionId, Guid? workerId, CancellationToken ct)
    {
        var workers = await Workers(acting).Select(w => w.Id).ToListAsync(ct);
        return processes.Of(workers)
            .Where(p => (sessionId is null || p.SessionId == sessionId) && (workerId is null || p.WorkerId == workerId))
            .ToList();
    }

    public async Task<ProcessDto> FindProcess(Acting acting, Guid processId, CancellationToken ct) =>
        (await ListProcesses(acting, null, null, ct)).FirstOrDefault(p => p.Id == processId)
        ?? throw WorkspaceException.NotFound("process");

    /// <summary>Asks a worker's daemon to stop, restart or remove one of its processes (at its next poll).</summary>
    public async Task AskProcess(Acting acting, Guid workerId, Guid processId, string? action, CancellationToken ct)
    {
        if (!await Workers(acting).AnyAsync(w => w.Id == workerId, ct)) throw WorkspaceException.NotFound("worker");
        if (!processes.Has(workerId, processId)) throw WorkspaceException.NotFound("process");
        if (action is null || !WorkerProcesses.Actions.Contains(action)) throw WorkspaceException.Invalid("action_invalid");
        processes.Ask(workerId, processId, action);
    }

    public async Task<List<ProjectDto>> ListProjects(Acting acting, CancellationToken ct)
    {
        var projects = await Projects(acting).Include(p => p.Repositories).ToListAsync(ct);
        return projects.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(ToDto).ToList();
    }

    public async Task<ProjectDto> GetProject(Acting acting, Guid id, CancellationToken ct) =>
        ToDto(await Projects(acting).Include(p => p.Repositories).SingleOrDefaultAsync(p => p.Id == id, ct)
            ?? throw WorkspaceException.NotFound("project"));

    private static ProjectDto ToDto(Project p) => new(
        p.Id,
        p.Name,
        p.Repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(r => new RepositoryDto(r.Id, r.Name, r.Url)).ToList());

    /// <summary>Newest change first.</summary>
    public async Task<List<SessionDto>> ListSessions(Acting acting, Guid? projectId, AgentSessionStatus? status, CancellationToken ct)
    {
        var query = Sessions(acting);
        if (projectId is { } p) query = query.Where(s => s.ProjectId == p);
        if (status is { } st) query = query.Where(s => s.Status == st);
        var sessions = await query.ToListAsync(ct);
        var names = await UserNames(sessions.Select(s => s.StartedByUserId), ct);
        // Sorted here: SQLite (the tests) cannot order on a DateTime column.
        return sessions.OrderByDescending(s => s.UpdatedAt).Select(s => ToDto(s, names)).ToList();
    }

    public async Task<SessionDto> GetSession(Acting acting, Guid id, CancellationToken ct)
    {
        var session = await FindSession(acting, id, ct);
        return ToDto(session, await UserNames([session.StartedByUserId], ct));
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
        return messages.Select(m => ToDto(m, names)).ToList();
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
        return ToDto(project);
    }

    public async Task<ProjectDto> RenameProject(Acting acting, Guid id, string? name, CancellationToken ct)
    {
        var project = await Projects(acting).Include(p => p.Repositories).SingleOrDefaultAsync(p => p.Id == id, ct)
            ?? throw WorkspaceException.NotFound("project");
        project.Name = await ValidProjectName(acting, name, id, ct);
        await db.SaveChangesAsync(ct);
        return ToDto(project);
    }

    /// <summary>Deletes the project with its sessions and checkouts.</summary>
    public async Task DeleteProject(Acting acting, Guid id, CancellationToken ct)
    {
        var project = await Projects(acting).SingleOrDefaultAsync(p => p.Id == id, ct)
            ?? throw WorkspaceException.NotFound("project");
        db.Projects.Remove(project);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A project by id, or by its name (ignoring case): an AI client usually knows the name.</summary>
    public async Task<Guid> ResolveProject(Acting acting, string idOrName, CancellationToken ct)
    {
        if (Guid.TryParse(idOrName, out var id) && await Projects(acting).AnyAsync(p => p.Id == id, ct))
            return id;
        var name = idOrName.Trim().ToLowerInvariant();
        var match = await Projects(acting).Where(p => p.Name.ToLower() == name).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
        return match ?? throw WorkspaceException.NotFound("project");
    }

    private async Task<string> ValidProjectName(Acting acting, string? raw, Guid? self, CancellationToken ct)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0) throw WorkspaceException.Invalid("name_required");
        if (name.Length > Project.NameMaxLength) throw WorkspaceException.Invalid("name_too_long");
        var lower = name.ToLowerInvariant();
        if (await Projects(acting).AnyAsync(p => p.Id != self && p.Name.ToLower() == lower, ct))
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

    private IQueryable<Repository> Repositories(Acting acting) =>
        db.Repositories.Where(r => db.Projects.Any(p => p.Id == r.ProjectId && p.OwnerUserId == acting.UserId));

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
    /// them over elsewhere.
    /// </summary>
    public async Task DeleteWorker(Acting acting, Guid id, CancellationToken ct)
    {
        var worker = await Workers(acting).SingleOrDefaultAsync(w => w.Id == id, ct)
            ?? throw WorkspaceException.NotFound("worker");
        await db.AgentSessions.Where(s => s.WorkerId == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.AgentSessionId, (string?)null)
                .SetProperty(s => s.Status, s => s.Status == AgentSessionStatus.Running ? AgentSessionStatus.Failed : s.Status), ct);
        db.Workers.Remove(worker);
        audit.Add(AuditTypes.WorkerRemoved, acting.UserId, detail: $"worker={worker.Id} name={worker.Name}");
        await db.SaveChangesAsync(ct);
        // Its token no longer counts, but a tunnel it opened before would stay
        // open, and with it the apps and their WebSockets: close it now.
        forwarding.Revoke(worker.Id);
        processes.Forget(worker.Id);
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
    /// <param name="workerId">The worker that must do it; null for whichever of the user's workers comes first.</param>
    public async Task<SessionDto> StartSession(Acting acting, Guid projectId, Guid? workerId, string? title, string? message, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct))
            throw WorkspaceException.NotFound("project");
        if (workerId is { } w && !await Workers(acting).AnyAsync(x => x.Id == w, ct))
            throw WorkspaceException.NotFound("worker");

        var text = ValidMessage(message);
        var now = Now;
        var session = new AgentSession
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            WorkerId = workerId,
            Title = ValidTitle(title) ?? DeriveTitle(text),
            Status = AgentSessionStatus.Queued,
            StartedByUserId = acting.UserId,
            StartedByClient = acting.Client,
            CreatedAt = now,
            UpdatedAt = now,
        };
        session.Messages.Add(NewMessage(acting, text, now));
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, session.Id, ct);
    }

    /// <summary>
    /// Adds a message from the person or their AI. A session that had stopped
    /// (idle or failed) is queued again, for a worker to go on with it.
    /// </summary>
    public async Task<MessageDto> Send(Acting acting, Guid sessionId, string? text, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        var message = NewMessage(acting, ValidMessage(text), Now);
        message.SessionId = session.Id;
        db.SessionMessages.Add(message);
        if (session.Status is AgentSessionStatus.Idle or AgentSessionStatus.Failed)
            session.Status = AgentSessionStatus.Queued;
        session.UpdatedAt = message.CreatedAt;
        await db.SaveChangesAsync(ct);
        return ToDto(message, await UserNames([acting.UserId], ct));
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

    private static string ValidMessage(string? raw)
    {
        var text = raw?.Trim() ?? "";
        if (text.Length == 0) throw WorkspaceException.Invalid("message_required");
        if (text.Length > SessionMessage.TextMaxLength) throw WorkspaceException.Invalid("message_too_long");
        return text;
    }

    private static string? ValidTitle(string? raw)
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

    private static SessionDto ToDto(AgentSession s, Dictionary<Guid, string> names) => new(
        s.Id,
        s.ProjectId,
        s.CheckoutId,
        s.WorkerId,
        s.Title,
        s.Status,
        s.Status == AgentSessionStatus.Waiting && s.WaitKind is { } kind ? new WaitDto(kind, s.WaitText ?? "") : null,
        Person(s.StartedByUserId, s.StartedByClient, names),
        s.CreatedAt,
        s.UpdatedAt);

    private static MessageDto ToDto(SessionMessage m, Dictionary<Guid, string> names) => new(
        m.Id,
        m.AuthorKind == ActorKind.Agent
            ? new ActorDto(ActorKind.Agent, Name: m.AuthorName ?? "Agent")
            : Person(m.AuthorUserId ?? Guid.Empty, m.AuthorKind == ActorKind.Ai ? m.AuthorName ?? "AI" : null, names),
        m.Text,
        m.Steps,
        m.CreatedAt);
}
