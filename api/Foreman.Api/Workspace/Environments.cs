using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workers;

namespace Foreman.Api.Workspace;

/// <summary>Where a project's environment stands.</summary>
public enum EnvironmentStatus
{
    /// <summary>No worker is set to run it.</summary>
    None,
    /// <summary>Its worker has not reported it: offline, or about to take it up.</summary>
    Waiting,
    /// <summary>Its worker is switching to the latest change.</summary>
    Applying,
    /// <summary>It runs what it is set to.</summary>
    Running,
    /// <summary>The latest change failed; it runs what ran before (see <see cref="EnvironmentDto.Error"/>).</summary>
    Failed,
}

/// <param name="Ref">What it should run: a branch, tag or commit; null for the head of the default branch.</param>
/// <param name="Commit">The commit it runs now, as its worker reports it; null when unknown.</param>
public sealed record EnvironmentRepositoryDto(Guid Id, string Name, string? Ref, string? Commit);

/// <param name="Directory">Where it runs, relative to the environment's folder: "." for the folder itself.</param>
public sealed record EnvironmentProcessDto(Guid Id, string Name, string Command, string Directory);

/// <summary>
/// A project's development environment: on which worker it runs, which ref of
/// each repository, and which processes. The processes as they run (status,
/// ports, output) are among the workspace's processes: those of the project
/// on that worker without a session.
/// </summary>
/// <param name="Generation">Goes up with every change; the worker carries out the latest.</param>
/// <param name="Error">Why the latest change failed, if it did.</param>
public sealed record EnvironmentDto(
    Guid ProjectId,
    Guid? WorkerId,
    int Generation,
    EnvironmentStatus Status,
    string? Error,
    IReadOnlyList<EnvironmentRepositoryDto> Repositories,
    IReadOnlyList<EnvironmentProcessDto> Processes);

/// <summary>
/// Where a change a session asked for will run. <see cref="Here"/>: on the
/// worker of the session, which can wait for it; otherwise on <see cref="WorkerName"/>.
/// </summary>
public sealed record EnvironmentHostDto(bool Here, string? WorkerName, int Generation);

/* ----------------------------- for the daemon ------------------------------ */

public sealed record EnvironmentRepositorySpecDto(Guid Id, string Name, string Url, string? Ref);

public sealed record EnvironmentProcessSpecDto(string Name, string Command, string Directory);

/// <summary>An environment the worker is to run, as it should be at <see cref="Generation"/>.</summary>
public sealed record EnvironmentSpecDto(
    Guid ProjectId,
    string ProjectName,
    int Generation,
    IReadOnlyList<EnvironmentRepositorySpecDto> Repositories,
    IReadOnlyList<EnvironmentProcessSpecDto> Processes);

/// <summary>
/// The environments as stored: what they should run. No checks of who may do
/// what: <see cref="WorkspaceService"/> and <see cref="WorkerService"/> make
/// those. Every change raises the generation, for the worker to carry out.
/// </summary>
public sealed class EnvironmentStore(ForemanDbContext db, TimeProvider clock, WorkerEnvironments runtime)
{
    public const int MaxProcesses = 10;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The project's environment, made (unsaved) if it has none yet.</summary>
    public async Task<ProjectEnvironment> Load(Guid projectId, CancellationToken ct)
    {
        // Made or loaded earlier in this request: the same one.
        if (db.ProjectEnvironments.Local.FirstOrDefault(e => e.ProjectId == projectId) is { } local) return local;
        var environment = await db.ProjectEnvironments.Include(e => e.Processes).SingleOrDefaultAsync(e => e.ProjectId == projectId, ct);
        if (environment is not null) return environment;
        environment = new ProjectEnvironment { ProjectId = projectId, UpdatedAt = Now };
        db.ProjectEnvironments.Add(environment);
        return environment;
    }

    /// <summary>Something it should run changed: the worker is to carry it out.</summary>
    public void Changed(ProjectEnvironment environment)
    {
        environment.Generation++;
        environment.UpdatedAt = Now;
    }

    public async Task SetWorker(Guid projectId, Guid? workerId, CancellationToken ct)
    {
        var environment = await Load(projectId, ct);
        if (environment.WorkerId == workerId) return;
        environment.WorkerId = workerId;
        environment.LastError = null;
        Changed(environment);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Sets what a repository runs, or all of them (<paramref name="repositoryId"/>
    /// null). The worker fetches anew, so the same ref again runs its latest commit.
    /// </summary>
    public async Task SetRef(Guid projectId, string? @ref, Guid? repositoryId, CancellationToken ct)
    {
        var environment = await Load(projectId, ct);
        var repositories = await db.Repositories.Where(r => r.ProjectId == projectId && (repositoryId == null || r.Id == repositoryId)).ToListAsync(ct);
        if (repositoryId is not null && repositories.Count == 0) throw WorkspaceException.NotFound("repository");
        foreach (var repository in repositories) repository.EnvironmentRef = @ref;
        Changed(environment);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Fetches and runs the latest of what it is set to, its processes started anew.</summary>
    public async Task Refresh(Guid projectId, CancellationToken ct)
    {
        Changed(await Load(projectId, ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Adds a process, or changes the one with this id, or else with this name.</summary>
    public async Task<EnvironmentProcess> SetProcess(Guid projectId, Guid? id, string? name, string? command, string? directory, CancellationToken ct)
    {
        var environment = await Load(projectId, ct);
        var validName = ValidProcessName(name);
        var process = id is { } i
            ? environment.Processes.SingleOrDefault(p => p.Id == i) ?? throw WorkspaceException.NotFound("process")
            : environment.Processes.SingleOrDefault(p => string.Equals(p.Name, validName, StringComparison.OrdinalIgnoreCase));
        if (environment.Processes.Any(p => p != process && string.Equals(p.Name, validName, StringComparison.OrdinalIgnoreCase)))
            throw WorkspaceException.Conflict("name_in_use");
        var validCommand = ValidCommand(command);
        var validDirectory = ValidDirectory(directory);
        if (process is null)
        {
            if (environment.Processes.Count >= MaxProcesses) throw WorkspaceException.Invalid("too_many_processes");
            process = new EnvironmentProcess
            {
                Id = Guid.CreateVersion7(),
                ProjectId = projectId,
                Name = validName,
                Command = validCommand,
                Directory = validDirectory,
                CreatedAt = Now,
            };
            // Added as new: a key set beforehand would otherwise read as an update.
            db.EnvironmentProcesses.Add(process);
            environment.Processes.Add(process);
        }
        else if (process.Name == validName && process.Command == validCommand && process.Directory == validDirectory)
            return process;
        else
        {
            process.Name = validName;
            process.Command = validCommand;
            process.Directory = validDirectory;
        }
        Changed(environment);
        await db.SaveChangesAsync(ct);
        return process;
    }

    /// <summary>Takes a process out, by id or else by name; false if there is none.</summary>
    public async Task<bool> RemoveProcess(Guid projectId, Guid? id, string? name, CancellationToken ct)
    {
        var environment = await db.ProjectEnvironments.Include(e => e.Processes).SingleOrDefaultAsync(e => e.ProjectId == projectId, ct);
        var process = environment?.Processes.FirstOrDefault(p => id is { } i
            ? p.Id == i
            : string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (environment is null || process is null) return false;
        environment.Processes.Remove(process);
        db.EnvironmentProcesses.Remove(process);
        Changed(environment);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The environments of these projects, as stored and as their workers report them; one for every project.</summary>
    public async Task<List<EnvironmentDto>> Dtos(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        var environments = await db.ProjectEnvironments.AsNoTracking().Include(e => e.Processes)
            .Where(e => projectIds.Contains(e.ProjectId)).ToDictionaryAsync(e => e.ProjectId, ct);
        var repositories = (await db.Repositories.AsNoTracking().Where(r => projectIds.Contains(r.ProjectId)).ToListAsync(ct))
            .ToLookup(r => r.ProjectId);
        return projectIds.Select(id => ToDto(id, environments.GetValueOrDefault(id), repositories[id])).ToList();
    }

    public async Task<EnvironmentDto> Dto(Guid projectId, CancellationToken ct) => (await Dtos([projectId], ct))[0];

    /// <summary>Where the environment runs on the worker, as its daemon last reported it; null if it did not say.</summary>
    public string? Folder(Guid workerId, Guid projectId) => runtime.Of(workerId, projectId)?.Folder;

    private EnvironmentDto ToDto(Guid projectId, ProjectEnvironment? environment, IEnumerable<Repository> repositories)
    {
        var report = environment?.WorkerId is { } w ? runtime.Of(w, projectId) : null;
        var status = environment?.WorkerId is null ? EnvironmentStatus.None
            : report is null ? EnvironmentStatus.Waiting
            : report.Generation < environment.Generation ? EnvironmentStatus.Applying
            : report.State switch
            {
                EnvironmentState.Running => EnvironmentStatus.Running,
                EnvironmentState.Failed => EnvironmentStatus.Failed,
                _ => EnvironmentStatus.Applying,
            };
        var error = status == EnvironmentStatus.Failed ? report?.Error ?? environment?.LastError : environment?.LastError;
        var commits = (report?.Repositories ?? []).ToDictionary(r => r.Id, r => r.Commit);
        return new EnvironmentDto(
            projectId,
            environment?.WorkerId,
            environment?.Generation ?? 0,
            status,
            error,
            repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Select(r => new EnvironmentRepositoryDto(r.Id, r.Name, r.EnvironmentRef, commits.GetValueOrDefault(r.Id)))
                .ToList(),
            (environment?.Processes ?? []).OrderBy(p => p.CreatedAt)
                .Select(p => new EnvironmentProcessDto(p.Id, p.Name, p.Command, p.Directory))
                .ToList());
    }

    /* ------------------------------ the daemon ------------------------------ */

    /// <summary>The worker is gone: so is what it reported.</summary>
    public void Forget(Guid workerId) => runtime.Forget(workerId);

    /// <summary>
    /// The environments the worker is to run: those set to it, of projects its
    /// owner is in or it is shared in.
    /// </summary>
    public async Task<List<EnvironmentSpecDto>> SpecsFor(Guid workerId, Guid ownerUserId, CancellationToken ct)
    {
        var environments = await db.ProjectEnvironments.AsNoTracking().Include(e => e.Processes)
            .Where(e => e.WorkerId == workerId && db.Projects.Any(p => p.Id == e.ProjectId
                && (p.OwnerUserId == ownerUserId || p.Members.Any(m => m.UserId == ownerUserId)
                    || db.ProjectWorkers.Any(pw => pw.ProjectId == p.Id && pw.WorkerId == workerId))))
            .ToListAsync(ct);
        if (environments.Count == 0) return [];
        var ids = environments.Select(e => e.ProjectId).ToList();
        var projects = await db.Projects.AsNoTracking().Include(p => p.Repositories)
            .Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        return environments.Select(e => new EnvironmentSpecDto(
                e.ProjectId,
                projects[e.ProjectId].Name,
                e.Generation,
                projects[e.ProjectId].Repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new EnvironmentRepositorySpecDto(r.Id, r.Name, r.Url, r.EnvironmentRef)).ToList(),
                e.Processes.OrderBy(p => p.CreatedAt)
                    .Select(p => new EnvironmentProcessSpecDto(p.Name, p.Command, p.Directory)).ToList()))
            .ToList();
    }

    /// <summary>
    /// What the worker reports of its environments. A change that failed leaves
    /// its error, and the refs it went back to: the environment is set to what
    /// runs, without a new generation, so the worker does not try it again.
    /// One that runs clears the error.
    /// </summary>
    public async Task Reported(Guid workerId, IReadOnlyList<EnvironmentReportInput>? reports, CancellationToken ct)
    {
        runtime.Reported(workerId, reports);
        var done = (reports ?? []).Where(r => r.State is EnvironmentState.Running or EnvironmentState.Failed).ToList();
        if (done.Count == 0) return;
        var ids = done.Select(r => r.ProjectId).ToList();
        var environments = await db.ProjectEnvironments.Where(e => e.WorkerId == workerId && ids.Contains(e.ProjectId)).ToListAsync(ct);
        var changed = false;
        foreach (var environment in environments)
        {
            var report = done.First(r => r.ProjectId == environment.ProjectId);
            if (report.Generation != environment.Generation) continue;
            if (report.State == EnvironmentState.Running)
            {
                if (environment.LastError is null) continue;
                environment.LastError = null;
                changed = true;
                continue;
            }
            var error = string.IsNullOrWhiteSpace(report.Error) ? "The change failed." : report.Error.Trim();
            error = error.Length > ProjectEnvironment.ErrorMaxLength ? error[..ProjectEnvironment.ErrorMaxLength] : error;
            if (environment.LastError != error)
            {
                environment.LastError = error;
                changed = true;
            }
            var back = (report.Repositories ?? []).ToDictionary(r => r.Id, r => string.IsNullOrWhiteSpace(r.Ref) ? null : r.Ref.Trim());
            var repositories = await db.Repositories.Where(r => r.ProjectId == environment.ProjectId).ToListAsync(ct);
            foreach (var repository in repositories)
                if (back.TryGetValue(repository.Id, out var @ref) && repository.EnvironmentRef != @ref)
                {
                    repository.EnvironmentRef = @ref;
                    changed = true;
                }
        }
        if (changed) await db.SaveChangesAsync(ct);
    }

    /* ------------------------------ validation ------------------------------ */

    /// <summary>A branch, tag or commit; null or empty for the default branch. Never one git could read as an option.</summary>
    public static string? ValidRef(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0) return null;
        if (value.Length > Checkout.BranchMaxLength || value.StartsWith('-') || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw WorkspaceException.Invalid("ref_invalid");
        return value;
    }

    public static string ValidProcessName(string? raw)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0) throw WorkspaceException.Invalid("name_required");
        if (name.Length > EnvironmentProcess.NameMaxLength) throw WorkspaceException.Invalid("name_too_long");
        return name;
    }

    public static string ValidCommand(string? raw)
    {
        var command = raw?.Trim() ?? "";
        if (command.Length == 0) throw WorkspaceException.Invalid("command_required");
        if (command.Length > EnvironmentProcess.CommandMaxLength) throw WorkspaceException.Invalid("command_too_long");
        return command;
    }

    /// <summary>A folder inside the environment's folder, with forward slashes: "." for the folder itself.</summary>
    public static string ValidDirectory(string? raw)
    {
        var directory = (raw ?? "").Trim().Replace('\\', '/').Trim('/');
        if (directory.Length == 0 || directory == ".") return ".";
        var parts = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (directory.Length > EnvironmentProcess.DirectoryMaxLength || directory.Contains(':')
            || parts.Any(p => p == ".." || p.Any(char.IsControl)))
            throw WorkspaceException.Invalid("directory_invalid");
        return string.Join('/', parts.Where(p => p != "."));
    }
}

/// <summary>
/// Projects' development environments. Anyone in a project sees and changes
/// its environment, as with its sessions; it runs on a worker of the user's
/// own or one shared with them in the project.
/// </summary>
public sealed partial class WorkspaceService
{
    public async Task<List<EnvironmentDto>> ListEnvironments(Acting acting, CancellationToken ct) =>
        await environments.Dtos(await Projects(acting).Select(p => p.Id).ToListAsync(ct), ct);

    public async Task<EnvironmentDto> GetEnvironment(Acting acting, Guid projectId, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>Sets the worker the environment runs on; null stops it. Its processes move along, and start there.</summary>
    public async Task<EnvironmentDto> SetEnvironmentWorker(Acting acting, Guid projectId, Guid? workerId, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        if (workerId is { } w) await CheckEnvironmentWorker(acting, projectId, w, ct);
        await environments.SetWorker(projectId, workerId, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>
    /// Has the environment run another ref: <paramref name="ref"/>, or the
    /// branch of session <paramref name="sessionId"/>; neither: the default
    /// branch. Of one repository, or all. Without a worker yet, it runs on the
    /// session's worker when there is one.
    /// </summary>
    public async Task<EnvironmentDto> RunInEnvironment(Acting acting, Guid projectId, string? @ref, Guid? repositoryId, Guid? sessionId, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        var target = EnvironmentStore.ValidRef(@ref);
        Guid? sessionWorker = null;
        if (sessionId is { } s)
        {
            var session = await Sessions(acting).SingleOrDefaultAsync(x => x.Id == s && x.ProjectId == projectId, ct)
                ?? throw WorkspaceException.NotFound("session");
            target = await db.Checkouts.Where(c => c.Id == session.CheckoutId).Select(c => c.Branch).SingleOrDefaultAsync(ct)
                ?? throw WorkspaceException.Conflict("session_has_no_branch");
            sessionWorker = session.WorkerId;
        }
        var environment = await environments.Load(projectId, ct);
        if (environment.WorkerId is null)
        {
            if (sessionWorker is not { } w) throw WorkspaceException.Conflict("environment_has_no_worker");
            await CheckEnvironmentWorker(acting, projectId, w, ct);
            environment.WorkerId = w;
        }
        await environments.SetRef(projectId, target, repositoryId, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>Runs the latest of what the environment is set to: fetched anew, its processes started again.</summary>
    public async Task<EnvironmentDto> RefreshEnvironment(Acting acting, Guid projectId, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        await environments.Refresh(projectId, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>Adds a process to the environment, or changes one (by id, or else by name).</summary>
    public async Task<EnvironmentDto> SetEnvironmentProcess(Acting acting, Guid projectId, Guid? processId, string? name, string? command, string? directory,
        CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        await environments.SetProcess(projectId, processId, name, command, directory, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>Gives a process of the environment (by id or by name) a new name; its command and folder stay.</summary>
    public async Task<EnvironmentDto> RenameEnvironmentProcess(Acting acting, Guid projectId, string idOrName, string? name, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        var key = idOrName.Trim();
        var processes = (await environments.Load(projectId, ct)).Processes;
        var process = processes.FirstOrDefault(p => Guid.TryParse(key, out var id) && p.Id == id)
            ?? processes.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
            ?? throw WorkspaceException.NotFound("process");
        await environments.SetProcess(projectId, process.Id, name, process.Command, process.Directory, ct);
        return await environments.Dto(projectId, ct);
    }

    /// <summary>Takes a process out of the environment, by id or by name: the worker stops it.</summary>
    public async Task<EnvironmentDto> RemoveEnvironmentProcess(Acting acting, Guid projectId, string idOrName, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        var removed = Guid.TryParse(idOrName, out var id) && await environments.RemoveProcess(projectId, id, null, ct)
            || await environments.RemoveProcess(projectId, null, idOrName, ct);
        if (!removed) throw WorkspaceException.NotFound("process");
        return await environments.Dto(projectId, ct);
    }

    private async Task CheckProject(Acting acting, Guid projectId, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct)) throw WorkspaceException.NotFound("project");
    }

    /// <summary>A worker the user may use in the project (<see cref="RunnerAccess"/>).</summary>
    private async Task CheckEnvironmentWorker(Acting acting, Guid projectId, Guid workerId, CancellationToken ct)
    {
        if (!await RunnerAccess.UsableBy(db, projectId, acting.UserId).AnyAsync(x => x.Id == workerId, ct))
            throw WorkspaceException.NotFound("worker");
    }
}
