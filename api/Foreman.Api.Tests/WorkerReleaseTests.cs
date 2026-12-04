using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Foreman.Api.Workers;

namespace Foreman.Api.Tests;

/// <summary>The worker for download, and the release workers update themselves to.</summary>
public sealed class WorkerReleaseTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "foreman-worker-releases", Guid.NewGuid().ToString("N"));

    public WorkerReleaseTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private ForemanApiFactory Factory() =>
        new(new Dictionary<string, string> { ["Workers:DownloadPath"] = _folder });

    private void Publish(string version, params (string Rid, string File, string Content)[] files)
    {
        foreach (var (rid, file, content) in files)
        {
            Directory.CreateDirectory(Path.Combine(_folder, rid));
            File.WriteAllText(Path.Combine(_folder, rid, file), content);
        }
        File.WriteAllText(Path.Combine(_folder, "release.json"), JsonSerializer.Serialize(new
        {
            version,
            files = files.Select(f => new { rid = f.Rid, file = f.File, sha256 = "ab12", size = f.Content.Length }),
        }));
    }

    [Fact]
    public async Task Release_lists_the_builds_without_signing_in()
    {
        Publish("sha-0123456789ab", ("win-x64", "foreman-worker.exe", "MZ"), ("linux-x64", "foreman-worker", "ELF!"));
        using var factory = Factory();

        var release = await factory.CreateClient().GetFromJsonAsync<WorkerReleaseDto>("/api/worker/release");

        Assert.Equal("sha-0123456789ab", release!.Version);
        Assert.Equal(["win-x64", "linux-x64"], release.Files.Select(f => f.Rid));
        Assert.Equal("/api/worker/download/linux-x64", release.Files[1].Url);
        Assert.Equal(4, release.Files[1].Size);
    }

    [Fact]
    public async Task Download_serves_the_file_as_an_attachment()
    {
        Publish("sha-0123456789ab", ("win-x64", "foreman-worker.exe", "MZ"));
        using var factory = Factory();

        using var response = await factory.CreateClient().GetAsync("/api/worker/download/win-x64");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("foreman-worker.exe", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("MZ", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("..%2Frelease.json")]
    public async Task Download_of_anything_not_listed_is_not_found(string rid)
    {
        Publish("sha-0123456789ab", ("win-x64", "foreman-worker.exe", "MZ"));
        using var factory = Factory();

        using var response = await factory.CreateClient().GetAsync($"/api/worker/download/{rid}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Release_listing_a_path_serves_nothing_from_it()
    {
        File.WriteAllText(Path.Combine(_folder, "secret.txt"), "no");
        File.WriteAllText(Path.Combine(_folder, "release.json"),
            """{"version":"sha-1","files":[{"rid":"..","file":"secret.txt","sha256":"x","size":2}]}""");
        using var factory = Factory();
        var client = factory.CreateClient();

        var release = await client.GetFromJsonAsync<WorkerReleaseDto>("/api/worker/release");

        Assert.Empty(release!.Files);
    }

    [Fact]
    public async Task Without_builds_the_release_is_empty()
    {
        using var factory = Factory();
        var client = factory.CreateClient();

        var release = await client.GetFromJsonAsync<WorkerReleaseDto>("/api/worker/release");
        using var download = await client.GetAsync("/api/worker/download/win-x64");

        Assert.Null(release!.Version);
        Assert.Empty(release.Files);
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }
}
