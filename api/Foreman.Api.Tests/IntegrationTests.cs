using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>
/// Integrating a session's branch into a target branch: asked for by an orchestrator only, carried out by the
/// session's worker, reported per repository, apart from the session's status; a conflict asks the agent, and
/// its resolution is never integrated by itself.
/// </summary>
public sealed class IntegrationTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly string[] CanIntegrate = ["attachments", "integrations"];

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public IntegrationTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private sealed record Setup(User Ann, string Cookie, string Token, Guid SessionId, IReadOnlyList<RepositoryDto> Repositories)
    {
        public Acting Orchestrator => new(Ann.Id, "Claude");
        public Acting Person => new(Ann.Id, null);
    }

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, string cookie, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, json: json));

    private Task<HttpResponseMessage> Daemon(string path, string token, object json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(json, options: Json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<string> Refusal(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;
    }

    private async Task<PollResultDto> Poll(string token, string[]? features = null, Guid[]? running = null) =>
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new { capacity = 2, running = running ?? [], features = features ?? CanIntegrate }));

    private async Task<string> Pair(string cookie)
    {
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name = "dev-01" }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, new { })).StatusCode);
        return (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
    }

    /// <summary>A session of a project with two repositories, that had a turn on the worker and is idle now, with its branch there.</summary>
    private async Task<Setup> IdleSession()
    {
        var ann = await _factory.CreateUser("ann@example.com");
        var cookie = await _factory.SignIn(ann);
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Game" }));
        var api = await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        var ui = await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/ui.git" }));
        var token = await Pair(cookie);
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Add a health check.", title = "Health check" }));

        var job = Assert.Single((await Poll(token)).Jobs);
        await Read<CheckoutDto>(await Daemon($"/api/worker/sessions/{session.Id}/checkout", token, new { path = "/work/game/abcd1234", branch = "foreman/abcd1234" }));
        await Finish(token, session.Id, job.Messages[^1].Id);
        return new Setup(ann, cookie, token, session.Id, [api, ui]);
    }

    private async Task Finish(string token, Guid sessionId, long handledThrough) =>
        Assert.Equal(HttpStatusCode.NoContent, (await Daemon($"/api/worker/sessions/{sessionId}/finish", token, new { handledThrough, failed = false })).StatusCode);

    private async Task<T> Workspace<T>(Func<WorkspaceService, Task<T>> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<WorkspaceService>());
    }

    private async Task<string> Refused(Func<WorkspaceService, Task> work)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return (await Assert.ThrowsAsync<WorkspaceException>(() => work(scope.ServiceProvider.GetRequiredService<WorkspaceService>()))).Code;
    }

    private Task<HttpResponseMessage> Report(string token, Guid integrationId, params object[] repositories) =>
        Daemon($"/api/worker/integrations/{integrationId}", token, new { repositories });

    private async Task<SessionDto> Session(Setup s) => await Workspace(w => w.GetSession(s.Orchestrator, s.SessionId, CancellationToken.None));

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task Only_an_orchestrator_integrates_an_idle_session_into_a_valid_branch()
    {
        var s = await IdleSession();

        Assert.Equal("orchestrator_only", await Refused(w => w.IntegrateSession(s.Person, s.SessionId, "main", false, CancellationToken.None)));
        Assert.Equal("target_required", await Refused(w => w.IntegrateSession(s.Orchestrator, s.SessionId, " ", false, CancellationToken.None)));
        foreach (var target in new[] { "--force", "main..dev", "a b", "main.lock", "refs/heads/main", "x:y", "HEAD" })
            Assert.Equal("target_invalid", await Refused(w => w.IntegrateSession(s.Orchestrator, s.SessionId, target, false, CancellationToken.None)));
        Assert.Equal("target_is_a_session_branch", await Refused(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "foreman/abcd1234", false, CancellationToken.None)));

        // Not while the agent works: a new message queues the session.
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{s.SessionId}/messages", s.Cookie, new { text = "One more thing." }));
        Assert.Equal("not_idle", await Refused(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None)));
    }

    [Fact]
    public async Task A_session_without_a_branch_cannot_be_integrated()
    {
        var ann = await _factory.CreateUser("ann@example.com");
        var cookie = await _factory.SignIn(ann);
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Game" }));
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Hi." }));
        await Workspace(w => w.StopSession(new Acting(ann.Id, "Claude"), session.Id, CancellationToken.None));

        Assert.Equal("session_has_no_branch", await Refused(w => w.IntegrateSession(new Acting(ann.Id, "Claude"), session.Id, "main", false, CancellationToken.None)));
    }

    [Fact]
    public async Task The_worker_carries_it_out_and_reports_every_repository_apart_from_the_status()
    {
        var s = await IdleSession();
        var asked = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, " main ", false, CancellationToken.None));
        Assert.Equal((IntegrationState.Pending, "main"), (asked.State, asked.Target));
        Assert.Equal(("Claude", ActorKind.Ai), (asked.RequestedBy.Client, asked.RequestedBy.Kind));
        Assert.Equal("integration_pending", await Refused(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None)));

        // A daemon that cannot integrate is not sent it; one that can, is.
        Assert.Null((await Poll(s.Token, features: ["attachments"])).Integrations);
        var job = Assert.Single((await Poll(s.Token)).Integrations!);
        Assert.Equal((asked.Id, s.SessionId, "/work/game/abcd1234", "foreman/abcd1234", "main"), (job.IntegrationId, job.SessionId, job.Folder, job.Branch, job.Target));
        Assert.Equal(["api", "ui"], job.Repositories.Select(r => r.Name));
        Assert.Equal("Merge foreman/abcd1234 into main: Health check", job.Message);
        var session = await Session(s);
        Assert.Equal((AgentSessionStatus.Idle, IntegrationState.Pending), (session.Status, session.Integration!.State));

        Assert.Equal("repositories_invalid", await Refusal(await Report(s.Token, asked.Id, new { id = Guid.NewGuid(), state = "merged" }), HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.NoContent, (await Report(s.Token, asked.Id,
            new { id = s.Repositories[0].Id, state = "merged", sessionCommit = "aaa", targetCommit = "bbb" },
            new { id = s.Repositories[1].Id, state = "upToDate", sessionCommit = "ccc", targetCommit = "ccc" })).StatusCode);
        Assert.Equal("not_pending_here", await Refusal(await Report(s.Token, asked.Id, new { id = s.Repositories[0].Id, state = "merged" }), HttpStatusCode.Conflict));

        var done = (await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!;
        Assert.Equal(IntegrationState.Integrated, done.State);
        Assert.NotNull(done.FinishedAt);
        Assert.Equal([("api", IntegrationRepositoryState.Merged, "bbb"), ("ui", IntegrationRepositoryState.UpToDate, "ccc")],
            done.Repositories.Select(r => (r.Name, r.State, r.TargetCommit)));
        Assert.Empty((await Poll(s.Token)).Integrations!);

        // Integrated is not completed: the status is the orchestrator's to set, apart from it.
        session = await Session(s);
        Assert.Equal((AgentSessionStatus.Idle, IntegrationState.Integrated), (session.Status, session.Integration!.State));
        var completed = await Workspace(w => w.CompleteSession(s.Orchestrator, s.SessionId, CancellationToken.None));
        Assert.Equal((AgentSessionStatus.Completed, IntegrationState.Integrated), (completed.Status, completed.Integration!.State));

        await using var check = _factory.Services.CreateAsyncScope();
        var audit = await check.ServiceProvider.GetRequiredService<ForemanDbContext>().AuditEvents
            .Where(a => a.Type.StartsWith("session_integration")).Select(a => a.Type).ToListAsync();
        Assert.Equal(["session_integration_reported", "session_integration_requested"], audit.Order());
    }

    [Fact]
    public async Task Only_the_sessions_own_worker_reports_it()
    {
        var s = await IdleSession();
        var asked = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));
        var bob = await _factory.CreateUser("bob@example.com");
        var bobs = await Pair(await _factory.SignIn(bob));

        Assert.Empty((await Poll(bobs)).Integrations!);
        Assert.Equal("not_pending_here", await Refusal(await Report(bobs, asked.Id, new { id = s.Repositories[0].Id, state = "merged" }), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_conflict_asks_the_agent_and_its_resolution_is_never_integrated_by_itself()
    {
        var s = await IdleSession();
        var asked = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", true, CancellationToken.None));
        Assert.Equal(HttpStatusCode.NoContent, (await Report(s.Token, asked.Id,
            new { id = s.Repositories[0].Id, state = "conflict", sessionCommit = "aaa", targetCommit = "bbb", files = new[] { "src/Program.cs", "README.md" } },
            new { id = s.Repositories[1].Id, state = "heldBack", sessionCommit = "ccc", targetCommit = "ddd" })).StatusCode);

        var conflict = (await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!;
        Assert.Equal((IntegrationState.Conflict, true), (conflict.State, conflict.AgentAsked));
        Assert.Equal(["src/Program.cs", "README.md"], conflict.Repositories[0].Files);

        // The agent gets a turn, asked in the orchestrator's name to resolve it in its own branch.
        var job = Assert.Single((await Poll(s.Token)).Jobs);
        var message = Assert.Single(job.Messages);
        Assert.Equal("Claude for ann@example.com", message.From);
        Assert.Contains("api: src/Program.cs, README.md", message.Text);
        Assert.Contains("git merge origin/main", message.Text);
        Assert.Contains("Do not push to main", message.Text);
        Assert.Empty((await Poll(s.Token, running: [s.SessionId])).Integrations!);

        // The agent's turn ends; nothing is integrated until the orchestrator asks again.
        await Finish(s.Token, s.SessionId, message.Id);
        Assert.Empty((await Poll(s.Token)).Integrations!);
        var session = await Session(s);
        Assert.Equal((AgentSessionStatus.Idle, IntegrationState.Conflict), (session.Status, session.Integration!.State));

        var again = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", true, CancellationToken.None));
        Assert.Equal(again.Id, Assert.Single((await Poll(s.Token)).Integrations!).IntegrationId);
    }

    [Fact]
    public async Task Without_asking_or_once_completed_the_agent_is_left_alone_on_a_conflict()
    {
        var s = await IdleSession();
        var first = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));
        await Report(s.Token, first.Id, new { id = s.Repositories[0].Id, state = "conflict", files = new[] { "a.txt" } });
        Assert.False((await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!.AgentAsked);
        Assert.Equal(AgentSessionStatus.Idle, (await Session(s)).Status);

        await Workspace(w => w.CompleteSession(s.Orchestrator, s.SessionId, CancellationToken.None));
        var second = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", true, CancellationToken.None));
        await Report(s.Token, second.Id, new { id = s.Repositories[0].Id, state = "conflict", files = new[] { "a.txt" } });

        var integration = (await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!;
        Assert.Equal((second.Id, IntegrationState.Conflict, false), (integration.Id, integration.State, integration.AgentAsked));
        Assert.Equal(AgentSessionStatus.Completed, (await Session(s)).Status);
        Assert.Empty((await Poll(s.Token)).Jobs);
    }

    [Fact]
    public async Task Uncommitted_changes_or_a_refused_push_fail_it()
    {
        var s = await IdleSession();
        var asked = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));
        await Report(s.Token, asked.Id,
            new { id = s.Repositories[0].Id, state = "uncommitted", files = new[] { "draft.txt" } },
            new { id = s.Repositories[1].Id, state = "heldBack" });
        Assert.Equal(IntegrationState.Failed, (await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!.State);

        var again = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));
        await Report(s.Token, again.Id,
            new { id = s.Repositories[0].Id, state = "merged" },
            new { id = s.Repositories[1].Id, state = "rejected", error = "git push was refused: ! [rejected] (fetch first)" });
        var integration = (await Workspace(w => w.GetIntegration(s.Orchestrator, s.SessionId, CancellationToken.None)))!;
        Assert.Equal(IntegrationState.Failed, integration.State);
        Assert.Contains("fetch first", integration.Repositories[1].Error);
    }

    [Fact]
    public async Task A_worker_that_never_reports_makes_way_after_a_while()
    {
        var s = await IdleSession();
        var stuck = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));
        _factory.Clock.Advance(Integrations.Timeout + TimeSpan.FromMinutes(1));

        var fresh = await Workspace(w => w.IntegrateSession(s.Orchestrator, s.SessionId, "main", false, CancellationToken.None));

        Assert.Equal(fresh.Id, Assert.Single((await Poll(s.Token)).Integrations!).IntegrationId);
        Assert.Equal("not_pending_here", await Refusal(await Report(s.Token, stuck.Id, new { id = s.Repositories[0].Id, state = "merged" }), HttpStatusCode.Conflict));
    }
}
