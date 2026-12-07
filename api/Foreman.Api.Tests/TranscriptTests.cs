using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Storage;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>
/// The agent's full conversation, kept apart from the worker: uploaded by the
/// worker that runs the session, read by the people in its project, and got
/// back by another worker that takes the session up.
/// </summary>
public sealed class TranscriptTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private const string Conversation = "abc-123";
    private const string Main = Conversation + ".jsonl";
    private static readonly string[] AllFeatures = [WorkerService.AttachmentsFeature, WorkerService.TranscriptsFeature];

    private readonly MemoryObjectStore _store = new();
    private readonly ForemanApiFactory _factory;
    private readonly HttpClient _client;

    public TranscriptTests()
    {
        _factory = new ForemanApiFactory(services: s => s.AddSingleton<IObjectStore>(_store));
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    /* ------------------------------- helpers ------------------------------ */

    private sealed record Person(User User, string Cookie);

    private async Task<Person> Join(string email)
    {
        var user = await _factory.CreateUser(email);
        return new Person(user, await _factory.SignIn(user));
    }

    private Task<HttpResponseMessage> Ui(HttpMethod method, string path, Person p, object? json = null) =>
        _client.SendAsync(_factory.Request(method, path, p.Cookie, json: json));

    private Task<HttpResponseMessage> Daemon(HttpMethod method, string path, string token, object? json = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? content : JsonContent.Create(json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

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

    private async Task<(Guid WorkerId, string Token)> Pair(Person p, string name)
    {
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name }));
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", p, new { })).StatusCode);
        var token = await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }));
        return (token.WorkerId, token.Token);
    }

    private async Task<PollResultDto> Poll(string token, string[]? features = null) =>
        await Read<PollResultDto>(await Daemon(HttpMethod.Post, "/api/worker/poll", token, new { capacity = 2, features = features ?? AllFeatures }));

    private async Task<(ProjectDto Project, SessionDto Session)> StartSession(Person p)
    {
        var project = await Read<ProjectDto>(await Ui(HttpMethod.Post, "/api/projects", p, new { name = "Foreman" }));
        var session = await Read<SessionDto>(await Ui(HttpMethod.Post, "/api/sessions", p, new { projectId = project.Id, message = "Add a health check." }));
        return (project, session);
    }

    private static byte[] Gzip(string text)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return buffer.ToArray();
    }

    private static string Gunzip(byte[] data)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string FilePath(Guid sessionId, string conversation, string path) =>
        $"/api/worker/sessions/{sessionId}/transcripts/{conversation}/file?path={Uri.EscapeDataString(path)}";

    private Task<HttpResponseMessage> Upload(string token, Guid sessionId, string path, byte[] gzipped, string conversation = Conversation) =>
        Daemon(HttpMethod.Put, FilePath(sessionId, conversation, path), token, content: new ByteArrayContent(gzipped));

    private Task<HttpResponseMessage> Upload(string token, Guid sessionId, string path, string text) =>
        Upload(token, sessionId, path, Gzip(text));

    private Task<HttpResponseMessage> Finish(string token, Guid sessionId, long handledThrough) =>
        Daemon(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/finish", token,
            new { handledThrough, agentSessionId = Conversation, failed = false });

    /* -------------------------------- tests ------------------------------- */

    [Fact]
    public async Task The_worker_keeps_the_conversation_after_a_turn_and_the_project_reads_it()
    {
        var ann = await Join("ann@example.com");
        var bob = await Join("bob@example.com");
        var (_, token) = await Pair(ann, "dev-01");
        var (project, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(token)).Jobs);
        Assert.Null(job.AgentSessionId);

        const string first = "{\"type\":\"user\"}\n";
        var kept = await Read<TranscriptFileDto>(await Upload(token, session.Id, Main, first));
        Assert.Equal((Main, (long)first.Length, Sha(first)), (kept.Path, kept.Size, kept.Sha256));
        await Read<TranscriptFileDto>(await Upload(token, session.Id, $"{Conversation}/subagents/agent-a1.jsonl", "{}\n"));
        await Read<TranscriptFileDto>(await Upload(token, session.Id, $"{Conversation}/tool-results/toolu_01.txt", "output"));

        // The next upload of a file takes the place of the last.
        const string both = first + "{\"type\":\"assistant\"}\n";
        await Read<TranscriptFileDto>(await Upload(token, session.Id, Main, both));
        var files = await Read<List<TranscriptFileDto>>(await Daemon(HttpMethod.Get, $"/api/worker/sessions/{session.Id}/transcripts/{Conversation}", token));
        Assert.Equal([Main, $"{Conversation}/subagents/agent-a1.jsonl", $"{Conversation}/tool-results/toolu_01.txt"], files.Select(f => f.Path));
        Assert.Equal(Sha(both), files[0].Sha256);
        Assert.Equal(both, Gunzip(_store.Objects[$"projects/{project.Id}/sessions/{session.Id}/transcripts/{Conversation}/{Main}.gz"]));
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(token, session.Id, job.Messages[^1].Id)).StatusCode);

        // Not in the project: not found, as if there were none.
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/transcripts", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/transcripts/{Conversation}/file?path={Main}", bob)).StatusCode);

        await Read<ProjectDto>(await Ui(HttpMethod.Post, $"/api/projects/{project.Id}/members", ann, new { email = "bob@example.com" }));
        var listed = await Read<List<SessionTranscriptDto>>(await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/transcripts", bob));
        Assert.Equal(3, listed.Count);
        Assert.All(listed, f => Assert.Equal(Conversation, f.AgentSessionId));

        var download = await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/transcripts/{Conversation}/file?path={Uri.EscapeDataString($"{Conversation}/subagents/agent-a1.jsonl")}", bob);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("{}\n", await download.Content.ReadAsStringAsync());
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("agent-a1.jsonl", download.Content.Headers.ContentDisposition?.FileNameStar ?? download.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal("application/x-ndjson", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Ui(HttpMethod.Get, $"/api/sessions/{session.Id}/transcripts/{Conversation}/file?path=other.jsonl", bob)).StatusCode);
    }

    [Fact]
    public async Task Only_the_worker_running_the_session_keeps_or_gets_its_conversation()
    {
        var ann = await Join("ann@example.com");
        var (_, token) = await Pair(ann, "dev-01");
        var (_, other) = await Pair(ann, "dev-02");
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(token)).Jobs);
        await Read<TranscriptFileDto>(await Upload(token, session.Id, Main, "{}\n"));

        // Another worker, even Ann's own, does not run it.
        Assert.Equal("not_running_here", await Problem(await Upload(other, session.Id, Main, "{}\n"), HttpStatusCode.Conflict));
        Assert.Equal("not_running_here", await Problem(await Daemon(HttpMethod.Get, FilePath(session.Id, Conversation, Main), other), HttpStatusCode.Conflict));
        // A browser cookie does not open the daemon's API.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(_factory.Request(HttpMethod.Get, $"/api/worker/sessions/{session.Id}/transcripts/{Conversation}", ann.Cookie))).StatusCode);

        // The turn over, the worker no longer writes to it.
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(token, session.Id, job.Messages[^1].Id)).StatusCode);
        Assert.Equal("not_running_here", await Problem(await Upload(token, session.Id, Main, "{}\n"), HttpStatusCode.Conflict));
    }

    [Theory]
    [InlineData("../abc-123.jsonl")]
    [InlineData("abc-123/../../secrets")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/x/abc-123.jsonl")]
    [InlineData("abc-123\\subagents\\a.jsonl")]
    [InlineData("other.jsonl")]
    [InlineData("other/a.jsonl")]
    [InlineData("abc-123")]
    [InlineData("abc-123/")]
    [InlineData("abc-123/.hidden")]
    [InlineData("abc-123//a.jsonl")]
    [InlineData("abc-123/a/b/c/d.jsonl")]
    [InlineData("")]
    public async Task A_path_outside_the_conversations_files_is_refused(string path)
    {
        var ann = await Join("ann@example.com");
        var (_, token) = await Pair(ann, "dev-01");
        var (_, session) = await StartSession(ann);
        Assert.Single((await Poll(token)).Jobs);

        Assert.Equal("transcript_path_invalid", await Problem(await Upload(token, session.Id, path, "{}\n"), HttpStatusCode.BadRequest));
        Assert.Empty(_store.Objects);
    }

    [Fact]
    public async Task What_is_no_gzip_or_no_conversation_id_is_refused()
    {
        var ann = await Join("ann@example.com");
        var (_, token) = await Pair(ann, "dev-01");
        var (_, session) = await StartSession(ann);
        Assert.Single((await Poll(token)).Jobs);

        Assert.Equal("transcript_invalid", await Problem(await Upload(token, session.Id, Main, Encoding.UTF8.GetBytes("{}\n")), HttpStatusCode.BadRequest));
        Assert.Equal("agent_session_id_invalid",
            await Problem(await Upload(token, session.Id, "a.b.jsonl", Gzip("{}\n"), conversation: "a.b"), HttpStatusCode.BadRequest));
        Assert.Empty(_store.Objects);
    }

    [Fact]
    public async Task Another_worker_goes_on_with_the_kept_conversation()
    {
        var ann = await Join("ann@example.com");
        var (firstId, first) = await Pair(ann, "dev-01");
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(first)).Jobs);
        await Read<CheckoutDto>(await Daemon(HttpMethod.Post, $"/api/worker/sessions/{session.Id}/checkout", first, new { path = "/work/s1", branch = "foreman/s1" }));
        await Read<TranscriptFileDto>(await Upload(first, session.Id, Main, "{\"type\":\"user\"}\n"));
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(first, session.Id, job.Messages[^1].Id)).StatusCode);

        // The first worker goes; a new message is for another.
        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{firstId}", ann)).StatusCode);
        var (_, second) = await Pair(ann, "dev-02");
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "And a test." }));

        var next = Assert.Single((await Poll(second)).Jobs);
        Assert.Equal(Conversation, next.AgentSessionId);
        Assert.Null(next.Checkout);
        var files = await Read<List<TranscriptFileDto>>(await Daemon(HttpMethod.Get, $"/api/worker/sessions/{session.Id}/transcripts/{Conversation}", second));
        var download = await Daemon(HttpMethod.Get, FilePath(session.Id, Conversation, Assert.Single(files).Path), second);
        Assert.Equal("{\"type\":\"user\"}\n", Gunzip(await download.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    public async Task An_older_worker_taking_the_session_over_starts_a_new_conversation()
    {
        var ann = await Join("ann@example.com");
        var (firstId, first) = await Pair(ann, "dev-01");
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(first)).Jobs);
        await Read<TranscriptFileDto>(await Upload(first, session.Id, Main, "{}\n"));
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(first, session.Id, job.Messages[^1].Id)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{firstId}", ann)).StatusCode);
        var (_, older) = await Pair(ann, "dev-02");
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "Go on." }));

        Assert.Null(Assert.Single((await Poll(older, [WorkerService.AttachmentsFeature])).Jobs).AgentSessionId);
    }

    [Fact]
    public async Task A_conversation_not_kept_starts_over_on_another_worker()
    {
        var ann = await Join("ann@example.com");
        var (firstId, first) = await Pair(ann, "dev-01");
        var (_, session) = await StartSession(ann);
        var job = Assert.Single((await Poll(first)).Jobs);
        Assert.Equal(HttpStatusCode.NoContent, (await Finish(first, session.Id, job.Messages[^1].Id)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Ui(HttpMethod.Delete, $"/api/workers/{firstId}", ann)).StatusCode);
        var (_, second) = await Pair(ann, "dev-02");
        await Read<MessageDto>(await Ui(HttpMethod.Post, $"/api/sessions/{session.Id}/messages", ann, new { text = "Go on." }));

        Assert.Null(Assert.Single((await Poll(second)).Jobs).AgentSessionId);
    }

    [Fact]
    public async Task Without_an_object_store_nothing_is_kept()
    {
        using var factory = new ForemanApiFactory();
        var client = factory.CreateClient();
        var user = await factory.CreateUser("ann@example.com");
        var cookie = await factory.SignIn(user);
        var start = await Read<PairingStartDto>(await client.PostAsJsonAsync("/api/worker/pair", new { name = "dev-01" }));
        await client.SendAsync(factory.Request(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, json: new { }));
        var token = (await Read<PairingTokenDto>(await client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;
        var project = await Read<ProjectDto>(await client.SendAsync(factory.Request(HttpMethod.Post, "/api/projects", cookie, json: new { name = "Foreman" })));
        var session = await Read<SessionDto>(await client.SendAsync(factory.Request(HttpMethod.Post, "/api/sessions", cookie, json: new { projectId = project.Id, message = "x" })));
        var poll = new HttpRequestMessage(HttpMethod.Post, "/api/worker/poll") { Content = JsonContent.Create(new { capacity = 1, features = AllFeatures }) };
        poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Single((await Read<PollResultDto>(await client.SendAsync(poll))).Jobs);

        var upload = new HttpRequestMessage(HttpMethod.Put, FilePath(session.Id, Conversation, Main)) { Content = new ByteArrayContent(Gzip("{}\n")) };
        upload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal("object_store_unavailable", await Problem(await client.SendAsync(upload), HttpStatusCode.ServiceUnavailable));
    }
}
