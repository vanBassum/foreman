using System.Text.Json;

namespace Foreman.Daemon;

/// <summary>
/// One usage limit of the Claude subscription this machine is signed in with,
/// as Claude Code last reported it. <see cref="Kind"/> as /usage names it:
/// "session" (the five hours), "weekly_all", "weekly_scoped" (one model's own
/// week, <see cref="Model"/>). <see cref="Percent"/>: used, 0 to 100.
/// <see cref="Severity"/>: "normal", "warning" or "critical", when known.
/// <see cref="Account"/> and <see cref="Organization"/>: the ids of the account
/// Claude Code was signed in with when it said so (<see cref="ClaudeAccount"/>),
/// null when that is not certain. Foreman pseudonymizes them on arrival.
/// </summary>
public sealed record UsageWindow(
    string Kind,
    string? Model,
    double Percent,
    DateTimeOffset? ResetsAt,
    string? Severity,
    DateTimeOffset ObservedAt,
    string? Account = null,
    string? Organization = null);

/// <summary>
/// The Claude account Claude Code is signed in with, as its .claude.json says
/// (oauthAccount): the account's and its organization's ids, nothing else. No
/// e-mail address, no credentials. Null when it is not signed in with an account
/// (an API key, say) or the file cannot be read.
/// </summary>
public sealed record ClaudeAccount(string Account, string? Organization)
{
    /// <summary>Where Claude Code keeps it: in its own folder when it has one (CLAUDE_CONFIG_DIR), otherwise in the home folder.</summary>
    public static string FilePath(ClaudeOptions claude) => claude.ConfigDirectory is { } folder
        ? Path.Combine(folder, ".claude.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");

    public static ClaudeAccount? Read(string path)
    {
        try
        {
            // Claude Code may be writing it.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(file);
            if (!document.RootElement.TryGetProperty("oauthAccount", out var account) || account.ValueKind != JsonValueKind.Object) return null;
            return Id(account, "accountUuid") is { } id ? new ClaudeAccount(id, Id(account, "organizationUuid")) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Id(JsonElement account, string property) =>
        account.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var id) && id != Guid.Empty ? id.ToString("D") : null;
}

/// <summary>
/// What the daemon knows of the subscription's limits. <see cref="CheckedAt"/>:
/// the last time it asked Claude Code's /usage; <see cref="Problem"/>: why that
/// gave no limits ("no_report", "no_limits", "not_local", "failed"), null when
/// it did. <see cref="ExtraUsage"/>: whether usage beyond the plan is turned on.
/// </summary>
public sealed record UsageReport(
    IReadOnlyList<UsageWindow> Windows,
    DateTimeOffset? CheckedAt = null,
    string? Problem = null,
    bool? ExtraUsage = null);

/// <summary>What /usage answered: the limits, or why there are none.</summary>
public sealed record UsageCheck(IReadOnlyList<UsageWindow>? Windows, string? Problem, bool? ExtraUsage = null);

/// <summary>
/// Reads the two places Claude Code tells the subscription's limits, both
/// without a model call and without credentials:
/// <list type="bullet">
/// <item>/usage sent as the prompt: a local command whose message carries a
/// usage_report with every limit (the session, the week, a model's week).</item>
/// <item>rate_limit_event, which comes along with a turn's answers: the
/// session's and the week's utilization, fresher while sessions run.</item>
/// </list>
/// </summary>
public static class UsageParser
{
    /// <summary>How rate_limit_event names the windows /usage calls session and weekly_all. Others it may name are left to /usage.</summary>
    private static readonly Dictionary<string, string> EventKinds = new()
    {
        ["five_hour"] = "session",
        ["seven_day"] = "weekly_all",
    };

    /// <summary>The windows a rate_limit_event line tells; empty when it is none or tells nothing we show.</summary>
    public static IReadOnlyList<UsageWindow> FromEvent(JsonElement root, DateTimeOffset now)
    {
        if (Str(root, "type") != "rate_limit_event"
            || !root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object) return [];

        var windows = new List<UsageWindow>();
        if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
        {
            foreach (var window in unified.EnumerateObject())
                if (EventWindow(window.Name, window.Value, now) is { } w) windows.Add(w);
        }
        else if (Str(info, "rateLimitType") is { } type && EventWindow(type, info, now) is { } only)
        {
            windows.Add(only);
        }
        return windows;
    }

    private static UsageWindow? EventWindow(string name, JsonElement value, DateTimeOffset now)
    {
        if (!EventKinds.TryGetValue(name, out var kind) || value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number) return null;
        DateTimeOffset? resets = value.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        // A fraction here (0.27); /usage says 27.
        return new UsageWindow(kind, null, Percent(u.GetDouble() * 100), resets, null, now);
    }

    /// <summary>
    /// What the output of `claude -p` with /usage as its prompt says, one
    /// stream-json line after another. A model took a turn (an older Claude
    /// Code that hands /usage to the model): "not_local". No result at all: "failed".
    /// </summary>
    public static UsageCheck FromUsageCommand(IEnumerable<string> lines, DateTimeOffset now)
    {
        UsageCheck? found = null;
        int? turns = null;
        foreach (var line in lines)
        {
            if (Parse(line) is not { } root) continue;
            switch (Str(root, "type"))
            {
                case "assistant" when root.TryGetProperty("usage_report", out var report):
                    found = FromReport(report, now);
                    break;
                case "result":
                    turns = root.TryGetProperty("num_turns", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
                    break;
            }
        }
        // No result: Claude Code did not get that far (not signed in, crashed). Worth another try later.
        if (turns is null) return new UsageCheck(null, "failed");
        if (turns > 0) return new UsageCheck(null, "not_local");
        return found ?? new UsageCheck(null, "no_report");
    }

    private static UsageCheck FromReport(JsonElement report, DateTimeOffset now)
    {
        if (report.ValueKind != JsonValueKind.Object
            || !report.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object
            || !limits.TryGetProperty("limits", out var list) || list.ValueKind != JsonValueKind.Array)
            return new UsageCheck(null, "no_limits");

        bool? extra = limits.TryGetProperty("extra_usage", out var e) && e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("is_enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? enabled.GetBoolean() : null;

        var windows = new List<UsageWindow>();
        foreach (var limit in list.EnumerateArray())
        {
            if (limit.ValueKind != JsonValueKind.Object || Str(limit, "kind") is not { Length: > 0 and <= 40 } kind) continue;
            if (!limit.TryGetProperty("percent", out var p) || p.ValueKind != JsonValueKind.Number) continue;
            var model = limit.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.Object
                && scope.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.Object ? Str(m, "display_name") : null;
            DateTimeOffset? resets = Str(limit, "resets_at") is { } at && DateTimeOffset.TryParse(at, out var parsed) ? parsed : null;
            windows.Add(new UsageWindow(kind, Cut(model, 60), Percent(p.GetDouble()), resets, Cut(Str(limit, "severity"), 20), now));
        }
        return new UsageCheck(windows, null, extra);
    }

    private static double Percent(double value) => Math.Round(Math.Clamp(value, 0, 100), 1);

    private static string? Cut(string? value, int max) => value is { Length: > 0 } v ? v.Length > max ? v[..max] : v : null;

    private static JsonElement? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var root = JsonDocument.Parse(line).RootElement;
            return root.ValueKind == JsonValueKind.Object ? root : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// The subscription's usage limits as Claude Code on this machine tells them,
/// for Foreman to show the worker's owner. It asks /usage (a local command of
/// Claude Code: no model call, nothing paid) at start, every
/// <see cref="CheckInterval"/>, and after a turn; between those it takes what
/// comes along with the turns. It reads no credentials and estimates nothing.
/// The last report is kept in ".foreman/usage.json" across restarts.
/// </summary>
public sealed class UsageMonitor(DaemonOptions options, ILogger<UsageMonitor> logger, Func<DateTimeOffset>? clock = null)
{
    /// <summary>How often /usage is asked while nothing else asks it: its endpoint is rate limited.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);

    /// <summary>After a turn, /usage is asked again once the last check is at least this old.</summary>
    public static readonly TimeSpan AfterTurnGap = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _lock = new();
    private UsageReport? _latest;
    private bool _loaded;
    private bool _turnEnded;
    private bool _stopped;
    private Task _checking = Task.CompletedTask;

    private string FilePath => Path.Combine(options.StateDirectory, "usage.json");

    public UsageReport? Latest
    {
        get
        {
            lock (_lock)
            {
                Load();
                return _latest;
            }
        }
    }

    /// <summary>The account Claude Code is signed in with now.</summary>
    public ClaudeAccount? Account() => ClaudeAccount.Read(ClaudeAccount.FilePath(options.Claude));

    /// <summary>
    /// A turn of a session reported windows: newer ones replace what was known of them. <paramref name="signedIn"/>: the
    /// account as the turn started; the windows are its only when it still is (no sign-in in between).
    /// </summary>
    public void Observe(IReadOnlyList<UsageWindow> windows, ClaudeAccount? signedIn = null)
    {
        if (windows.Count == 0) return;
        windows = Of(windows, signedIn is not null && signedIn == Account() ? signedIn : null);
        lock (_lock)
        {
            Load();
            var known = _latest?.Windows ?? [];
            var merged = known.ToList();
            foreach (var window in windows)
            {
                var i = merged.FindIndex(w => w.Kind == window.Kind && w.Model == window.Model);
                if (i < 0) merged.Add(window);
                else if (merged[i].ObservedAt <= window.ObservedAt)
                    // The event has no severity: keep the one /usage gave, as long as the window did not start over
                    // (/usage tells its reset to the microsecond, the event to the second).
                    merged[i] = window with { Severity = SameReset(merged[i].ResetsAt, window.ResetsAt) ? merged[i].Severity : null };
            }
            Save((_latest ?? new UsageReport([])) with { Windows = merged });
        }
    }

    private static IReadOnlyList<UsageWindow> Of(IReadOnlyList<UsageWindow> windows, ClaudeAccount? account) =>
        windows.Select(w => w with { Account = account?.Account, Organization = account?.Organization }).ToList();

    private static bool SameReset(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x && b is { } y && (x - y).Duration() < TimeSpan.FromMinutes(1);

    /// <summary>What /usage answered. Its limits are complete: they replace what was known.</summary>
    public void Checked(UsageCheck check)
    {
        lock (_lock)
        {
            Load();
            var previous = _latest ?? new UsageReport([]);
            Save(check.Windows is { } windows
                ? new UsageReport(windows, _now(), null, check.ExtraUsage)
                : previous with { CheckedAt = _now(), Problem = check.Problem });
            // Claude Code handed /usage to the model: asking again would spend the subscription.
            if (check.Problem == "not_local") _stopped = true;
        }
    }

    /// <summary>A turn ended: its work changed the usage.</summary>
    public void TurnEnded() => _turnEnded = true;

    /// <summary>Called with every poll: starts a check of /usage when one is due, in the background.</summary>
    public void Tick(CancellationToken ct)
    {
        if (!Due()) return;
        _turnEnded = false;
        _checking = Task.Run(() => Check(ct), CancellationToken.None);
    }

    internal bool Due()
    {
        if (_stopped || !_checking.IsCompleted) return false;
        var last = Latest?.CheckedAt;
        if (last is null) return true;
        var age = _now() - last.Value;
        return age >= CheckInterval || (_turnEnded && age >= AfterTurnGap);
    }

    private async Task Check(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CheckTimeout);
            Directory.CreateDirectory(options.StateDirectory);
            var before = Account();
            using var process = System.Diagnostics.Process.Start(Processes.ClaudeStartInfo(options.Claude,
                [
                    "-p", "--output-format", "stream-json", "--verbose",
                    // Nothing to keep, and no MCP servers to start for a local command.
                    "--no-session-persistence", "--strict-mcp-config",
                    // Should /usage reach a model after all, it is one short turn of the smallest.
                    "--max-turns", "1", "--model", "haiku",
                ],
                options.StateDirectory)) ?? throw new InvalidOperationException($"Could not start {options.Claude.Command}.");
            using var kill = timeout.Token.Register(() => Processes.Kill(process));
            // On stdin, as the turns do: an argument starting with / is a path to some shells.
            await process.StandardInput.WriteAsync("/usage");
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(CancellationToken.None);
            await errors;
            ct.ThrowIfCancellationRequested();
            var check = UsageParser.FromUsageCommand(output.Split('\n'), _now());
            // The limits are the account's that was signed in all along; after a sign-in in between, nobody's for sure.
            var account = before is not null && before == Account() ? before : null;
            if (check.Windows is { } windows) check = check with { Windows = Of(windows, account) };
            if (check.Problem is { } problem) logger.LogInformation("Claude Code's /usage gave no limits ({Problem})", problem);
            Checked(check);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not ask Claude Code for its usage: {Error}", e.Message);
            Checked(new UsageCheck(null, "failed"));
        }
    }

    private void Save(UsageReport report)
    {
        _latest = report;
        try
        {
            Directory.CreateDirectory(options.StateDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(report, ForemanClient.Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Could not keep the usage report: {Error}", e.Message);
        }
    }

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(FilePath))
                _latest = JsonSerializer.Deserialize<UsageReport>(File.ReadAllText(FilePath), ForemanClient.Json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug("No earlier usage report: {Error}", e.Message);
        }
    }
}
