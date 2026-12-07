using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <summary>How many sessions work towards a goal, by their status: its progress, beside the status people give it.</summary>
public sealed record GoalSessionsDto(int Total, int Queued, int Running, int Waiting, int Idle, int Failed, int Completed);

public sealed record GoalDto(
    Guid Id,
    Guid ProjectId,
    string Title,
    string Description,
    GoalStatus Status,
    ActorDto CreatedBy,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    GoalSessionsDto Sessions);

/// <summary>A goal with the sessions that work towards it, most recently changed first.</summary>
public sealed record GoalDetailDto(GoalDto Goal, IReadOnlyList<SessionDto> Sessions);

/// <summary>
/// Goals: what a project means to reach. Anyone in the project sees and
/// changes them, as with its sessions; a goal's status is what people set,
/// never derived. A session works towards at most one goal of its project.
/// </summary>
public sealed partial class WorkspaceService
{
    private IQueryable<Goal> Goals(Acting acting)
    {
        var projects = Projects(acting).Select(p => p.Id);
        return db.Goals.Where(g => projects.Contains(g.ProjectId));
    }

    /// <summary>
    /// The goals of the user's projects: those still to reach first (in
    /// progress, then open), then done and cancelled; within each, the oldest
    /// first. Optionally of one project, in one status, or with
    /// <paramref name="search"/> in the title or description.
    /// </summary>
    public async Task<List<GoalDto>> ListGoals(Acting acting, Guid? projectId, GoalStatus? status, string? search, CancellationToken ct)
    {
        var query = Goals(acting);
        if (projectId is { } p) query = query.Where(g => g.ProjectId == p);
        if (status is { } st) query = query.Where(g => g.Status == st);
        if (search?.Trim().ToLowerInvariant() is { Length: > 0 } text)
            query = query.Where(g => g.Title.ToLower().Contains(text) || g.Description.ToLower().Contains(text));
        var goals = await query.ToListAsync(ct);
        return (await ToDtos(goals, ct))
            .OrderBy(g => StatusOrder(g.Status)).ThenBy(g => g.CreatedAt).ToList();
    }

    private static int StatusOrder(GoalStatus status) => status switch
    {
        GoalStatus.InProgress => 0,
        GoalStatus.Open => 1,
        GoalStatus.Done => 2,
        _ => 3,
    };

    public async Task<GoalDetailDto> GetGoal(Acting acting, Guid id, CancellationToken ct)
    {
        var goal = await FindGoal(acting, id, ct);
        var sessions = await db.AgentSessions.Where(s => s.GoalId == id).ToListAsync(ct);
        var names = await UserNames(sessions.Select(s => s.StartedByUserId), ct);
        var ids = sessions.Select(s => s.Id).ToList();
        var reported = await ReportedDone(ids, ct);
        var integrations = await LastIntegrations(ids, ct);
        return new GoalDetailDto(
            (await ToDtos([goal], ct))[0],
            sessions.OrderByDescending(s => s.UpdatedAt).Select(s => ToDto(s, names, reported.Contains(s.Id), integrations.GetValueOrDefault(s.Id))).ToList());
    }

    public async Task<GoalDto> CreateGoal(Acting acting, Guid projectId, string? title, string? description, GoalStatus? status, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct))
            throw WorkspaceException.NotFound("project");
        var now = Now;
        var goal = new Goal
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Title = ValidGoalTitle(title),
            Description = ValidGoalDescription(description),
            Status = status ?? GoalStatus.Open,
            CreatedByUserId = acting.UserId,
            CreatedByClient = acting.Client,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Goals.Add(goal);
        await db.SaveChangesAsync(ct);
        return (await ToDtos([goal], ct))[0];
    }

    /// <summary>Changes what is given; null leaves it as it is. An empty description clears it.</summary>
    public async Task<GoalDto> UpdateGoal(Acting acting, Guid id, string? title, string? description, GoalStatus? status, CancellationToken ct)
    {
        var goal = await FindGoal(acting, id, ct);
        if (title is not null) goal.Title = ValidGoalTitle(title);
        if (description is not null) goal.Description = ValidGoalDescription(description);
        if (status is { } st) goal.Status = st;
        goal.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return (await ToDtos([goal], ct))[0];
    }

    /// <summary>Deletes the goal. Its sessions stay, without a goal.</summary>
    public async Task DeleteGoal(Acting acting, Guid id, CancellationToken ct)
    {
        db.Goals.Remove(await FindGoal(acting, id, ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Links the session to a goal of its own project, or with null unlinks it.</summary>
    public async Task<SessionDto> SetSessionGoal(Acting acting, Guid sessionId, Guid? goalId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        if (goalId is { } g && !await db.Goals.AnyAsync(x => x.Id == g && x.ProjectId == session.ProjectId, ct))
            throw WorkspaceException.NotFound("goal");
        session.GoalId = goalId;
        await db.SaveChangesAsync(ct);
        return await GetSession(acting, sessionId, ct);
    }

    private async Task<Goal> FindGoal(Acting acting, Guid id, CancellationToken ct) =>
        await Goals(acting).SingleOrDefaultAsync(g => g.Id == id, ct)
        ?? throw WorkspaceException.NotFound("goal");

    private async Task<List<GoalDto>> ToDtos(List<Goal> goals, CancellationToken ct)
    {
        var ids = goals.Select(g => g.Id).ToList();
        var sessions = ids.Count == 0
            ? []
            : await db.AgentSessions.Where(s => s.GoalId != null && ids.Contains(s.GoalId.Value))
                .Select(s => new { GoalId = s.GoalId!.Value, s.Status }).ToListAsync(ct);
        var byGoal = sessions.ToLookup(s => s.GoalId, s => s.Status);
        var names = await UserNames(goals.Select(g => g.CreatedByUserId), ct);
        return goals.Select(g =>
        {
            var statuses = byGoal[g.Id].ToList();
            int Count(AgentSessionStatus status) => statuses.Count(s => s == status);
            return new GoalDto(
                g.Id,
                g.ProjectId,
                g.Title,
                g.Description,
                g.Status,
                Person(g.CreatedByUserId, g.CreatedByClient, names),
                g.CreatedAt,
                g.UpdatedAt,
                new GoalSessionsDto(
                    statuses.Count,
                    Count(AgentSessionStatus.Queued),
                    Count(AgentSessionStatus.Running),
                    Count(AgentSessionStatus.Waiting),
                    Count(AgentSessionStatus.Idle),
                    Count(AgentSessionStatus.Failed),
                    Count(AgentSessionStatus.Completed)));
        }).ToList();
    }

    private static string ValidGoalTitle(string? raw)
    {
        var title = raw?.Trim() ?? "";
        if (title.Length == 0) throw WorkspaceException.Invalid("title_required");
        if (title.Length > Goal.TitleMaxLength) throw WorkspaceException.Invalid("title_too_long");
        return title;
    }

    private static string ValidGoalDescription(string? raw)
    {
        var description = raw?.Trim() ?? "";
        if (description.Length > Goal.DescriptionMaxLength) throw WorkspaceException.Invalid("description_too_long");
        return description;
    }
}
