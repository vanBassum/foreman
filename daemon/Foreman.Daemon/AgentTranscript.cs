using System.Text.Json;

namespace Foreman.Daemon;

/// <summary>A message for the session: what the agent said, and what it did on the way.</summary>
public sealed record AgentMessage(string Text, IReadOnlyList<string> Steps);

/// <summary>What the agent used in one turn, its subagents included.</summary>
/// <param name="InputTokens">Input neither read from nor written to the prompt cache.</param>
/// <param name="PeakContextTokens">The most the main agent's context held at one call.</param>
public sealed record TurnUsage(int Calls, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, int? PeakContextTokens);

/// <summary>
/// Reads Claude Code's output (--output-format stream-json, one JSON object a
/// line) and turns it into session messages as they come, so the person sees
/// the agent at work: each piece of text at once, with the tools it used
/// since the last message as one line each ("Edited api/Program.cs", "Ran
/// dotnet test"). Tools used without text go out on their own once they have
/// waited <see cref="StepDelay"/>, or at the end of the run.
/// </summary>
public sealed class AgentTranscript(string workingDirectory, Func<DateTime>? clock = null)
{
    /// <summary>How long tool steps wait for text to go with them.</summary>
    public static readonly TimeSpan StepDelay = TimeSpan.FromSeconds(5);

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly List<string> _steps = [];
    private DateTime _firstStepAt;
    private IReadOnlyList<UsageWindow> _usage = [];

    // Per model call (message id): its usage as last streamed; a reply comes in one line per block.
    private readonly Dictionary<string, (long Input, long Output, long CacheRead, long CacheWrite)> _calls = [];
    private (long Input, long Output, long CacheRead, long CacheWrite)? _resultTokens;
    private int? _peakContext;

    public string? SessionId { get; private set; }

    /// <summary>The run's result: set when Claude Code reports it.</summary>
    public bool? Failed { get; private set; }
    public string? ResultText { get; private set; }

    /// <summary>How much of the model's context the conversation fills: what its last reply was given, plus what it wrote.</summary>
    public int? ContextTokens { get; private set; }

    /// <summary>How many tokens the model holds, as the result reports it.</summary>
    public int? ContextWindow { get; private set; }

    /// <summary>
    /// What the turn used: its model calls, and their tokens as the result adds them up
    /// over every model (subagents included), or as the calls streamed when no result came.
    /// Null when the turn made no call.
    /// </summary>
    public TurnUsage? Usage
    {
        get
        {
            if (_calls.Count == 0 && _resultTokens is null) return null;
            var tokens = _resultTokens ?? _calls.Values.Aggregate((0L, 0L, 0L, 0L),
                (sum, c) => (sum.Item1 + c.Input, sum.Item2 + c.Output, sum.Item3 + c.CacheRead, sum.Item4 + c.CacheWrite));
            return new TurnUsage(_calls.Count, tokens.Item1, tokens.Item2, tokens.Item3, tokens.Item4, _peakContext);
        }
    }

    /// <summary>The subscription's usage limits a rate_limit_event told since the last call; empty when none came.</summary>
    public IReadOnlyList<UsageWindow> TakeUsage()
    {
        var usage = _usage;
        _usage = [];
        return usage;
    }

    /// <summary>Takes one line of output; returns the messages to post now.</summary>
    public IReadOnlyList<AgentMessage> Read(string line)
    {
        var ready = new List<AgentMessage>();
        Parse(line, ready);
        if (_steps.Count > 0 && _now() - _firstStepAt >= StepDelay && Flush() is { } steps) ready.Add(steps);
        return ready;
    }

    private void Parse(string line, List<AgentMessage> ready)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(line).RootElement;
        }
        catch (JsonException)
        {
            return;
        }
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("session_id", out var id) && id.ValueKind == JsonValueKind.String)
            SessionId = id.GetString();

        switch (Str(root, "type"))
        {
            case "assistant" when root.TryGetProperty("message", out var message)
                && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                if (message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (Str(message, "id") is { } callId)
                        _calls[callId] = (Long(usage, "input_tokens"), Long(usage, "output_tokens"),
                            Long(usage, "cache_read_input_tokens"), Long(usage, "cache_creation_input_tokens"));
                    // A subagent's replies say how full its own context is, not this one's.
                    if (Str(root, "parent_tool_use_id") is null)
                    {
                        ContextTokens = Int(usage, "input_tokens") + Int(usage, "cache_creation_input_tokens")
                            + Int(usage, "cache_read_input_tokens") + Int(usage, "output_tokens");
                        if (ContextTokens > (_peakContext ?? 0)) _peakContext = ContextTokens;
                    }
                }
                foreach (var block in content.EnumerateArray())
                {
                    switch (Str(block, "type"))
                    {
                        case "text" when Str(block, "text") is { } text && !string.IsNullOrWhiteSpace(text):
                            ready.Add(new AgentMessage(text.Trim(), _steps.ToList()));
                            _steps.Clear();
                            break;
                        case "tool_use":
                            if (Describe(block) is not { } step) break;
                            if (_steps.Count == 0) _firstStepAt = _now();
                            _steps.Add(step);
                            break;
                    }
                }
                break;

            case "rate_limit_event" when UsageParser.FromEvent(root, new DateTimeOffset(_now(), TimeSpan.Zero)) is { Count: > 0 } windows:
                _usage = windows;
                break;

            case "result":
                Failed = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True
                    || Str(root, "subtype") is { } subtype && subtype != "success";
                ResultText = Str(root, "result");
                // Per model; the main one is the one that read the most.
                if (root.TryGetProperty("modelUsage", out var models) && models.ValueKind == JsonValueKind.Object)
                    ContextWindow = models.EnumerateObject()
                        .Select(m => m.Value)
                        .Where(m => m.ValueKind == JsonValueKind.Object && Int(m, "contextWindow") > 0)
                        .OrderByDescending(m => (long)Int(m, "inputTokens") + Int(m, "cacheReadInputTokens") + Int(m, "cacheCreationInputTokens"))
                        .Select(m => (int?)Int(m, "contextWindow"))
                        .FirstOrDefault() ?? ContextWindow;
                if (root.TryGetProperty("modelUsage", out var perModel) && perModel.ValueKind == JsonValueKind.Object)
                {
                    var all = perModel.EnumerateObject().Select(m => m.Value).Where(m => m.ValueKind == JsonValueKind.Object).ToList();
                    _resultTokens = (all.Sum(m => Long(m, "inputTokens")), all.Sum(m => Long(m, "outputTokens")),
                        all.Sum(m => Long(m, "cacheReadInputTokens")), all.Sum(m => Long(m, "cacheCreationInputTokens")));
                }
                break;
        }
    }

    /// <summary>Steps not posted yet, at the end of the run or when they waited long enough.</summary>
    public AgentMessage? Flush()
    {
        if (_steps.Count == 0) return null;
        var message = new AgentMessage("", _steps.ToList());
        _steps.Clear();
        return message;
    }

    /// <summary>One line for a tool the agent used; null for bookkeeping that says nothing.</summary>
    internal string? Describe(JsonElement block)
    {
        var name = Str(block, "name") ?? "tool";
        var input = block.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
        string? Arg(string key) => input.ValueKind == JsonValueKind.Object ? Str(input, key) : null;

        return name switch
        {
            "Edit" or "MultiEdit" => $"Edited {RelativePath(Arg("file_path"))}",
            "Write" => $"Wrote {RelativePath(Arg("file_path"))}",
            "NotebookEdit" => $"Edited {RelativePath(Arg("notebook_path"))}",
            "Read" => $"Read {RelativePath(Arg("file_path"))}",
            "Bash" => $"Ran {FirstLine(Arg("command"))}",
            "Grep" => $"Searched for {Arg("pattern")}",
            "Glob" => $"Looked for {Arg("pattern")}",
            "WebFetch" => $"Fetched {Arg("url")}",
            "WebSearch" => $"Searched the web for {Arg("query")}",
            "Task" or "Agent" => $"Asked a subagent: {Arg("description")}",
            "TodoWrite" or "ToolSearch" => null,
            // The daemon's own process tools.
            Tools + "start_process" => $"Started {Arg("name")} ({FirstLine(Arg("command"))})",
            Tools + "restart_process" => $"Restarted {Arg("name")}",
            Tools + "stop_process" => $"Stopped {Arg("name")}",
            Tools + "process_output" => $"Read the output of {Arg("name")}",
            Tools + "list_processes" => null,
            Tools + "set_session_title" => $"Renamed the session to {Arg("title")}",
            _ when name.StartsWith("mcp__", StringComparison.Ordinal) && name.Split("__", 3) is [_, var server, var tool] =>
                $"Used {tool} ({server})",
            _ => $"Used {name}",
        };
    }

    /// <summary>How Claude Code names the tools of the daemon's MCP server.</summary>
    private const string Tools = "mcp__" + AgentToolServer.ServerName + "__";

    private string RelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "a file";
        try
        {
            var relative = Path.GetRelativePath(workingDirectory, path);
            return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static string FirstLine(string? command)
    {
        var line = (command ?? "").Split('\n', 2)[0].Trim();
        return line.Length > 120 ? line[..119] + "…" : line;
    }

    private static int Int(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    private static long Long(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : 0;

    private static string? Str(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
