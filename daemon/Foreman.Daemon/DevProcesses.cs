using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Foreman.Daemon;

public enum DevProcessStatus
{
    Running,
    Stopped,
    Failed,
}

/// <summary>A process as Foreman sees it (api/Foreman.Api/Workers/WorkerProcesses.cs).</summary>
public sealed record DevProcessReport(
    Guid Id,
    Guid SessionId,
    string Name,
    string Command,
    string Directory,
    DevProcessStatus Status,
    int? ExitCode,
    IReadOnlyList<int> Ports,
    IReadOnlyList<string> Output);

/// <summary>
/// The long-running processes of the sessions on this machine: a dev server,
/// an API, a watcher. They belong to a session's folder, not to a turn of the
/// agent: they keep running after Claude Code is done, until the agent or the
/// person stops them, or the daemon stops. The ports a process prints as
/// localhost addresses ("Local: http://localhost:5173/") are what Foreman
/// offers to open.
/// </summary>
public sealed partial class DevProcesses(ILogger<DevProcesses> logger) : IDisposable
{
    public const int MaxPerSession = 8;
    public const int OutputLines = 500;
    public const int ReportedLines = 100;
    public const int LineMaxLength = 1000;
    public const int NameMaxLength = 60;
    public const int CommandMaxLength = 2000;

    private readonly ConcurrentDictionary<Guid, DevProcess> _processes = new();

    public IReadOnlyList<DevProcess> List(Guid? sessionId = null) =>
        _processes.Values.Where(p => sessionId is null || p.SessionId == sessionId)
            .OrderBy(p => p.StartedAt).ToList();

    public DevProcess? Find(Guid sessionId, string name) =>
        _processes.Values.FirstOrDefault(p => p.SessionId == sessionId && string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    public DevProcess? Find(Guid id) => _processes.GetValueOrDefault(id);

    /// <summary>
    /// Starts <paramref name="command"/> through the shell in
    /// <paramref name="directory"/>; a process of the session with the same
    /// name is stopped first and takes its place (a restart).
    /// </summary>
    public DevProcess Start(Guid sessionId, string sessionFolder, string name, string command, string? directory = null)
    {
        name = ValidName(name);
        command = command?.Trim() ?? "";
        if (command.Length is 0 or > CommandMaxLength)
            throw new ArgumentException($"The command must be 1 to {CommandMaxLength} characters.");
        var folder = Inside(sessionFolder, directory);

        var existing = Find(sessionId, name);
        if (existing is null && List(sessionId).Count >= MaxPerSession)
            throw new ArgumentException($"A session can have at most {MaxPerSession} processes; stop or remove one first.");

        var process = existing ?? new DevProcess(Guid.NewGuid(), sessionId, sessionFolder, name);
        process.Launch(command, folder, logger);
        _processes[process.Id] = process;
        return process;
    }

    public void Stop(DevProcess process) => process.Stop();

    public void Restart(DevProcess process) => process.Launch(process.Command, process.Directory, logger);

    /// <summary>Stops it and forgets it: it no longer shows in Foreman.</summary>
    public void Remove(DevProcess process)
    {
        process.Stop();
        _processes.TryRemove(process.Id, out _);
    }

    /// <summary>Applies what the person asked for in Foreman's UI.</summary>
    public void Apply(ProcessCommand command)
    {
        if (Find(command.ProcessId) is not { } process) return;
        switch (command.Action)
        {
            case "stop": Stop(process); break;
            case "restart": Restart(process); break;
            case "remove": Remove(process); break;
        }
    }

    public IReadOnlyList<DevProcessReport> Report() => List().Select(p => p.Report()).ToList();

    public void Dispose()
    {
        foreach (var process in _processes.Values) process.Stop();
    }

    internal static string ValidName(string? raw)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length is 0 or > NameMaxLength)
            throw new ArgumentException($"The name must be 1 to {NameMaxLength} characters, e.g. \"ui\" or \"api\".");
        return name;
    }

    /// <summary>A subfolder of the session's folder (e.g. "ui"), never outside it.</summary>
    internal static string Inside(string sessionFolder, string? directory)
    {
        var root = Path.GetFullPath(sessionFolder);
        if (string.IsNullOrWhiteSpace(directory) || directory.Trim() is "." or "./") return root;
        var full = Path.GetFullPath(Path.Combine(root, directory.Trim()));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.Equals(root, comparison) && !full.StartsWith(prefix, comparison))
            throw new ArgumentException("The directory must be inside your working folder.");
        if (!System.IO.Directory.Exists(full)) throw new ArgumentException($"There is no folder {directory} in your working folder.");
        return full;
    }

    /// <summary>The localhost ports a line of output names, e.g. Vite's "Local: http://localhost:5173/".</summary>
    internal static IEnumerable<int> Ports(string line)
    {
        foreach (Match match in LocalAddress().Matches(Ansi().Replace(line, "")))
            if (int.TryParse(match.Groups[1].Value, out var port) && port is > 0 and <= 65535)
                yield return port;
    }

    [GeneratedRegex(@"\bhttps?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]):(\d{2,5})\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalAddress();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07]*\x07")]
    internal static partial Regex Ansi();
}

/// <summary>One managed process. Its id stays the same across restarts.</summary>
public sealed class DevProcess(Guid id, Guid sessionId, string sessionFolder, string name)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<string> _output = new();
    private readonly List<int> _ports = [];
    private Process? _process;
    private int _generation;

    public Guid Id { get; } = id;
    public Guid SessionId { get; } = sessionId;
    public string SessionFolder { get; } = sessionFolder;
    public string Name { get; } = name;
    public string Command { get; private set; } = "";
    public string Directory { get; private set; } = sessionFolder;
    public DateTimeOffset StartedAt { get; private set; }
    public DevProcessStatus Status { get; private set; } = DevProcessStatus.Stopped;
    public int? ExitCode { get; private set; }

    public IReadOnlyList<int> Ports
    {
        get { lock (_lock) return _ports.ToList(); }
    }

    public IReadOnlyList<string> Output(int lines)
    {
        lock (_lock) return _output.Skip(Math.Max(0, _output.Count - lines)).ToList();
    }

    /// <summary>The folder relative to the session's, as the agent and the person name it.</summary>
    public string RelativeDirectory => Path.GetRelativePath(SessionFolder, Directory) is var r && r != "." ? r.Replace('\\', '/') : ".";

    public DevProcessReport Report() =>
        new(Id, SessionId, Name, Command, RelativeDirectory, Status, ExitCode, Ports, Output(DevProcesses.ReportedLines));

    internal void Launch(string command, string directory, ILogger logger)
    {
        Stop();
        Process process;
        int generation;
        lock (_lock)
        {
            Command = command;
            Directory = directory;
            StartedAt = DateTimeOffset.UtcNow;
            ExitCode = null;
            _ports.Clear();
            _output.Clear();
            generation = ++_generation;

            process = new Process { StartInfo = StartInfo(command, directory), EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => Append(generation, e.Data);
            process.ErrorDataReceived += (_, e) => Append(generation, e.Data);
            process.Exited += (_, _) => Exited(generation, process);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            Status = DevProcessStatus.Running;
        }
        logger.LogInformation("Process {Name} of session {Session}: {Command}", Name, SessionId, command);
    }

    internal void Stop()
    {
        Process? process;
        lock (_lock)
        {
            process = _process;
            _process = null;
            _generation++;
            if (Status == DevProcessStatus.Running) Status = DevProcessStatus.Stopped;
        }
        if (process is null) return;
        Processes.Kill(process);
        process.Dispose();
    }

    private void Append(int generation, string? line)
    {
        if (line is null) return;
        if (line.Length > DevProcesses.LineMaxLength) line = line[..DevProcesses.LineMaxLength] + "…";
        lock (_lock)
        {
            if (generation != _generation) return;
            _output.AddLast(DevProcesses.Ansi().Replace(line, ""));
            while (_output.Count > DevProcesses.OutputLines) _output.RemoveFirst();
            foreach (var port in DevProcesses.Ports(line))
                if (!_ports.Contains(port)) _ports.Add(port);
        }
    }

    private void Exited(int generation, Process process)
    {
        int code;
        try
        {
            code = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        lock (_lock)
        {
            if (generation != _generation) return;
            ExitCode = code;
            Status = code == 0 ? DevProcessStatus.Stopped : DevProcessStatus.Failed;
            _process = null;
        }
    }

    /// <summary>Through the shell, as the agent would type it: "npm run dev", "dotnet watch".</summary>
    private static ProcessStartInfo StartInfo(string command, string directory)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            // cmd /s /c "…": cmd strips the outer quotes and runs the rest as typed.
            info.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
        }
        // Nobody sits at this machine: no browser to open, no colours to read.
        info.Environment["BROWSER"] = "none";
        info.Environment["NO_COLOR"] = "1";
        info.Environment["FORCE_COLOR"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return info;
    }
}
