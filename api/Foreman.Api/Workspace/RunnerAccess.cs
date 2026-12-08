using System.Linq.Expressions;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <summary>
/// Who may have a session run on which worker: the one rule, for choosing a
/// worker (starting a session, placing an environment) and for the worker
/// taking queued sessions up. A person uses their own workers, in every
/// project they are in. Someone else's only where its owner shared it in that
/// very project (<see cref="ProjectWorker"/>): with everyone in it, or with
/// them by name. Both must still be in the project. A session runs on behalf
/// of whoever started it.
/// </summary>
public static class RunnerAccess
{
    /// <summary>The workers <paramref name="userId"/> may run sessions of the project on.</summary>
    public static IQueryable<Worker> UsableBy(ForemanDbContext db, Guid projectId, Guid userId) =>
        db.Workers.Where(w =>
            (w.OwnerUserId == userId
                || db.ProjectWorkers.Any(pw => pw.ProjectId == projectId && pw.WorkerId == w.Id
                    && (pw.AllMembers || pw.Users.Any(u => u.UserId == userId))))
            && db.Projects.Any(p => p.Id == projectId
                && (p.OwnerUserId == userId || p.Members.Any(m => m.UserId == userId))
                && (p.OwnerUserId == w.OwnerUserId || p.Members.Any(m => m.UserId == w.OwnerUserId))));

    /// <summary>
    /// The sessions the worker may run, as far as access goes: the same rule as
    /// <see cref="UsableBy"/>, with the session's starter as the user.
    /// </summary>
    public static Expression<Func<AgentSession, bool>> MayRunOn(ForemanDbContext db, Guid workerId, Guid workerOwnerId) =>
        s => (s.StartedByUserId == workerOwnerId
                || db.ProjectWorkers.Any(pw => pw.ProjectId == s.ProjectId && pw.WorkerId == workerId
                    && (pw.AllMembers || pw.Users.Any(u => u.UserId == s.StartedByUserId))))
            && db.Projects.Any(p => p.Id == s.ProjectId
                && (p.OwnerUserId == s.StartedByUserId || p.Members.Any(m => m.UserId == s.StartedByUserId))
                && (p.OwnerUserId == workerOwnerId || p.Members.Any(m => m.UserId == workerOwnerId)));
}
