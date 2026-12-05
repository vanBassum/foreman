using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>
/// Files that go with a message: uploaded to a project, sent by id, shown to
/// the people in the project, and handed to the worker that runs the session.
/// </summary>
public sealed class AttachmentTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>A 1×1 PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public AttachmentTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private sealed record Person(User User, string Cookie);

    private async Task<Person> Join(string email)
    {
        var user = await _factory.CreateUser(email);
        return new Person(user, await _factory.SignIn(user));
    }

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, Person p, object? json = null, HttpContent? content = null) =>
        _client.SendAsync(_factory.Request(method, path, p.Cookie, json: json, content: content));

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<string?> Problem(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString();
    }

    private static ByteArrayContent Body(byte[] data, string type)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return content;
    }

    /// <summary>As the UI uploads: the raw file, its name in the query.</summary>
    private Task<HttpResponseMessage> Upload(Person p, Guid projectId, string name, byte[] data, string type = "application/octet-stream") =>
        Ui(HttpMethod.Post, $"/api/projects/{projectId}/attachments?name={Uri.EscapeDataString(name)}", p, content: Body(data, type));

    private async Task<ProjectDto> Project(Person p, string name = "Foreman") =>
        await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", p, new { name }));

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task A_pasted_image_goes_with_a_new_session_and_shows_inline_for_the_project()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);

        // A screenshot from the clipboard, whatever type the browser claims: its bytes say PNG.
        var shot = await Read<AttachmentDto>(await Upload(ann, project.Id, "image.png", Png, "text/plain"));
        Assert.Equal(("image.png", "image/png", Png.Length, true), (shot.Name, shot.ContentType, (int)shot.Size, shot.Image));
        var log = await Read<AttachmentDto>(await Upload(ann, project.Id, "build.log", "error CS1002"u8.ToArray(), "text/plain"));
        Assert.False(log.Image);

        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = "", attachmentIds = new[] { shot.Id, log.Id } }));
        // No text: the first file names the session.
        Assert.Equal("image.png", session.Title);

        var message = Assert.Single(await Read<List<MessageDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/messages", ann)));
        Assert.Equal([shot.Id, log.Id], message.Attachments!.Select(a => a.Id));

        var image = await Ui(HttpMethod.Get, $"/api/attachments/{shot.Id}", ann);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync());
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", image.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", image.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", image.Headers.GetValues("Content-Security-Policy").Single());

        var download = await Ui(HttpMethod.Get, $"/api/attachments/{shot.Id}?download=true", ann);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        var text = await Ui(HttpMethod.Get, $"/api/attachments/{log.Id}", ann);
        Assert.Equal("attachment", text.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("build.log", text.Content.Headers.ContentDisposition?.FileNameStar ?? text.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        // A message without files keeps the shape it always had.
        var plain = await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "Also this." });
        Assert.DoesNotContain("attachments", await plain.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_follow_up_takes_files_from_a_multipart_form()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "Start." }));

        var form = new MultipartFormDataContent { { Body(Png, "image/png"), "file", "screen shot.png" } };
        var shot = await Read<AttachmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/attachments", ann, content: form));
        Assert.Equal("screen shot.png", shot.Name);

        var sent = await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann,
            new { text = "What is wrong here?", attachmentIds = new[] { shot.Id } }));
        Assert.Equal(shot.Id, Assert.Single(sent.Attachments!).Id);
        // Sent once: it cannot go with another message.
        Assert.Equal("attachment_not_found", await Problem(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann,
            new { text = "Again", attachmentIds = new[] { shot.Id } }), HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task A_raw_body_labelled_as_a_form_is_the_file_and_a_broken_form_is_refused()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);

        // curl --data-binary @shot.png without a type: urlencoded, still the file.
        var shot = await Read<AttachmentDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/attachments?name=shot.png", ann,
            content: Body(Png, "application/x-www-form-urlencoded")));
        Assert.True(shot.Image);

        var broken = new ByteArrayContent("--x\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\nno end"u8.ToArray());
        broken.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
        Assert.Equal("attachment_invalid", await Problem(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/attachments", ann,
            content: broken), HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Bytes_that_only_claim_to_be_an_image_are_a_download()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);
        var fake = await Read<AttachmentDto>(await Upload(ann, project.Id, "cat.png", "<script>alert(1)</script>"u8.ToArray(), "image/png"));
        Assert.False(fake.Image);
        Assert.DoesNotContain("image", fake.ContentType);
        var svg = await Read<AttachmentDto>(await Upload(ann, project.Id, "x.svg", "<svg onload=alert(1)/>"u8.ToArray(), "image/svg+xml"));
        Assert.False(svg.Image);

        var response = await Ui(HttpMethod.Get, $"/api/attachments/{svg.Id}", ann);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.DoesNotContain("svg", response.Content.Headers.ContentType?.MediaType ?? "");
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Users\ann\a<b>:c?.txt", "a_b__c_.txt")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("LPT1", "_LPT1")]
    [InlineData("..", "file")]
    [InlineData("  ", "file")]
    [InlineData("invoice\u202Egnp.exe", "invoicegnp.exe")]
    [InlineData("tab\there.txt", "tabhere.txt")]
    [InlineData(".hidden. ", "hidden")]
    public void File_names_are_safe_on_every_file_system(string raw, string safe) =>
        Assert.Equal(safe, Attachments.SafeName(raw));

    [Fact]
    public void A_long_name_keeps_its_extension()
    {
        var name = Attachments.SafeName(new string('a', 300) + ".png");
        Assert.Equal(Attachment.NameMaxLength, name.Length);
        Assert.EndsWith("a.png", name);
    }

    [Fact]
    public async Task Only_the_people_in_the_project_see_a_sent_file_and_only_the_uploader_one_not_sent_yet()
    {
        var ann = await Join("ann@example.com");
        var bob = await Join("bob@example.com");
        var eve = await Join("eve@example.com");
        var project = await Project(ann);
        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));

        var pending = await Read<AttachmentDto>(await Upload(ann, project.Id, "a.png", Png));
        // Not sent yet: Ann's alone, also within the project.
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/attachments/{pending.Id}", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Ui(HttpMethod.Get, $"/api/attachments/{pending.Id}", ann)).StatusCode);

        // Bob cannot send it, nor take it back.
        var bobs = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", bob, new { projectId = project.Id, message = "Hi" }));
        Assert.Equal("attachment_not_found", await Problem(await Ui(HttpMethod.Post, $"/api/sessions/{bobs.Id}/messages", bob,
            new { text = "Mine now", attachmentIds = new[] { pending.Id } }), HttpStatusCode.NotFound));
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Delete, $"/api/attachments/{pending.Id}", bob)).StatusCode);

        // Nor can Ann send it into another project's session.
        var other = await Project(ann, "Other");
        var elsewhere = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = other.Id, message = "Hi" }));
        Assert.Equal("attachment_not_found", await Problem(await Ui(HttpMethod.Post, $"/api/sessions/{elsewhere.Id}/messages", ann,
            new { text = "x", attachmentIds = new[] { pending.Id } }), HttpStatusCode.NotFound));

        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{bobs.Id}/messages", ann, new { text = "Look", attachmentIds = new[] { pending.Id } }));
        Assert.Equal(HttpStatusCode.OK, (await Ui(HttpMethod.Get, $"/api/attachments/{pending.Id}", bob)).StatusCode);

        // Someone outside the project sees nothing, and cannot upload to it.
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/attachments/{pending.Id}", eve)).StatusCode);
        Assert.Equal("project_not_found", await Problem(await Upload(eve, project.Id, "x.png", Png), HttpStatusCode.NotFound));

        // Signed out, or without the CSRF header: nothing.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync($"/api/attachments/{pending.Id}")).StatusCode);
        var forged = _factory.Request(HttpMethod.Post, $"/api/projects/{project.Id}/attachments?name=x.png", ann.Cookie, csrf: false, content: Body(Png, "image/png"));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(forged)).StatusCode);

        // A member who leaves loses it.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}/members/{bob.User.Id}", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/attachments/{pending.Id}", bob)).StatusCode);
    }

    [Fact]
    public async Task Limits_hold_and_say_what_is_wrong()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);

        Assert.Equal("attachment_empty", await Problem(await Upload(ann, project.Id, "empty.txt", []), HttpStatusCode.BadRequest));
        Assert.Equal("attachment_too_large", await Problem(
            await Upload(ann, project.Id, "big.bin", new byte[Attachments.MaxSize + 1]), HttpStatusCode.RequestEntityTooLarge));

        var ids = new List<Guid>();
        for (var i = 0; i <= Attachments.MaxPerMessage; i++)
            ids.Add((await Read<AttachmentDto>(await Upload(ann, project.Id, $"{i}.png", Png))).Id);
        Assert.Equal("too_many_attachments", await Problem(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = "x", attachmentIds = ids }), HttpStatusCode.BadRequest));
        Assert.Equal("message_required", await Problem(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = " " }), HttpStatusCode.BadRequest));
        Assert.Equal("attachment_not_found", await Problem(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = "x", attachmentIds = new[] { Guid.NewGuid() } }), HttpStatusCode.NotFound));

        // Taken back before sending: gone.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/attachments/{ids[0]}", ann)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/attachments/{ids[0]}", ann)).StatusCode);

        // Not sent within a day: gone at the next upload.
        _factory.Clock.Advance(Attachments.PendingLifetime + TimeSpan.FromMinutes(1));
        ann = ann with { Cookie = await _factory.SignIn(ann.User) };
        await Read<AttachmentDto>(await Upload(ann, project.Id, "new.png", Png));
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/attachments/{ids[1]}", ann)).StatusCode);
    }

    [Fact]
    public async Task Deleting_the_project_takes_its_files_along()
    {
        var ann = await Join("ann@example.com");
        var project = await Project(ann);
        var shot = await Read<AttachmentDto>(await Upload(ann, project.Id, "a.png", Png));
        await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann, new { projectId = project.Id, message = "x", attachmentIds = new[] { shot.Id } }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/projects/{project.Id}", ann)).StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        Assert.Empty(db.Attachments);
        Assert.Empty(db.AttachmentContents);
    }

    /* ------------------------------- worker -------------------------------- */

    private Task<HttpResponseMessage> Daemon(HttpMethod method, string path, string token, object? json = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : JsonContent.Create(json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private async Task<string> Pair(Person p, string name = "dev-01")
    {
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", p, new { })).StatusCode);
        return (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
    }

    [Fact]
    public async Task The_worker_running_the_session_gets_the_files_and_no_other_does()
    {
        var ann = await Join("ann@example.com");
        var token = await Pair(ann);
        var project = await Project(ann);
        var shot = await Read<AttachmentDto>(await Upload(ann, project.Id, "error.png", Png));
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = "Fix what the screenshot shows.", attachmentIds = new[] { shot.Id } }));

        var poll = await Read<PollResultDto>(await Daemon(HttpMethod.Post, "/api/worker/poll", token, new { capacity = 1, features = new[] { "attachments" } }));
        var message = Assert.Single(Assert.Single(poll.Jobs).Messages);
        Assert.Equal("Fix what the screenshot shows.", message.Text);
        var file = Assert.Single(message.Attachments!);
        Assert.Equal((shot.Id, "error.png", "image/png", true), (file.Id, file.Name, file.ContentType, file.Image));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Png)), file.Sha256);

        var download = await Daemon(HttpMethod.Get, $"/api/worker/attachments/{shot.Id}", token);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Png, await download.Content.ReadAsByteArrayAsync());

        // Another worker, even Ann's own, does not run it.
        var other = await Pair(ann, "dev-02");
        Assert.Equal(HttpStatusCode.NotFound, (await Daemon(HttpMethod.Get, $"/api/worker/attachments/{shot.Id}", other)).StatusCode);
        // A browser cookie does not open the daemon's API.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ui(HttpMethod.Get, $"/api/worker/attachments/{shot.Id}", ann)).StatusCode);

        // The turn over, the file is no longer handed out.
        await Daemon(HttpMethod.Post, $"/api/worker/sessions/{session.Id}/finish", token, new { handledThrough = message.Id, failed = false });
        Assert.Equal(HttpStatusCode.NotFound, (await Daemon(HttpMethod.Get, $"/api/worker/attachments/{shot.Id}", token)).StatusCode);
    }

    [Fact]
    public async Task An_older_worker_gets_the_names_in_the_text_so_the_agent_knows()
    {
        var ann = await Join("ann@example.com");
        var token = await Pair(ann);
        var project = await Project(ann);
        var shot = await Read<AttachmentDto>(await Upload(ann, project.Id, "error.png", Png));
        await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", ann,
            new { projectId = project.Id, message = "Look.", attachmentIds = new[] { shot.Id } }));

        var raw = await (await Daemon(HttpMethod.Post, "/api/worker/poll", token, new { capacity = 1 })).Content.ReadAsStringAsync();
        var poll = JsonSerializer.Deserialize<PollResultDto>(raw, Json)!;
        var message = Assert.Single(Assert.Single(poll.Jobs).Messages);
        Assert.Null(message.Attachments);
        Assert.StartsWith("Look.\n\n[Attached in Foreman", message.Text);
        Assert.Contains("error.png", message.Text);
    }
}
