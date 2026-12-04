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
    private AgentToolServer _server = null!;
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        _server = new AgentToolServer(_processes, new DaemonOptions { WorkDirectory = _work }, new ForemanClient(new HttpClient()), NullLogger<AgentToolServer>.Instance);
        await _server.StartAsync(CancellationToken.None);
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
    public async Task A_turn_starts_a_dev_server_through_the_tools_and_its_token_dies_with_the_turn()
    {
        var session = Guid.NewGuid();
        var project = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(_work, "s1")).FullName;
        var main = Directory.CreateDirectory(Path.Combine(_work, "main")).FullName;
        string url, token;
        using (var tools = _server.Open(new AgentTurn(session, project, folder, _ => Task.FromResult(main))))
        {
            (url, token) = Read(tools);

            var list = await Call(url, token, "tools/list");
            var names = list.Result!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
            Assert.Superset(new HashSet<string> { "start_process", "stop_process", "restart_process", "list_processes", "process_output" }, names);

            var command = OperatingSystem.IsWindows()
                ? "echo   Local:   http://localhost:5197/ && ping -n 60 127.0.0.1 >nul"
                : "echo '  Local:   http://localhost:5197/' && sleep 60";
            var started = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "ui", command } });
            var text = started.Result!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("http://localhost:5197/", text);
            Assert.Contains("running", text);

            // By default in the project's folder, for every session of the project.
            var process = Assert.Single(_processes.List(project));
            Assert.Equal(main, process.Directory);
            Assert.Null(process.SessionId);

            // In the session's own folder when asked.
            var own = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "branch", command = "echo hi", folder = "session" } });
            Assert.Contains("\"session\"", own.Result!["content"]![0]!["text"]!.GetValue<string>());
            var branch = _processes.Find(project, "branch")!;
            Assert.Equal((folder, (Guid?)session), (branch.Directory, branch.SessionId));

            // Outside its folder: refused, as a tool error the agent reads.
            var outside = await Call(url, token, "tools/call", new { name = "start_process", arguments = new { name = "x", command = "echo", directory = ".." } });
            Assert.True(outside.Result!["isError"]!.GetValue<bool>());

            await Call(url, token, "tools/call", new { name = "stop_process", arguments = new { name = "ui" } });
            Assert.Equal(DevProcessStatus.Stopped, process.Status);
        }

        Assert.False(File.Exists(Path.Combine(_work, ".foreman", "mcp", $"{session:N}.json")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(url, token, "tools/list")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(url, "guess", "tools/list")).Status);
    }
}
