using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Foreman.Api.Data;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>A daemon: pairing with its owner, then taking sessions up and working on them.</summary>
public sealed class WorkerTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public WorkerTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private async Task<string> SignIn(string email = "ann@example.com") =>
        await _factory.SignIn(await _factory.CreateUser(email));

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, string cookie, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, json: json));

    /// <summary>As the daemon calls: a bearer token or none, no cookie, no CSRF header.</summary>
    private Task<HttpResponseMessage> Daemon(string path, string? token, object json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(json) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<string?> PairingError(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!.GetValue<string>();
    }

    /// <summary>The whole pairing as daemon and user go through it; returns the daemon's token.</summary>
    private async Task<string> Pair(string cookie, string name = "dev-01")
    {
        var start = await Read<PairingStartDto>(await Daemon("/api/worker/pair", null, new { name }));
        Assert.Equal($"{ForemanApiFactory.Origin}/pair?code={start.UserCode}", start.VerificationUriComplete);
        Assert.Equal("authorization_pending", await PairingError(await Daemon("/api/worker/pair/token", null, new { deviceCode = start.DeviceCode })));

        var info = await Read<PairingInfoDto>(await Ui(HttpMethod.Get, $"/api/workers/pairing/{start.UserCode.ToLowerInvariant()}", cookie));
        Assert.Equal(name, info.WorkerName);
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, new { })).StatusCode);

        var token = await Read<PairingTokenDto>(await Daemon("/api/worker/pair/token", null, new { deviceCode = start.DeviceCode }));
        Assert.Equal(name, token.WorkerName);
        // Once only.
        Assert.Equal("expired_token", await PairingError(await Daemon("/api/worker/pair/token", null, new { deviceCode = start.DeviceCode })));
        return token.Token;
    }

    private async Task<PollResultDto> Poll(string token, params Guid[] running) =>
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new { capacity = 2, running }));

    private async Task<(ProjectDto Project, SessionDto Session)> StartSession(string cookie, string message = "Add a health check.")
    {
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Foreman" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/ui.git" }));
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message }));
        return (project, session);
    }

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task A_paired_worker_shows_online_for_its_owner_only()
    {
        var ann = await SignIn("ann@example.com");
        var token = await Pair(ann);

        var poll = await Poll(token);
        Assert.Equal("dev-01", poll.WorkerName);
        Assert.Empty(poll.Jobs);

        var workspace = await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann));
        var worker = Assert.Single(workspace.Workers);
        Assert.True(worker.Online);

        var bob = await SignIn("bob@example.com");
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Workers);

        _factory.Clock.Advance(WorkspaceService.OnlineWindow + TimeSpan.FromSeconds(1));
        Assert.False((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single().Online);
    }

    [Fact]
    public async Task A_denied_or_late_pairing_gets_no_token()
    {
        var ann = await SignIn();
        var denied = await Read<PairingStartDto>(await Daemon("/api/worker/pair", null, new { name = "x" }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{denied.UserCode}/deny", ann)).StatusCode);
        Assert.Equal("access_denied", await PairingError(await Daemon("/api/worker/pair/token", null, new { deviceCode = denied.DeviceCode })));

        var late = await Read<PairingStartDto>(await Daemon("/api/worker/pair", null, new { name = "x" }));
        _factory.Clock.Advance(WorkerService.PairingLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{late.UserCode}/allow", ann, new { })).StatusCode);
        Assert.Equal("expired_token", await PairingError(await Daemon("/api/worker/pair/token", null, new { deviceCode = late.DeviceCode })));
    }

    [Fact]
    public async Task A_worker_token_opens_only_the_daemon_api_and_dies_with_the_worker()
    {
        var ann = await SignIn();
        var token = await Pair(ann);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/workspace");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Daemon("/api/worker/poll", null, new { capacity = 1 })).StatusCode);

        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single();
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{worker.Id}", ann)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Daemon("/api/worker/poll", token, new { capacity = 1 })).StatusCode);
    }

    [Fact]
    public async Task A_worker_shows_the_daemon_version_of_its_last_request()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var workerId = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single().Id;
        Assert.Null((await Worker(ann, workerId)).DaemonVersion);

        var poll = new HttpRequestMessage(HttpMethod.Post, "/api/worker/poll") { Content = JsonContent.Create(new { capacity = 1 }) };
        poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        poll.Headers.UserAgent.ParseAdd("foreman-worker/sha-50fef0c900e5");
        Assert.True((await _client.SendAsync(poll)).IsSuccessStatusCode);
        Assert.Equal("sha-50fef0c900e5", (await Worker(ann, workerId)).DaemonVersion);

        // A request without the daemon's User-Agent leaves it as it was.
        Assert.True((await Daemon("/api/worker/poll", token, new { capacity = 1 })).IsSuccessStatusCode);
        Assert.Equal("sha-50fef0c900e5", (await Worker(ann, workerId)).DaemonVersion);
    }

    [Fact]
    public async Task The_worker_takes_a_session_up_and_the_conversation_goes_back_and_forth()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var (_, session) = await StartSession(ann);

        var job = Assert.Single((await Poll(token)).Jobs);
        Assert.Equal(session.Id, job.SessionId);
        Assert.Equal(["api", "ui"], job.Repositories.Select(r => r.Name));
        Assert.Null(job.Checkout);
        Assert.Equal("Add a health check.", Assert.Single(job.Messages).Text);
        Assert.Equal("ann@example.com", job.Messages[0].From);
        // Nothing chosen: the default model and context limit.
        Assert.Equal(("claude-opus-5-5", 200_000, "medium"), (job.Model, job.ContextLimit, job.Effort));

        await Read<CheckoutDto>(await Daemon($"/api/worker/sessions/{session.Id}/checkout", token, new { path = "/work/foreman/s1", branch = "foreman/s1" }));
        await Read<AgentMessageResultDto>(await Daemon($"/api/worker/sessions/{session.Id}/messages", token, new { text = "Done.", steps = new[] { "Edit api/Program.cs" } }));

        // Running: the worker does not get it twice; a new message waits for the turn to end.
        Assert.Empty((await Poll(token, session.Id)).Jobs);
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "And a test." }));

        Assert.Equal(HttpStatusCode.NoContent, (await Daemon($"/api/worker/sessions/{session.Id}/finish", token,
            new { handledThrough = job.Messages[^1].Id, agentSessionId = "claude-123", failed = false })).StatusCode);

        var next = Assert.Single((await Poll(token)).Jobs);
        Assert.Equal("claude-123", next.AgentSessionId);
        Assert.Equal("/work/foreman/s1", next.Checkout?.Path);
        Assert.Equal("And a test.", Assert.Single(next.Messages).Text);

        Assert.Equal("Add a health check.", next.Title);

        // The agent says how full its context is, and renames the session when the work moved on.
        await Read<AgentMessageResultDto>(await Daemon($"/api/worker/sessions/{session.Id}/messages", token, new { text = "Testing.", steps = Array.Empty<string>(), contextTokens = 41000 }));
        Assert.Equal(HttpStatusCode.NoContent, (await Daemon($"/api/worker/sessions/{session.Id}/title", token, new { title = "Health check with tests" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Daemon($"/api/worker/sessions/{session.Id}/title", token, new { title = " " })).StatusCode);

        await Daemon($"/api/worker/sessions/{session.Id}/finish", token, new
        {
            handledThrough = next.Messages[^1].Id, failed = false, contextTokens = 52000, contextWindow = 200000,
            usage = new { calls = 12, inputTokens = 30, outputTokens = 4000, cacheReadTokens = 500_000, cacheWriteTokens = 60_000, peakContextTokens = 58_000 },
        });
        var workspace = await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann));
        // What the turn used, on top of what it had: the earlier turn reported none.
        Assert.Equal(new SessionUsageDto(12, 30, 4000, 500_000, 60_000, 58_000), workspace.Sessions.Single().Usage);
        Assert.Equal(AgentSessionStatus.Idle, workspace.Sessions.Single().Status);
        Assert.Equal(("Health check with tests", 52000, 200000),
            (workspace.Sessions.Single().Title, workspace.Sessions.Single().ContextTokens, workspace.Sessions.Single().ContextWindow));
        // Not running any more: no renaming.
        Assert.Equal(HttpStatusCode.Conflict, (await Daemon($"/api/worker/sessions/{session.Id}/title", token, new { title = "Late" })).StatusCode);
        Assert.Equal("foreman/s1", workspace.Checkouts.Single().Branch);

        var messages = await Read<List<MessageDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann));
        var agent = messages.First(m => m.Author.Kind == ActorKind.Agent);
        Assert.Equal(["Edit api/Program.cs"], agent.Steps);
        Assert.Equal(WorkerService.AgentName, agent.Author.Name);
    }

    [Fact]
    public async Task The_agent_reporting_done_is_a_signal_in_the_conversation_and_never_completes_the_session()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(token)).Jobs);

        Assert.Equal(HttpStatusCode.BadRequest, (await Daemon($"/api/worker/sessions/{session.Id}/done", token, new { summary = " " })).StatusCode);
        await Read<AgentMessageResultDto>(await Daemon($"/api/worker/sessions/{session.Id}/done", token, new { summary = "Health check added." }));
        await Daemon($"/api/worker/sessions/{session.Id}/finish", token, new { handledThrough = job.Messages[^1].Id, failed = false });

        // Idle, not completed: only an orchestrator completes a session.
        var reported = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Sessions.Single();
        Assert.Equal((AgentSessionStatus.Idle, true), (reported.Status, reported.DoneReported));
        var messages = await Read<List<MessageDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann));
        Assert.Equal(WorkerService.DoneReportPrefix + "Health check added.", messages.Single(m => m.Author.Kind == ActorKind.Agent).Text);

        // Not running any more: no report. And more work from a person makes the earlier report stale.
        Assert.Equal(HttpStatusCode.Conflict, (await Daemon($"/api/worker/sessions/{session.Id}/done", token, new { summary = "Late." })).StatusCode);
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "And a test." }));
        var asked = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Sessions.Single();
        Assert.Equal((AgentSessionStatus.Queued, false), (asked.Status, asked.DoneReported));
    }

    [Fact]
    public async Task A_stopped_session_has_its_worker_end_the_agent_and_goes_idle_with_nothing_left_to_run()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(token)).Jobs);
        Assert.Empty((await Poll(token, session.Id)).Stops ?? []);
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "And a test." }));

        var stopping = await Read<SessionDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/stop", ann));
        Assert.Equal((AgentSessionStatus.Running, true), (stopping.Status, stopping.Stopping));
        // The worker hears of it with its poll, while it still runs the session.
        Assert.Equal([session.Id], (await Poll(token, session.Id)).Stops!);

        Assert.Equal(HttpStatusCode.NoContent, (await Daemon($"/api/worker/sessions/{session.Id}/finish", token,
            new { handledThrough = job.Messages[^1].Id, failed = true, error = "killed", stopped = true })).StatusCode);
        var stopped = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Sessions.Single(s => s.Id == session.Id);
        Assert.Equal((AgentSessionStatus.Idle, false), (stopped.Status, stopped.Stopping));
        // The message sent during the turn will not run, and the stop is said in the conversation.
        Assert.Empty((await Poll(token)).Jobs);
        var messages = await Read<List<MessageDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann));
        Assert.Equal(WorkerService.StoppedText, messages[^1].Text);
    }

    [Fact]
    public async Task A_session_the_daemon_lost_on_a_restart_is_taken_up_again()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var (_, session) = await StartSession(ann);
        Assert.Single((await Poll(token)).Jobs);

        // The daemon restarted: it runs nothing.
        Assert.Equal(session.Id, Assert.Single((await Poll(token)).Jobs).SessionId);
    }

    [Fact]
    public async Task A_worker_gets_only_its_owners_sessions_and_a_failure_shows()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var bobsWorker = await Pair(bob, "bobs");
        var annsWorker = await Pair(ann, "anns");
        var (_, session) = await StartSession(ann);

        Assert.Empty((await Poll(bobsWorker)).Jobs);
        Assert.Equal(HttpStatusCode.Conflict, (await Daemon($"/api/worker/sessions/{session.Id}/messages", bobsWorker, new { text = "Hi" })).StatusCode);

        var job = Assert.Single((await Poll(annsWorker)).Jobs);
        await Daemon($"/api/worker/sessions/{session.Id}/finish", annsWorker, new { handledThrough = job.Messages[^1].Id, failed = true, error = "claude: command not found" });

        var workspace = await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann));
        Assert.Equal(AgentSessionStatus.Failed, workspace.Sessions.Single().Status);
        var messages = await Read<List<MessageDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann));
        Assert.Equal("claude: command not found", messages[^1].Text);

        // Writing again queues it for the same worker.
        await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "Try again." });
        Assert.Empty((await Poll(bobsWorker)).Jobs);
        Assert.Single((await Poll(annsWorker)).Jobs);
    }

    [Fact]
    public async Task The_daemons_processes_show_for_the_owner_who_can_stop_them()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var token = await Pair(ann);
        var (_, session) = await StartSession(ann);
        var processId = Guid.NewGuid();
        object Report(string status) => new
        {
            capacity = 2,
            running = Array.Empty<Guid>(),
            processes = new[]
            {
                new
                {
                    id = processId, sessionId = session.Id, name = "ui", command = "npm run dev", directory = "ui",
                    status, exitCode = (int?)null, ports = new[] { 5173, 5173, 0 },
                    output = new[] { "VITE v7.1.0  ready in 300 ms", "  Local:   http://localhost:5173/" },
                },
            },
        };

        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, Report("running")));
        var process = Assert.Single((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Processes);
        Assert.Equal((processId, session.Id, "ui", ProcessStatus.Running), (process.Id, process.SessionId, process.Name, process.Status));
        Assert.Equal([5173], process.Ports);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Processes);

        var path = $"/api/workers/{process.WorkerId}/processes/{processId}";
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, path, bob, new { action = "stop" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Ui(HttpMethod.Post, path, ann, new { action = "format c:" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, $"/api/workers/{process.WorkerId}/processes/{Guid.NewGuid()}", ann, new { action = "stop" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Ui(HttpMethod.Post, path, ann, new { action = "stop" })).StatusCode);

        // The daemon gets it with its next poll, once.
        var poll = await Read<PollResultDto>(await Daemon("/api/worker/poll", token, Report("running")));
        Assert.Equal(new ProcessCommandDto(processId, "stop"), Assert.Single(poll.Commands!));
        Assert.Empty((await Read<PollResultDto>(await Daemon("/api/worker/poll", token, Report("stopped")))).Commands!);
        Assert.Equal(ProcessStatus.Stopped, (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Processes.Single().Status);

        // A removed worker's processes go with it.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{process.WorkerId}", ann)).StatusCode);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Processes);
    }

    /* -------------------------------- limits ------------------------------ */

    private Task<HttpResponseMessage> SetLimit(string cookie, Guid workerId, int? maxSessions) =>
        Ui(HttpMethod.Put, $"/api/workers/{workerId}/max-sessions", cookie, new { maxSessions });

    private async Task<WorkerDto> Worker(string cookie, Guid id) =>
        (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cookie))).Workers.Single(w => w.Id == id);

    private Task<HttpResponseMessage> Finish(string token, WorkerJobDto job) =>
        Daemon($"/api/worker/sessions/{job.SessionId}/finish", token, new { handledThrough = job.Messages[^1].Id, failed = false });

    [Fact]
    public async Task The_owners_limit_keeps_sessions_beyond_it_queued_and_holds_from_the_next_poll()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var (project, _) = await StartSession(ann);
        for (var i = 0; i < 4; i++)
            await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = $"Task {i}." }));
        var workerId = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single().Id;

        // No limit set: the worker's own capacity holds (2, as the daemon asks).
        var first = (await Poll(token)).Jobs;
        Assert.Equal(2, first.Count);
        var worker = await Worker(ann, workerId);
        Assert.Equal(((int?)null, (int?)2, 2), (worker.MaxSessions, worker.WorkerCapacity, worker.ActiveSessions));

        // Lowered to 1: both running go on, nothing new starts, also when one finishes.
        Assert.Equal(1, (await Read<WorkerDto>(await SetLimit(ann, workerId, 1))).MaxSessions);
        Assert.Empty((await Poll(token, [.. first.Select(j => j.SessionId)])).Jobs);
        var sessions = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Sessions;
        Assert.Equal(2, sessions.Count(s => s.Status == AgentSessionStatus.Running));
        Assert.Equal(3, sessions.Count(s => s.Status == AgentSessionStatus.Queued));
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(token, first[0])).StatusCode);
        Assert.Empty((await Poll(token, first[1].SessionId)).Jobs);
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(token, first[1])).StatusCode);
        var one = Assert.Single((await Poll(token)).Jobs);

        // Raised to 3, more than the daemon asks for: two more at once.
        await Read<WorkerDto>(await SetLimit(ann, workerId, 3));
        Assert.Equal(2, (await Poll(token, one.SessionId)).Jobs.Count);
        worker = await Worker(ann, workerId);
        Assert.Equal(((int?)3, 3), (worker.MaxSessions, worker.ActiveSessions));

        // Back to the worker's own setting.
        Assert.Null((await Read<WorkerDto>(await SetLimit(ann, workerId, null))).MaxSessions);
    }

    [Fact]
    public async Task Only_a_workers_owner_sets_its_limit()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var carol = await SignIn("carol@example.com");
        await Pair(ann);
        var workerId = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single().Id;
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Game" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/workers/{workerId}", ann));

        Assert.Equal(HttpStatusCode.BadRequest, (await SetLimit(ann, workerId, 0)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SetLimit(ann, workerId, WorkerService.MaxCapacity + 1)).StatusCode);
        await Read<WorkerDto>(await SetLimit(ann, workerId, 4));

        // Bob sees the lent worker and its limit, but it is Ann's to set; Carol does not see it.
        Assert.Equal(4, (await Worker(bob, workerId)).MaxSessions);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetLimit(bob, workerId, 8)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetLimit(carol, workerId, 8)).StatusCode);
        Assert.Equal(4, (await Worker(ann, workerId)).MaxSessions);
    }

    /* ------------------------------- sharing ------------------------------ */

    [Fact]
    public async Task A_shared_project_is_worked_in_together_but_managed_by_its_owner()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var carol = await SignIn("carol@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Game" }));

        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "nobody@example.com" })).StatusCode);
        var shared = await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "BOB@example.com" }));
        Assert.Equal("bob@example.com", Assert.Single(shared.Members).Email);
        Assert.Equal(HttpStatusCode.Conflict, (await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" })).StatusCode);

        // Bob works in it, but does not manage it; Carol does not see it.
        var seen = Assert.Single((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Projects);
        Assert.False(seen.Mine);
        Assert.Equal("ann@example.com", seen.Owner.Email);
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", bob, new { url = "https://example.com/me/game.git" }));
        Assert.Equal(HttpStatusCode.Forbidden, (await Ui(HttpMethod.Put, $"/api/projects/{project.Id}", bob, new { name = "Mine now" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", bob, new { email = "carol@example.com" })).StatusCode);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", carol))).Projects);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", carol, new { url = "https://x/y.git" })).StatusCode);

        // Each runs their sessions on their own workers.
        var annsToken = await Pair(ann, "anns-box");
        var bobsToken = await Pair(bob, "bobs-box");
        var bobs = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, message = "Add a score." }));
        Assert.Empty((await Poll(annsToken)).Jobs);
        Assert.Equal(bobs.Id, Assert.Single((await Poll(bobsToken)).Jobs).SessionId);
        Assert.Contains(bobs.Id, (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Sessions.Select(s => s.Id));

        // Ann lends hers: then Bob's work may go there too, and Bob sees it, not to manage.
        var annsWorker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single(w => w.Mine).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/workers/{annsWorker}", bob)).StatusCode);
        var lending = await Read<ProjectDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/workers/{annsWorker}", ann));
        var share = Assert.Single(lending.SharedWorkers);
        Assert.Equal((annsWorker, true, "ann@example.com"), (share.WorkerId, share.AllMembers, share.Owner.Email));
        var lent = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Workers.Single(w => w.Id == annsWorker);
        Assert.Equal((false, "ann@example.com"), (lent.Mine, lent.Owner));
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Delete, $"/api/workers/{annsWorker}", bob)).StatusCode);
        var onAnns = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, workerId = annsWorker, message = "Add sound." }));
        Assert.Equal(onAnns.Id, Assert.Single((await Poll(annsToken)).Jobs).SessionId);

        // Taken back: Bob's session there lets go of it.
        await Read<ProjectDto>(await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}/workers/{annsWorker}", ann));
        var released = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Sessions.Single(s => s.Id == onAnns.Id);
        Assert.Null(released.WorkerId);
        Assert.Equal(AgentSessionStatus.Failed, released.Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, workerId = annsWorker, message = "Again." })).StatusCode);

        // Bob leaves.
        var bobId = shared.Members.Single().Id;
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}/members/{bobId}", bob)).StatusCode);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Projects);
    }

    /// <summary>Ann's project with Bob and Carol in it, one repository, and Ann's worker; Bob and Carol have none.</summary>
    private async Task<(string Ann, string Bob, string Carol, ProjectDto Project, Guid AnnsWorker, string AnnsToken)> SharedProject(string name = "Game")
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var carol = await SignIn("carol@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", ann, new { url = "https://example.com/me/game.git" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        project = await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "carol@example.com" }));
        var token = await Pair(ann, "anns-box");
        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single(w => w.Mine).Id;
        return (ann, bob, carol, project, worker, token);
    }

    private async Task<SessionDto> Start(string cookie, Guid projectId, string message, Guid? workerId = null) =>
        await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", cookie, new { projectId, workerId, message }));

    private async Task<ProjectDto> ProjectAs(string cookie, Guid projectId) =>
        (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cookie))).Projects.Single(p => p.Id == projectId);

    [Fact]
    public async Task By_default_a_worker_serves_only_its_owner()
    {
        var (ann, bob, _, project, annsWorker, annsToken) = await SharedProject();

        var bobs = await Start(bob, project.Id, "Add a score.");
        Assert.Empty((await Poll(annsToken)).Jobs);
        Assert.Equal(AgentSessionStatus.Queued, (await ProjectSessions(bob)).Single(s => s.Id == bobs.Id).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, workerId = annsWorker, message = "Hi." })).StatusCode);
        Assert.Empty((await ProjectAs(bob, project.Id)).UsableWorkers);
        Assert.Equal([annsWorker], (await ProjectAs(ann, project.Id)).UsableWorkers);
    }

    private async Task<IReadOnlyList<SessionDto>> ProjectSessions(string cookie) =>
        (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cookie))).Sessions;

    [Fact]
    public async Task A_worker_shared_with_named_members_serves_only_them()
    {
        var (ann, bob, carol, project, annsWorker, annsToken) = await SharedProject();
        var bobId = project.Members.Single(m => m.Email == "bob@example.com").Id;
        var carolId = project.Members.Single(m => m.Email == "carol@example.com").Id;
        var path = $"/api/projects/{project.Id}/workers/{annsWorker}";

        // Only its owner shares it, with people of the project, at least one.
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Put, path, bob, new { allMembers = false, members = new[] { bobId } })).StatusCode);
        var daveId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await Ui(HttpMethod.Put, path, ann, new { allMembers = false, members = new[] { daveId } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Ui(HttpMethod.Put, path, ann, new { allMembers = false, members = Array.Empty<Guid>() })).StatusCode);

        var shared = await Read<ProjectDto>(await Ui(HttpMethod.Put, path, ann, new { allMembers = false, members = new[] { bobId } }));
        var share = Assert.Single(shared.SharedWorkers);
        Assert.Equal((false, bobId), (share.AllMembers, Assert.Single(share.Members)));
        Assert.Equal([annsWorker], (await ProjectAs(bob, project.Id)).UsableWorkers);
        Assert.Empty((await ProjectAs(carol, project.Id)).UsableWorkers);

        // Carol's work waits for a worker of her own; Bob's goes to Ann's.
        var carols = await Start(carol, project.Id, "Add music.");
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, "/api/sessions", carol, new { projectId = project.Id, workerId = annsWorker, message = "Hi." })).StatusCode);
        Assert.Empty((await Poll(annsToken)).Jobs);
        var bobs = await Start(bob, project.Id, "Add a score.");
        Assert.Equal(bobs.Id, Assert.Single((await Poll(annsToken)).Jobs).SessionId);

        // Shared with Carol instead: Bob's session lets go of it, Carol's is taken up.
        shared = await Read<ProjectDto>(await Ui(HttpMethod.Put, path, ann, new { allMembers = false, members = new[] { carolId } }));
        Assert.Equal(carolId, Assert.Single(Assert.Single(shared.SharedWorkers).Members));
        var released = (await ProjectSessions(bob)).Single(s => s.Id == bobs.Id);
        Assert.Null(released.WorkerId);
        Assert.Equal(AgentSessionStatus.Failed, released.Status);
        Assert.Equal(carols.Id, Assert.Single((await Poll(annsToken, bobs.Id)).Jobs).SessionId);

        // Carol leaves: a share with her alone is with no one, so it goes.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}/members/{carolId}", carol)).StatusCode);
        Assert.Empty((await ProjectAs(ann, project.Id)).SharedWorkers);
        Assert.Null((await ProjectSessions(ann)).Single(s => s.Id == carols.Id).WorkerId);
    }

    [Fact]
    public async Task A_worker_shared_in_one_project_serves_no_other()
    {
        var (ann, bob, _, game, annsWorker, annsToken) = await SharedProject();
        var other = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Other" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{other.Id}/repositories", ann, new { url = "https://example.com/me/other.git" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{other.Id}/members", ann, new { email = "bob@example.com" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Put, $"/api/projects/{game.Id}/workers/{annsWorker}", ann));

        Assert.Equal([annsWorker], (await ProjectAs(bob, game.Id)).UsableWorkers);
        Assert.Empty((await ProjectAs(bob, other.Id)).UsableWorkers);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = other.Id, workerId = annsWorker, message = "Hi." })).StatusCode);
        var inOther = await Start(bob, other.Id, "Add a menu.");
        Assert.Empty((await Poll(annsToken)).Jobs);
        Assert.Equal(AgentSessionStatus.Queued, (await ProjectSessions(bob)).Single(s => s.Id == inOther.Id).Status);
    }

    [Fact]
    public async Task A_process_of_the_projects_own_folder_shows_for_every_member_and_no_one_else()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var cid = await SignIn("cid@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Game" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var token = await Pair(ann);
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Run it." }));
        var job = Assert.Single((await Poll(token)).Jobs);
        Assert.Equal(project.Id, job.ProjectId);
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new
        {
            capacity = 2,
            running = new[] { session.Id },
            processes = new[]
            {
                new
                {
                    id = Guid.NewGuid(), projectId = (Guid?)project.Id, sessionId = (Guid?)null, name = "tool", command = "python serve.py", directory = ".",
                    status = "running", exitCode = (int?)null, ports = new[] { 8000 }, output = Array.Empty<string>(),
                },
                // Of neither a project nor a session: left out.
                new
                {
                    id = Guid.NewGuid(), projectId = (Guid?)null, sessionId = (Guid?)null, name = "stray", command = "x", directory = ".",
                    status = "running", exitCode = (int?)null, ports = Array.Empty<int>(), output = Array.Empty<string>(),
                },
            },
        }));

        var process = Assert.Single((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Processes);
        Assert.Equal((project.Id, (Guid?)null, "tool"), (process.ProjectId, process.SessionId, process.Name));
        Assert.Equal(process.Id, Assert.Single((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob))).Processes).Id);
        Assert.Equal(HttpStatusCode.Redirect, (await Ui(HttpMethod.Get, $"/api/forward/open?worker={process.WorkerId}&port=8000", bob)).StatusCode);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cid))).Processes);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/forward/open?worker={process.WorkerId}&port=8000", cid)).StatusCode);
    }

    [Fact]
    public async Task A_member_opens_only_the_projects_apps_on_anothers_worker()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Game" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var token = await Pair(ann);
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Run it." }));
        await Poll(token);
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new
        {
            capacity = 2,
            running = new[] { session.Id },
            processes = new[]
            {
                new
                {
                    id = Guid.NewGuid(), sessionId = session.Id, name = "game", command = "npm run dev", directory = ".",
                    status = "running", exitCode = (int?)null, ports = new[] { 5173 }, output = Array.Empty<string>(),
                },
            },
        }));

        var workspace = await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", bob));
        var process = Assert.Single(workspace.Processes);
        Assert.Equal(HttpStatusCode.Redirect, (await Ui(HttpMethod.Get, $"/api/forward/open?worker={process.WorkerId}&port=5173", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/forward/open?worker={process.WorkerId}&port=22", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await Ui(HttpMethod.Get, $"/api/forward/open?worker={process.WorkerId}&port=22", ann)).StatusCode);
        // Bob may stop it, as Ann may.
        Assert.Equal(HttpStatusCode.Accepted,
            (await Ui(HttpMethod.Post, $"/api/workers/{process.WorkerId}/processes/{process.Id}", bob, new { action = "stop" })).StatusCode);
    }

    /* ------------------------- subscription usage -------------------------- */

    private static object Usage(DateTimeOffset at, double session = 28) => new
    {
        windows = new object[]
        {
            new { kind = "session", percent = session, resetsAt = at.AddHours(4), severity = "normal", observedAt = at },
            new { kind = "weekly_scoped", model = "Fable", percent = 18, resetsAt = at.AddDays(3), observedAt = at },
        },
        checkedAt = at,
        extraUsage = false,
    };

    [Fact]
    public async Task Usage_goes_to_the_workers_owner_and_nobody_else()
    {
        var ann = await SignIn();
        var bob = await SignIn("bob@example.com");
        var annsToken = await Pair(ann, "anns-box");
        await Pair(bob, "bobs-box");
        var now = _factory.Clock.GetUtcNow();

        // Before a report: the worker, without usage.
        var none = Assert.Single(await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", ann)));
        Assert.Null(none.Usage);

        await Read<PollResultDto>(await Daemon("/api/worker/poll", annsToken, new { capacity = 2, usage = Usage(now) }));
        var mine = Assert.Single(await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", ann)));
        Assert.Equal("anns-box", mine.WorkerName);
        Assert.Equal(["session", "weekly_scoped"], mine.Usage!.Windows.Select(w => w.Kind));
        Assert.Equal((28.0, "normal"), (mine.Usage.Windows[0].Percent, mine.Usage.Windows[0].Severity));
        Assert.Equal("Fable", mine.Usage.Windows[1].Model);
        Assert.False(mine.Usage.ExtraUsage);

        // A poll without usage (an older daemon) leaves it as it was.
        await Poll(annsToken);
        Assert.NotNull(Assert.Single(await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", ann))).Usage);

        // Lent to a project Bob is in: Bob runs sessions on it, but its usage is Ann's account.
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Game" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        await Read<ProjectDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/workers/{mine.WorkerId}", ann));
        var bobs = await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", bob));
        Assert.Equal("bobs-box", Assert.Single(bobs).WorkerName);
        Assert.Null(bobs[0].Usage);
        var workspace = await (await Ui(HttpMethod.Get, "/api/workspace", bob)).Content.ReadAsStringAsync();
        Assert.Contains("anns-box", workspace);
        Assert.DoesNotContain("Fable", workspace);
        Assert.DoesNotContain("percent", workspace, StringComparison.OrdinalIgnoreCase);

        // Removed: gone with it.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{mine.WorkerId}", ann)).StatusCode);
        Assert.Empty(await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", ann)));
    }

    [Fact]
    public async Task A_daemons_usage_report_is_kept_within_bounds()
    {
        var ann = await SignIn();
        var token = await Pair(ann);
        var now = _factory.Clock.GetUtcNow();
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new
        {
            capacity = 2,
            usage = new
            {
                windows = new object[]
                {
                    new { kind = "session", percent = 140, observedAt = now.AddDays(1), severity = "<b>bad</b>" },
                    new { kind = "Not A Kind!", percent = 10, observedAt = now },
                    new { kind = "weekly_all", percent = -5, observedAt = now },
                },
                checkedAt = now.AddYears(1),
                problem = "no such <problem>",
            },
        }));
        var usage = Assert.Single(await Read<List<WorkerUsageDto>>(await Ui(HttpMethod.Get, "/api/workers/usage", ann))).Usage!;
        Assert.Equal(["session", "weekly_all"], usage.Windows.Select(w => w.Kind));
        Assert.Equal([100.0, 0.0], usage.Windows.Select(w => w.Percent));
        Assert.Null(usage.Windows[0].Severity);
        Assert.Equal(now, usage.Windows[0].ObservedAt);
        Assert.Equal(now, usage.CheckedAt);
        Assert.Null(usage.Problem);
    }
}
