using System.Collections.Concurrent;

namespace Foreman.Daemon;

/// <summary>
/// Runs the projects' environments Foreman sets to this worker: per project a
/// folder ("&lt;work&gt;/&lt;project&gt;/main") with every repository on the ref it
/// should run, and its processes running there. Foreman sends what each should
/// be at every poll, with a generation that goes up with every change; a new
/// generation is carried out here, without an agent:
///
/// 1. fetch, and check every repository out on its ref, detached;
/// 2. start the processes that are new or changed, all of them when a commit
///    changed, and remove those no longer in it;
/// 3. watch them for a while: one that ends with an error fails the change.
///
/// A change that fails goes back to the commits that ran before, and the
/// processes start again there; the report says why, and Foreman sets the
/// environment to what runs. After a restart of the daemon the environments
/// start again as they were.
/// </summary>
public sealed class EnvironmentRunner(SessionFolders folders, DevProcesses processes, ILogger<EnvironmentRunner> logger)
{
    /// <summary>How long new processes are watched before a change counts as done.</summary>
    public TimeSpan HealthWindow { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Output lines of a failing process quoted in the error.</summary>
    private const int ErrorLines = 15;

    private sealed class Slot(Guid projectId)
    {
        public Guid ProjectId { get; } = projectId;
        public readonly Lock Lock = new();

        /// <summary>What Foreman wants it to be.</summary>
        public EnvironmentSpec Wanted = null!;

        /// <summary>What was carried out last, successfully or not; null before the first.</summary>
        public EnvironmentSpec? Applied;

        /// <summary>The processes of the last change that ran, to go back to.</summary>
        public IReadOnlyList<EnvironmentProcessSpec>? GoodProcesses;

        public EnvironmentReport Report = null!;
        public Task Work = Task.CompletedTask;
        public readonly CancellationTokenSource Gone = new();
    }

    private readonly ConcurrentDictionary<Guid, Slot> _environments = new();

    /// <summary>
    /// Takes what Foreman wants the worker's environments to be: carries out a
    /// new generation of each, and stops those it is no longer to run. Null
    /// (a Foreman without environments): nothing changes.
    /// </summary>
    public void Sync(IReadOnlyList<EnvironmentSpec>? specs, CancellationToken ct)
    {
        if (specs is null) return;
        foreach (var spec in specs)
        {
            var environment = _environments.GetOrAdd(spec.ProjectId, id => new Slot(id)
            {
                Report = new EnvironmentReport(id, 0, EnvironmentState.Applying, null, []),
            });
            lock (environment.Lock)
            {
                environment.Wanted = spec;
                if (!environment.Work.IsCompleted || environment.Applied?.Generation == spec.Generation) continue;
                var token = CancellationTokenSource.CreateLinkedTokenSource(ct, environment.Gone.Token).Token;
                environment.Work = Task.Run(() => Carry(environment, token), CancellationToken.None);
            }
        }

        var wanted = specs.Select(s => s.ProjectId).ToHashSet();
        foreach (var (id, environment) in _environments)
        {
            if (wanted.Contains(id)) continue;
            _environments.TryRemove(id, out _);
            environment.Gone.Cancel();
            _ = environment.Work.ContinueWith(_ =>
            {
                foreach (var process in processes.OfEnvironment(id)) processes.Remove(process);
                logger.LogInformation("Environment of project {Project}: no longer runs here", id);
            }, TaskScheduler.Default);
        }
    }

    /// <summary>How far each environment is, for Foreman.</summary>
    public IReadOnlyList<EnvironmentReport> Report() =>
        _environments.Values.Select(e => { lock (e.Lock) return e.Report; }).ToList();

    /// <summary>What Foreman wants the project's environment to be, as last sent; null if it does not run here.</summary>
    public EnvironmentSpec? Spec(Guid projectId)
    {
        if (!_environments.TryGetValue(projectId, out var environment)) return null;
        lock (environment.Lock) return environment.Wanted;
    }

    public EnvironmentReport? Of(Guid projectId)
    {
        if (!_environments.TryGetValue(projectId, out var environment)) return null;
        lock (environment.Lock) return environment.Report;
    }

    /// <summary>Whether a change is being carried out now: the daemon does not update itself meanwhile.</summary>
    public bool Busy => _environments.Values.Any(e => !e.Work.IsCompleted);

    /// <summary>
    /// Waits until the environment has carried out <paramref name="generation"/>
    /// (or a later one), or the time is up; returns its report then.
    /// </summary>
    public async Task<EnvironmentReport?> WaitFor(Guid projectId, int generation, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var report = Of(projectId);
            if (report is not null && report.Generation >= generation && report.State != EnvironmentState.Applying) return report;
            if (DateTimeOffset.UtcNow >= until) return report;
            await Task.Delay(250, ct);
        }
    }

    /// <summary>Carries out the generation Foreman wants, and again while a newer one came in meanwhile.</summary>
    private async Task Carry(Slot environment, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            EnvironmentSpec spec;
            lock (environment.Lock)
            {
                spec = environment.Wanted;
                if (environment.Applied?.Generation == spec.Generation) return;
            }
            try
            {
                await Apply(environment, spec, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Nothing to go back to could be brought back either: say so, and wait for the next change.
                logger.LogError(e, "Environment of project {Project}: generation {Generation}", spec.ProjectId, spec.Generation);
                lock (environment.Lock)
                {
                    environment.Applied = spec;
                    environment.Report = environment.Report with { Generation = spec.Generation, State = EnvironmentState.Failed, Error = e.Message };
                }
            }
        }
    }

    private async Task Apply(Slot environment, EnvironmentSpec spec, CancellationToken ct)
    {
        var folder = folders.EnvironmentFolder(spec.ProjectName);
        EnvironmentReport before;
        lock (environment.Lock)
        {
            before = environment.Report;
            environment.Report = before with { Generation = spec.Generation, State = EnvironmentState.Applying, Error = null, Folder = folder };
        }
        logger.LogInformation("Environment of {Project}: switching to generation {Generation}", spec.ProjectName, spec.Generation);
        Directory.CreateDirectory(folder);

        // What runs now, to go back to: the commit of each repository, and the ref it came from.
        var previous = new Dictionary<Guid, EnvironmentRepositoryReport>();
        foreach (var repository in spec.Repositories)
        {
            var commit = await SessionFolders.CurrentCommit(Path.Combine(folder, repository.Name), ct);
            var known = before.Repositories.FirstOrDefault(r => r.Id == repository.Id);
            previous[repository.Id] = new EnvironmentRepositoryReport(repository.Id, commit,
                known is not null && known.Commit == commit ? known.Ref : commit);
        }

        string? error = null;
        var now = new List<EnvironmentRepositoryReport>();
        try
        {
            foreach (var repository in spec.Repositories)
                now.Add(new EnvironmentRepositoryReport(repository.Id, await folders.CheckoutEnvironment(folder, AsRepository(repository), repository.Ref, ct), repository.Ref));
            var moved = now.Any(r => previous[r.Id].Commit != r.Commit);
            var started = Start(spec.ProjectId, folder, spec.Processes, restartAll: moved);
            error = await Watch(started, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException)
        {
            error = e.Message;
        }
        VsCodeWorkspace.Write(folder, logger);

        if (error is null)
        {
            lock (environment.Lock)
            {
                environment.Applied = spec;
                environment.GoodProcesses = spec.Processes;
                environment.Report = new EnvironmentReport(spec.ProjectId, spec.Generation, EnvironmentState.Running, null, now, folder);
            }
            logger.LogInformation("Environment of {Project}: runs generation {Generation}", spec.ProjectName, spec.Generation);
            return;
        }

        // Back to what ran before.
        logger.LogWarning("Environment of {Project}: generation {Generation} failed, going back: {Error}", spec.ProjectName, spec.Generation, error);
        var back = new List<EnvironmentRepositoryReport>();
        foreach (var repository in spec.Repositories)
        {
            var was = previous[repository.Id];
            if (was.Commit is not null)
            {
                try
                {
                    await folders.CheckoutEnvironment(folder, AsRepository(repository), was.Commit, ct);
                }
                catch (InvalidOperationException e)
                {
                    error += $" Going back failed too: {e.Message}";
                }
            }
            back.Add(was);
        }
        try
        {
            Start(spec.ProjectId, folder, environment.GoodProcesses ?? spec.Processes, restartAll: true);
        }
        catch (ArgumentException e)
        {
            error += $" Starting the processes again failed: {e.Message}";
        }
        lock (environment.Lock)
        {
            environment.Applied = spec;
            environment.Report = new EnvironmentReport(spec.ProjectId, spec.Generation, EnvironmentState.Failed, error, back, folder);
        }
    }

    private static Repository AsRepository(EnvironmentRepository repository) => new(repository.Id, repository.Name, repository.Url);

    /// <summary>
    /// Brings the environment's processes to <paramref name="wanted"/>: removes
    /// the others, starts the new and changed ones (all of them with
    /// <paramref name="restartAll"/>, and any that does not run). Returns those started.
    /// </summary>
    private List<DevProcess> Start(Guid projectId, string folder, IReadOnlyList<EnvironmentProcessSpec> wanted, bool restartAll)
    {
        var names = wanted.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var process in processes.OfEnvironment(projectId))
            if (!names.Contains(process.Name) || process.Root != folder)
                processes.Remove(process);

        var started = new List<DevProcess>();
        foreach (var spec in wanted)
        {
            var existing = processes.Find(projectId, null, spec.Name);
            var directory = DevProcesses.Inside(folder, spec.Directory);
            if (existing is not null && !restartAll && existing.Status == DevProcessStatus.Running
                && existing.Command == spec.Command && existing.Directory == directory)
                continue;
            started.Add(processes.Start(projectId, null, folder, spec.Name, spec.Command, spec.Directory));
        }
        return started;
    }

    /// <summary>
    /// Watches the processes just started until each printed an address or the
    /// window is over: one that ends with an error fails the change, with its
    /// last lines as the reason. Null when all is well.
    /// </summary>
    private async Task<string?> Watch(IReadOnlyList<DevProcess> started, CancellationToken ct)
    {
        if (started.Count == 0) return null;
        var until = DateTimeOffset.UtcNow + HealthWindow;
        while (true)
        {
            if (started.FirstOrDefault(p => p.Status == DevProcessStatus.Failed) is { } failed)
            {
                var lines = failed.Output(ErrorLines);
                return $"The process {failed.Name} stopped with exit code {failed.ExitCode}." +
                       (lines.Count > 0 ? "\n" + string.Join('\n', lines) : "");
            }
            if (started.All(p => p.Ports.Count > 0 || p.Status == DevProcessStatus.Stopped) || DateTimeOffset.UtcNow >= until) return null;
            await Task.Delay(250, ct);
        }
    }
}
