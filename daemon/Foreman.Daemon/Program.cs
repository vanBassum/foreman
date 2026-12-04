using Microsoft.Extensions.Options;
using Foreman.Daemon;

/* -------------------------------------------------------------------------- */
/*  foreman-daemon: a headless development worker. It pairs with a Foreman     */
/*  account once, then takes that account's sessions up and runs Claude Code   */
/*  for them in its work directory. See daemon/README.md.                      */
/* -------------------------------------------------------------------------- */

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(o => o.ServiceName = "Foreman daemon");
builder.Services.AddSystemd();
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
    DefaultRequestHeaders = { { "User-Agent", "foreman-daemon/1.0" } },
}));
builder.Services.AddSingleton<CredentialStore>();
builder.Services.AddSingleton<SessionFolders>();
builder.Services.AddSingleton<SessionRunner>();
builder.Services.AddSingleton<AppTunnel>();
builder.Services.AddSingleton<DevProcesses>();
// Started before the daemon takes work: every turn of Claude Code gets its tools.
builder.Services.AddSingleton<AgentToolServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentToolServer>());
builder.Services.AddHostedService<Daemon>();

builder.Build().Run();
