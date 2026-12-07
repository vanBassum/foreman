using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

public sealed class SessionTranscriptsTests : IDisposable
{
    private const string Conversation = "0b6f1c1e-5d3a-4c55-9a43-7f3a2f6f9e10";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "foreman-transcript-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _session = Guid.NewGuid();
    /// <summary>What Foreman keeps: each path's bytes, uncompressed.</summary>
    private readonly Dictionary<string, byte[]> _kept = [];
    private readonly List<string> _uploaded = [];
    private bool _wrongChecksum;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>Foreman, as far as transcripts go, for this session's conversation and the worker's token only.</summary>
    private sealed class Api(SessionTranscriptsTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization?.Parameter != "foreman_w_token") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var uri = request.RequestUri!;
            var list = $"/api/worker/sessions/{test._session}/transcripts/{Conversation}";
            var path = HttpUtility.ParseQueryString(uri.Query)["path"];
            if (request.Method == HttpMethod.Get && uri.AbsolutePath == list)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(test._kept.Select(f => new TranscriptFile(f.Key, f.Value.Length,
                        test._wrongChecksum ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(f.Value))))),
                };
            if (uri.AbsolutePath != list + "/file" || path is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal("application/gzip", request.Content!.Headers.ContentType!.MediaType);
                await using var gzip = new GZipStream(await request.Content.ReadAsStreamAsync(ct), CompressionMode.Decompress);
                using var data = new MemoryStream();
                await gzip.CopyToAsync(data, ct);
                test._kept[path] = data.ToArray();
                test._uploaded.Add(path);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            using var gzipped = new MemoryStream();
            await using (var gzip = new GZipStream(gzipped, CompressionMode.Compress, leaveOpen: true))
                await gzip.WriteAsync(test._kept[path], ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gzipped.ToArray()) };
        }
    }

    /// <summary>The daemon of one worker, with Claude Code's state in a folder of its own.</summary>
    private SessionTranscripts Worker(string name) =>
        new(new ForemanClient(new HttpClient(new Api(this)) { BaseAddress = new Uri("https://foreman.test") }) { Token = "foreman_w_token" },
            NullLogger<SessionTranscripts>.Instance, Path.Combine(_root, name, ".claude"));

    private string Folder(string worker) => Path.Combine(_root, worker, "foreman-work", "foreman", "a1e09a28");

    private static void Write(string directory, string path, string text)
    {
        var file = Path.Combine(directory, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    [Fact]
    public void Claude_codes_folder_for_a_working_folder_has_a_dash_for_every_other_character()
    {
        var transcripts = Worker("one");
        var folder = Folder("one");
        var name = Path.GetFileName(transcripts.ProjectDirectory(folder));
        Assert.Equal(Path.GetFullPath(folder).Length, name.Length);
        Assert.Matches("^[A-Za-z0-9-]+$", name);
        Assert.EndsWith("-foreman-work-foreman-a1e09a28", name);
    }

    [Fact]
    public async Task After_a_turn_the_conversation_is_kept_and_then_only_what_changed()
    {
        var transcripts = Worker("one");
        var directory = transcripts.ProjectDirectory(Folder("one"));
        Write(directory, $"{Conversation}.jsonl", "{\"type\":\"user\"}\n");
        Write(directory, $"{Conversation}/subagents/agent-1.jsonl", "{}\n");
        Write(directory, $"{Conversation}/tool-results/out.txt", "big output");
        Write(directory, $"{Conversation}/odd name.txt", "not Foreman's");
        Write(directory, "another.jsonl", "another conversation");

        await transcripts.Keep(_session, Conversation, Folder("one"), CancellationToken.None);

        Assert.Equal([$"{Conversation}.jsonl", $"{Conversation}/subagents/agent-1.jsonl", $"{Conversation}/tool-results/out.txt"], _kept.Keys.Order());
        Assert.Equal("big output"u8.ToArray(), _kept[$"{Conversation}/tool-results/out.txt"]);

        _uploaded.Clear();
        File.AppendAllText(Path.Combine(directory, $"{Conversation}.jsonl"), "{\"type\":\"assistant\"}\n");
        await transcripts.Keep(_session, Conversation, Folder("one"), CancellationToken.None);
        Assert.Equal([$"{Conversation}.jsonl"], _uploaded);
    }

    [Fact]
    public async Task Another_worker_gets_the_conversation_back_where_claude_code_looks()
    {
        var one = Worker("one");
        var directory = one.ProjectDirectory(Folder("one"));
        Write(directory, $"{Conversation}.jsonl", "{\"type\":\"user\"}\n");
        Write(directory, $"{Conversation}/subagents/agent-1.jsonl", "{}\n");
        await one.Keep(_session, Conversation, Folder("one"), CancellationToken.None);

        var two = Worker("two");
        Assert.True(await two.Restore(_session, Conversation, Folder("two"), CancellationToken.None));

        var restored = two.ProjectDirectory(Folder("two"));
        Assert.Equal("{\"type\":\"user\"}\n", File.ReadAllText(Path.Combine(restored, $"{Conversation}.jsonl")));
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(restored, Conversation, "subagents", "agent-1.jsonl")));
        Assert.Empty(Directory.GetFiles(restored, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Without_a_conversation_to_get_back_claude_code_starts_a_new_one()
    {
        // Foreman has none (it was never kept, or Foreman is older).
        Assert.False(await Worker("two").Restore(_session, Conversation, Folder("two"), CancellationToken.None));

        // What came down does not match: not used.
        _kept[$"{Conversation}.jsonl"] = "{}\n"u8.ToArray();
        _wrongChecksum = true;
        Assert.False(await Worker("two").Restore(_session, Conversation, Folder("two"), CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(Worker("two").ProjectDirectory(Folder("two")), $"{Conversation}.jsonl")));

        // An id that would lead out of Claude Code's folder.
        Assert.False(await Worker("two").Restore(_session, "../../x", Folder("two"), CancellationToken.None));
    }

    [Fact]
    public async Task A_conversation_this_worker_has_is_used_without_asking_foreman()
    {
        var one = Worker("one");
        Write(one.ProjectDirectory(Folder("one")), $"{Conversation}.jsonl", "{}\n");
        _wrongChecksum = true;
        Assert.True(await one.Restore(_session, Conversation, Folder("one"), CancellationToken.None));
    }

    [Theory]
    [InlineData($"{Conversation}.jsonl", true)]
    [InlineData($"{Conversation}/subagents/agent-1.jsonl", true)]
    [InlineData($"{Conversation}/a/b/c.txt", true)]
    [InlineData($"{Conversation}/a/b/c/d.txt", false)]
    [InlineData($"{Conversation}/../x.jsonl", false)]
    [InlineData("other/x.jsonl", false)]
    [InlineData($"{Conversation}/.hidden", false)]
    public void Only_paths_foreman_takes_are_kept_or_written(string path, bool valid) =>
        Assert.Equal(valid, SessionTranscripts.ValidPath(Conversation, path));

    [Fact]
    public void The_agent_is_told_when_its_earlier_conversation_is_gone()
    {
        var job = new Job(Guid.NewGuid(), "Foreman", [], null, Conversation, []);
        Assert.DoesNotContain("could not be restored", SessionRunner.Context(job, "foreman/x"));
        Assert.Contains("could not be restored", SessionRunner.Context(job, "foreman/x", conversationLost: true));
    }
}
