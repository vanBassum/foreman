using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

public sealed class AgentTranscriptTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "work", "foreman", "abcd1234");

    private static string Json(string s) => s.Replace('\'', '"');

    private static string Tool(string name, string input) =>
        Json($"{{'type':'assistant','message':{{'content':[{{'type':'tool_use','name':'{name}','input':{input}}}]}}}}");

    private static string Text(string text) =>
        Json($"{{'type':'assistant','message':{{'content':[{{'type':'text','text':'{text}'}}]}}}}");

    [Theory]
    [InlineData(1_000_000, 400_000, 400_000)]
    [InlineData(200_000, 400_000, 200_000)]
    [InlineData(null, 400_000, 400_000)]
    [InlineData(1_000_000, null, 1_000_000)]
    public void The_reported_context_window_is_the_sessions_limit_when_smaller(int? model, int? limit, int? expected) =>
        Assert.Equal(expected, SessionRunner.ContextWindow(model, limit));

    [Fact]
    public void It_knows_how_full_the_context_is_and_how_much_it_holds()
    {
        var transcript = new AgentTranscript(Folder);
        transcript.Read(Json("{'type':'assistant','message':{'usage':{'input_tokens':9,'cache_creation_input_tokens':1000,'cache_read_input_tokens':40000,'output_tokens':200},'content':[]}}"));
        Assert.Equal(41209, transcript.ContextTokens);
        // A subagent's reply is about its own context.
        transcript.Read(Json("{'type':'assistant','parent_tool_use_id':'t1','message':{'usage':{'input_tokens':5,'output_tokens':5},'content':[]}}"));
        Assert.Equal(41209, transcript.ContextTokens);
        Assert.Null(transcript.ContextWindow);

        transcript.Read(Json("{'type':'result','subtype':'success','result':'ok','modelUsage':{" +
            "'claude-haiku':{'inputTokens':10,'cacheReadInputTokens':0,'contextWindow':200000}," +
            "'claude-opus':{'inputTokens':900,'cacheReadInputTokens':40000,'contextWindow':1000000}}}"));
        Assert.Equal(1000000, transcript.ContextWindow);
    }

    [Fact]
    public void It_adds_up_what_the_turn_used()
    {
        var transcript = new AgentTranscript(Folder);
        Assert.Null(transcript.Usage);
        // One call streams a line per block, its usage on each: counted once, as last given.
        transcript.Read(Json("{'type':'assistant','message':{'id':'m1','usage':{'input_tokens':2,'cache_creation_input_tokens':1000,'cache_read_input_tokens':50000,'output_tokens':10},'content':[]}}"));
        transcript.Read(Json("{'type':'assistant','message':{'id':'m1','usage':{'input_tokens':2,'cache_creation_input_tokens':1000,'cache_read_input_tokens':50000,'output_tokens':300},'content':[]}}"));
        transcript.Read(Json("{'type':'assistant','message':{'id':'m2','usage':{'input_tokens':1,'cache_creation_input_tokens':500,'cache_read_input_tokens':51000,'output_tokens':100},'content':[]}}"));
        // A subagent's call counts too, but not for the main context's peak.
        transcript.Read(Json("{'type':'assistant','parent_tool_use_id':'t1','message':{'id':'s1','usage':{'input_tokens':5,'cache_read_input_tokens':90000,'output_tokens':5},'content':[]}}"));
        Assert.Equal(new TurnUsage(3, 8, 405, 191000, 1500, 51601), transcript.Usage);

        // The result's sum over every model wins: it knows calls the stream did not show.
        transcript.Read(Json("{'type':'result','subtype':'success','result':'ok','modelUsage':{" +
            "'claude-haiku':{'inputTokens':100,'outputTokens':50,'cacheReadInputTokens':0,'cacheCreationInputTokens':0}," +
            "'claude-opus':{'inputTokens':8,'outputTokens':405,'cacheReadInputTokens':191000,'cacheCreationInputTokens':1500}}}"));
        Assert.Equal(new TurnUsage(3, 108, 455, 191000, 1500, 51601), transcript.Usage);
    }

    [Fact]
    public void Text_goes_out_at_once_with_the_tools_used_before_it()
    {
        var transcript = new AgentTranscript(Folder);
        var file = Path.Combine(Folder, "api", "Program.cs").Replace("\\", "\\\\");

        Assert.Empty(transcript.Read(Json("{'type':'system','subtype':'init','session_id':'s-1'}")));
        var first = Assert.Single(transcript.Read(Text("I will add the endpoint.")));
        Assert.Equal("I will add the endpoint.", first.Text);
        Assert.Empty(first.Steps);

        Assert.Empty(transcript.Read(Tool("Edit", Json($"{{'file_path':'{file}'}}"))));
        Assert.Empty(transcript.Read(Tool("Bash", Json("{'command':'dotnet test\\nmore'}"))));
        Assert.Empty(transcript.Read(Tool("TodoWrite", "{}")));
        Assert.Empty(transcript.Read(Json("{'type':'user','message':{'content':[{'type':'tool_result'}]}}")));

        var second = Assert.Single(transcript.Read(Text("Done.")));
        Assert.Equal("Done.", second.Text);
        Assert.Equal(["Edited api/Program.cs", "Ran dotnet test"], second.Steps);

        Assert.Empty(transcript.Read(Json("{'type':'result','subtype':'success','is_error':false,'result':'Done.','session_id':'s-1'}")));
        Assert.Null(transcript.Flush());
        Assert.Equal("s-1", transcript.SessionId);
        Assert.False(transcript.Failed);
    }

    [Fact]
    public void Steps_without_text_go_out_after_a_while_and_at_the_end()
    {
        var now = DateTime.UtcNow;
        var transcript = new AgentTranscript(Folder, () => now);
        Assert.Empty(transcript.Read(Tool("Glob", Json("{'pattern':'**/*.cs'}"))));
        now += AgentTranscript.StepDelay;
        var waited = Assert.Single(transcript.Read(Json("{'type':'user','message':{'content':[]}}")));
        Assert.Equal("", waited.Text);
        Assert.Equal(["Looked for **/*.cs"], waited.Steps);

        Assert.Empty(transcript.Read(Tool("Read", Json("{'file_path':'x.cs'}"))));
        Assert.Equal(["Read x.cs"], transcript.Flush()?.Steps);
    }

    [Fact]
    public void Process_tools_read_as_what_they_did_and_tool_lookups_not_at_all()
    {
        var transcript = new AgentTranscript(Folder);
        Assert.Empty(transcript.Read(Tool("ToolSearch", Json("{'query':'select:mcp__foreman__start_process'}"))));
        Assert.Empty(transcript.Read(Tool("mcp__foreman__start_process", Json("{'name':'game','command':'npm run dev'}"))));
        Assert.Empty(transcript.Read(Tool("mcp__foreman__list_processes", "{}")));
        Assert.Empty(transcript.Read(Tool("mcp__foreman__restart_process", Json("{'name':'game'}"))));
        Assert.Empty(transcript.Read(Tool("mcp__github__create_issue", "{}")));
        Assert.Equal(["Started game (npm run dev)", "Restarted game", "Used create_issue (github)"], transcript.Flush()?.Steps);
    }

    [Fact]
    public void An_error_result_and_noise_are_read_as_such()
    {
        var transcript = new AgentTranscript(Folder);
        Assert.Empty(transcript.Read("not json"));
        Assert.Empty(transcript.Read(""));
        transcript.Read(Json("{'type':'result','subtype':'error_max_turns','is_error':true,'result':'Too many turns'}"));
        Assert.True(transcript.Failed);
        Assert.Equal("Too many turns", transcript.ResultText);
    }
}

public sealed class SessionRunnerTests
{
    private static Job Job(params JobMessage[] messages) =>
        new(Guid.NewGuid(), "Foreman", [new Repository(Guid.NewGuid(), "api", "x"), new Repository(Guid.NewGuid(), "ui", "y")], null, null, messages);

    [Fact]
    public void One_message_goes_as_it_is_several_say_who_wrote_them()
    {
        Assert.Equal("Go.", SessionRunner.Prompt(Job(new JobMessage(1, "Ann", "Go."))));
        Assert.Equal("Ann:\nGo.\n\nChatGPT for Ann:\nFaster.",
            SessionRunner.Prompt(Job(new JobMessage(1, "Ann", "Go."), new JobMessage(2, "ChatGPT for Ann", "Faster."))));
    }

    [Fact]
    public void The_agent_is_told_where_it_works()
    {
        var context = SessionRunner.Context(Job(), "foreman/abcd1234");
        Assert.Contains("api/, ui/", context);
        Assert.Contains("foreman/abcd1234", context);
        // Through Foreman the person's browser reaches one port per link, never the worker's localhost.
        Assert.Contains("relative path", context);
        Assert.Contains("Files git ignores", context);
    }
}

public sealed class SessionFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "foreman-daemon-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            // Git marks its objects read-only.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, directory, CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Trim();
    }

    /// <summary>A repository with one commit, to clone from by its path.</summary>
    private async Task<string> Origin(string name)
    {
        var origin = Path.Combine(_root, "origin", name);
        Directory.CreateDirectory(origin);
        await Git(origin, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(origin, "README.md"), name);
        await Git(origin, "add", ".");
        await Git(origin, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first");
        return origin;
    }

    [Fact]
    public async Task Every_repository_gets_a_worktree_on_the_sessions_branch_and_later_ones_are_added()
    {
        var options = new DaemonOptions { WorkDirectory = Path.Combine(_root, "work") };
        var folders = new SessionFolders(options, NullLogger<SessionFolders>.Instance);
        var api = new Repository(Guid.NewGuid(), "api", await Origin("api"));
        var session = Guid.NewGuid();
        var job = new Job(session, "Why am I broke", [api], null, null, []);

        var (path, branch) = await folders.Prepare(job, CancellationToken.None);
        Assert.Equal(Path.Combine(options.WorkDirectory, "why-am-i-broke", SessionFolders.ShortId(session)), path);
        Assert.Equal(SessionFolders.BranchFor(session), branch);
        Assert.Equal("api", await File.ReadAllTextAsync(Path.Combine(path, "api", "README.md")));
        Assert.Equal(branch, await Git(Path.Combine(path, "api"), "branch", "--show-current"));
        // Not tracking the default branch: a push must never land there.
        Assert.Equal("", (await Processes.Run("git", ["config", $"branch.{branch}.merge"], Path.Combine(path, "api"), CancellationToken.None)).Output.Trim());

        var ui = new Repository(Guid.NewGuid(), "ui", await Origin("ui"));
        var again = job with { Repositories = [api, ui], Checkout = new Checkout(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), branch, path) };
        await folders.Prepare(again, CancellationToken.None);
        Assert.Equal("ui", await File.ReadAllTextAsync(Path.Combine(path, "ui", "README.md")));
    }

    [Theory]
    [InlineData("Why am I broke", "why-am-i-broke")]
    [InlineData("  SourFace!! ", "sourface")]
    [InlineData("***", "project")]
    public void A_project_name_becomes_a_folder_name(string name, string slug) =>
        Assert.Equal(slug, SessionFolders.Slug(name));
}

public sealed class AppTunnelTests
{
    /// <summary>An app on one loopback address only, as Python's http.server (IPv4) or Vite on Windows (IPv6).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_app_on_one_loopback_address_answers_at_once(bool ipv6)
    {
        var listener = new System.Net.Sockets.TcpListener(ipv6 ? System.Net.IPAddress.IPv6Loopback : System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptSocketAsync();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await using var stream = await AppTunnel.ConnectLoopback(port, CancellationToken.None);
            // Windows gives up on the other address only after two seconds.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
            using var accepted = await accept;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Nothing_listening_is_an_error()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(async () => await AppTunnel.ConnectLoopback(port, CancellationToken.None));
    }
}
