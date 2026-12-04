using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>Projects and sessions as the UI uses them, over /api.</summary>
public sealed class WorkspaceTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public WorkspaceTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private async Task<string> SignIn(string email = "ann@example.com") =>
        await _factory.SignIn(await _factory.CreateUser(email));

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string cookie, object? json = null) =>
        await _client.SendAsync(_factory.Request(method, path, cookie, json: json));

    private async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private async Task<ProjectDto> CreateProject(string cookie, string name = "Foreman") =>
        await Read<ProjectDto>(await Send(HttpMethod.Post, "/api/projects", cookie, new { name }));

    [Fact]
    public async Task The_workspace_needs_a_signed_in_user()
    {
        var response = await _client.GetAsync("/api/workspace");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_project_name_is_required_and_unique()
    {
        var cookie = await SignIn();
        await CreateProject(cookie, "Foreman");

        var empty = await Send(HttpMethod.Post, "/api/projects", cookie, new { name = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("name_required", await empty.Content.ReadAsStringAsync());

        var twice = await Send(HttpMethod.Post, "/api/projects", cookie, new { name = "foreman" });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Contains("name_in_use", await twice.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_new_session_is_queued_with_its_first_message()
    {
        var ann = await SignIn("ann@example.com");
        var project = await CreateProject(ann);

        var session = await Read<SessionDto>(await Send(HttpMethod.Post, "/api/sessions", ann, new
        {
            projectId = project.Id,
            message = "Implement the worker registration flow.\nWith tests.",
        }));
        Assert.Equal(AgentSessionStatus.Queued, session.Status);
        Assert.Equal("Implement the worker registration flow.", session.Title);
        Assert.Equal(new ActorDto(ActorKind.User, Name: "ann@example.com"), session.StartedBy);

        var workspace = await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", ann));
        Assert.Equal(session.Id, Assert.Single(workspace.Sessions).Id);

        var reply = await Read<MessageDto>(await Send(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "Also the handshake." }));
        var messages = await Read<List<MessageDto>>(await Send(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann));
        Assert.Equal(["Implement the worker registration flow.\nWith tests.", "Also the handshake."], messages.Select(m => m.Text));

        var since = await Read<List<MessageDto>>(await Send(HttpMethod.Get, $"/api/sessions/{session.Id}/messages?after={messages[0].Id}", ann));
        Assert.Equal(reply.Id, Assert.Single(since).Id);
    }

    [Fact]
    public async Task Projects_and_their_sessions_are_private_to_their_owner()
    {
        var ann = await SignIn("ann@example.com");
        var project = await CreateProject(ann, "Foreman");
        var session = await Read<SessionDto>(await Send(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Go." }));

        var bob = await SignIn("bob@example.com");
        var workspace = await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", bob));
        Assert.Empty(workspace.Projects);
        Assert.Empty(workspace.Sessions);

        // Someone else's is not found, as if it did not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", bob, new { text = "Hi" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/sessions/{session.Id}/answer", bob, new { approve = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, message = "Go." })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/api/projects/{project.Id}", bob, new { name = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/api/projects/{project.Id}", bob)).StatusCode);

        // Names are unique per owner only.
        await CreateProject(bob, "Foreman");
        Assert.Single((await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", ann))).Projects);
        Assert.Single((await Read<List<MessageDto>>(await Send(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann))));
    }

    [Fact]
    public async Task Someone_elses_worker_is_refused()
    {
        var cookie = await SignIn("ann@example.com");
        var project = await CreateProject(cookie);
        var bob = await _factory.CreateUser("bob@example.com");
        var worker = await Seed(db =>
        {
            var w = new Worker { Id = Guid.CreateVersion7(), OwnerUserId = bob.Id, Name = "dev-01", TokenHash = new byte[32] };
            db.Workers.Add(w);
            return w.Id;
        });

        var response = await Send(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, workerId = worker, message = "Go." });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("worker_not_found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_project_has_several_repositories_named_after_their_url()
    {
        var cookie = await SignIn();
        var project = await CreateProject(cookie);

        var api = await Read<RepositoryDto>(await Send(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { url = "git@github.com:me/foreman-api.git" }));
        var ui = await Read<RepositoryDto>(await Send(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { name = "ui", url = "https://github.com/me/foreman-ui" }));
        Assert.Equal("foreman-api", api.Name);

        var twice = await Send(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { name = "UI", url = "x" });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        var badName = await Send(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { name = "../etc", url = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, badName.StatusCode);
        var option = await Send(HttpMethod.Post, $"/api/projects/{project.Id}/repositories", cookie, new { name = "evil", url = "--upload-pack=touch /tmp/x" });
        Assert.Equal(HttpStatusCode.BadRequest, option.StatusCode);

        var workspace = await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", cookie));
        Assert.Equal(["foreman-api", "ui"], workspace.Projects.Single().Repositories.Select(r => r.Name));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/repositories/{ui.Id}", cookie)).StatusCode);
        var bob = await SignIn("bob@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/api/repositories/{api.Id}", bob)).StatusCode);
    }

    [Fact]
    public async Task Answering_an_approval_lets_the_agent_go_on()
    {
        var cookie = await SignIn();
        var project = await CreateProject(cookie);
        var session = await Read<SessionDto>(await Send(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Migrate." }));

        var notWaiting = await Send(HttpMethod.Post, $"/api/sessions/{session.Id}/answer", cookie, new { approve = true });
        Assert.Equal(HttpStatusCode.Conflict, notWaiting.StatusCode);

        await Seed(db =>
        {
            var s = db.AgentSessions.Single(x => x.Id == session.Id);
            s.Status = AgentSessionStatus.Waiting;
            s.WaitKind = WaitKind.Approval;
            s.WaitText = "Run dotnet ef database update";
            return s.Id;
        });
        var workspace = await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", cookie));
        Assert.Equal(new WaitDto(WaitKind.Approval, "Run dotnet ef database update"), workspace.Sessions[0].Waiting);

        var answered = await Read<SessionDto>(await Send(HttpMethod.Post, $"/api/sessions/{session.Id}/answer", cookie, new { approve = false }));
        Assert.Equal(AgentSessionStatus.Running, answered.Status);
        Assert.Null(answered.Waiting);
        var messages = await Read<List<MessageDto>>(await Send(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", cookie));
        Assert.Equal("Denied.", messages[^1].Text);
    }

    [Fact]
    public async Task Deleting_a_project_takes_its_sessions_along()
    {
        var cookie = await SignIn();
        var project = await CreateProject(cookie);
        await Send(HttpMethod.Post, "/api/sessions", cookie, new { projectId = project.Id, message = "Go." });

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/projects/{project.Id}", cookie)).StatusCode);

        var workspace = await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", cookie));
        Assert.Empty(workspace.Projects);
        Assert.Empty(workspace.Sessions);
    }

    [Theory]
    [InlineData("Short title", "Short title")]
    [InlineData("Make the world generator deterministic so that every seed gives the same world", "Make the world generator deterministic so that every seed…")]
    public void A_long_first_line_is_cut_at_a_word(string message, string title) =>
        Assert.Equal(title, WorkspaceService.DeriveTitle(message));

    private async Task<T> Seed<T>(Func<ForemanDbContext, T> change)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var result = change(db);
        await db.SaveChangesAsync();
        return result;
    }
}
