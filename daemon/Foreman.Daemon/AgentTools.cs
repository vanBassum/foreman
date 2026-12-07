using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Foreman.Daemon;

/// <summary>A turn of a session that may use the tools, by its token, with the session's own folder.</summary>
public sealed record AgentTurn(Guid SessionId, Guid ProjectId, string Folder);

/// <summary>
/// The tools the daemon gives Claude Code: an MCP server on 127.0.0.1 (a free
/// port), for managing the project's long-running processes, naming the
/// session and reporting its work done. Each turn gets a token of its own, in an MCP configuration file
/// Claude Code is started with; the token reaches only that project's processes.
/// </summary>
public sealed class AgentToolServer(DevProcesses processes, EnvironmentRunner environments, DaemonOptions options, ForemanClient client,
    ILogger<AgentToolServer> logger) : IHostedService
{
    public const string ServerName = "foreman";

    private readonly ConcurrentDictionary<string, AgentTurn> _turns = new();
    private WebApplication? _app;

    /// <summary>Where the MCP server listens, once started.</summary>
    public string? Url { get; private set; }

    public async Task StartAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(processes);
        builder.Services.AddSingleton(environments);
        builder.Services.AddSingleton(client);
        builder.Services.AddSingleton(this);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "Foreman", Version = "1.0" };
                o.ServerInstructions = AgentTools.Instructions;
            })
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<AgentTools>();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || !_turns.TryGetValue(header["Bearer ".Length..], out var turn))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            context.Items[typeof(AgentTurn)] = turn;
            await next(context);
        });
        app.MapMcp("/mcp");
        await app.StartAsync(ct);
        _app = app;

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Url = address.TrimEnd('/') + "/mcp";
        logger.LogDebug("Tools for Claude Code on {Url}", Url);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_app is not null) await _app.StopAsync(ct);
    }

    /// <summary>
    /// Lets one turn use the tools: writes the MCP configuration Claude Code is
    /// started with (--mcp-config) and returns its path. Dispose to end it.
    /// With <paramref name="flashLore"/>, the configuration also holds FlashLore, read only.
    /// </summary>
    public TurnTools Open(AgentTurn turn, FlashLoreGrant? flashLore = null)
    {
        if (Url is null) throw new InvalidOperationException("The tool server has not started.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _turns[token] = turn;
        var sessionId = turn.SessionId;

        var directory = Path.Combine(options.StateDirectory, "mcp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{sessionId:N}.json");
        var servers = new Dictionary<string, object>
        {
            [ServerName] = new { type = "http", url = Url, headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" } },
        };
        if (flashLore is not null)
            servers[FlashLoreAccess.ServerName] = new
            {
                type = "http",
                url = flashLore.Url,
                headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {flashLore.Token}" },
            };
        File.WriteAllText(path, JsonSerializer.Serialize(new { mcpServers = servers }));
        return new TurnTools(path, () =>
        {
            _turns.TryRemove(token, out _);
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Left behind; the next turn of the session overwrites it.
            }
        });
    }
}

public sealed class TurnTools(string configPath, Action close) : IDisposable
{
    public string ConfigPath { get; } = configPath;

    public void Dispose() => close();
}

/// <summary>
/// A process as the agent reads it. <see cref="Folder"/>: "environment" for one
/// of the project's environment, "session" for one in the session's own folder.
/// <see cref="Note"/>: what else there is to know, such as where it runs instead.
/// </summary>
public sealed record ProcessInfo(
    string Name,
    string Command,
    string Folder,
    string Directory,
    string Status,
    int? ExitCode,
    IReadOnlyList<string> Urls,
    IReadOnlyList<string>? Output = null,
    string? Note = null);

/// <summary>A repository of the environment: the commit it runs, and the ref that commit came from.</summary>
public sealed record EnvironmentRepositoryInfo(string Name, string? Ref, string? Commit);

/// <summary>
/// The project's environment after a change: <see cref="Status"/> is running,
/// failed (it went back to what ran before; <see cref="Error"/> says why),
/// applying (not done yet) or elsewhere (on another worker, see <see cref="Note"/>).
/// </summary>
public sealed record EnvironmentInfo(
    string Status,
    string? Error,
    IReadOnlyList<EnvironmentRepositoryInfo> Repositories,
    IReadOnlyList<ProcessInfo> Processes,
    string? Note = null);

[McpServerToolType]
public sealed class AgentTools(IHttpContextAccessor http, DevProcesses processes, EnvironmentRunner environments, ForemanClient client)
{
    public const string Instructions =
        "The project's development environment and long-running processes: dev servers, APIs, tools, watchers. " +
        "The environment is the project's own folder (../main) where its apps run for the person to open and test, apart from the sessions. " +
        "start_process adds a process to it: it keeps running after your turn and starts again after every switch, " +
        "and the person gets a link in Foreman to every localhost address it prints. " +
        "To let the person try your work, commit it and call run_in_environment: the environment switches to your branch and restarts its processes, " +
        "without an agent, and goes back to what ran before if they fail. " +
        "Start them with these tools instead of running them in the background yourself. " +
        "Pass folder \"session\" to start_process only for a quick test of your own branch apart from the environment. " +
        "When the work of the session is finished, report it with report_done; that does not complete the session, whoever directs it decides.";

    private const int StartWait = 15;

    /// <summary>How long run_in_environment and start_process wait for the environment's worker to carry a change out.</summary>
    private static readonly TimeSpan ChangeWait = TimeSpan.FromSeconds(120);

    private AgentTurn Turn => (AgentTurn)http.HttpContext!.Items[typeof(AgentTurn)]!;

    [McpServerTool(Name = "set_session_title"),
     Description("Gives this session a new title in Foreman: a few words for what the work is now about. " +
                 "Use it when the work has clearly moved on from the current title, not for every turn.")]
    public async Task<string> SetSessionTitle(
        [Description("The new title: short, at most a line.")] string title,
        CancellationToken ct = default)
    {
        var line = title.Split('\n', 2)[0].Trim();
        if (line.Length == 0) throw new McpException("The title is empty.");
        await client.SetTitle(Turn.SessionId, line.Length > 100 ? line[..100] : line, ct);
        return $"The session is now called \"{line}\".";
    }

    [McpServerTool(Name = "report_done"),
     Description("Reports that you consider the work of this session done: what was asked is finished, committed, and checked. " +
                 "It only tells whoever directs the session (an orchestrator); it does not close or complete the session. " +
                 "They check the work and decide; until then the session stays as it is and may get more work. " +
                 "Call it once, at the end of the turn that finished the work, not for every turn.")]
    public async Task<string> ReportDone(
        [Description("What is done, in a few lines: what changed, where (branch, commits), how it was checked, and anything left open.")] string summary,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(summary)) throw new McpException("The summary is empty.");
        try
        {
            await client.ReportDone(Turn.SessionId, summary.Trim(), ct);
        }
        catch (HttpRequestException e)
        {
            throw new McpException(e.Message);
        }
        return "Reported. The session is not completed by this: whoever directs it checks the work and decides.";
    }

    [McpServerTool(Name = "start_process"),
     Description("Starts a long-running process (a dev server, an API, a tool, a watcher) through the shell. " +
                 "By default it becomes a process of the project's environment: it runs in the environment's folder, on the refs the environment runs, " +
                 "keeps running after your turn and starts again after every switch (run_in_environment). " +
                 "A process of the environment with the same name is replaced, so this is also how to change its command. " +
                 "With folder \"session\" it runs in your own working folder instead, on your branch, apart from the environment: for a quick test of your own. " +
                 "Waits until it runs and returns its first output and the localhost addresses it printed. " +
                 "Let a server listen on localhost and print its address; do not let it open a browser.")]
    public async Task<ProcessInfo> StartProcess(
        [Description("A short name, e.g. \"ui\" or \"api\".")] string name,
        [Description("The command as you would type it, e.g. \"npm run dev\" or \"npm install && npm run dev\".")] string command,
        [Description("A subfolder to run it in, e.g. \"ui\" (a repository's folder). Leave out for the folder itself.")] string? directory = null,
        [Description("\"environment\" (the default): the project's environment. \"session\": your own working folder, on your branch.")] string folder = "environment",
        CancellationToken ct = default)
    {
        var turn = Turn;
        var own = folder.Trim().ToLowerInvariant() switch
        {
            "environment" or "project" or "" => false,
            "session" => true,
            _ => throw new McpException("folder is \"environment\" or \"session\"."),
        };
        if (own) return await StartOwn(turn, name, command, directory, ct);

        try
        {
            DevProcesses.ValidName(name);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message);
        }
        var host = await Ask(() => client.SetEnvironmentProcess(turn.SessionId, name, command, directory, ct));
        if (!host.Here)
            return new ProcessInfo(name.Trim(), command.Trim(), "environment", directory ?? ".", "elsewhere", null, [],
                Note: $"The environment runs on the worker {host.WorkerName}: it starts the process there within seconds. Its links show in Foreman.");

        var report = await environments.WaitFor(turn.ProjectId, host.Generation, ChangeWait, ct);
        if (processes.Find(turn.ProjectId, null, name) is not { } process)
            throw new McpException(report?.Error ?? "The environment has not started the process yet; list_processes shows it once it has.");
        await UntilAddress(process, ct);
        return Info(process, 40) with { Note = report?.State == EnvironmentState.Failed ? report.Error : null };
    }

    /// <summary>A process in the session's own folder, on its branch, apart from the environment.</summary>
    private async Task<ProcessInfo> StartOwn(AgentTurn turn, string name, string command, string? directory, CancellationToken ct)
    {
        DevProcess process;
        try
        {
            process = processes.Start(turn.ProjectId, turn.SessionId, turn.Folder, name, command, directory);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message);
        }
        await UntilAddress(process, ct);
        return Info(process, 40);
    }

    [McpServerTool(Name = "run_in_environment"),
     Description("Has the project's environment run your branch (commit your work first: only commits go along), or another branch, tag or commit. " +
                 "The worker checks it out in every repository of the environment and restarts its processes; if one fails, it goes back to what ran before. " +
                 "Waits until that is done, and returns the commits it runs, its processes with their addresses, and the error if it failed.")]
    public async Task<EnvironmentInfo> RunInEnvironment(
        [Description("A branch, tag or commit; leave out for your own branch.")] string? @ref = null,
        CancellationToken ct = default)
    {
        var turn = Turn;
        var host = await Ask(() => client.RunInEnvironment(turn.SessionId, string.IsNullOrWhiteSpace(@ref) ? null : @ref.Trim(), ct));
        if (!host.Here)
            return new EnvironmentInfo("elsewhere", null, [], [],
                $"The environment runs on the worker {host.WorkerName}: it switches there within a minute. " +
                "It finds your branch there only once you pushed it. Foreman shows the outcome.");

        var report = await environments.WaitFor(turn.ProjectId, host.Generation, ChangeWait, ct);
        var names = (environments.Spec(turn.ProjectId)?.Repositories ?? []).ToDictionary(r => r.Id, r => r.Name);
        return new EnvironmentInfo(
            report?.State.ToString().ToLowerInvariant() ?? "applying",
            report?.Error,
            (report?.Repositories ?? []).Select(r => new EnvironmentRepositoryInfo(names.GetValueOrDefault(r.Id, r.Id.ToString()), r.Ref, r.Commit)).ToList(),
            processes.OfEnvironment(turn.ProjectId).Select(p => Info(p, 0)).ToList());
    }

    [McpServerTool(Name = "stop_process"),
     Description("Stops a process: one of your own, or else of the environment (until its next switch).")]
    public ProcessInfo StopProcess([Description("Its name.")] string name)
    {
        var process = Named(name);
        processes.Stop(process);
        return Info(process, 0);
    }

    [McpServerTool(Name = "restart_process"),
     Description("Restarts a process with the same command and folder: one of your own, or else of the environment. " +
                 "E.g. after a change it does not pick up itself, or so a build can replace files it holds.")]
    public async Task<ProcessInfo> RestartProcess([Description("Its name.")] string name, CancellationToken ct = default)
    {
        var process = Named(name);
        processes.Restart(process);
        await UntilAddress(process, ct, settle: false);
        return Info(process, 40);
    }

    [McpServerTool(Name = "list_processes", ReadOnly = true),
     Description("The processes of the project's environment on this machine, and your own, running or not.")]
    public IReadOnlyList<ProcessInfo> ListProcesses()
    {
        var turn = Turn;
        return processes.List(turn.ProjectId).Where(p => p.SessionId is null || p.SessionId == turn.SessionId).Select(p => Info(p, 0)).ToList();
    }

    [McpServerTool(Name = "process_output", ReadOnly = true), Description("The last lines a process printed (stdout and stderr together).")]
    public ProcessInfo ProcessOutput(
        [Description("Its name.")] string name,
        [Description("How many of the last lines, at most 500.")] int lines = 100) =>
        Info(Named(name), Math.Clamp(lines, 1, DevProcesses.OutputLines));

    /// <summary>One of the session's own by this name, or else of the environment.</summary>
    private DevProcess Named(string name)
    {
        var turn = Turn;
        return processes.Find(turn.ProjectId, turn.SessionId, name) ?? processes.Find(turn.ProjectId, null, name)
            ?? throw new McpException($"There is no process named \"{name}\". list_processes shows them.");
    }

    /// <summary>Until it prints an address, ends, or the wait is over.</summary>
    private static async Task UntilAddress(DevProcess process, CancellationToken ct, bool settle = true)
    {
        for (var waited = 0; waited < StartWait * 4; waited++)
        {
            if (process.Ports.Count > 0 || process.Status != DevProcessStatus.Running) break;
            await Task.Delay(250, ct);
        }
        if (settle && process.Ports.Count > 0) await Task.Delay(500, ct);
    }

    /// <summary>A call to Foreman; what it refuses becomes a tool error the agent reads.</summary>
    private static async Task<T> Ask<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (HttpRequestException e)
        {
            throw new McpException(e.Message);
        }
    }

    private static ProcessInfo Info(DevProcess process, int lines) => new(
        process.Name,
        process.Command,
        process.SessionId is null ? "environment" : "session",
        process.RelativeDirectory,
        process.Status.ToString().ToLowerInvariant(),
        process.ExitCode,
        process.Ports.Select(p => $"http://localhost:{p}/").ToList(),
        lines > 0 ? process.Output(lines) : null);
}
