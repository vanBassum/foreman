using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Storage;
using Foreman.Api.Workers;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>
/// Attachments with an object store: new ones go there, those from before
/// stay readable from the database and are copied over without being removed.
/// </summary>
public sealed class ObjectStoreAttachmentTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly MemoryObjectStore _store = new();
    private readonly ForemanApiFactory _factory;
    private readonly HttpClient _client;

    public ObjectStoreAttachmentTests()
    {
        _factory = new ForemanApiFactory(services: s => s.AddSingleton<IObjectStore>(_store));
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private async Task<(string Cookie, ProjectDto Project, AttachmentDto Shot)> Upload()
    {
        var cookie = await _factory.SignIn(await _factory.CreateUser("ann@example.com"));
        var project = await Read<ProjectDto>(await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/projects", cookie, json: new { name = "Foreman" })));
        var body = new ByteArrayContent(AttachmentTests.Png);
        body.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var shot = await Read<AttachmentDto>(await _client.SendAsync(
            _factory.Request(HttpMethod.Post, $"/api/projects/{project.Id}/attachments?name=a.png", cookie, content: body)));
        return (cookie, project, shot);
    }

    private async Task<byte[]> Get(string cookie, Guid id)
    {
        var response = await _client.SendAsync(_factory.Request(HttpMethod.Get, $"/api/attachments/{id}", cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    [Fact]
    public async Task A_new_file_goes_to_the_object_store_not_the_database()
    {
        var (cookie, project, shot) = await Upload();

        var key = $"projects/{project.Id}/attachments/{shot.Id}";
        Assert.Equal(AttachmentTests.Png, _store.Objects[key]);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            Assert.Equal(key, (await db.Attachments.SingleAsync()).BlobKey);
            Assert.Empty(db.AttachmentContents);
        }
        Assert.Equal(AttachmentTests.Png, await Get(cookie, shot.Id));
    }

    [Fact]
    public async Task A_file_from_before_is_read_from_the_database_and_copied_over_without_removing_it()
    {
        var (cookie, project, shot) = await Upload();
        // As it was before the object store: the bytes in the database only.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        await db.Attachments.ExecuteUpdateAsync(u => u.SetProperty(a => a.BlobKey, (string?)null));
        db.AttachmentContents.Add(new AttachmentContent { AttachmentId = shot.Id, Data = AttachmentTests.Png });
        await db.SaveChangesAsync();
        _store.Objects.Clear();

        Assert.Equal(AttachmentTests.Png, await Get(cookie, shot.Id));

        Assert.Equal(1, await AttachmentCopier.CopyAll(db, _store, CancellationToken.None));
        var key = $"projects/{project.Id}/attachments/{shot.Id}";
        Assert.Equal(AttachmentTests.Png, _store.Objects[key]);
        Assert.Equal(key, (await db.Attachments.AsNoTracking().SingleAsync()).BlobKey);
        Assert.Single(db.AttachmentContents);
        Assert.Equal(0, await AttachmentCopier.CopyAll(db, _store, CancellationToken.None));

        // Lost from the store: the database still has it.
        _store.Objects.Clear();
        Assert.Equal(AttachmentTests.Png, await Get(cookie, shot.Id));
    }

    [Fact]
    public async Task The_worker_running_the_session_gets_the_file_from_the_object_store()
    {
        var (cookie, project, shot) = await Upload();
        await Read<SessionDto>(await _client.SendAsync(_factory.Request(HttpMethod.Post, "/api/sessions", cookie,
            json: new { projectId = project.Id, message = "Look.", attachmentIds = new[] { shot.Id } })));
        var start = await Read<PairingStartDto>(await _client.PostAsJsonAsync("/api/worker/pair", new { name = "dev-01" }));
        await _client.SendAsync(_factory.Request(HttpMethod.Post, $"/api/workers/pairing/{start.UserCode}/allow", cookie, json: new { }));
        var token = (await Read<PairingTokenDto>(await _client.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode = start.DeviceCode }))).Token;

        var poll = new HttpRequestMessage(HttpMethod.Post, "/api/worker/poll") { Content = JsonContent.Create(new { capacity = 1, features = new[] { "attachments" } }) };
        poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Single((await Read<PollResultDto>(await _client.SendAsync(poll))).Jobs);
        var download = new HttpRequestMessage(HttpMethod.Get, $"/api/worker/attachments/{shot.Id}");
        download.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(AttachmentTests.Png, await (await _client.SendAsync(download)).Content.ReadAsByteArrayAsync());
    }
}
