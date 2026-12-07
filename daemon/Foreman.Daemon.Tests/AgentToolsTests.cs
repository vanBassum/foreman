using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

/// <summary>The MCP server Claude Code gets its process tools from, called as Claude Code calls it.</summary>
public sealed class AgentToolsTests : IAsyncLifetime
{
    private readonly string _work = Directory.CreateTempSubdirectory("foreman-tools-").FullName;
    private readonly DevProcesses _processes = new(NullLogger<DevProcesses>.Instance);
    private EnvironmentRunner _runner = null!;
    private AgentToolServer _server = null!;
    private readonly HttpClient _http = new();
    private readonly Guid _project = Guid.NewGuid();
    private readonly List<EnvironmentProcessSpec> _environment = [];
    private int _generation;
    private string? _ranRef = "unset";
    private readonly List<(string Path, string Summary)> _doneReports = [];

    public async Task InitializeAsync()
    {
        var options = new DaemonOptions { WorkDirectory = _work };
        _runner = new EnvironmentRunner(new SessionFolders(options, NullLogger<SessionFolders>.Instance), _processes, NullLogger<EnvironmentRunner>.Instance)
        {
            HealthWindow = TimeSpan.FromSeconds(1),
        };
        var foreman = new ForemanClient(new HttpClient(new FakeForeman(this)) { BaseAddress = new Uri("http://foreman.test") });
        _server = new AgentToolServer(_processes, _runner, options, foreman, NullLogger<AgentToolServer>.Instance);
        await _server.StartAsync(CancellationToken.None);
    }

    /// <summary>
    /// Foreman, as far as the tools need it: a process the agent adds to the
    /// environment, or a ref it asks for, makes a new generation, which the
    /// next poll brings to this worker; here at once.
    /// </summary>
    private sealed class FakeForeman(AgentToolsTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/done"))
            {
                test._doneReports.Add((path, body["summary"]!.GetValue<string>()));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":1}", Encoding.UTF8, "application/json") };
            }
            if (path.EndsWith("/environment/processes"))
            {
                var name = body["name"]!.GetValue<string>();
                test._environment.RemoveAll(p => p.Name == name);
                test._environment.Add(new EnvironmentProcessSpec(name, body["command"]!.GetValue<string>(), body["directory"]?.GetValue<string>() ?? "."));
            }
            else if (path.EndsWith("/environment/run"))
                test._ranRef = body["ref"]?.GetValue<string>();
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var generation = ++test._generation;
            test._runner.Sync([new EnvironmentSpec(test._project, "Demo", generation, [], test._environment.ToList())], CancellationToken.None);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { here = true, workerName = "here", generation }), Encoding.UTF8, "application/json"),
            };
        }
    }

    public async Task DisposeAsync()
    {
        await _server.StopAsync(CancellationToken.None);
        _processes.Dispose();
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // A process may still hold it for a moment.
        }
    }

    private static (string Url, string Token) Read(TurnTools tools)
    {
        var server = JsonNode.Parse(File.ReadAllText(tools.ConfigPath))!["mcpServers"]![AgentToolServer.ServerName]!;
        Assert.Equal("http", server["type"]!.GetValue<string>());
        return (server["url"]!.GetValue<string>(), server["headers"]!["Authorization"]!.GetValue<string>()["Bearer ".Length..]);
    }

    private async Task<(HttpStatusCode Status, JsonNode? Result)> Call(string url, string token, string method, object? parameters = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
        var body = await response.Content.ReadAsStringAsync();
        // Streamable HTTP may answer as an event stream: the JSON is on the data line.
        var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').First(l => l.StartsWith("data:"))["data:".Length..];
        return (response.StatusCode, JsonNode.Parse(json)!["result"]);
    }

    [Fact]
    public async Task A_turn_adds_a_dev_server_to_the_environment_runs_its_branch_and_its_token_dies_with_the_turn()
    {
        var session = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_work, "s1")).FullName;
        var main = Path.Combine(_work, "demo", SessionFolders.ProjectFolderName);
        string url, token;
        using (var tools = _server.Open(new AgentTurn(session, _project, folder)))
        {
            (url, token) = Read(tools);

            var list = await Call(url, token, "tools/list");
            var names = list.Result!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
            Assert.Superset(new HashSet<string> { "start_process", "stop_process", "restart_process", "list_processes", "process_output", "run_in_environment" }, names);

            var command = OperatingSystem.IsWindows()
                ? "echo   Local:   http://localhost:5197/ && ping -n 60 127.0.0.1 >nul"
                : "echo '  Local:   http://localhost:5197/' && sleep 60";
            var started = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "ui", command } });
            var text = started.Result!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("http://localhost:5197/", text);
            Assert.Contains("running", text);

            // By default a process of the project's environment, in its folder, for every session of the project.
            var process = Assert.Single(_processes.List(_project));
            Assert.Equal(Path.GetFullPath(main), process.Directory);
            Assert.Null(process.SessionId);
            Assert.Equal("ui", Assert.Single(_environment).Name);

            // In the session's own folder when asked, beside the environment's.
            var own = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "ui", command = "echo hi", folder = "session" } });
            Assert.Contains("\"session\"", own.Result!["content"]![0]!["text"]!.GetValue<string>());
            var branch = _processes.Find(_project, session, "ui")!;
            Assert.Equal((folder, (Guid?)session), (branch.Directory, branch.SessionId));
            Assert.Same(process, _processes.Find(_project, null, "ui"));

            // Outside its folder: refused, as a tool error the agent reads.
            var outside = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "x", command = "echo", directory = "..", folder = "session" } });
            Assert.True(outside.Result!["isError"]!.GetValue<bool>());

            // The environment runs the session's branch: Foreman picks the branch, the worker switches and reports.
            var ran = await Call(url, token, "tools/call", new { name = "run_in_environment", arguments = new { } });
            Assert.Null(_ranRef);
            Assert.Contains("running", ran.Result!["content"]![0]!["text"]!.GetValue<string>());

            // Its own first, by name.
            await Call(url, token, "tools/call", new { name = "stop_process", arguments = new { name = "ui" } });
            for (var i = 0; i < 100 && branch.Status == DevProcessStatus.Running; i++) await Task.Delay(50);
            Assert.NotEqual(DevProcessStatus.Running, branch.Status);
            Assert.Equal(DevProcessStatus.Running, _processes.Find(_project, null, "ui")!.Status);
        }

        Assert.False(File.Exists(Path.Combine(_work, ".foreman", "mcp", $"{session:N}.json")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(url, token, "tools/list")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(url, "guess", "tools/list")).Status);
    }

    [Fact]
    public async Task Report_done_only_signals_Foreman_for_the_turns_own_session()
    {
        var session = Guid.NewGuid();
        using var tools = _server.Open(new AgentTurn(session, _project, _work));
        var (url, token) = Read(tools);

        var empty = await Call(url, token, "tools/call", new { name = "report_done", arguments = new { summary = "  " } });
        Assert.True(empty.Result!["isError"]!.GetValue<bool>());
        Assert.Empty(_doneReports);

        var reported = await Call(url, token, "tools/call", new { name = "report_done", arguments = new { summary = " Health check added, tests pass. " } });
        Assert.False(reported.Result!["isError"]?.GetValue<bool>() ?? false);
        Assert.Contains("not completed", reported.Result!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(($"/api/worker/sessions/{session}/done", "Health check added, tests pass."), Assert.Single(_doneReports));
    }
}
