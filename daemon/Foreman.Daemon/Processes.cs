using System.Diagnostics;
using System.Text;

namespace Foreman.Daemon;

public sealed record ProcessResult(int ExitCode, string Output, string Error);

/// <summary>Starting programs: git and Claude Code. Arguments are passed as a list, never through a shell string.</summary>
public static class Processes
{
    /// <summary>
    /// Finds the program on the PATH. On Windows a bare name may be a .exe or a
    /// .cmd (npm installs Claude Code as claude.cmd), and a .cmd only runs
    /// through cmd.exe.
    /// </summary>
    public static ProcessStartInfo StartInfo(string command, IEnumerable<string> arguments, string workingDirectory)
    {
        var resolved = Resolve(command);
        var info = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows() && Path.GetExtension(resolved) is ".cmd" or ".bat")
        {
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/s");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(resolved);
        }
        else
        {
            info.FileName = resolved;
        }
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Git must never stop to ask for a password: there is nobody to answer.
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return info;
    }

    public const string ClaudeConfigDirectoryVariable = "CLAUDE_CONFIG_DIR";

    /// <summary>Claude Code, with its own folder (sign-in, settings, conversations) when the daemon has one set.</summary>
    public static ProcessStartInfo ClaudeStartInfo(ClaudeOptions claude, IEnumerable<string> arguments, string workingDirectory)
    {
        var info = StartInfo(claude.Command, arguments, workingDirectory);
        if (claude.ConfigDirectory is { } folder) info.Environment[ClaudeConfigDirectoryVariable] = folder;
        return info;
    }

    private static string Resolve(string command)
    {
        if (Path.IsPathRooted(command) || command.Contains('/') || command.Contains('\\')) return command;
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        if (OperatingSystem.IsWindows() && Path.HasExtension(command)) extensions = [""];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), command + extension.ToLowerInvariant());
                if (File.Exists(candidate)) return candidate;
            }
        return command;
    }

    /// <summary>Runs to the end and collects the output.</summary>
    public static async Task<ProcessResult> Run(string command, IEnumerable<string> arguments, string workingDirectory, CancellationToken ct)
    {
        using var process = Process.Start(StartInfo(command, arguments, workingDirectory))
            ?? throw new InvalidOperationException($"Could not start {command}.");
        process.StandardInput.Close();
        using var kill = ct.Register(() => Kill(process));
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return new ProcessResult(process.ExitCode, await output, await error);
    }

    public static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Gone already.
        }
    }
}
