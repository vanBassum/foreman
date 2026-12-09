using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Foreman.Daemon;

/// <summary>
/// This computer's own settings for personal checkouts, in
/// %APPDATA%\Foreman\local.json (~/.config/Foreman/local.json elsewhere):
/// apart from a worker's, which this computer may not run at all.
/// </summary>
public sealed class LocalSettings
{
    /// <summary>Where the projects' checkouts go: "&lt;root&gt;/&lt;project&gt;".</summary>
    public string? Root { get; set; }

    public static string DefaultPath => Path.Combine(WorkerSettings.Folder(null), "local.json");

    public static string DefaultRoot => OperatingSystem.IsWindows()
        ? @"C:\Workspace"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Workspace");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static LocalSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<LocalSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}

/// <summary>
/// The foreman-local:// link handler: what a click on "Open on this computer" in
/// Foreman starts, "foreman-worker local handle &lt;link&gt;". Registered for the
/// user alone (Windows: HKCU\Software\Classes; Linux: a .desktop file under
/// ~/.local/share/applications). macOS needs an app bundle for that: there
/// the person runs the command Foreman shows instead.
/// </summary>
public static class LocalLinkHandler
{
    private const string WindowsKey = @"Software\Classes\" + LocalRequest.Scheme;
    private const string DesktopFile = LocalRequest.Scheme + ".desktop";

    public static string WindowsCommand(string exe) => $"\"{exe}\" local handle \"%1\"";

    /// <summary>The command registered now, or null.</summary>
    public static string? Registered()
    {
        if (OperatingSystem.IsWindows())
            return Registry.CurrentUser.OpenSubKey(WindowsKey + @"\shell\open\command")?.GetValue("") as string;
        if (OperatingSystem.IsLinux())
            return File.Exists(LinuxDesktopPath)
                ? File.ReadLines(LinuxDesktopPath).FirstOrDefault(l => l.StartsWith("Exec="))?[5..]
                : null;
        return null;
    }

    /// <summary>Registers this program for foreman-local:// links. Null when done; otherwise why not.</summary>
    public static string? Register(string exe)
    {
        if (OperatingSystem.IsWindows())
        {
            RegisterWindows(exe);
            return null;
        }
        if (OperatingSystem.IsLinux()) return RegisterLinux(exe);
        return "This system has no link handler Foreman can register. Run the command Foreman shows beside the link instead.";
    }

    public static void Unregister()
    {
        if (OperatingSystem.IsWindows()) Registry.CurrentUser.DeleteSubKeyTree(WindowsKey, throwOnMissingSubKey: false);
        else if (OperatingSystem.IsLinux() && File.Exists(LinuxDesktopPath)) File.Delete(LinuxDesktopPath);
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows(string exe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(WindowsKey);
        key.SetValue("", "URL:Foreman personal checkout");
        key.SetValue("URL Protocol", "");
        using var command = key.CreateSubKey(@"shell\open\command");
        command.SetValue("", WindowsCommand(exe));
    }

    private static string LinuxDesktopPath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data
            ? data
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "applications", DesktopFile);

    private static string? RegisterLinux(string exe)
    {
        // The Exec line has its own quoting; a path that would need more than plain quotes is refused.
        if (exe.Any(c => c is '"' or '`' or '$' or '\\' or '%' || char.IsControl(c)))
            return $"The path {exe} has characters a .desktop file cannot hold. Move foreman-worker to a plainer path.";
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxDesktopPath)!);
        File.WriteAllText(LinuxDesktopPath, $"""
            [Desktop Entry]
            Type=Application
            Name=Foreman personal checkout
            Exec="{exe}" local handle %u
            Terminal=true
            NoDisplay=true
            MimeType=x-scheme-handler/{LocalRequest.Scheme};

            """);
        try
        {
            using var xdg = Process.Start(new ProcessStartInfo("xdg-mime", ["default", DesktopFile, $"x-scheme-handler/{LocalRequest.Scheme}"]) { UseShellExecute = false });
            xdg?.WaitForExit(10_000);
            return xdg is { ExitCode: 0 } ? null : "xdg-mime did not take the handler; links may not open it.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "xdg-mime is not installed; links may not open it. Run the command Foreman shows instead.";
        }
    }
}

/// <summary>
/// "foreman-worker local …": personal checkouts on the person's own computer,
/// apart from the worker (which this computer need not run). Never pairs,
/// never takes work, never touches a work directory.
/// </summary>
public static class LocalCommand
{
    private const string Usage = """
        Personal checkouts of Foreman projects on this computer.

          foreman-worker local setup [--root <folder>]   choose the root and register foreman-local:// links
          foreman-worker local status                    show the root, the link handler and what is found
          foreman-worker local open "<link>" [--root <folder>] [--yes] [--no-vscode]
                                                         make or reuse the checkout and open it in VS Code
          foreman-worker local remove                    unregister the link handler (checkouts stay)
        """;

    public static async Task<int> Run(string[] args)
    {
        try
        {
            return args switch
            {
                ["setup", .. var rest] => Setup(Option(rest, "--root")),
                ["status"] => Status(),
                ["remove"] => Remove(),
                // What a click on a link starts: the link alone, never options (it comes from a web page).
                ["handle", var link] => await Open(link, root: null, yes: false, vsCode: true, fromLink: true),
                ["handle", ..] => Fail("A link starts this with the link alone."),
                ["open", var link, .. var rest] when !link.StartsWith("--") =>
                    await Open(link, Option(rest, "--root"), rest.Contains("--yes"), !rest.Contains("--no-vscode"), fromLink: false),
                _ => Help(),
            };
        }
        catch (LocalCheckoutException e)
        {
            return Fail(e.Message);
        }
    }

    private static string? Option(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        if (at < 0) return null;
        if (at + 1 >= args.Length) throw new LocalCheckoutException($"{name} needs a value.");
        return args[at + 1];
    }

    private static int Help()
    {
        Console.WriteLine(Usage);
        return 2;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine();
        Console.Error.WriteLine($"  {message}");
        Console.Error.WriteLine();
        return 1;
    }

    private static string Root(string? given, out string? problem)
    {
        var settings = LocalSettings.Load(LocalSettings.DefaultPath);
        return LocalCheckout.ValidRoot(given ?? settings.Root ?? LocalSettings.DefaultRoot, out problem) ?? "";
    }

    private static int Setup(string? rootOption)
    {
        var root = Root(rootOption, out var problem);
        if (problem is not null) return Fail(problem);
        var workers = LocalCheckout.KnownWorkerFolders();
        if (workers.FirstOrDefault(w => IsWithin(root, w) || IsWithin(w, root)) is { } worker)
            return Fail($"{root} and the work directory of a Foreman worker ({worker}) overlap. Choose a root apart from it.");

        new LocalSettings { Root = root }.Save(LocalSettings.DefaultPath);
        Console.WriteLine($"  Root      {root}   (in {LocalSettings.DefaultPath})");
        var exe = Environment.ProcessPath;
        var registration = exe is null ? "This program's path is unknown." : LocalLinkHandler.Register(exe);
        Console.WriteLine(registration is null
            ? $"  Links     {LocalRequest.Scheme}:// opens {exe}"
            : $"  Links     not registered: {registration}");
        if (exe is not null && Path.GetFileName(Path.GetDirectoryName(exe)) is { } dir && dir.StartsWith("net", StringComparison.Ordinal))
            Console.WriteLine("            (a build from the source: run setup again from the downloaded foreman-worker to keep the handler when bin is cleaned)");
        Console.WriteLine();
        Console.WriteLine("  In Foreman, \"Open on this computer\" now clones the project here and opens VS Code.");
        return 0;
    }

    private static bool IsWithin(string path, string folder) =>
        (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar)
        .StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static int Status()
    {
        var saved = LocalSettings.Load(LocalSettings.DefaultPath).Root;
        var root = Root(null, out var problem);
        Console.WriteLine($"  Root      {(problem is null ? root : problem)}{(saved is null ? "   (default: not set up yet)" : "")}");
        var registered = LocalLinkHandler.Registered();
        var exe = Environment.ProcessPath;
        Console.WriteLine(registered is null
            ? "  Links     not registered: run `foreman-worker local setup`"
            : $"  Links     {registered}" + (exe is not null && !registered.Contains(exe, StringComparison.OrdinalIgnoreCase) ? "   (another copy of foreman-worker)" : ""));
        var git = Processes.Run("git", ["--version"], Environment.CurrentDirectory, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"  Git       {(git.ExitCode == 0 ? git.Output.Trim() : "not found on the PATH")}");
        if (problem is null && Directory.Exists(root))
        {
            var checkouts = Directory.EnumerateDirectories(root)
                .Where(d => File.Exists(Path.Combine(d, LocalCheckout.MarkerFile)))
                .Select(Path.GetFileName)
                .ToList();
            Console.WriteLine($"  Projects  {(checkouts.Count == 0 ? "none yet" : string.Join(", ", checkouts))}");
        }
        foreach (var worker in LocalCheckout.KnownWorkerFolders())
            Console.WriteLine($"  Worker    {worker}   (the worker's alone: never used for a personal checkout)");
        PortNote();
        return 0;
    }

    private static int Remove()
    {
        LocalLinkHandler.Unregister();
        Console.WriteLine($"  {LocalRequest.Scheme}:// links no longer open foreman-worker. Settings and checkouts stay.");
        return 0;
    }

    private static async Task<int> Open(string link, string? root, bool yes, bool vsCode, bool fromLink)
    {
        var code = await OpenInner(link, root, yes, vsCode, fromLink);
        // Started by a link, the window would close before anything is read.
        if (fromLink && code != 0 && !Console.IsInputRedirected)
        {
            Console.WriteLine("  Press Enter to close.");
            Console.ReadLine();
        }
        return code;
    }

    private static async Task<int> OpenInner(string link, string? rootOption, bool yes, bool vsCode, bool fromLink)
    {
        var request = LocalRequest.Parse(link);
        var root = Root(rootOption, out var problem);
        if (problem is not null) return Fail(problem);

        var checkout = new LocalCheckout(LocalCheckout.KnownWorkerFolders(), showGit: !Console.IsOutputRedirected);
        var plan = await checkout.Plan(request, root, CancellationToken.None);
        Show(plan);
        if (!plan.CanGo)
        {
            Console.WriteLine("  Nothing was changed.");
            return 1;
        }

        if (plan.Changes && !yes)
        {
            if (Console.IsInputRedirected)
                return Fail("This would clone or write files: add --yes to go ahead without being asked.");
            Console.Write("  Go ahead? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                Console.WriteLine("  Nothing was changed.");
                return fromLink ? 0 : 1;
            }
        }

        var outcome = await checkout.Run(plan, CancellationToken.None);
        Console.WriteLine();
        foreach (var name in outcome.Cloned) Console.WriteLine($"  Cloned    {name}");
        foreach (var failure in outcome.Failed) Console.WriteLine($"  Failed    {failure}");
        foreach (var warning in outcome.Warnings) Console.WriteLine($"  Note      {warning}");
        if (request.Branch is { } branch)
            Console.WriteLine($"""
                  The session works on {branch}, on its worker. Foreman switches no branch here:
                  once that branch is pushed, `git fetch` and `git switch {branch}` in a repository yourself.
                """);
        if (outcome.WorkspaceFile is { } file)
        {
            Console.WriteLine($"  Workspace {file}");
            if (vsCode && !LocalCheckout.OpenInVsCode(file))
                Console.WriteLine("  VS Code did not open: open that file in VS Code yourself (File → Open Workspace from File).");
        }
        return outcome.Failed.Count == 0 ? 0 : 1;
    }

    private static void Show(LocalPlan plan)
    {
        Console.WriteLine();
        Console.WriteLine($"  Foreman project \"{plan.Request.ProjectName}\": personal checkout on this computer");
        Console.WriteLine($"  Folder    {plan.ProjectFolder}");
        var width = plan.Repositories.Select(r => r.Repository.Name.Length).DefaultIfEmpty(0).Max();
        foreach (var repository in plan.Repositories)
        {
            var what = repository.State switch
            {
                LocalRepositoryState.Clone => "clone ",
                LocalRepositoryState.Reuse => "use   ",
                _ => "skip  ",
            };
            var note = repository.State == LocalRepositoryState.Reuse ? $"{repository.Note} (left as it is)" : repository.Note;
            Console.WriteLine($"    {repository.Repository.Name.PadRight(width)}  {what} {note}");
        }
        Console.WriteLine($"  Workspace {plan.WorkspaceFile}" + plan.Workspace switch
        {
            WorkspaceChange.Create => " (new)",
            WorkspaceChange.AddFolders => " (adds the missing folders)",
            _ => "",
        });
        foreach (var warning in plan.Warnings) Console.WriteLine($"  Note      {warning}");
        foreach (var problem in plan.Problems) Console.WriteLine($"  Problem   {problem}");
        if (plan.CanGo) PortNote();
        Console.WriteLine();
    }

    /// <summary>A worker here runs its dev servers on this computer's localhost too.</summary>
    private static void PortNote()
    {
        if (LocalCheckout.KnownWorkerFolders().Count == 0) return;
        Console.WriteLine("  Ports     A Foreman worker works on this computer too: its dev servers listen on this localhost.");
        Console.WriteLine("            Give your own dev servers other ports, or they collide (the second one fails or moves).");
    }
}
