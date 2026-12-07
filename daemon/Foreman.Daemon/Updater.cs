using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Foreman.Daemon;

/// <summary>
/// Keeps the worker at the version Foreman serves. It asks now and then; when
/// Foreman has another version and the worker is idle, it downloads the build
/// for this platform, checks its SHA-256, puts it in place of the running file
/// and starts it with the same arguments, after this one has stopped
/// (<see cref="RestartIfUpdated"/>).
/// </summary>
public sealed class Updater(DaemonOptions options, ForemanClient client, IHostApplicationLifetime lifetime, ILogger<Updater> logger)
{
    /// <summary>How often the worker asks Foreman for its version.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);

    /// <summary>Set once the new file is in place: start it when this process ends.</summary>
    private static string? _replacedWith;

    /// <summary>The new version is in place: take no more work.</summary>
    public bool Restarting => _replacedWith is not null;

    private WorkerReleaseFile? _pending;
    private string? _pendingVersion;
    private DateTime _nextCheck = DateTime.MinValue;

    /// <summary>The release this build belongs to (sha-&lt;12 hex&gt;), or "dev" for a local build.</summary>
    public static string CurrentVersion { get; } =
        typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";

    /// <summary>A published single file (a download), not `dotnet run` or a build folder.</summary>
    // Location is empty inside a single file: exactly what is asked here.
#pragma warning disable IL3000
    public static bool IsSingleFile => string.IsNullOrEmpty(typeof(Updater).Assembly.Location);
#pragma warning restore IL3000

    /// <summary>The platform name of the builds: win-x64, linux-arm64, osx-arm64, ...</summary>
    public static string? CurrentRid()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : null;
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        return os is null || arch is null ? null : $"{os}-{arch}";
    }

    /// <summary>
    /// The build to update to, or null and why not. Pure, so it can be tested:
    /// the caller passes what it knows about this process.
    /// </summary>
    internal static (WorkerReleaseFile? File, string? Reason) Decide(
        bool enabled, string current, bool singleFile, string? rid, WorkerRelease release)
    {
        if (!enabled) return (null, "auto-update is off (Foreman:AutoUpdate)");
        if (current == "dev" || !singleFile) return (null, "this is a local build, not a download");
        if (string.IsNullOrEmpty(release.Version)) return (null, "Foreman serves no worker builds");
        if (release.Version == current) return (null, null);
        var file = release.Files.FirstOrDefault(f => f.Rid == rid);
        return file is null ? (null, $"Foreman has no build for {rid ?? "this platform"}") : (file, null);
    }

    /// <summary>
    /// Called from the poll loop. Asks Foreman every <see cref="CheckInterval"/>;
    /// installs a new version only while <paramref name="idle"/>, and then stops
    /// the daemon so <see cref="RestartIfUpdated"/> can start the new one.
    /// Never throws: a failed update leaves the running version as it is.
    /// </summary>
    public async Task Tick(bool idle, CancellationToken ct)
    {
        if (_replacedWith is not null) return;
        try
        {
            if (DateTime.UtcNow >= _nextCheck)
            {
                _nextCheck = DateTime.UtcNow + CheckInterval;
                var release = await client.GetRelease(ct);
                var (file, reason) = Decide(options.AutoUpdate, CurrentVersion, IsSingleFile, CurrentRid(), release);
                if (file is not null && _pendingVersion != release.Version)
                    logger.LogInformation("Foreman has worker {Version} (this is {Current}); it is installed once no session runs and no process is running.",
                        release.Version, CurrentVersion);
                else if (reason is not null && _pendingVersion is null && release.Version != CurrentVersion)
                    logger.LogDebug("Not updating: {Reason}", reason);
                (_pending, _pendingVersion) = (file, file is null ? null : release.Version);
            }
            if (_pending is null || !idle) return;
            await Install(_pending, _pendingVersion!, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Update failed, this version keeps running: {Error}", e.Message);
            _pending = null;
            _pendingVersion = null;
        }
    }

    private async Task Install(WorkerReleaseFile file, string version, CancellationToken ct)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The worker's own file is unknown.");
        var next = exe + ".new";
        var old = exe + ".old";

        // Other workers on this machine may run from the same file (instances): one at a time swaps it.
        using var updating = TryLockUpdate(exe)
            ?? throw new InvalidOperationException("another worker started from this file is updating it");
        if (await HasHash(exe, file.Sha256, ct))
        {
            // Such a worker put this version in place already; this one still runs the old one (from .old).
            _replacedWith = exe;
            logger.LogInformation("Worker {Version} is in place already; restarting.", version);
            lifetime.StopApplication();
            return;
        }

        logger.LogInformation("Downloading worker {Version} for {Rid}...", version, file.Rid);
        await using (var stream = File.Create(next))
            await client.Download(file.Url, stream, ct);

        if (!await HasHash(next, file.Sha256, ct))
        {
            File.Delete(next);
            throw new InvalidOperationException($"the download's SHA-256 is not the {file.Sha256} Foreman said");
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(next, File.GetUnixFileMode(exe));

        // A running file can be renamed (on Windows too), not overwritten.
        File.Delete(old);
        File.Move(exe, old);
        try
        {
            File.Move(next, exe);
        }
        catch
        {
            File.Move(old, exe);
            throw;
        }

        _replacedWith = exe;
        logger.LogInformation("Worker {Version} is in place; restarting.", version);
        lifetime.StopApplication();
    }

    internal static async Task<bool> HasHash(string path, string sha256, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        return hash.Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The right to swap the worker's file, held while the stream is open, or
    /// null while another process holds it. The lock file stays: deleting it on
    /// close would let a waiting process lock a file that is no longer there.
    /// </summary>
    internal static FileStream? TryLockUpdate(string exe)
    {
        try
        {
            return new FileStream(exe + ".updating", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// After the host stopped: start the new version with the same arguments, in
    /// the same console. Under a service manager (Windows service, systemd) the
    /// manager starts it: the process ends with exit code 1 so it does.
    /// </summary>
    public static void RestartIfUpdated()
    {
        if (_replacedWith is null) return;
        if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()
            || Microsoft.Extensions.Hosting.Systemd.SystemdHelpers.IsSystemdService())
        {
            Environment.ExitCode = 1;
            return;
        }
        var start = new ProcessStartInfo(_replacedWith) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        foreach (var arg in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(arg);
        Process.Start(start);
    }

    /// <summary>At start: remove the file a previous update left (the old version), once it has exited.</summary>
    public static void CleanUp()
    {
        if (Environment.ProcessPath is not { } exe || !File.Exists(exe + ".old")) return;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                try
                {
                    File.Delete(exe + ".old");
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // The old version may still be exiting.
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
        });
    }
}
