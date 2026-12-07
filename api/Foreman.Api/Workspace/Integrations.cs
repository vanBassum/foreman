using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <param name="SessionCommit">The session's commit that was to be integrated.</param>
/// <param name="TargetCommit">The target's commit after: the merge once pushed, else the target as it was.</param>
/// <param name="Files">The files that conflict, or that nobody committed.</param>
public sealed record IntegrationRepositoryDto(
    Guid Id,
    string Name,
    IntegrationRepositoryState State,
    string? SessionCommit = null,
    string? TargetCommit = null,
    IReadOnlyList<string>? Files = null,
    string? Error = null);

/// <summary>An orchestrator's request to merge a session's branch into <see cref="Target"/>, and how it went.</summary>
/// <param name="AgentAsked">On the conflict, the session's agent was asked to resolve it in its own branch.</param>
public sealed record IntegrationDto(
    Guid Id,
    Guid SessionId,
    string Target,
    IntegrationState State,
    ActorDto RequestedBy,
    DateTime RequestedAt,
    DateTime? FinishedAt,
    bool AskAgentOnConflict,
    bool AgentAsked,
    IReadOnlyList<IntegrationRepositoryDto> Repositories,
    string? Error = null);

/// <summary>A session's last integration, in brief, beside its status.</summary>
public sealed record IntegrationStatusDto(Guid Id, string Target, IntegrationState State, DateTime RequestedAt);

/// <summary>What integrations have in common for the orchestrator's side and the worker's.</summary>
public static class Integrations
{
    /// <summary>A pending integration the worker has not reported this long after makes way for a new one.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    public const int MaxFiles = 200;
    public const int FileMaxLength = 1000;
    public const int ErrorMaxLength = 2000;
    public const int CommitMaxLength = 64;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize(IReadOnlyList<IntegrationRepositoryDto> repositories) => JsonSerializer.Serialize(repositories, Json);

    public static IReadOnlyList<IntegrationRepositoryDto> Deserialize(string? repositories) =>
        repositories is null ? [] : JsonSerializer.Deserialize<List<IntegrationRepositoryDto>>(repositories, Json) ?? [];

    /// <summary>Integrated only when every repository is on the target; a conflict anywhere makes it a conflict.</summary>
    public static IntegrationState Overall(IReadOnlyList<IntegrationRepositoryDto> repositories)
    {
        if (repositories.All(r => r.State is IntegrationRepositoryState.Merged or IntegrationRepositoryState.UpToDate))
            return IntegrationState.Integrated;
        return repositories.Any(r => r.State == IntegrationRepositoryState.Conflict) ? IntegrationState.Conflict : IntegrationState.Failed;
    }

    /// <summary>
    /// A branch to integrate into, as git takes it (git check-ref-format), and never one git could read as an
    /// option. Not a session's own branch: those are the sessions' alone.
    /// </summary>
    public static string ValidTarget(string? raw)
    {
        var target = raw?.Trim() ?? "";
        if (target.Length == 0) throw WorkspaceException.Invalid("target_required");
        if (target.Length > SessionIntegration.TargetMaxLength
            || target.StartsWith('-') || target.StartsWith('/') || target.EndsWith('/') || target.EndsWith('.')
            || target.EndsWith(".lock") || target.Contains("..") || target.Contains("//") || target.Contains("@{")
            || target == "HEAD" || target == "@" || target.StartsWith("refs/")
            || target.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "~^:?*[\\".Contains(c)))
            throw WorkspaceException.Invalid("target_invalid", $"\"{target}\" is not a branch name.");
        if (target.StartsWith("foreman/"))
            throw WorkspaceException.Invalid("target_is_a_session_branch", "foreman/… branches are the sessions' own; integrate into a branch of the project.");
        return target;
    }

    /// <summary>What the session's agent is asked when its work conflicts with the target.</summary>
    public static string ConflictMessage(string target, IReadOnlyList<IntegrationRepositoryDto> repositories)
    {
        var conflicts = repositories
            .Where(r => r.State == IntegrationRepositoryState.Conflict)
            .Select(r => $"- {r.Name}: {string.Join(", ", r.Files ?? [])}");
        return $"Integrating this session into {target} conflicts; nothing was merged or pushed:\n" +
               string.Join("\n", conflicts) + "\n\n" +
               $"In each of these repositories, merge origin/{target} into your own branch (git fetch origin, then git merge origin/{target}), " +
               "resolve the conflicts keeping what both sides meant, check that it builds and the tests pass, commit, and report done. " +
               $"Do not push to {target} yourself: your resolution is integrated only once it has been checked and integration is asked for again.";
    }

    public static IntegrationStatusDto Status(SessionIntegration i) => new(i.Id, i.Target, i.State, i.RequestedAt);
}

public sealed partial class WorkspaceService
{
    /// <summary>
    /// Asks the session's worker to merge the session's branch into <paramref name="target"/> in every repository
    /// of the project, and to push the merges, never forced; nothing is pushed unless every repository merges
    /// cleanly. Only an orchestrator may, as with completing (an AI over MCP); only of an idle or completed
    /// session. The session's status stays as it is: integrating is apart from completing. On a conflict, with
    /// <paramref name="askAgentOnConflict"/>, the session's agent is asked to resolve it in its own branch; its
    /// resolution is never integrated by itself: the orchestrator checks it and asks again.
    /// </summary>
    public async Task<IntegrationDto> IntegrateSession(Acting acting, Guid sessionId, string? target, bool askAgentOnConflict, CancellationToken ct)
    {
        if (acting.Kind != ActorKind.Ai) throw WorkspaceException.OrchestratorOnly();
        var session = await FindSession(acting, sessionId, ct);
        var branch = Integrations.ValidTarget(target);
        if (session.Status is not (AgentSessionStatus.Idle or AgentSessionStatus.Completed))
            throw WorkspaceException.Conflict("not_idle", "Integrate a session once its agent's turn is over: idle or completed.");
        var checkout = await db.Checkouts.AsNoTracking().SingleOrDefaultAsync(c => c.Id == session.CheckoutId, ct)
            ?? throw WorkspaceException.Conflict("session_has_no_branch");

        var now = Now;
        foreach (var pending in await db.SessionIntegrations.Where(i => i.SessionId == session.Id && i.State == IntegrationState.Pending).ToListAsync(ct))
        {
            if (now - pending.RequestedAt < Integrations.Timeout) throw WorkspaceException.Conflict("integration_pending");
            pending.State = IntegrationState.Failed;
            pending.FinishedAt = now;
            pending.Error = "The worker did not carry it out in time; asked again.";
        }

        var integration = new SessionIntegration
        {
            Id = Guid.CreateVersion7(),
            SessionId = session.Id,
            WorkerId = checkout.WorkerId,
            Target = branch,
            State = IntegrationState.Pending,
            AskAgentOnConflict = askAgentOnConflict,
            RequestedByUserId = acting.UserId,
            RequestedByClient = acting.Client ?? "AI",
            RequestedAt = now,
        };
        db.SessionIntegrations.Add(integration);
        audit.Add(AuditTypes.SessionIntegrationRequested, acting.UserId,
            detail: $"session={session.Id} target={branch} integration={integration.Id} client={acting.Client}");
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request for this session got in first (the unique index on pending integrations).
            throw WorkspaceException.Conflict("integration_pending");
        }
        return await ToDto(integration, ct);
    }

    /// <summary>The session's last integration; null if none was asked for.</summary>
    public async Task<IntegrationDto?> GetIntegration(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        // Picked here: SQLite (the tests) cannot order on a DateTime column.
        var integration = (await db.SessionIntegrations.AsNoTracking().Where(i => i.SessionId == session.Id).ToListAsync(ct))
            .OrderByDescending(i => i.RequestedAt).ThenByDescending(i => i.Id)
            .FirstOrDefault();
        return integration is null ? null : await ToDto(integration, ct);
    }

    /// <summary>Of these sessions, the last integration of each that has one.</summary>
    private async Task<Dictionary<Guid, IntegrationStatusDto>> LastIntegrations(List<Guid> sessionIds, CancellationToken ct)
    {
        if (sessionIds.Count == 0) return [];
        var integrations = await db.SessionIntegrations.AsNoTracking().Where(i => sessionIds.Contains(i.SessionId)).ToListAsync(ct);
        return integrations.GroupBy(i => i.SessionId).ToDictionary(
            g => g.Key,
            g => Integrations.Status(g.OrderByDescending(i => i.RequestedAt).ThenByDescending(i => i.Id).First()));
    }

    private async Task<IntegrationDto> ToDto(SessionIntegration i, CancellationToken ct) => new(
        i.Id,
        i.SessionId,
        i.Target,
        i.State,
        Person(i.RequestedByUserId, i.RequestedByClient, await UserNames([i.RequestedByUserId], ct)),
        i.RequestedAt,
        i.FinishedAt,
        i.AskAgentOnConflict,
        i.AgentAsked,
        Integrations.Deserialize(i.Repositories),
        i.Error);
}
