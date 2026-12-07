using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;

namespace Foreman.Daemon.Tests;

/// <summary>
/// Sessions get FlashLore read only or not at all: checked against a FlashLore
/// that answers as the real one does, with its read and its write tools.
/// </summary>
public sealed class FlashLoreTests : IAsyncLifetime
{
    private const string Token = "flk_secret-read-only-token";

    private readonly FakeFlashLore _flashLore = new();
    private readonly LogRecorder _log = new();
    private WebApplication _app = null!;
    private string _url = null!;

    public sealed class FakeFlashLore
    {
        public bool CanWrite { get; set; }
    }

    public sealed record GuidanceResult(string Guidance, bool CanWrite);

    [McpServerToolType]
    public sealed class FakeFlashLoreTools(FakeFlashLore flashLore)
    {
        [McpServerTool(Name = "read_guidance", ReadOnly = true), Description("The working method.")]
        public GuidanceResult ReadGuidance(Guid? projectId = null) => new("Log decisions.", flashLore.CanWrite);

        [McpServerTool(Name = "list_log_entries", ReadOnly = true), Description("Lists a project's log.")]
        public string ListLogEntries(Guid projectId) => "[]";

        [McpServerTool(Name = "append_log_entry", Destructive = false, Idempotent = false), Description("Appends to the log.")]
        public string AppendLogEntry(Guid projectId, string text) => "appended";

        [McpServerTool(Name = "delete_projector", Destructive = true), Description("Removes a projector.")]
        public string DeleteProjector(Guid projectId, Guid projectorId) => "removed";
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_flashLore);
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<FakeFlashLoreTools>();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization.ToString() != $"Bearer {Token}")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        _app.MapMcp("/api/mcp");
        await _app.StartAsync();
        _url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/api/mcp";
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private FlashLoreAccess Access(string url, string token) =>
        new(new DaemonOptions { FlashLore = new FlashLoreOptions { Url = url, Token = token } }, _log);

    [Fact]
    public async Task A_read_only_token_gives_FlashLore_without_its_write_tools()
    {
        var grant = await Access(_url, Token).ReadOnly(CancellationToken.None);

        Assert.NotNull(grant);
        Assert.Equal(Token, grant.Token);
        Assert.Equal(["append_log_entry", "delete_projector"], grant.WriteTools.Order());
        var arguments = SessionRunner.McpArguments("turn.json", grant);
        Assert.Contains("--strict-mcp-config", arguments);
        var disallowed = arguments[arguments.ToList().IndexOf("--disallowedTools") + 1].Split(',');
        Assert.Equal(["mcp__flashlore__append_log_entry", "mcp__flashlore__delete_projector"], disallowed.Order());
    }

    [Fact]
    public async Task A_token_that_may_write_gives_no_FlashLore()
    {
        _flashLore.CanWrite = true;

        Assert.Null(await Access(_url, Token).ReadOnly(CancellationToken.None));
        Assert.Contains(_log.Messages, m => m.Contains("may write"));
    }

    [Fact]
    public async Task A_refused_token_or_an_unreachable_FlashLore_gives_none_and_logs_no_secret()
    {
        Assert.Null(await Access(_url, "flk_wrong-secret").ReadOnly(CancellationToken.None));
        Assert.Null(await Access("http://127.0.0.1:1/api/mcp", Token).ReadOnly(CancellationToken.None));
        Assert.Null(await Access(_url, "").ReadOnly(CancellationToken.None));
        Assert.Null(await Access("not a url", Token).ReadOnly(CancellationToken.None));

        Assert.NotEmpty(_log.Messages);
        Assert.DoesNotContain(_log.Messages, m => m.Contains("secret"));
    }

    [Fact]
    public async Task Without_FlashLore_set_up_a_turn_still_gets_only_its_own_servers()
    {
        Assert.Null(await Access("", "").ReadOnly(CancellationToken.None));
        Assert.Empty(_log.Messages);

        var arguments = SessionRunner.McpArguments("turn.json", null);
        Assert.Equal(["--strict-mcp-config", "--mcp-config", "turn.json"], arguments);
    }

    [Fact]
    public async Task The_turn_configuration_holds_FlashLore_only_when_granted()
    {
        var work = Directory.CreateTempSubdirectory("foreman-flashlore-").FullName;
        var options = new DaemonOptions { WorkDirectory = work };
        var processes = new DevProcesses(NullLogger<DevProcesses>.Instance);
        var runner = new EnvironmentRunner(new SessionFolders(options, NullLogger<SessionFolders>.Instance), processes, NullLogger<EnvironmentRunner>.Instance);
        var server = new AgentToolServer(processes, runner, options, new ForemanClient(new HttpClient { BaseAddress = new Uri("http://foreman.test") }),
            NullLogger<AgentToolServer>.Instance);
        await server.StartAsync(CancellationToken.None);
        try
        {
            var turn = new AgentTurn(Guid.NewGuid(), Guid.NewGuid(), work);
            using (var tools = server.Open(turn))
            {
                var servers = JsonNode.Parse(File.ReadAllText(tools.ConfigPath))!["mcpServers"]!.AsObject();
                Assert.Equal([AgentToolServer.ServerName], servers.Select(s => s.Key));
            }

            var grant = new FlashLoreGrant(_url, Token, ["append_log_entry"]);
            using (var tools = server.Open(turn, grant))
            {
                var servers = JsonNode.Parse(File.ReadAllText(tools.ConfigPath))!["mcpServers"]!.AsObject();
                Assert.Equal([AgentToolServer.ServerName, FlashLoreAccess.ServerName], servers.Select(s => s.Key));
                var flashLore = servers[FlashLoreAccess.ServerName]!;
                Assert.Equal(_url, flashLore["url"]!.GetValue<string>());
                Assert.Equal($"Bearer {Token}", flashLore["headers"]!["Authorization"]!.GetValue<string>());
            }
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
            processes.Dispose();
            Directory.Delete(work, recursive: true);
        }
    }

    private sealed class LogRecorder : ILogger<FlashLoreAccess>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception) + exception);
        }
    }
}
