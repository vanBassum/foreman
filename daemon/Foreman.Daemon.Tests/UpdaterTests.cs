namespace Foreman.Daemon.Tests;

/// <summary>When the worker updates itself, and when it leaves itself alone.</summary>
public sealed class UpdaterTests
{
    private static readonly WorkerRelease Release = new("sha-222222222222",
    [
        new WorkerReleaseFile("win-x64", "/api/worker/download/win-x64", "aa", 10),
        new WorkerReleaseFile("linux-x64", "/api/worker/download/linux-x64", "bb", 20),
    ]);

    [Fact]
    public void A_download_on_another_version_updates_to_its_platforms_build()
    {
        var (file, reason) = Updater.Decide(true, "sha-111111111111", true, "linux-x64", Release);

        Assert.Equal("/api/worker/download/linux-x64", file?.Url);
        Assert.Null(reason);
    }

    [Fact]
    public void The_same_version_stays()
    {
        var (file, reason) = Updater.Decide(true, "sha-222222222222", true, "win-x64", Release);

        Assert.Null(file);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData(false, "sha-111111111111", true, "win-x64")]   // turned off
    [InlineData(true, "dev", true, "win-x64")]                 // a local build
    [InlineData(true, "sha-111111111111", false, "win-x64")]   // dotnet run, a build folder
    [InlineData(true, "sha-111111111111", true, "osx-arm64")]  // no build for this platform
    [InlineData(true, "sha-111111111111", true, null)]         // an unknown platform
    public void Otherwise_it_does_not_update_and_says_why(bool enabled, string current, bool singleFile, string? rid)
    {
        var (file, reason) = Updater.Decide(enabled, current, singleFile, rid, Release);

        Assert.Null(file);
        Assert.NotNull(reason);
    }

    [Fact]
    public void A_Foreman_without_builds_updates_nothing()
    {
        var (file, reason) = Updater.Decide(true, "sha-111111111111", true, "win-x64", new WorkerRelease(null, []));

        Assert.Null(file);
        Assert.NotNull(reason);
    }

    [Fact]
    public void A_local_build_is_dev()
    {
        Assert.Equal("dev", Updater.CurrentVersion);
        Assert.NotNull(Updater.CurrentRid());
    }
}
