using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

public sealed class UsageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 17, 0, 0, TimeSpan.Zero);
    private readonly string _work = Path.Combine(Path.GetTempPath(), "foreman-usage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }

    private static string Json(string s) => s.Replace('\'', '"');

    // As Claude Code 2.1.292 writes them (trimmed).
    private static readonly string Event = Json(
        "{'type':'rate_limit_event','rate_limit_info':{'status':'allowed','resetsAt':1796419200,'rateLimitType':'five_hour','isUsingOverage':false," +
        "'unifiedWindows':{'five_hour':{'utilization':0.24,'resetsAt':1796419200},'seven_day':{'utilization':0.5,'resetsAt':1796652000}," +
        "'something_new':{'utilization':0.9}}},'session_id':'s'}");

    private static readonly string[] UsageOutput =
    [
        Json("{'type':'system','subtype':'init','session_id':'s'}"),
        Json("{'type':'assistant','message':{'model':'<synthetic>','content':[{'type':'text','text':'Current session: 28% used'}]}," +
            "'usage_report':{'rate_limits':{'limits':[" +
            "{'kind':'session','group':'session','percent':28,'resets_at':'2026-12-04T21:20:00.409284+00:00','scope':null,'severity':'normal','is_active':false}," +
            "{'kind':'weekly_all','group':'weekly','percent':51,'resets_at':'2026-12-07T14:00:00+00:00','scope':null,'severity':'normal','is_active':true}," +
            "{'kind':'weekly_scoped','group':'weekly','percent':18,'resets_at':'2026-12-07T14:00:00+00:00','scope':{'model':{'display_name':'Fable'},'surface':null},'severity':'warning','is_active':false}]," +
            "'extra_usage':{'is_enabled':false,'monthly_limit':null}}},'local_command_run':{'command':'usage','args':''}}"),
        Json("{'type':'result','subtype':'success','is_error':false,'num_turns':0,'total_cost_usd':0,'local_command':'usage','result':'...'}"),
    ];

    [Fact]
    public void A_rate_limit_event_gives_the_session_and_the_week_in_percent()
    {
        var windows = UsageParser.FromEvent(JsonDocument.Parse(Event).RootElement, Now);
        Assert.Equal(2, windows.Count);
        Assert.Equal(new UsageWindow("session", null, 24, DateTimeOffset.FromUnixTimeSeconds(1796419200), null, Now), windows[0]);
        Assert.Equal(new UsageWindow("weekly_all", null, 50, DateTimeOffset.FromUnixTimeSeconds(1796652000), null, Now), windows[1]);

        // Without unifiedWindows: the one it is about.
        var single = UsageParser.FromEvent(JsonDocument.Parse(Json(
            "{'type':'rate_limit_event','rate_limit_info':{'status':'allowed_warning','rateLimitType':'seven_day','utilization':0.81,'resetsAt':1796652000}}")).RootElement, Now);
        Assert.Equal("weekly_all", Assert.Single(single).Kind);
        Assert.Equal(81, single[0].Percent);

        // No utilization: nothing to show.
        Assert.Empty(UsageParser.FromEvent(JsonDocument.Parse(Json("{'type':'rate_limit_event','rate_limit_info':{'status':'rejected','resetsAt':1}}")).RootElement, Now));
    }

    [Fact]
    public void Usage_gives_every_limit_with_its_model_and_severity()
    {
        var check = UsageParser.FromUsageCommand(UsageOutput, Now);
        Assert.Null(check.Problem);
        Assert.False(check.ExtraUsage);
        Assert.Equal(["session", "weekly_all", "weekly_scoped"], check.Windows!.Select(w => w.Kind));
        var fable = check.Windows![2];
        Assert.Equal("Fable", fable.Model);
        Assert.Equal(18, fable.Percent);
        Assert.Equal("warning", fable.Severity);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero), fable.ResetsAt);
    }

    [Fact]
    public void Usage_says_why_it_has_no_limits()
    {
        // Handed to the model (an older Claude Code): never ask again.
        Assert.Equal("not_local", UsageParser.FromUsageCommand(
            [Json("{'type':'result','subtype':'success','num_turns':1,'result':'I cannot run /usage'}")], Now).Problem);
        Assert.Equal("no_report", UsageParser.FromUsageCommand(
            [Json("{'type':'result','subtype':'success','num_turns':0,'local_command':'usage'}")], Now).Problem);
        Assert.Equal("no_limits", UsageParser.FromUsageCommand(
            [Json("{'type':'assistant','usage_report':{'rate_limits':null}}"), Json("{'type':'result','num_turns':0,'local_command':'usage'}")], Now).Problem);
        // No result: it did not run through; ask again later.
        Assert.Equal("failed", UsageParser.FromUsageCommand(["garbage", ""], Now).Problem);
    }

    [Fact]
    public void The_transcript_hands_on_what_an_event_told_once()
    {
        var transcript = new AgentTranscript(_work);
        Assert.Empty(transcript.Read(Event));
        Assert.Equal(2, transcript.TakeUsage().Count);
        Assert.Empty(transcript.TakeUsage());
    }

    [Fact]
    public void Turns_update_what_usage_said_and_usage_replaces_it_and_it_survives_a_restart()
    {
        var now = Now;
        var monitor = Monitor(() => now);
        Assert.Null(monitor.Latest);
        Assert.True(monitor.Due());

        monitor.Checked(UsageParser.FromUsageCommand(UsageOutput, now));
        Assert.Equal(3, monitor.Latest!.Windows.Count);
        Assert.Equal(now, monitor.Latest.CheckedAt);
        Assert.False(monitor.Due());

        // A turn later: the session and the week are newer; the model's week stays as /usage saw it.
        now += TimeSpan.FromMinutes(1);
        monitor.Observe(UsageParser.FromEvent(JsonDocument.Parse(Event).RootElement, now));
        var windows = monitor.Latest.Windows;
        Assert.Equal(24, windows.Single(w => w.Kind == "session").Percent);
        Assert.Equal(now, windows.Single(w => w.Kind == "session").ObservedAt);
        // Same window, so the severity /usage gave stays.
        Assert.Equal("normal", windows.Single(w => w.Kind == "session").Severity);
        Assert.Equal(Now, windows.Single(w => w.Kind == "weekly_scoped").ObservedAt);

        // After a turn, /usage is asked again once the last check is old enough.
        monitor.TurnEnded();
        Assert.False(monitor.Due());
        now = Now + UsageMonitor.AfterTurnGap;
        Assert.True(monitor.Due());

        // A failed check keeps what was known and says why.
        monitor.Checked(new UsageCheck(null, "failed"));
        Assert.Equal("failed", monitor.Latest.Problem);
        Assert.Equal(3, monitor.Latest.Windows.Count);

        var restarted = Monitor(() => now);
        var kept = restarted.Latest!;
        Assert.Equal((monitor.Latest.CheckedAt, monitor.Latest.Problem), (kept.CheckedAt, kept.Problem));
        Assert.Equal(monitor.Latest.Windows, kept.Windows);
    }

    [Fact]
    public void When_usage_reaches_the_model_it_is_not_asked_again()
    {
        var now = Now;
        var monitor = Monitor(() => now);
        monitor.Checked(new UsageCheck(null, "not_local"));
        now += TimeSpan.FromDays(1);
        Assert.False(monitor.Due());
    }

    /* ------------------------------- the account ------------------------------- */

    private const string Account = "6f1c2a8e-3b4d-4e5f-9a0b-1c2d3e4f5a6b";
    private const string Team = "c0ffee00-1234-4abc-8def-0123456789ab";

    /// <summary>A .claude.json as Claude Code writes it, signed in to <paramref name="account"/> (trimmed).</summary>
    private void SignIn(string account, string? organization = Team)
    {
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, ".claude.json"), Json(
            "{'numStartups':12,'userID':'0a1b2c3d4e5f','oauthAccount':{'accountUuid':'" + account + "','emailAddress':'ann@example.com'," +
            (organization is null ? "" : "'organizationUuid':'" + organization + "',") +
            "'organizationRole':'user','organizationType':'claude_team','displayName':'Ann'}}"));
    }

    [Fact]
    public void The_account_is_its_two_ids_and_nothing_else_of_what_claude_code_keeps()
    {
        var path = Path.Combine(_work, ".claude.json");
        Assert.Null(ClaudeAccount.Read(path));

        SignIn(Account.ToUpperInvariant());
        var account = ClaudeAccount.Read(path);
        Assert.Equal(new ClaudeAccount(Account, Team), account);
        Assert.DoesNotContain("example.com", account!.ToString());

        SignIn(Account, organization: null);
        Assert.Equal(new ClaudeAccount(Account, null), ClaudeAccount.Read(path));

        foreach (var file in new[] { "{'oauthAccount':{'accountUuid':'ann@example.com'}}", "{'primaryApiKey':'x'}", "{'oauthAccount':", "" })
        {
            File.WriteAllText(path, Json(file));
            Assert.Null(ClaudeAccount.Read(path));
        }
    }

    [Fact]
    public void A_turns_limits_are_the_accounts_only_when_it_stayed_signed_in()
    {
        var now = Now;
        var monitor = AccountMonitor(() => now);
        SignIn(Account);
        var signedIn = monitor.Account();
        Assert.Equal(new ClaudeAccount(Account, Team), signedIn);

        monitor.Observe(UsageParser.FromEvent(JsonDocument.Parse(Event).RootElement, now), signedIn);
        Assert.All(monitor.Latest!.Windows, w => Assert.Equal((Account, Team), (w.Account, w.Organization)));

        // Someone signed in to another account during the next turn: whose these limits are is not certain.
        SignIn("0d9e8f7a-6b5c-4d3e-8f1a-2b3c4d5e6f70");
        now += TimeSpan.FromMinutes(1);
        monitor.Observe(UsageParser.FromEvent(JsonDocument.Parse(Event).RootElement, now), signedIn);
        Assert.All(monitor.Latest!.Windows.Where(w => w.ObservedAt == now), w => Assert.Equal((null, null), (w.Account, w.Organization)));

        // Without an account to start with, none either.
        now += TimeSpan.FromMinutes(1);
        monitor.Observe(UsageParser.FromEvent(JsonDocument.Parse(Event).RootElement, now));
        Assert.All(monitor.Latest!.Windows.Where(w => w.ObservedAt == now), w => Assert.Null(w.Account));
    }

    private UsageMonitor AccountMonitor(Func<DateTimeOffset> clock) =>
        new(new DaemonOptions { WorkDirectory = _work, Claude = new ClaudeOptions { ConfigDirectory = _work } }, NullLogger<UsageMonitor>.Instance, clock);

    private UsageMonitor Monitor(Func<DateTimeOffset> clock) =>
        new(new DaemonOptions { WorkDirectory = _work }, NullLogger<UsageMonitor>.Instance, clock);
}
