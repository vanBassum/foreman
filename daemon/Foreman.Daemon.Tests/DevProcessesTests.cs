using Microsoft.Extensions.Logging.Abstractions;

namespace Foreman.Daemon.Tests;

public sealed class DevProcessesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("foreman-dev-").FullName;
    private readonly DevProcesses _processes = new(NullLogger<DevProcesses>.Instance);
    private readonly Guid _project = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();

    public void Dispose()
    {
        _processes.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A process may still hold it for a moment.
        }
    }

    /// <summary>Prints a dev server's address, then keeps running.</summary>
    private static string Server(int port) => OperatingSystem.IsWindows()
        ? $"echo   Local:   http://localhost:{port}/ && ping -n 60 127.0.0.1 >nul"
        : $"echo '  Local:   http://localhost:{port}/' && sleep 60";

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; !condition() && i < 200; i++) await Task.Delay(50);
        Assert.True(condition());
    }

    [Theory]
    [InlineData("  ➜  Local:   http://localhost:5173/", 5173)]
    [InlineData("\u001b[32m  ➜\u001b[39m  \u001b[1mLocal\u001b[22m:   \u001b[36mhttp://localhost:\u001b[1m5174\u001b[22m/\u001b[39m", 5174)]
    [InlineData("Now listening on: http://127.0.0.1:5200", 5200)]
    [InlineData("Listening on http://0.0.0.0:8080 and http://[::1]:8081", 8080, 8081)]
    [InlineData("See https://example.com:8443/ for docs")]
    public void Ports_come_from_the_localhost_addresses_a_process_prints(string line, params int[] ports) =>
        Assert.Equal(ports, DevProcesses.Ports(line));

    [Fact]
    public void A_process_runs_only_inside_the_session_folder()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "ui"));
        Assert.Equal(Path.Combine(_folder, "ui"), DevProcesses.Inside(_folder, "ui"));
        Assert.Equal(Path.GetFullPath(_folder), DevProcesses.Inside(_folder, null));
        Assert.Throws<ArgumentException>(() => DevProcesses.Inside(_folder, ".."));
        Assert.Throws<ArgumentException>(() => DevProcesses.Inside(_folder, Path.GetTempPath()));
        Assert.Throws<ArgumentException>(() => DevProcesses.Inside(_folder, "missing"));
    }

    [Fact]
    public async Task A_dev_server_keeps_running_shows_its_port_and_stops_when_asked()
    {
        var process = _processes.Start(_project, null, _folder, "ui", Server(5199));
        await Until(() => process.Ports.Contains(5199));
        Assert.Equal(DevProcessStatus.Running, process.Status);

        var report = Assert.Single(_processes.Report());
        Assert.Equal((process.Id, _project, (Guid?)null, "ui", "."), (report.Id, report.ProjectId, report.SessionId, report.Name, report.Directory));
        Assert.Contains(report.Output, l => l.Contains("http://localhost:5199/"));

        // The same name again is a restart: same id, new command.
        var again = _processes.Start(_project, null, _folder, "UI", Server(5198));
        Assert.Same(process, again);
        await Until(() => process.Ports.Contains(5198));
        Assert.DoesNotContain(5199, process.Ports);

        _processes.Apply(new ProcessCommand(process.Id, "stop"));
        Assert.Equal(DevProcessStatus.Stopped, process.Status);
        _processes.Apply(new ProcessCommand(process.Id, "remove"));
        Assert.Empty(_processes.Report());
    }

    [Fact]
    public async Task A_process_that_ends_with_an_error_shows_as_failed()
    {
        var process = _processes.Start(_project, _session, _folder, "build", "exit 3");
        await Until(() => process.Status != DevProcessStatus.Running);
        Assert.Equal(DevProcessStatus.Failed, process.Status);
        Assert.Equal(3, process.ExitCode);
        Assert.Equal(_session, Assert.Single(_processes.List(_project)).SessionId);
        Assert.Empty(_processes.List(Guid.NewGuid()));
    }

    [Fact]
    public async Task A_name_is_the_environments_or_a_sessions_own_and_starting_it_in_another_folder_replaces_it()
    {
        var other = Directory.CreateDirectory(Path.Combine(_folder, "other")).FullName;
        var own = _processes.Start(_project, _session, _folder, "tool", "exit 0");
        var environment = _processes.Start(_project, null, _folder, "tool", "exit 0");
        await Until(() => own.Status != DevProcessStatus.Running && environment.Status != DevProcessStatus.Running);
        // The session's own does not take the environment's place, nor the other way round.
        Assert.NotSame(own, environment);
        Assert.Same(own, _processes.Find(_project, _session, "TOOL"));
        Assert.Same(environment, _processes.Find(_project, null, "TOOL"));

        var moved = _processes.Start(_project, null, other, "tool", "exit 0");
        Assert.NotSame(environment, moved);
        Assert.Same(moved, Assert.Single(_processes.OfEnvironment(_project)));
        Assert.Equal(2, _processes.List(_project).Count);
    }
}
