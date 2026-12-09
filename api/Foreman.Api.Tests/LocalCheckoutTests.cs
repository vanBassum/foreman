using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>A personal checkout of a project on the person's own computer: the link Foreman hands out for it.</summary>
public sealed class LocalCheckoutTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public LocalCheckoutTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private async Task<string> SignIn(string email) => await _factory.SignIn(await _factory.CreateUser(email));

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, string cookie, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, cookie, json: json));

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

    private async Task Repository(string cookie, Guid projectId, string url, string? name = null) =>
        await Read<RepositoryDto>(await Ui(HttpMethod.Post, $"/api/projects/{projectId}/repositories", cookie, new { url, name }));

    /// <summary>The JSON in the link, as the worker reads it.</summary>
    private static JsonElement Payload(string link)
    {
        Assert.StartsWith("foreman-local://open?d=", link);
        var data = link["foreman-local://open?d=".Length..].Replace('-', '+').Replace('_', '/');
        return JsonDocument.Parse(Convert.FromBase64String(data.PadRight(data.Length + (4 - data.Length % 4) % 4, '='))).RootElement;
    }

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task Everyone_in_the_project_gets_a_link_with_the_repositories_they_can_clone_and_no_credentials()
    {
        var ann = await SignIn("ann@example.com");
        var bob = await SignIn("bob@example.com");
        var eve = await SignIn("eve@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Why am I broke" }));
        await Repository(ann, project.Id, "https://x-access-token:ghp_secret@github.com/me/web.git");
        await Repository(ann, project.Id, "git@github.com:me/api.git");
        await Repository(ann, project.Id, @"D:\repos\tools");
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var path = $"/api/projects/{project.Id}/local-checkout";

        var checkout = await Read<LocalCheckoutDto>(await Ui(HttpMethod.Get, path, bob));

        Assert.Equal(("Why am I broke", "why-am-i-broke", (string?)null), (checkout.ProjectName, checkout.Folder, checkout.Branch));
        Assert.Equal(
            [
                new LocalRepositoryDto("api", "git@github.com:me/api.git", null),
                new LocalRepositoryDto("tools", null, "worker_path"),
                new LocalRepositoryDto("web", "https://github.com/me/web.git", null),
            ],
            checkout.Repositories);
        Assert.Equal($"foreman-worker local open \"{checkout.Link}\"", checkout.Command);
        Assert.DoesNotContain("ghp_secret", checkout.Command);

        var payload = Payload(checkout.Link);
        Assert.Equal(1, payload.GetProperty("v").GetInt32());
        Assert.Equal(project.Id, payload.GetProperty("project").GetGuid());
        Assert.Equal("why-am-i-broke", payload.GetProperty("folder").GetString());
        Assert.Equal(["api", "web"], payload.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
        Assert.DoesNotContain("secret", payload.GetRawText());
        Assert.DoesNotContain(@"D:\\", payload.GetRawText());

        Assert.Equal("project_not_found", await Refusal(await Ui(HttpMethod.Get, path, eve), HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task A_session_names_its_branch_once_a_worker_made_its_checkout()
    {
        var ann = await SignIn("ann@example.com");
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", ann, new { name = "Foreman" }));
        Assert.Equal("project_has_no_repositories",
            await Refusal(await Ui(HttpMethod.Get, $"/api/projects/{project.Id}/local-checkout", ann), HttpStatusCode.Conflict));
        await Repository(ann, project.Id, "https://github.com/me/foreman.git");
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Go." }));
        var path = $"/api/sessions/{session.Id}/local-checkout";

        Assert.Null((await Read<LocalCheckoutDto>(await Ui(HttpMethod.Get, path, ann))).Branch);

        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name = "desk" }));
        await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", ann, new { });
        var token = (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
        Task<HttpResponseMessage> Daemon(string url, object json)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return _client.SendAsync(request);
        }
        await Daemon("/api/worker/poll", new { capacity = 2, running = Array.Empty<Guid>() });
        await Read<CheckoutDto>(await Daemon($"/api/worker/sessions/{session.Id}/checkout",
            new { path = @"C:\Users\ann\foreman-work\foreman\ab12cd34", branch = "foreman/ab12cd34" }));

        var checkout = await Read<LocalCheckoutDto>(await Ui(HttpMethod.Get, path, ann));

        Assert.Equal(("foreman", "foreman/ab12cd34"), (checkout.Folder, checkout.Branch));
        Assert.Equal("foreman/ab12cd34", Payload(checkout.Link).GetProperty("branch").GetString());
        // The worker's folder is no part of it.
        Assert.DoesNotContain("foreman-work", Payload(checkout.Link).GetRawText());
    }

    [Theory]
    [InlineData("git@github.com:me/api.git", "git@github.com:me/api.git", null)]
    [InlineData("https://github.com/me/api", "https://github.com/me/api", null)]
    [InlineData("https://ghp_token@github.com/me/api.git", "https://github.com/me/api.git", null)]
    [InlineData("ssh://git:pw@host:2222/me/api.git", "ssh://git@host:2222/me/api.git", null)]
    [InlineData("file:///srv/git/api.git", null, "worker_path")]
    [InlineData(@"C:\repos\api", null, "worker_path")]
    [InlineData("/srv/git/api.git", null, "worker_path")]
    [InlineData("ftp://host/api.git", null, "unsupported_address")]
    public void An_address_is_handed_out_as_another_computer_clones_it(string url, string? cloneUrl, string? problem) =>
        Assert.Equal((cloneUrl, problem), LocalCheckoutLinks.CloneUrl(url));

    [Theory]
    [InlineData("Why am I broke", "why-am-i-broke")]
    [InlineData("  ", "project")]
    [InlineData("CON", "con-project")]
    public void The_folder_is_the_project_name_as_a_plain_folder_name(string name, string folder) =>
        Assert.Equal(folder, LocalCheckoutLinks.Slug(name));
}
