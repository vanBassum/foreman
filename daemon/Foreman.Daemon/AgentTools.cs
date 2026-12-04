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

/// <summary>
/// A turn of a session that may use the tools, by its token: the session's
/// own folder, and the project's folder, made ready when first asked for.
/// </summary>
public sealed record AgentTurn(Guid SessionId, Guid ProjectId, string Folder, Func<CancellationToken, Task<string>> ProjectFolder);

/// <summary>
/// The tools the daemon gives Claude Code: an MCP server on 127.0.0.1 (a free
/// port), for managing the project's long-running processes and naming the
/// session. Each turn gets a token of its own, in an MCP configuration file
/// Claude Code is started with; the token reaches only that project's processes.
/// </summary>
public sealed class AgentToolServer(DevProcesses processes, DaemonOptions options, ForemanClient client, ILogger<AgentToolServer> logger) : IHostedService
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
    /// </summary>
    public TurnTools Open(AgentTurn turn)
    {
        if (Url is null) throw new InvalidOperationException("The tool server has not started.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _turns[token] = turn;
        var sessionId = turn.SessionId;

        var directory = Path.Combine(options.StateDirectory, "mcp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{sessionId:N}.json");
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [ServerName] = new { type = "http", url = Url, headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" } },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(config));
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

/// <summary>A process as the agent reads it. <see cref="Folder"/>: "project", or "session" for one in a session's own folder.</summary>
public sealed record ProcessInfo(
    string Name,
    string Command,
    string Folder,
    string Directory,
    string Status,
    int? ExitCode,
    IReadOnlyList<string> Urls,
    IReadOnlyList<string>? Output = null);

[McpServerToolType]
public sealed class AgentTools(IHttpContextAccessor http, DevProcesses processes, ForemanClient client)
{
    public const string Instructions =
        "Long-running processes of the project: dev servers, APIs, tools, watchers. They belong to the project, " +
        "not to your session: every session of the project sees and manages them, by name. " +
        "Start them with start_process instead of running them in the background yourself: " +
        "they keep running after your turn, you can read their output later, " +
        "and the person gets a link in Foreman to every localhost address a process prints. " +
        "One runs in the project's folder (the main branch of each repository) unless you ask for your session's own folder, to try your branch.";

    private const int StartWait = 15;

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

    [McpServerTool(Name = "start_process"),
     Description("Starts a long-running process of the project (a dev server, an API, a tool, a watcher), through the shell. " +
                 "By default in the project's folder, on the latest of each repository's main branch; with folder \"session\" in your own working folder, to try your branch. " +
                 "A process of the project with the same name is stopped first, so this is also how to change its command. " +
                 "It keeps running after your turn. Waits a few seconds and returns its first output and the localhost addresses it printed. " +
                 "Let a server listen on localhost and print its address; do not let it open a browser.")]
    public async Task<ProcessInfo> StartProcess(
        [Description("A short name, e.g. \"ui\" or \"api\".")] string name,
        [Description("The command as you would type it, e.g. \"npm run dev\" or \"dotnet run\".")] string command,
        [Description("A subfolder to run it in, e.g. \"ui\" (a repository's folder). Leave out for the folder itself.")] string? directory = null,
        [Description("\"project\" (the default): the project's folder, on main. \"session\": your own working folder, on your branch.")] string folder = "project",
        CancellationToken ct = default)
    {
        var turn = Turn;
        var own = folder.Trim().ToLowerInvariant() switch
        {
            "project" or "" => false,
            "session" => true,
            _ => throw new McpException("folder is \"project\" or \"session\"."),
        };
        DevProcess process;
        try
        {
            var root = own ? turn.Folder : await turn.ProjectFolder(ct);
            process = processes.Start(turn.ProjectId, own ? turn.SessionId : null, root, name, command, directory);
        }
        catch (InvalidOperationException e)
        {
            // Git could not bring the project's folder up to date.
            throw new McpException(e.Message);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message);
        }

        // Until it prints an address, ends, or the wait is over.
        for (var waited = 0; waited < StartWait * 4; waited++)
        {
            if (process.Ports.Count > 0 || process.Status != DevProcessStatus.Running) break;
            await Task.Delay(250, ct);
        }
        if (process.Ports.Count > 0) await Task.Delay(500, ct);
        return Info(process, 40);
    }

    [McpServerTool(Name = "stop_process"), Description("Stops a process of the project.")]
    public ProcessInfo StopProcess([Description("Its name.")] string name)
    {
        var process = Named(name);
        processes.Stop(process);
        return Info(process, 0);
    }

    [McpServerTool(Name = "restart_process"),
     Description("Restarts a process of the project with the same command and folder, e.g. after a change it does not pick up itself, or so a build can replace files it holds.")]
    public async Task<ProcessInfo> RestartProcess([Description("Its name.")] string name, CancellationToken ct = default)
    {
        var process = Named(name);
        processes.Restart(process);
        for (var waited = 0; waited < StartWait * 4 && process.Ports.Count == 0 && process.Status == DevProcessStatus.Running; waited++)
            await Task.Delay(250, ct);
        return Info(process, 40);
    }

    [McpServerTool(Name = "list_processes", ReadOnly = true), Description("The processes of the project on this machine, running or not.")]
    public IReadOnlyList<ProcessInfo> ListProcesses() =>
        processes.List(Turn.ProjectId).Select(p => Info(p, 0)).ToList();

    [McpServerTool(Name = "process_output", ReadOnly = true), Description("The last lines a process printed (stdout and stderr together).")]
    public ProcessInfo ProcessOutput(
        [Description("Its name.")] string name,
        [Description("How many of the last lines, at most 500.")] int lines = 100) =>
        Info(Named(name), Math.Clamp(lines, 1, DevProcesses.OutputLines));

    private DevProcess Named(string name) =>
        processes.Find(Turn.ProjectId, name) ?? throw new McpException($"The project has no process named \"{name}\". list_processes shows them.");

    private static ProcessInfo Info(DevProcess process, int lines) => new(
        process.Name,
        process.Command,
        process.SessionId is null ? "project" : "session",
        process.RelativeDirectory,
        process.Status.ToString().ToLowerInvariant(),
        process.ExitCode,
        process.Ports.Select(p => $"http://localhost:{p}/").ToList(),
        lines > 0 ? process.Output(lines) : null);
}
