using Microsoft.Extensions.Options;
using Foreman.Daemon;

/* -------------------------------------------------------------------------- */
/*  foreman-worker: a headless development worker. It pairs with a Foreman     */
/*  account once, then takes that account's sessions up and runs Claude Code   */
/*  for them in its work directory. See daemon/README.md.                      */
/* -------------------------------------------------------------------------- */

// A previous update leaves the old version beside this one.
Updater.CleanUp();

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(o => o.ServiceName = "Foreman daemon");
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
    .PostConfigure(o =>
    {
        if (string.IsNullOrWhiteSpace(o.WorkDirectory))
            o.WorkDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "foreman-work");
        o.WorkDirectory = Path.GetFullPath(Environment.ExpandEnvironmentVariables(o.WorkDirectory));
        o.ApiUrl = o.ApiUrl.Trim().TrimEnd('/');
    })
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
builder.Services.AddSingleton<SessionRunner>();
builder.Services.AddSingleton<AppTunnel>();
builder.Services.AddSingleton<DevProcesses>();
builder.Services.AddSingleton<Updater>();
// Started before the daemon takes work: every turn of Claude Code gets its tools.
builder.Services.AddSingleton<AgentToolServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentToolServer>());
builder.Services.AddHostedService<Daemon>();

builder.Build().Run();

// Stopped for an update: the new version takes over.
Updater.RestartIfUpdated();
