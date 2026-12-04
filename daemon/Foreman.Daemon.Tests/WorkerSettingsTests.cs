using Microsoft.Extensions.Configuration;

namespace Foreman.Daemon.Tests;

public sealed class WorkerSettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"foreman-worker-{Guid.NewGuid():N}", "worker.json");

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static ConfigurationManager Config(params (string Key, string Value)[] values)
    {
        var config = new ConfigurationManager();
        foreach (var (key, value) in values) config[key] = value;
        return config;
    }

    [Theory]
    [InlineData("foreman.example.nl", "https://foreman.example.nl")]
    [InlineData(" https://foreman.example.nl/ ", "https://foreman.example.nl")]
    [InlineData("http://localhost:5177", "http://localhost:5177")]
    [InlineData("ftp://foreman.example.nl", null)]
    [InlineData("https://foreman.example.nl/some/path", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void An_address_is_an_http_origin(string? input, string? expected) =>
        Assert.Equal(expected, WorkerSettings.NormalizeUrl(input));

    [Fact]
    public void What_was_given_is_remembered_and_used_the_next_time()
    {
        WorkerSettings.Apply(Config(("Foreman:ApiUrl", "https://foreman.example.nl/"), ("Foreman:WorkDirectory", "D:/work")), _path);

        var next = Config();
        WorkerSettings.Apply(next, _path);
        Assert.Equal("https://foreman.example.nl", next["Foreman:ApiUrl"]);
        Assert.Equal("D:/work", next["Foreman:WorkDirectory"]);
    }

    [Fact]
    public void What_is_given_wins_over_what_was_remembered()
    {
        new WorkerSettings { ApiUrl = "https://old.example.nl" }.Save(_path);

        var config = Config(("Foreman:ApiUrl", "https://new.example.nl"));
        WorkerSettings.Apply(config, _path);
        Assert.Equal("https://new.example.nl", config["Foreman:ApiUrl"]);
        Assert.Equal("https://new.example.nl", WorkerSettings.Load(_path).ApiUrl);
    }

    [Fact]
    public void A_broken_file_is_as_good_as_none()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "{ not json");
        Assert.Null(WorkerSettings.Load(_path).ApiUrl);
    }
}
