using Microsoft.Extensions.Options;
using Foreman.Api.Telemetry;
using Foreman.Api.Workers;

namespace Foreman.Api.Tests;

/// <summary>Which Claude account, organization and quota pool telemetry and limits are of, and how a pool's limit is read.</summary>
public sealed class ClaudeAccountsTests
{
    private const string Key = "a-test-key-of-at-least-thirty-two-characters";
    private const string Account = "6f1c2a8e-3b4d-4e5f-9a0b-1c2d3e4f5a6b";
    private const string OtherAccount = "0d9e8f7a-6b5c-4d3e-8f1a-2b3c4d5e6f70";
    private const string Team = "c0ffee00-1234-4abc-8def-0123456789ab";
    private const string Personal = "11111111-2222-4333-8444-555555555555";

    private static ClaudeAccounts Accounts(string? key = Key) => new(Options.Create(new TelemetrySettings { PseudonymKey = key }));

    [Fact]
    public void The_same_ids_give_the_same_pseudonyms_however_they_are_written()
    {
        var a = Accounts().Of(Account, Team);
        var b = Accounts().Of($" {Account.ToUpperInvariant()} ", $"{{{Team}}}");

        Assert.Equal(a, b);
        Assert.Matches("^acct-[0-9a-f]{20}$", a.Account);
        Assert.Matches("^org-[0-9a-f]{20}$", a.Organization);
        Assert.Matches("^pool-[0-9a-f]{20}$", a.QuotaPool);
    }

    [Fact]
    public void An_account_is_one_identity_and_each_of_its_organizations_another_pool()
    {
        var team = Accounts().Of(Account, Team);
        var personal = Accounts().Of(Account, Personal);
        var colleague = Accounts().Of(OtherAccount, Team);

        Assert.Equal(team.Account, personal.Account);
        Assert.NotEqual(team.QuotaPool, personal.QuotaPool);
        Assert.Equal(team.Organization, colleague.Organization);
        Assert.NotEqual(team.Account, colleague.Account);
        Assert.NotEqual(team.QuotaPool, colleague.QuotaPool);
        // Each kind its own: the account's pseudonym is no organization's or pool's.
        Assert.NotEqual(team.Account![5..], Accounts().Of(null, Account).Organization![4..]);
    }

    [Fact]
    public void A_pool_needs_both_ids_and_nothing_else_counts_as_one()
    {
        Assert.Equal((true, (string?)null), (Accounts().Of(Account, null).Account is not null, Accounts().Of(Account, null).QuotaPool));
        Assert.Equal(ClaudeIdentity.Unknown, Accounts().Of(null, null));
        Assert.Equal(ClaudeIdentity.Unknown, Accounts().Of("ann@example.com", "Ann's team"));
        Assert.Equal(ClaudeIdentity.Unknown, Accounts().Of(Guid.Empty.ToString(), Guid.Empty.ToString()));
    }

    [Fact]
    public void Without_a_long_enough_key_no_account_is_told()
    {
        Assert.Equal(ClaudeIdentity.Unknown, Accounts(null).Of(Account, Team));
        Assert.Equal(ClaudeIdentity.Unknown, Accounts("short").Of(Account, Team));
        Assert.NotEqual(Accounts().Of(Account, Team).Account, Accounts(Key + "-rotated").Of(Account, Team).Account);
    }

    /* --------------------------------- pools --------------------------------- */

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-09T12:00:00Z");

    private static (string, UsageWindowDto) Seen(string worker, string? pool, double percent, int minutesAgo, DateTimeOffset? resets,
        string kind = "session") =>
        (worker, new UsageWindowDto(kind, null, percent, resets, null, Now.AddMinutes(-minutesAgo), QuotaPool: pool));

    [Fact]
    public void A_pools_limit_is_its_latest_valid_observation_in_each_window()
    {
        var resets = Now.AddHours(3);
        var limits = QuotaTelemetry.Pools(
        [
            Seen("dev-01", "pool-a", 40, 30, resets),
            // The rate limit event tells the reset to the second: the same window.
            Seen("dev-02", "pool-a", 35, 5, resets.AddSeconds(-0.6)),
            // Reset already: says nothing of the window now.
            Seen("dev-03", "pool-a", 99, 1, Now.AddMinutes(-1)),
            // Reset early, as Anthropic sometimes does: a window of its own, not joined.
            Seen("dev-03", "pool-a", 2, 2, Now.AddHours(5)),
        ], Now);

        Assert.Equal(2, limits.Count);
        var window = limits.Single(l => l.ResetsAt < Now.AddHours(4));
        Assert.Equal((35.0, Now.AddMinutes(-5), 2), (window.Percent, window.ObservedAt, window.Workers));
        Assert.Equal(2.0, limits.Single(l => l.ResetsAt > Now.AddHours(4)).Percent);
    }

    [Fact]
    public void Limits_of_unknown_pools_stay_each_workers_own_and_kinds_stay_apart()
    {
        var resets = Now.AddHours(3);
        var limits = QuotaTelemetry.Pools(
        [
            Seen("dev-01", null, 40, 30, resets),
            Seen("dev-02", null, 35, 5, resets),
            Seen("dev-02", null, 60, 5, Now.AddDays(3), kind: "weekly_all"),
            Seen("dev-01", "pool-a", 10, 5, null),
            Seen("dev-02", "pool-a", 12, 2, null),
        ], Now);

        Assert.Equal(4, limits.Count);
        Assert.Equal([("dev-01", "session", 40.0), ("dev-02", "session", 35.0), ("dev-02", "weekly_all", 60.0)],
            limits.Where(l => l.QuotaPool is null).Select(l => (l.Worker!, l.Kind, l.Percent)).Order());
        // Without a reset both are of the one window there is.
        var pool = limits.Single(l => l.QuotaPool == "pool-a");
        Assert.Equal((12.0, 2, (string?)null), (pool.Percent, pool.Workers, pool.Worker));
    }
}
