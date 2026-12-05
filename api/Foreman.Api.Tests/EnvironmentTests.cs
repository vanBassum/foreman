using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>A project's development environment: what it should run, and its worker carrying that out.</summary>
public sealed class EnvironmentTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public EnvironmentTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private async Task<string> SignIn(string email) => await _factory.SignIn(await _factory.CreateUser(email));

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

    private async Task<string> Pair(string cookie, string name = "dev-01")
    {
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, new { })).StatusCode);
        return (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
    }

    private async Task<PollResultDto> Poll(string token, object[]? environments = null, Guid[]? running = null) =>
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new { capacity = 2, running = running ?? [], environments }));

    private async Task<ProjectDto> Project(string cookie)
    {
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name = "Game" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/ui.git" }));
        return project;
    }

    private async Task<EnvironmentDto> Environment(string cookie, Guid projectId) =>
        await Read<EnvironmentDto>(await Ui(HttpMethod.Get, $"/api/projects/{projectId}/environment", cookie));

    private static object Report(EnvironmentSpecDto spec, string state, string? error = null, Func<EnvironmentRepositorySpecDto, string?>? @ref = null) => new
    {
        projectId = spec.ProjectId,
        generation = spec.Generation,
        state,
        error,
        repositories = spec.Repositories.Select(r => new { id = r.Id, commit = $"c-{r.Name}", @ref = @ref is null ? r.Ref : @ref(r) }).ToArray(),
    };

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task The_environment_goes_to_its_worker_which_carries_out_every_change()
    {
        var ann = await SignIn("ann@example.com");
        var project = await Project(ann);
        var token = await Pair(ann);
        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single();

        // Nothing set: no worker runs it.
        var none = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Environments.Single();
        Assert.Equal((EnvironmentStatus.None, 0), (none.Status, none.Generation));
        Assert.Equal(["api", "ui"], none.Repositories.Select(r => r.Name));
        Assert.Empty((await Poll(token)).Environments!);

        // A worker and a process: the worker gets it at its next poll.
        Assert.Equal("worker_not_found", await Refusal(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = Guid.NewGuid() }),
            HttpStatusCode.NotFound));
        await Read<EnvironmentDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = worker.Id }));
        var set = await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/processes", ann,
            new { name = "ui", command = "npm run dev", directory = "ui\\" }));
        Assert.Equal(("ui", "ui"), (Assert.Single(set.Processes).Name, set.Processes[0].Directory));
        Assert.Equal(EnvironmentStatus.Waiting, set.Status);
        Assert.Equal("process_not_found", await Refusal(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/processes/{Guid.NewGuid()}", ann,
            new { name = "x", command = "y" }), HttpStatusCode.NotFound));
        Assert.Equal("directory_invalid", await Refusal(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/processes", ann,
            new { name = "api", command = "dotnet run", directory = "../elsewhere" }), HttpStatusCode.BadRequest));

        var spec = Assert.Single((await Poll(token)).Environments!);
        Assert.Equal((project.Id, "Game", set.Generation), (spec.ProjectId, spec.ProjectName, spec.Generation));
        Assert.Equal(new EnvironmentProcessSpecDto("ui", "npm run dev", "ui"), Assert.Single(spec.Processes));
        Assert.All(spec.Repositories, r => Assert.Null(r.Ref));

        // Switching: it shows as applying until the worker reports the generation running.
        await Poll(token, [Report(spec, "running")]);
        Assert.Equal(EnvironmentStatus.Running, (await Environment(ann, project.Id)).Status);
        var api = spec.Repositories.Single(r => r.Name == "api");
        var ran = await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { @ref = "feature/x", repositoryId = api.Id }));
        Assert.Equal(EnvironmentStatus.Applying, ran.Status);
        Assert.Equal(["feature/x", null], ran.Repositories.Select(r => r.Ref));
        Assert.Equal("ref_invalid", await Refusal(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { @ref = "--upload-pack=x" }),
            HttpStatusCode.BadRequest));

        var next = Assert.Single((await Poll(token, [Report(spec, "running")])).Environments!);
        Assert.Equal(ran.Generation, next.Generation);
        Assert.Equal("feature/x", next.Repositories.Single(r => r.Id == api.Id).Ref);
        await Poll(token, [Report(next, "running")]);
        var running = await Environment(ann, project.Id);
        Assert.Equal(EnvironmentStatus.Running, running.Status);
        Assert.Equal("c-api", running.Repositories.Single(r => r.Id == api.Id).Commit);

        // Taking its worker away: the worker no longer gets it.
        await Read<EnvironmentDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = (Guid?)null }));
        Assert.Empty((await Poll(token)).Environments!);
        Assert.Equal(EnvironmentStatus.None, (await Environment(ann, project.Id)).Status);
    }

    [Fact]
    public async Task A_failed_switch_sets_the_environment_to_what_runs_without_trying_again()
    {
        var ann = await SignIn("ann@example.com");
        var project = await Project(ann);
        var token = await Pair(ann);
        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single();
        await Read<EnvironmentDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = worker.Id }));
        await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { @ref = "main" }));
        var good = Assert.Single((await Poll(token)).Environments!);
        await Poll(token, [Report(good, "running")]);

        await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { @ref = "broken" }));
        var bad = Assert.Single((await Poll(token)).Environments!);
        Assert.All(bad.Repositories, r => Assert.Equal("broken", r.Ref));

        // The worker went back to main.
        var after = Assert.Single((await Poll(token, [Report(bad, "failed", "The process ui stopped with exit code 1.", _ => "main")])).Environments!);
        Assert.Equal(bad.Generation, after.Generation);
        var environment = await Environment(ann, project.Id);
        Assert.Equal(EnvironmentStatus.Failed, environment.Status);
        Assert.Contains("exit code 1", environment.Error);
        Assert.All(environment.Repositories, r => Assert.Equal("main", r.Ref));
        Assert.All(Assert.Single((await Poll(token, [Report(bad, "failed", "x", _ => "main")])).Environments!).Repositories, r => Assert.Equal("main", r.Ref));

        // The next change that runs clears the error.
        var refreshed = await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/refresh", ann));
        Assert.Equal(bad.Generation + 1, refreshed.Generation);
        var fresh = Assert.Single((await Poll(token)).Environments!);
        await Poll(token, [Report(fresh, "running")]);
        Assert.Null((await Environment(ann, project.Id)).Error);
    }

    [Fact]
    public async Task A_sessions_agent_adds_processes_and_runs_its_branch_on_its_own_worker()
    {
        var ann = await SignIn("ann@example.com");
        var project = await Project(ann);
        var token = await Pair(ann);
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Build it." }));
        var job = Assert.Single((await Poll(token)).Jobs);

        // No branch yet: nothing to run.
        Assert.Equal(HttpStatusCode.Conflict, (await Daemon($"/api/worker/sessions/{session.Id}/environment/run", token, new { })).StatusCode);
        await Read<CheckoutDto>(await Daemon($"/api/worker/sessions/{session.Id}/checkout", token, new { path = "/work/game/abcd1234", branch = "foreman/abcd1234" }));

        var host = await Read<EnvironmentHostDto>(await Daemon($"/api/worker/sessions/{session.Id}/environment/processes", token,
            new { name = "api", command = "dotnet run", directory = "api" }));
        Assert.True(host.Here);
        var ran = await Read<EnvironmentHostDto>(await Daemon($"/api/worker/sessions/{session.Id}/environment/run", token, new { }));
        Assert.True(ran.Generation > host.Generation);

        var spec = Assert.Single((await Poll(token, running: [job.SessionId])).Environments!);
        Assert.Equal(ran.Generation, spec.Generation);
        Assert.All(spec.Repositories, r => Assert.Equal("foreman/abcd1234", r.Ref));
        Assert.Equal("api", Assert.Single(spec.Processes).Name);

        // The UI runs a session's branch by the session.
        await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { }));
        Assert.All((await Environment(ann, project.Id)).Repositories, r => Assert.Null(r.Ref));
        var bySession = await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", ann, new { sessionId = session.Id }));
        Assert.All(bySession.Repositories, r => Assert.Equal("foreman/abcd1234", r.Ref));
    }

    [Fact]
    public async Task Only_the_projects_people_see_and_change_its_environment_and_removing_its_process_takes_it_out()
    {
        var ann = await SignIn("ann@example.com");
        var cid = await SignIn("cid@example.com");
        var project = await Project(ann);
        var token = await Pair(ann);
        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single();
        await Read<EnvironmentDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = worker.Id }));
        await Read<EnvironmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/processes", ann, new { name = "ui", command = "npm run dev" }));

        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/projects/{project.Id}/environment", cid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/environment/run", cid, new { @ref = "x" })).StatusCode);
        Assert.Empty((await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cid))).Environments);
        // Cid's own worker is not one the project may run on.
        var cidToken = await Pair(cid, "cid-01");
        var cidWorker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", cid))).Workers.Single();
        Assert.Equal(HttpStatusCode.NotFound,
            (await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = cidWorker.Id })).StatusCode);
        Assert.Empty((await Poll(cidToken)).Environments!);

        // The worker reports the process; removing it in the UI takes it out of the environment.
        var spec = Assert.Single((await Poll(token)).Environments!);
        var processId = Guid.NewGuid();
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new
        {
            capacity = 2,
            running = Array.Empty<Guid>(),
            processes = new[]
            {
                new
                {
                    id = processId, projectId = (Guid?)project.Id, sessionId = (Guid?)null, name = "ui", command = "npm run dev", directory = ".",
                    status = "running", exitCode = (int?)null, ports = new[] { 5173 }, output = Array.Empty<string>(),
                },
            },
            environments = new[] { Report(spec, "running") },
        }));
        Assert.Equal(HttpStatusCode.Accepted,
            (await Ui(HttpMethod.Post, $"/api/workers/{worker.Id}/processes/{processId}", ann, new { action = "remove" })).StatusCode);
        var after = await Environment(ann, project.Id);
        Assert.Empty(after.Processes);
        Assert.Equal(spec.Generation + 1, after.Generation);
    }
}
