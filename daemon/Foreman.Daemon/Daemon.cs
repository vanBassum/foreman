using System.Collections.Concurrent;
using System.Diagnostics;

namespace Foreman.Daemon;

/// <summary>
/// The daemon's life: pair with an account when it has no token yet, then ask
/// Foreman for work every few seconds and run each session it gets beside the
/// others, up to its capacity.
/// </summary>
public sealed class Daemon(
    DaemonOptions options,
    ForemanClient client,
    CredentialStore credentials,
    SessionRunner runner,
    AppTunnel tunnel,
    DevProcesses processes,
    EnvironmentRunner environments,
    SessionIntegrator integrations,
    Updater updater,
    UsageMonitor usage,
    ILogger<Daemon> logger) : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    // Per running session: cancelled when someone stops it in Foreman.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _stops = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(options.WorkDirectory);
        VsCodeWorkspace.WriteAll(options, logger);
        while (!stoppingToken.IsCancellationRequested)
        {
            client.Token = (credentials.Load() ?? await Pair(stoppingToken)).Token;
            using var paired = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var apps = options.ForwardApps ? tunnel.Run(paired.Token) : Task.CompletedTask;
            try
            {
                await Work(stoppingToken);
            }
            catch (UnpairedException)
            {
                logger.LogWarning("Foreman no longer accepts this worker (removed, or its owner blocked). Pairing again.");
                credentials.Delete();
                client.Token = null;
            }
            finally
            {
                await paired.CancelAsync();
                await apps;
            }
        }
    }

    private async Task Work(CancellationToken ct)
    {
        var backoff = options.PollInterval;
        string? name = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var (id, task) in _running)
                    if (task.IsCompleted)
                    {
                        _running.TryRemove(id, out _);
                        if (_stops.TryRemove(id, out var done)) done.Dispose();
                    }

                var poll = await client.Poll(options.Capacity, _running.Keys.ToList(), processes.Report(), usage.Latest, ct, environments.Report());
                usage.Tick(ct);
                foreach (var id in poll.Stops ?? [])
                    if (_stops.TryGetValue(id, out var stop) && !stop.IsCancellationRequested)
                    {
                        logger.LogInformation("Session {Session}: stopped in Foreman", id);
                        await stop.CancelAsync();
                    }
                foreach (var command in poll.Commands ?? [])
                {
                    logger.LogInformation("Process {Process}: {Action}, as asked in Foreman", command.ProcessId, command.Action);
                    processes.Apply(command);
                }
                environments.Sync(poll.Environments, ct);
                integrations.Sync(poll.Integrations, ct);
                if (name != poll.WorkerName)
                {
                    logger.LogInformation("Working as {Worker} for {Api}, in {WorkDirectory} (version {Version})",
                        poll.WorkerName, options.ApiUrl, options.WorkDirectory, Updater.CurrentVersion);
                    name = poll.WorkerName;
                }
                foreach (var job in poll.Jobs)
                {
                    logger.LogInformation("Session {Session} of {Project}: {Count} new message(s)", job.SessionId, job.ProjectName, job.Messages.Count);
                    var stopped = new CancellationTokenSource();
                    _stops[job.SessionId] = stopped;
                    _running[job.SessionId] = Task.Run(() => runner.Run(job, ct, stopped.Token), CancellationToken.None);
                }
                backoff = options.PollInterval;

                // Idle: no turn runs, no session's own process runs, no environment is switching and nothing is being
                // integrated, so an update interrupts nothing. The environments' processes start again after it, as they were.
                var idle = _running.Values.All(t => t.IsCompleted)
                    && processes.List().All(p => p.SessionId is null || p.Status != DevProcessStatus.Running)
                    && !environments.Busy
                    && !integrations.Busy;
                await updater.Tick(idle, ct);
                if (updater.Restarting) break;
            }
            catch (UnpairedException)
            {
                throw;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Foreman away, the network down: try again, less often.
                logger.LogWarning("Cannot reach Foreman: {Error}", e.Message);
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }

            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        // Stopping: the sessions end with the processes they started.
        await Task.WhenAll(_running.Values.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
    }

    /// <summary>
    /// Pairing as in the OAuth device flow: show the link and the code, open the
    /// browser when this machine has one, and wait until the user allowed it.
    /// </summary>
    private async Task<StoredCredentials> Pair(CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(options.Name) ? Environment.MachineName : options.Name;
        while (true)
        {
            var start = await client.StartPairing(name, ct);
            var expires = DateTime.UtcNow.AddSeconds(start.ExpiresIn);
            // On the console as well as in the log: this is the one thing the user must do.
            Console.WriteLine();
            Console.WriteLine("  Pair this worker with your Foreman account:");
            Console.WriteLine($"    open   {start.VerificationUriComplete}");
            Console.WriteLine($"    code   {start.UserCode}");
            Console.WriteLine();
            if (options.OpenBrowser) OpenBrowser(start.VerificationUriComplete);

            while (DateTime.UtcNow < expires)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(start.Interval, 1)), ct);
                PairingToken? token;
                try
                {
                    token = await client.PollPairing(start.DeviceCode, ct);
                }
                catch (InvalidOperationException e)
                {
                    logger.LogWarning("{Error}", e.Message);
                    break;
                }
                catch (HttpRequestException e)
                {
                    logger.LogWarning("Cannot reach Foreman: {Error}", e.Message);
                    continue;
                }
                if (token is null) continue;

                var stored = new StoredCredentials(options.ApiUrl, token.WorkerId, token.Token);
                credentials.Save(stored);
                logger.LogInformation("Paired as {Worker}.", token.WorkerName);
                return stored;
            }
            logger.LogInformation("The pairing was not allowed in time. A new code follows.");
        }
    }

    private void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", [url]);
            else if (Environment.GetEnvironmentVariable("DISPLAY") is not null || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not null)
                Process.Start("xdg-open", [url]);
        }
        catch (Exception e)
        {
            // No browser here (a headless worker): the link on the console is enough.
            logger.LogDebug("No browser: {Error}", e.Message);
        }
    }
}
