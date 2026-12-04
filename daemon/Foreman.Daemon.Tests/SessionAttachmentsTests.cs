using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

public sealed class SessionAttachmentsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "foreman-attachment-tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<Guid, byte[]> _served = [];
    private readonly List<string> _asked = [];

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Foreman, as far as downloads go: the bytes of each attachment, for the worker's token only.</summary>
    private sealed class Api(SessionAttachmentsTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            test._asked.Add(request.RequestUri!.AbsolutePath);
            if (request.Headers.Authorization?.Parameter != "foreman_w_token") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var id = Guid.Parse(request.RequestUri.Segments[^1]);
            return Task.FromResult(test._served.TryGetValue(id, out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private SessionAttachments Attachments() =>
        new(new ForemanClient(new HttpClient(new Api(this)) { BaseAddress = new Uri("https://foreman.test") }) { Token = "foreman_w_token" },
            NullLogger<SessionAttachments>.Instance);

    private JobAttachment Serve(string name, byte[] data, bool image = false, string? sha = null)
    {
        var id = Guid.NewGuid();
        _served[id] = data;
        return new JobAttachment(id, name, image ? "image/png" : "text/plain", data.Length, image, sha ?? Convert.ToHexStringLower(SHA256.HashData(data)));
    }

    private static Job Job(params JobMessage[] messages) => new(Guid.NewGuid(), "Foreman", [], null, null, messages);

    [Fact]
    public async Task The_files_land_in_the_session_folder_and_the_agent_is_told_where()
    {
        var shot = Serve("screen.png", [0x89, 0x50, 0x4E, 0x47], image: true);
        var again = Serve("screen.png", [1, 2, 3], image: true);
        var log = Serve("build.log", "error"u8.ToArray());
        var job = Job(new JobMessage(7, "Ann", "What breaks?", [shot, again, log]));

        var saved = (await Attachments().Save(job, _folder, CancellationToken.None))[7];

        var folder = Path.Combine(_folder, SessionAttachments.FolderName, "7");
        Assert.Equal([Path.Combine(folder, "screen.png"), Path.Combine(folder, "screen (2).png"), Path.Combine(folder, "build.log")],
            saved.Select(s => s.Path));
        Assert.Equal("error"u8.ToArray(), await File.ReadAllBytesAsync(saved[2].Path!));
        Assert.Empty(Directory.GetFiles(folder, "*.part"));

        var prompt = SessionRunner.Prompt(job, new Dictionary<long, IReadOnlyList<SavedAttachment>> { [7] = saved });
        Assert.StartsWith("What breaks?\n\nAttached files", prompt);
        Assert.Contains($"- {Path.Combine(folder, "screen.png")} (image/png, 4 bytes)", prompt);
        Assert.Contains("Read tool", prompt);
    }

    [Fact]
    public async Task A_file_already_there_is_kept_and_a_wrong_one_is_reported_not_used()
    {
        var shot = Serve("a.png", [1, 2, 3], image: true);
        var job = Job(new JobMessage(1, "Ann", "", [shot]));
        await Attachments().Save(job, _folder, CancellationToken.None);
        _asked.Clear();
        // The turn tried again (the daemon restarted): no second download.
        await Attachments().Save(job, _folder, CancellationToken.None);
        Assert.Empty(_asked);

        var bad = Serve("bad.png", [9, 9, 9], image: true, sha: new string('0', 64));
        var gone = new JobAttachment(Guid.NewGuid(), "gone.txt", "text/plain", 3, false, new string('0', 64));
        var saved = (await Attachments().Save(Job(new JobMessage(2, "Ann", "x", [bad, gone])), _folder, CancellationToken.None))[2];
        Assert.All(saved, s => Assert.Null(s.Path));
        Assert.False(File.Exists(Path.Combine(_folder, SessionAttachments.FolderName, "2", "bad.png")));
        var described = SessionAttachments.Describe(saved);
        Assert.Contains("bad.png: could not be downloaded (its checksum does not match)", described);
        Assert.DoesNotContain("Read tool", described);
    }

    [Theory]
    [InlineData("../../../etc/cron.d/x", "x")]
    [InlineData(@"..\..\evil.ps1", "evil.ps1")]
    [InlineData("..", "file")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("a‮txt.exe", "atxt.exe")]
    public void A_name_never_leads_out_of_the_folder(string name, string safe)
    {
        Assert.Equal(safe, SessionAttachments.SafeName(name));
        var folder = Path.GetFullPath(_folder);
        Assert.StartsWith(folder, SessionAttachments.Inside(folder, SessionAttachments.SafeName(name)));
        Assert.Throws<InvalidOperationException>(() => SessionAttachments.Inside(folder, "../x"));
    }

    [Fact]
    public async Task A_worker_that_was_removed_stops_rather_than_carry_on()
    {
        var shot = Serve("a.png", [1], image: true);
        var attachments = new SessionAttachments(
            new ForemanClient(new HttpClient(new Api(this)) { BaseAddress = new Uri("https://foreman.test") }) { Token = "foreman_w_revoked" },
            NullLogger<SessionAttachments>.Instance);
        await Assert.ThrowsAsync<UnpairedException>(() => attachments.Save(Job(new JobMessage(1, "Ann", "x", [shot])), _folder, CancellationToken.None));
    }
}
