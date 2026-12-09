using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Foreman.Api.Telemetry;

namespace Foreman.Api.Workers;

/// <summary>One usage limit as the daemon sends it (daemon/Foreman.Daemon/Usage.cs).</summary>
/// <param name="Account">The Claude account Claude Code was signed in with when it said so (its .claude.json), as an id;
/// null when the daemon could not tell for sure. Pseudonymized on arrival, never kept as it came.</param>
/// <param name="Organization">That account's organization, as <paramref name="Account"/>.</param>
public sealed record UsageWindowInput(
    string? Kind,
    string? Model,
    double Percent,
    DateTimeOffset? ResetsAt,
    string? Severity,
    DateTimeOffset ObservedAt,
    string? Account = null,
    string? Organization = null);

/// <summary>The usage limits of the Claude subscription the worker is signed in with, as its daemon knows them.</summary>
public sealed record UsageReportInput(
    UsageWindowInput[]? Windows,
    DateTimeOffset? CheckedAt = null,
    string? Problem = null,
    bool? ExtraUsage = null);

/// <summary>
/// One limit of the subscription: <see cref="Kind"/> "session" (five hours),
/// "weekly_all", "weekly_scoped" (one <see cref="Model"/>'s week), or another
/// Claude Code names. <see cref="Percent"/>: used, 0 to 100, as Claude Code said
/// it at <see cref="ObservedAt"/>.
/// </summary>
/// <param name="EvenPacePercent">
/// Where <see cref="Percent"/> would be now had the limit been spent evenly over
/// its window (five hours, a week): the share of the window gone by. Null when not known.
/// </param>
/// <param name="AheadPoints">
/// <see cref="Percent"/> minus <see cref="EvenPacePercent"/>: above 0 it is spent
/// faster than the window lasts (slow down), below 0 there is room.
/// </param>
/// <param name="Account">The pseudonym of the account the limit is of (<see cref="ClaudeAccounts"/>); null when not known.</param>
/// <param name="Organization">The pseudonym of its organization; null when not known.</param>
/// <param name="QuotaPool">The pseudonym of the seat (account in organization) the limit is of; null unless both are known.</param>
public sealed record UsageWindowDto(
    string Kind,
    string? Model,
    double Percent,
    DateTimeOffset? ResetsAt,
    string? Severity,
    DateTimeOffset ObservedAt,
    double? EvenPacePercent = null,
    double? AheadPoints = null,
    string? Account = null,
    string? Organization = null,
    string? QuotaPool = null)
{
    private static readonly Dictionary<string, TimeSpan> Lengths = new()
    {
        ["session"] = TimeSpan.FromHours(5),
        ["weekly_all"] = TimeSpan.FromDays(7),
        ["weekly_scoped"] = TimeSpan.FromDays(7),
    };

    /// <summary>With the pace as of <paramref name="now"/>; unchanged when the window's length or reset is not known, or it is over.</summary>
    public UsageWindowDto WithPace(DateTimeOffset now)
    {
        if (ResetsAt is not { } resets || !Lengths.TryGetValue(Kind, out var length) || resets <= now) return this;
        var even = Math.Round(Math.Clamp((1 - (resets - now) / length) * 100, 0, 100), 1);
        return this with { EvenPacePercent = even, AheadPoints = Math.Round(Percent - even, 1) };
    }
}

/// <summary>
/// <see cref="CheckedAt"/>: when the daemon last asked Claude Code's /usage;
/// <see cref="Problem"/>: why that gave no limits, null when it did.
/// <see cref="ReportedAt"/>: when the daemon last sent this.
/// </summary>
public sealed record UsageReportDto(
    IReadOnlyList<UsageWindowDto> Windows,
    DateTimeOffset? CheckedAt,
    string? Problem,
    bool? ExtraUsage,
    DateTimeOffset ReportedAt);

/// <summary>A worker of the user's and its usage; <see cref="Usage"/> null when its daemon has reported none (yet).</summary>
public sealed record WorkerUsageDto(Guid WorkerId, string WorkerName, bool Online, UsageReportDto? Usage);

/// <summary>
/// The Claude subscription usage of each worker, as its daemon last reported it
/// in its poll. It is the worker owner's own account, so only the owner sees
/// it, and the AI they connected (get_usage, to spare the limits): never the
/// people of a project the worker is lent to, never in the workspace. Kept in
/// memory only, as the processes are: the daemon
/// keeps its last report and sends it with every poll.
/// </summary>
public sealed class WorkerUsage(TimeProvider clock, ClaudeAccounts accounts)
{
    public const int MaxWindows = 12;

    /// <summary>Whatever a daemon claims, a time in the future is now.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    private static readonly Regex Code = new("^[a-z0-9_]{1,40}$", RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<Guid, UsageReportDto> _reports = new();

    /// <summary>The daemon's report replaces the last one. A daemon from before usage sends none: nothing changes.</summary>
    public void Reported(Guid workerId, UsageReportInput? input)
    {
        if (input is null) return;
        var now = clock.GetUtcNow();
        DateTimeOffset NotAfterNow(DateTimeOffset at) => at > now + Skew ? now : at;

        var windows = (input.Windows ?? [])
            .Where(w => w is not null && w.Kind is not null && Code.IsMatch(w.Kind) && double.IsFinite(w.Percent))
            .Take(MaxWindows)
            .Select(w =>
            {
                var identity = accounts.Of(w.Account, w.Organization);
                return new UsageWindowDto(
                    w.Kind!,
                    Cut(w.Model, 60),
                    Math.Round(Math.Clamp(w.Percent, 0, 100), 1),
                    w.ResetsAt,
                    w.Severity is { } s && Code.IsMatch(s) ? s : null,
                    NotAfterNow(w.ObservedAt),
                    Account: identity.Account,
                    Organization: identity.Organization,
                    QuotaPool: identity.QuotaPool);
            })
            .ToList();
        _reports[workerId] = new UsageReportDto(
            windows,
            input.CheckedAt is { } checkedAt ? NotAfterNow(checkedAt) : null,
            input.Problem is { } p && Code.IsMatch(p) ? p : null,
            input.ExtraUsage,
            now);
    }

    /// <summary>The last report, with each limit's pace as of now.</summary>
    public UsageReportDto? Of(Guid workerId)
    {
        if (_reports.GetValueOrDefault(workerId) is not { } report) return null;
        var now = clock.GetUtcNow();
        return report with { Windows = report.Windows.Select(w => w.WithPace(now)).ToList() };
    }

    /// <summary>Every worker's last report, as its daemon said it (no pace): for <see cref="Telemetry.QuotaTelemetry"/>.</summary>
    public IReadOnlyList<KeyValuePair<Guid, UsageReportDto>> All() => _reports.ToArray();

    /// <summary>The worker is gone: so is what it said.</summary>
    public void Forget(Guid workerId) => _reports.TryRemove(workerId, out _);

    private static string? Cut(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length > max ? value[..max] : value;
}
