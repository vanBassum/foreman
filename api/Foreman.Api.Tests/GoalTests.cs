using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>A project's goals, and the sessions that work towards them, as the UI uses them.</summary>
public sealed class GoalTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public GoalTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private async Task<string> SignIn(string email) => await _factory.SignIn(await _factory.CreateUser(email));

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string cookie, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, json: json));

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private async Task<ProjectDto> CreateProject(string cookie, string name) =>
        await Read<ProjectDto>(await Send(HttpMethod.Post, "/api/projects", cookie, new { name }));

    private async Task<GoalDto> CreateGoal(string cookie, Guid projectId, string title, string? description = null, string? status = null) =>
        await Read<GoalDto>(await Send(HttpMethod.Post, $"/api/projects/{projectId}/goals", cookie, new { title, description, status }));

    private async Task<SessionDto> StartSession(string cookie, Guid projectId, Guid? goalId = null, string message = "Go.") =>
        await Read<SessionDto>(await Send(HttpMethod.Post, "/api/sessions", cookie, new { projectId, goalId, message }));

    private async Task<WorkspaceDto> Workspace(string cookie) =>
        await Read<WorkspaceDto>(await Send(HttpMethod.Get, "/api/workspace", cookie));

    [Fact]
    public async Task A_goal_is_made_changed_and_listed_with_its_status()
    {
        var ann = await SignIn("ann@example.com");
        var project = await CreateProject(ann, "Foreman");

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, $"/api/projects/{project.Id}/goals", ann, new { title = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Send(HttpMethod.Post, $"/api/projects/{project.Id}/goals", ann, new { title = new string('x', Goal.TitleMaxLength + 1) })).StatusCode);

        var goal = await CreateGoal(ann, project.Id, " Goals in Foreman ", "Per project.");
        Assert.Equal(("Goals in Foreman", "Per project.", GoalStatus.Open), (goal.Title, goal.Description, goal.Status));
        Assert.Equal(ActorKind.User, goal.CreatedBy.Kind);
        Assert.Equal(0, goal.Sessions.Total);

        // Only what is given changes; an empty description clears it.
        var started = await Read<GoalDto>(await Send(HttpMethod.Put, $"/api/goals/{goal.Id}", ann, new { status = "inProgress" }));
        Assert.Equal(("Goals in Foreman", "Per project.", GoalStatus.InProgress), (started.Title, started.Description, started.Status));
        var cleared = await Read<GoalDto>(await Send(HttpMethod.Put, $"/api/goals/{goal.Id}", ann, new { title = "Goals", description = "" }));
        Assert.Equal(("Goals", "", GoalStatus.InProgress), (cleared.Title, cleared.Description, cleared.Status));

        // Still to reach first: in progress, then open, then done and cancelled.
        var done = await CreateGoal(ann, project.Id, "Sharing", status: "done");
        var open = await CreateGoal(ann, project.Id, "Approvals");
        var cancelled = await CreateGoal(ann, project.Id, "Sprints", status: "cancelled");
        Assert.Equal([goal.Id, open.Id, done.Id, cancelled.Id], (await Workspace(ann)).Goals.Select(g => g.Id));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/goals/{cancelled.Id}", ann)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/goals/{cancelled.Id}", ann)).StatusCode);
    }

    [Fact]
    public async Task Sessions_work_towards_a_goal_and_show_its_progress()
    {
        var ann = await SignIn("ann@example.com");
        var project = await CreateProject(ann, "Foreman");
        var other = await CreateProject(ann, "Other");
        var goal = await CreateGoal(ann, project.Id, "Goals");
        var elsewhere = await CreateGoal(ann, other.Id, "Elsewhere");

        // An existing session, without a goal, stays as it is.
        var before = await StartSession(ann, project.Id);
        Assert.Null(before.GoalId);

        var first = await StartSession(ann, project.Id, goal.Id);
        Assert.Equal(goal.Id, first.GoalId);
        // A goal of another project is not this session's to work towards.
        Assert.Equal(HttpStatusCode.NotFound,
            (await Send(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, goalId = elsewhere.Id, message = "Go." })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/api/sessions/{before.Id}/goal", ann, new { goalId = elsewhere.Id })).StatusCode);

        var linked = await Read<SessionDto>(await Send(HttpMethod.Put, $"/api/sessions/{before.Id}/goal", ann, new { goalId = goal.Id }));
        Assert.Equal(goal.Id, linked.GoalId);

        var detail = await Read<GoalDetailDto>(await Send(HttpMethod.Get, $"/api/goals/{goal.Id}", ann));
        Assert.Equal(new GoalSessionsDto(2, 2, 0, 0, 0, 0, 0), detail.Goal.Sessions);
        Assert.Equal(new[] { first.Id, before.Id }.Order(), detail.Sessions.Select(s => s.Id).Order());
        // Progress is what the sessions do; the goal's status is what people set.
        Assert.Equal(GoalStatus.Open, detail.Goal.Status);

        var unlinked = await Read<SessionDto>(await Send(HttpMethod.Put, $"/api/sessions/{before.Id}/goal", ann, new { goalId = (Guid?)null }));
        Assert.Null(unlinked.GoalId);
        Assert.Equal(1, (await Workspace(ann)).Goals.Single(g => g.Id == goal.Id).Sessions.Total);

        // Deleting the goal leaves its sessions, without it.
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/goals/{goal.Id}", ann)).StatusCode);
        var workspace = await Workspace(ann);
        Assert.Null(workspace.Sessions.Single(s => s.Id == first.Id).GoalId);
        Assert.Equal(2, workspace.Sessions.Count(s => s.ProjectId == project.Id));

        // Deleting the project takes its goals along.
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/projects/{other.Id}", ann)).StatusCode);
        Assert.Empty((await Workspace(ann)).Goals);
    }

    [Fact]
    public async Task Everyone_in_a_project_works_with_its_goals_and_no_one_else_sees_them()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var carol = await SignIn("carol@example.com");
        var project = await CreateProject(ann, "Game");
        await Read<ProjectDto>(await Send(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var goal = await CreateGoal(ann, project.Id, "Sound");

        // Bob, a member, does all of it, as with the project's sessions.
        Assert.Equal(goal.Id, Assert.Single((await Workspace(bob)).Goals).Id);
        var bobs = await CreateGoal(bob, project.Id, "Score");
        await Read<GoalDto>(await Send(HttpMethod.Put, $"/api/goals/{goal.Id}", bob, new { status = "done" }));
        var session = await StartSession(bob, project.Id, bobs.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/goals/{bobs.Id}", bob)).StatusCode);

        // Carol is not in it: for her none of it exists.
        Assert.Empty((await Workspace(carol)).Goals);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/goals/{goal.Id}", carol)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/api/goals/{goal.Id}", carol, new { status = "open" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/api/goals/{goal.Id}", carol)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/projects/{project.Id}/goals", carol, new { title = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, $"/api/sessions/{session.Id}/goal", carol, new { goalId = goal.Id })).StatusCode);

        // Bob leaves: the goals stay with the project, out of his sight.
        var bobId = (await Workspace(ann)).Projects.Single().Members.Single().Id;
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/projects/{project.Id}/members/{bobId}", bob)).StatusCode);
        Assert.Empty((await Workspace(bob)).Goals);
        Assert.Equal(GoalStatus.Done, Assert.Single((await Workspace(ann)).Goals).Status);
    }
}
