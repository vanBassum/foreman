using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>Opening a session's checkout, or the project's environment, in VS Code on its worker.</summary>
public sealed class VsCodeTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public VsCodeTests() => _client = _factory.CreateClient();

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

    private async Task<string> Pair(string cookie)
    {
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name = "desk" }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, new { })).StatusCode);
        return (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
    }

    private async Task<PollResultDto> Poll(string token, object[]? environments = null) =>
        await Read<PollResultDto>(await Daemon("/api/worker/poll", token, new { capacity = 2, running = Array.Empty<Guid>(), environments }));

    private async Task<ProjectDto> Project(string cookie, string name)
    {
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", cookie, new { name }));
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "https://example.com/me/api.git" }));
        return project;
    }

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task The_owner_of_the_worker_opens_the_session_checkout_and_is_warned_while_its_agent_works()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var eve = await SignIn("eve@example.com");
        var token = await Pair(ann);
        var project = await Project(ann, "Foreman");
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Go." }));
        var path = $"/api/sessions/{session.Id}/vscode";

        Assert.Equal("session_has_no_checkout", await Refusal(await Ui(HttpMethod.Get, path, ann), HttpStatusCode.Conflict));

        var job = Assert.Single((await Poll(token)).Jobs);
        await Read<CheckoutDto>(await Daemon($"/api/worker/sessions/{session.Id}/checkout", token,
            new { path = @"C:\Users\Ann Smith\foreman-work\foreman\ab12cd34", branch = "foreman/ab12cd34" }));

        var open = await Read<VsCodeDto>(await Ui(HttpMethod.Get, path, ann));
        Assert.Equal(("desk", true), (open.WorkerName, open.WorkerOnline));
        Assert.Equal(@"C:\Users\Ann Smith\foreman-work\foreman\ab12cd34", open.Folder);
        Assert.Equal(@"C:\Users\Ann Smith\foreman-work\foreman\ab12cd34.code-workspace", open.WorkspaceFile);
        Assert.Equal("vscode://file/C:/Users/Ann%20Smith/foreman-work/foreman/ab12cd34.code-workspace?windowId=_blank", open.Uri);
        Assert.Equal(VsCodeWarning.AgentActive, open.Warning);

        await Daemon($"/api/worker/sessions/{session.Id}/finish", token, new { handledThrough = job.Messages[^1].Id, failed = false });
        Assert.Null((await Read<VsCodeDto>(await Ui(HttpMethod.Get, path, ann))).Warning);

        // In the project, but not at the worker's machine; not in the project at all.
        Assert.Equal("worker_owner_only", await Refusal(await Ui(HttpMethod.Get, path, bob), HttpStatusCode.Forbidden));
        Assert.Equal("session_not_found", await Refusal(await Ui(HttpMethod.Get, path, eve), HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task The_environment_opens_where_its_worker_reported_its_folder()
    {
        var ann = await SignIn("ann@example.com");
        var token = await Pair(ann);
        var project = await Project(ann, "Game");
        var path = $"/api/projects/{project.Id}/environment/vscode";

        Assert.Equal("environment_has_no_worker", await Refusal(await Ui(HttpMethod.Get, path, ann), HttpStatusCode.Conflict));

        var worker = (await Read<WorkspaceDto>(await Ui(HttpMethod.Get, "/api/workspace", ann))).Workers.Single();
        await Read<EnvironmentDto>(await Ui(HttpMethod.Put, $"/api/projects/{project.Id}/environment/worker", ann, new { workerId = worker.Id }));
        var spec = Assert.Single((await Poll(token)).Environments!);
        Assert.Equal("environment_folder_unknown", await Refusal(await Ui(HttpMethod.Get, path, ann), HttpStatusCode.Conflict));

        object Report(string state) => new
        {
            projectId = spec.ProjectId,
            generation = spec.Generation,
            state,
            folder = @"D:\work\game\main",
            repositories = spec.Repositories.Select(r => new { id = r.Id, commit = "c1", @ref = r.Ref }).ToArray(),
        };
        await Poll(token, [Report("applying")]);
        var switching = await Read<VsCodeDto>(await Ui(HttpMethod.Get, path, ann));
        Assert.Equal(("vscode://file/D:/work/game/main.code-workspace?windowId=_blank", VsCodeWarning.EnvironmentSwitching), (switching.Uri, switching.Warning));

        await Poll(token, [Report("running")]);
        var open = await Read<VsCodeDto>(await Ui(HttpMethod.Get, path, ann));
        Assert.Equal((@"D:\work\game\main", @"D:\work\game\main.code-workspace", (VsCodeWarning?)null), (open.Folder, open.WorkspaceFile, open.Warning));
    }

    [Theory]
    [InlineData(@"C:\work\p\ab12cd34.code-workspace", "vscode://file/C:/work/p/ab12cd34.code-workspace")]
    [InlineData(@"c:\a b\#1\100%\x.code-workspace", "vscode://file/c:/a%20b/%231/100%25/x.code-workspace")]
    [InlineData("/home/ann/foreman-work/p/main.code-workspace", "vscode://file/home/ann/foreman-work/p/main.code-workspace")]
    [InlineData(@"\\server\share\x.code-workspace", null)]
    [InlineData(@"work\x.code-workspace", null)]
    [InlineData(@"C:\work\..\x.code-workspace", null)]
    public void A_link_encodes_every_part_of_an_absolute_path(string path, string? uri) =>
        Assert.Equal(uri, VsCodeLinks.FileUri(path));
}
