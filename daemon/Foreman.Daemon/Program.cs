using Microsoft.Extensions.Options;
using Foreman.Daemon;

/* -------------------------------------------------------------------------- */
/*  foreman-worker: a headless development worker. It pairs with a Foreman     */
/*  account once, then takes that account's sessions up and runs Claude Code   */
/*  for them in its work directory. See daemon/README.md.                      */
/* -------------------------------------------------------------------------- */

// Personal checkouts on the person's own computer: no worker, no pairing, no work directory.
if (args is ["local", .. var localArgs]) return await LocalCommand.Run(localArgs);

// A previous update leaves the old version beside this one.
Updater.CleanUp();

var builder = Host.CreateApplicationBuilder(args);
var instance = builder.Configuration["Foreman:Instance"]?.Trim() is { Length: > 0 } name ? name : null;
var settingsPath = WorkerSettings.PathFor(instance);
if (instance is not null && !WorkerSettings.IsValidInstance(instance))
    return Stop("Foreman:Instance must be a short name of letters, digits, '-' and '_', e.g. \"work\".");
// Foreman's address and the work directory as remembered from an earlier
// start, or asked for: a downloaded worker also starts with a double-click.
WorkerSettings.Apply(builder.Configuration, settingsPath);
if (WorkerSettings.NormalizeUrl(builder.Configuration["Foreman:ApiUrl"]) is null)
    return Stop("Foreman:ApiUrl must be the address of Foreman, e.g. https://foreman.example.nl.");

builder.Services.AddWindowsService(o => o.ServiceName = instance is null ? "Foreman daemon" : $"Foreman daemon ({instance})");
builder.Services.AddSystemd();
// As in appsettings.json, which a downloaded worker (one file) does not have:
// without these, every poll would be logged by HttpClient.
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddOptions<DaemonOptions>()
    .Bind(builder.Configuration.GetSection(DaemonOptions.Section))
    .PostConfigure(o => o.Complete(Environment.GetEnvironmentVariable(Processes.ClaudeConfigDirectoryVariable)))
    .Validate(o => Uri.TryCreate(o.ApiUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http",
        "Foreman:ApiUrl must be the address of Foreman, e.g. https://foreman.example.nl.")
    .Validate(o => o.Capacity is >= 1 and <= 8, "Foreman:Capacity must be 1 to 8.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<DaemonOptions>>().Value);

// One client for the daemon's life; connections are renewed now and then, so a changed DNS entry is followed.
builder.Services.AddSingleton(sp => new ForemanClient(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
{
    BaseAddress = new Uri(sp.GetRequiredService<DaemonOptions>().ApiUrl),
    Timeout = TimeSpan.FromSeconds(30),
    DefaultRequestHeaders = { { "User-Agent", $"foreman-worker/{Updater.CurrentVersion}" } },
}));
builder.Services.AddSingleton<CredentialStore>();
builder.Services.AddSingleton<SessionFolders>();
builder.Services.AddSingleton<SessionAttachments>();
builder.Services.AddSingleton<FlashLoreAccess>();
// Claude Code's folder as the worker gives it to Claude Code: an instance has its own (CLAUDE_CONFIG_DIR is only set for Claude Code).
builder.Services.AddSingleton(sp => new SessionTranscripts(sp.GetRequiredService<ForemanClient>(),
    sp.GetRequiredService<ILogger<SessionTranscripts>>(), sp.GetRequiredService<DaemonOptions>().Claude.ConfigDirectory));
builder.Services.AddSingleton<SessionRunner>();
builder.Services.AddSingleton<AppTunnel>();
builder.Services.AddSingleton<DevProcesses>();
builder.Services.AddSingleton<EnvironmentRunner>();
builder.Services.AddSingleton<SessionIntegrator>();
builder.Services.AddSingleton<Updater>();
builder.Services.AddSingleton(sp => new UsageMonitor(sp.GetRequiredService<DaemonOptions>(), sp.GetRequiredService<ILogger<UsageMonitor>>()));
// Started before the daemon takes work: every turn of Claude Code gets its tools.
builder.Services.AddSingleton<AgentToolServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentToolServer>());
builder.Services.AddHostedService<Daemon>();

IHost host;
DaemonOptions options;
try
{
    host = builder.Build();
    options = host.Services.GetRequiredService<DaemonOptions>();
}
catch (OptionsValidationException e)
{
    return Stop([.. e.Failures]);
}

var workDirectoryLock = WorkDirectoryLock.TryAcquire(options.StateDirectory);
if (workDirectoryLock is null)
    return Stop($"Another worker already runs in {options.WorkDirectory}.",
        "Give each worker on this machine its own --Foreman:Instance=<name> (or its own --Foreman:WorkDirectory).");
if (options.Claude.ConfigDirectory is { } claudeFolder && !Directory.Exists(claudeFolder))
    host.Services.GetRequiredService<ILogger<Program>>().LogWarning(
        "Claude Code's folder {Folder} does not exist yet. Sign in to Claude Code there once: set {Variable}={Folder} and run `claude`.",
        claudeFolder, Processes.ClaudeConfigDirectoryVariable, claudeFolder);

host.Run();

// Before the new version starts: it takes the lock.
workDirectoryLock.Dispose();
// Stopped for an update: the new version takes over.
Updater.RestartIfUpdated();
// As RestartIfUpdated left it: 1 asks a service manager to start the new version.
return Environment.ExitCode;

/// <summary>A setting is missing or wrong: say which, without a stack trace.</summary>
int Stop(params string[] failures)
{
    Console.Error.WriteLine();
    foreach (var failure in failures) Console.Error.WriteLine($"  {failure}");
    Console.Error.WriteLine($"  Settings: --Foreman:ApiUrl=https://... on the command line, or {settingsPath}");
    if (WorkerSettings.CanAsk && OperatingSystem.IsWindows())
    {
        // Started with a double-click, the window would close before it is read.
        Console.Error.WriteLine("  Press Enter to close.");
        Console.ReadLine();
    }
    return 1;
}
