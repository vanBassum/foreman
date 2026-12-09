using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Foreman.Daemon;

/* -------------------------------------------------------------------------- */
/*  A personal checkout: the project's repositories cloned on the person's     */
/*  own computer, under a root of their choosing ("C:\Workspace\<project>"),   */
/*  with a VS Code workspace beside them. Never a worker's folders: those      */
/*  belong to the agents and the environment. Foreman's UI hands out a         */
/*  foreman-local:// link (api/Foreman.Api/Workspace/LocalCheckout.cs); this   */
/*  side checks it, clones what is missing and opens VS Code. A clone that is  */
/*  there already is only looked at: never fetched, pulled, reset or switched. */
/* -------------------------------------------------------------------------- */

public sealed class LocalCheckoutException(string message) : Exception(message);

public sealed record LocalRepository(string Name, string Url);

/// <summary>What a foreman-local:// link asks for, checked: names that are safe folder names, addresses git may clone.</summary>
public sealed partial record LocalRequest(Guid ProjectId, string ProjectName, string Folder, string? Branch, IReadOnlyList<LocalRepository> Repositories)
{
    public const string Scheme = "foreman-local";
    public const int Version = 1;
    private const int MaxLinkLength = 32_000;

    private sealed record Payload(int V, Guid Project, string? Name, string? Folder, string? Branch, List<LocalRepository>? Repositories);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A link as Foreman makes it: "foreman-local://open?d=&lt;base64url JSON&gt;".</summary>
    public static LocalRequest Parse(string link)
    {
        link = link.Trim();
        if (link.Length > MaxLinkLength || !link.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase))
            throw new LocalCheckoutException($"This is no {Scheme}:// link from Foreman.");
        var query = link.IndexOf('?') is var q and >= 0 ? link[(q + 1)..] : "";
        var data = query.Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p is ["d", _])?[1];
        Payload? payload;
        try
        {
            payload = data is null ? null : JsonSerializer.Deserialize<Payload>(FromBase64Url(Uri.UnescapeDataString(data)), Json);
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            payload = null;
        }
        if (payload is null) throw new LocalCheckoutException("The link is damaged: copy it from Foreman again.");
        if (payload.V != Version)
            throw new LocalCheckoutException("This link needs a newer foreman-worker. Download it again from Foreman (Settings → Workers).");
        return Check(payload.Project, payload.Name, payload.Folder, payload.Branch, payload.Repositories ?? []);
    }

    private static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    private static LocalRequest Check(Guid project, string? name, string? folder, string? branch, List<LocalRepository> repositories)
    {
        if (project == Guid.Empty) throw new LocalCheckoutException("The link names no project.");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl))
            throw new LocalCheckoutException("The link has no valid project name.");
        if (folder is null || !ProjectFolderName().IsMatch(folder) || IsReservedName(folder))
            throw new LocalCheckoutException("The link has no valid folder name for the project.");
        if (branch is not null && (branch.Length is 0 or > 250 || branch.StartsWith('-') || branch.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
            throw new LocalCheckoutException("The link has no valid branch name.");
        if (repositories.Count is 0 or > 50) throw new LocalCheckoutException("The link lists no repositories.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in repositories)
        {
            if (repository.Name is not { } repositoryName || !IsRepositoryName(repositoryName))
                throw new LocalCheckoutException($"\"{repository.Name}\" is no safe folder name for a repository.");
            if (!seen.Add(repositoryName))
                throw new LocalCheckoutException($"Two repositories would share the folder \"{repositoryName}\".");
            if (repository.Url is null) throw new LocalCheckoutException($"{repositoryName}: the link has no address.");
        }
        return new LocalRequest(project, name.Trim(), folder, branch, repositories);
    }

    /// <summary>One folder name: what Foreman allows (letters, digits, '.', '-', '_'), not hidden, nothing Windows treats specially.</summary>
    public static bool IsRepositoryName(string name) =>
        RepositoryName().IsMatch(name) && !name.EndsWith('.') && !IsReservedName(name)
        && !string.Equals(name, LocalCheckout.MarkerFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>CON, NUL, COM1 and the like: Windows will not have them as a file or folder, not even with an extension.</summary>
    private static bool IsReservedName(string name) => ReservedName().IsMatch(name.Split('.')[0]);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,59}$")]
    private static partial Regex ProjectFolderName();

    [GeneratedRegex("^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex RepositoryName();

    [GeneratedRegex("^(con|prn|aux|nul|com[0-9]|lpt[0-9]|conin\\$|conout\\$)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();
}

/// <summary>Repository addresses as git takes them: which may be cloned here, and when two name the same repository.</summary>
public static partial class GitUrl
{
    private static readonly string[] Schemes = ["https", "http", "ssh", "git"];

    /// <summary>
    /// Null when this computer's git may clone it; otherwise why not. Only
    /// network addresses: a path is one on the worker, and file://, ext:: and
    /// the like are refused, as is an address with a password or token in it:
    /// credentials are left to the person's own git (SSH key, credential helper).
    /// </summary>
    public static string? Problem(string url)
    {
        if (url.Length is 0 or > 2000 || url.StartsWith('-') || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || url.Contains("::"))
            return "it is not an address git may clone here";
        if (url.Contains("://"))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "it is not a valid address";
            if (uri.Scheme == "file") return "it is a path on the worker, not an address this computer can clone from";
            if (!Schemes.Contains(uri.Scheme)) return $"git would use \"{uri.Scheme}\" for it, which is not allowed here";
            if (uri.Host.Length == 0 || uri.Host.StartsWith('-')) return "it has no valid host";
            if (uri.UserInfo.Contains(':'))
                return "it holds a password or token; leave credentials to your own git (SSH key or credential helper)";
            return null;
        }
        return ScpLike().IsMatch(url) ? null : "it is a path on the worker, not an address this computer can clone from";
    }

    /// <summary>
    /// What tells repositories apart: host and path, in lower case, without the
    /// user, the scheme and ".git". "git@github.com:me/x.git" and
    /// "https://github.com/me/x" are the same repository.
    /// </summary>
    public static string Key(string url)
    {
        string key;
        if (url.Contains("://") && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme != "file")
            key = uri.Host + "/" + Uri.UnescapeDataString(uri.AbsolutePath).Trim('/');
        else if (ScpLike().Match(url) is { Success: true } scp)
            key = scp.Groups["host"].Value + "/" + scp.Groups["path"].Value.Trim('/');
        else
            key = Path.GetFullPath(url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : url)
                .Replace('\\', '/').TrimEnd('/');
        if (key.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) key = key[..^4];
        return key.TrimEnd('/').ToLowerInvariant();
    }

    public static bool Same(string a, string b)
    {
        try
        {
            return Key(a) == Key(b);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or UriFormatException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>The address without a password or token, to show.</summary>
    public static string Redact(string url) =>
        url.Contains("://") && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Contains(':')
            ? new UriBuilder(uri) { Password = "", UserName = "" }.Uri.ToString()
            : url;

    // "git@github.com:me/x.git", "host:path": a host of two characters or more, so "C:\x" is not one.
    [GeneratedRegex(@"^(?:[A-Za-z0-9._~-]+@)?(?<host>[A-Za-z0-9][A-Za-z0-9.-]+):(?<path>[^:\\][^\\]*)$")]
    private static partial Regex ScpLike();
}

public enum LocalRepositoryState
{
    /// <summary>Not there yet: cloned.</summary>
    Clone,
    /// <summary>A clone of it is there: used as it is.</summary>
    Reuse,
    /// <summary>Cannot be cloned from this computer (a path on the worker): left out.</summary>
    Skip,
}

public sealed record LocalRepositoryPlan(LocalRepository Repository, string Folder, LocalRepositoryState State, string Note);

public enum WorkspaceChange { None, Create, AddFolders, CannotUpdate }

/// <summary>What opening the link would do, before anything is done. Any problem stops it all.</summary>
public sealed record LocalPlan(
    LocalRequest Request,
    string Root,
    string ProjectFolder,
    string WorkspaceFile,
    IReadOnlyList<LocalRepositoryPlan> Repositories,
    WorkspaceChange Workspace,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Warnings)
{
    public bool CanGo => Problems.Count == 0;

    /// <summary>Whether it clones or writes something: then the person is asked first.</summary>
    public bool Changes => Repositories.Any(r => r.State == LocalRepositoryState.Clone)
        || Workspace is WorkspaceChange.Create or WorkspaceChange.AddFolders;
}

public sealed record LocalOutcome(IReadOnlyList<string> Cloned, IReadOnlyList<string> Failed, string? WorkspaceFile, IReadOnlyList<string> Warnings);

/// <summary>
/// Plans and makes a personal checkout. <paramref name="workerFolders"/> are the
/// work directories of Foreman workers on this computer: nothing is ever made
/// in one, nor one swallowed by the checkout. With <paramref name="showGit"/>
/// a clone shows git's own progress and questions (a password, a host key) in
/// the console; otherwise git runs without asking.
/// </summary>
public sealed class LocalCheckout(IReadOnlyList<string> workerFolders, bool showGit = false)
{
    /// <summary>Beside the repositories: which project the folder is the checkout of, so two projects of the same name do not mix.</summary>
    public const string MarkerFile = ".foreman-project.json";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>A root as typed: absolute, on a local drive, without "..". Null with a reason otherwise.</summary>
    public static string? ValidRoot(string? raw, out string? problem)
    {
        problem = null;
        var value = Environment.ExpandEnvironmentVariables(raw?.Trim().Trim('"') ?? "");
        if (value.StartsWith('~'))
            value = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + value[1..];
        if (value.Length == 0 || !Path.IsPathFullyQualified(value))
            problem = "The root must be a full path, e.g. C:\\Workspace.";
        else if (value.StartsWith(@"\\") || value.StartsWith("//"))
            problem = "The root must be on a drive of this computer, not a network share.";
        else if (value.Any(char.IsControl) || value.Replace('\\', '/').Split('/').Contains(".."))
            problem = "The root must be a plain path, without \"..\".";
        return problem is null ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)) : null;
    }

    public async Task<LocalPlan> Plan(LocalRequest request, string root, CancellationToken ct)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var projectFolder = Path.Combine(root, request.Folder);
        var workspaceFile = Path.Combine(projectFolder, request.Folder + VsCodeWorkspace.Extension);

        var worker = WorkerFolderAt(root) ?? WorkerFolderAt(projectFolder) ?? WorkerFolderWithin(projectFolder);
        if (worker is not null)
            problems.Add($"{projectFolder} would be in, or hold, the work directory of a Foreman worker ({worker}). " +
                "That folder is the worker's alone: choose another root with `foreman-worker local setup --root <folder>`.");
        if (IsInside(RealPath(root), RealPath(WorkerSettings.Folder(null))))
            problems.Add($"{root} is in Foreman's own settings folder: choose another root.");
        if (File.Exists(projectFolder)) problems.Add($"{projectFolder} is a file, not a folder.");
        if (problems.Count == 0 && await EnclosingRepository(projectFolder, ct) is { } enclosing)
            problems.Add($"{projectFolder} would be inside the git repository {enclosing}. Choose a root outside any repository.");
        if (problems.Count == 0) CheckMarker(request, projectFolder, problems);

        var repositories = new List<LocalRepositoryPlan>();
        foreach (var repository in request.Repositories)
        {
            var folder = Path.Combine(projectFolder, repository.Name);
            if (GitUrl.Problem(repository.Url) is { } why && !File.Exists(repository.Url) && !Directory.Exists(repository.Url))
            {
                repositories.Add(new(repository, folder, LocalRepositoryState.Skip, why));
                warnings.Add($"{repository.Name} is left out: {why}.");
                continue;
            }
            if (problems.Count > 0 && worker is not null) continue;
            var (state, note, problem) = await Inspect(repository, folder, ct);
            if (problem is not null) problems.Add(problem);
            else repositories.Add(new(repository, folder, state, note));
        }

        var present = repositories.Where(r => r.State != LocalRepositoryState.Skip).Select(r => r.Repository.Name).ToList();
        var (workspace, workspaceWarning) = present.Count == 0 ? (WorkspaceChange.None, null) : WorkspaceNeeds(workspaceFile, present);
        if (workspaceWarning is not null) warnings.Add(workspaceWarning);
        if (present.Count == 0 && problems.Count == 0)
            problems.Add("None of the project's repositories can be cloned on this computer.");
        return new LocalPlan(request, root, projectFolder, workspaceFile, repositories, workspace, problems, warnings);
    }

    /// <summary>
    /// Clones what the plan says, one at a time, then writes the workspace with
    /// the repositories that are there. A clone that fails stops the rest; those
    /// cloned before stay, and are used as they are next time.
    /// </summary>
    public async Task<LocalOutcome> Run(LocalPlan plan, CancellationToken ct)
    {
        if (!plan.CanGo) throw new InvalidOperationException("The plan has problems.");
        Directory.CreateDirectory(plan.ProjectFolder);
        WriteMarker(plan.Request, plan.ProjectFolder);

        var cloned = new List<string>();
        var failed = new List<string>();
        foreach (var repository in plan.Repositories.Where(r => r.State == LocalRepositoryState.Clone))
        {
            // Checked again just before: something may have appeared since the plan.
            if (Directory.Exists(repository.Folder) && Directory.EnumerateFileSystemEntries(repository.Folder).Any())
            {
                failed.Add($"{repository.Repository.Name}: {repository.Folder} is not empty any more; not cloned.");
                break;
            }
            var error = await Clone(repository, ct);
            if (error is null)
            {
                cloned.Add(repository.Repository.Name);
                continue;
            }
            failed.Add($"{repository.Repository.Name}: {error}");
            break;
        }

        var warnings = new List<string>();
        var present = plan.Repositories
            .Where(r => r.State != LocalRepositoryState.Skip && Directory.Exists(Path.Combine(r.Folder, ".git")))
            .Select(r => r.Repository.Name)
            .ToList();
        string? workspaceFile = null;
        if (present.Count > 0)
        {
            if (WriteWorkspace(plan.WorkspaceFile, present) is { } warning) warnings.Add(warning);
            if (File.Exists(plan.WorkspaceFile)) workspaceFile = plan.WorkspaceFile;
        }
        return new LocalOutcome(cloned, failed, workspaceFile, warnings);
    }

    private async Task<string?> Clone(LocalRepositoryPlan repository, CancellationToken ct)
    {
        // "--" ends the options: the address and folder are never read as one.
        string[] arguments = ["clone", "--origin", "origin", "--", repository.Repository.Url, repository.Folder];
        if (!showGit)
        {
            var result = await Processes.Run("git", arguments, Path.GetDirectoryName(repository.Folder)!, ct);
            return result.ExitCode == 0 ? null : LastLine(result.Error) ?? $"git clone ended with {result.ExitCode}";
        }
        // In the person's console: git's progress shows, and their credential helper or SSH may ask.
        var info = new ProcessStartInfo("git") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(repository.Folder)! };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start git.");
        using var kill = ct.Register(() => Processes.Kill(process));
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return process.ExitCode == 0 ? null : $"git clone ended with {process.ExitCode} (see above)";
    }

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    /* ---------------------------- existing folders ---------------------------- */

    /// <summary>What is in the repository's folder now: nothing (clone), a clone of it (reuse), or anything else (a problem).</summary>
    private async Task<(LocalRepositoryState State, string Note, string? Problem)> Inspect(LocalRepository repository, string folder, CancellationToken ct)
    {
        var name = repository.Name;
        if (File.Exists(folder)) return (default, "", $"{name}: {folder} is a file. Move it away first.");
        if (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any())
            return (LocalRepositoryState.Clone, GitUrl.Redact(repository.Url), null);
        if (IsLink(folder))
            return (default, "", $"{name}: {folder} is a link to another folder. Foreman only uses a clone that is really there.");

        var gitPath = Path.Combine(folder, ".git");
        if (File.Exists(gitPath))
        {
            var worktreeOf = File.ReadAllText(gitPath).Contains(".foreman", StringComparison.OrdinalIgnoreCase)
                ? " of a Foreman worker's repository" : "";
            return (default, "", $"{name}: {folder} is a git worktree{worktreeOf}, not a clone of its own. Move it away first.");
        }
        if (!Directory.Exists(gitPath))
            return (default, "", $"{name}: {folder} already holds files, and is no git repository. Move it away, or clone {GitUrl.Redact(repository.Url)} there yourself.");

        var top = await Git(folder, ct, "rev-parse", "--show-toplevel");
        if (top is null || !SamePath(top, folder))
            return (default, "", $"{name}: git does not take {folder} as a repository of its own" + (top is null ? " (is it marked safe? see `git config safe.directory`)." : $" (it says {top})."));

        var remotes = (await Git(folder, ct, "config", "--get-regexp", @"^remote\..*\.url$") ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2) is [_, var url] ? url : "")
            .Where(url => url.Length > 0)
            .ToList();
        if (!remotes.Any(url => GitUrl.Same(url, repository.Url)))
            return (default, "", $"{name}: {folder} is a clone of {(remotes.Count == 0 ? "no remote" : string.Join(", ", remotes.Select(GitUrl.Redact)))}, " +
                $"not of {GitUrl.Redact(repository.Url)}. Move it away first, or give it that remote yourself.");

        // Only looked at: no fetch, no pull, no switch. "--no-optional-locks": not even the index is refreshed.
        var branch = await Git(folder, ct, "branch", "--show-current") is { Length: > 0 } current
            ? $"on {current}"
            : await Git(folder, ct, "rev-parse", "--short", "HEAD") is { Length: > 0 } commit ? $"detached at {commit}" : "empty";
        var changes = (await Git(folder, ct, "--no-optional-locks", "status", "--porcelain") ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        return (LocalRepositoryState.Reuse, changes == 0 ? branch : $"{branch}, {changes} uncommitted change{(changes == 1 ? "" : "s")}", null);
    }

    private static async Task<string?> Git(string folder, CancellationToken ct, params string[] arguments)
    {
        var result = await Processes.Run("git", arguments, folder, ct);
        return result.ExitCode == 0 ? result.Output.Trim() : null;
    }

    /// <summary>The repository the folder (or the nearest folder above it that exists) lies in, if any.</summary>
    private static async Task<string?> EnclosingRepository(string folder, CancellationToken ct)
    {
        string? existing = folder;
        while (existing is not null && !Directory.Exists(existing)) existing = Path.GetDirectoryName(existing);
        if (existing is null) return null;
        return await Git(existing, ct, "rev-parse", "--show-toplevel") is { Length: > 0 } top ? Path.GetFullPath(top) : null;
    }

    private static void CheckMarker(LocalRequest request, string projectFolder, List<string> problems)
    {
        var file = Path.Combine(projectFolder, MarkerFile);
        if (!File.Exists(file)) return;
        try
        {
            var marked = JsonNode.Parse(File.ReadAllText(file))?["projectId"]?.GetValue<string>();
            if (Guid.TryParse(marked, out var id) && id == request.ProjectId) return;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
        }
        problems.Add($"{projectFolder} is the checkout of another Foreman project (see {MarkerFile} there). " +
            "Rename one of the projects, or move that folder away.");
    }

    private static void WriteMarker(LocalRequest request, string projectFolder)
    {
        var file = Path.Combine(projectFolder, MarkerFile);
        if (File.Exists(file)) return;
        File.WriteAllText(file, JsonSerializer.Serialize(new { projectId = request.ProjectId, name = request.ProjectName }, Indented) + "\n");
    }

    /* -------------------------------- workspace ------------------------------- */

    /// <summary>
    /// "&lt;project&gt;.code-workspace" beside the repositories, with each as a root
    /// by its relative path, so the folder can be moved as a whole. One that is
    /// there is kept: only missing roots are added, nothing else changes; one
    /// with comments, or that is no JSON, is left alone. Returns a warning then.
    /// </summary>
    public static string? WriteWorkspace(string file, IReadOnlyList<string> repositories)
    {
        var (change, warning) = WorkspaceNeeds(file, repositories);
        if (change == WorkspaceChange.Create)
        {
            var json = new JsonObject
            {
                ["folders"] = new JsonArray(repositories.Select(r => (JsonNode)new JsonObject { ["path"] = r }).ToArray()),
                ["settings"] = new JsonObject(),
            };
            File.WriteAllText(file, json.ToJsonString(Indented) + "\n");
        }
        else if (change == WorkspaceChange.AddFolders)
        {
            var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            if (json["folders"] is not JsonArray folders) json["folders"] = folders = [];
            foreach (var missing in Missing(folders, repositories)) folders.Add(new JsonObject { ["path"] = missing });
            File.WriteAllText(file, json.ToJsonString(Indented) + "\n");
        }
        return warning;
    }

    private static (WorkspaceChange, string?) WorkspaceNeeds(string file, IReadOnlyList<string> repositories)
    {
        if (!File.Exists(file)) return (WorkspaceChange.Create, null);
        var text = File.ReadAllText(file);
        JsonNode? json;
        try
        {
            json = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            try
            {
                json = JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (JsonException)
            {
                return (WorkspaceChange.CannotUpdate, $"{file} is no JSON Foreman can read; it is left as it is.");
            }
            var missingThere = json?["folders"] is JsonArray commented ? Missing(commented, repositories) : repositories;
            return missingThere.Count == 0
                ? (WorkspaceChange.None, null)
                : (WorkspaceChange.CannotUpdate, $"{file} has comments, so Foreman leaves it as it is. Add these folders to it yourself: {string.Join(", ", missingThere)}.");
        }
        if (json is not JsonObject root || (root["folders"] is { } f && f is not JsonArray))
            return (WorkspaceChange.CannotUpdate, $"{file} is no VS Code workspace Foreman can read; it is left as it is.");
        return Missing(root["folders"] as JsonArray ?? [], repositories).Count == 0 ? (WorkspaceChange.None, null) : (WorkspaceChange.AddFolders, null);
    }

    private static List<string> Missing(JsonArray folders, IReadOnlyList<string> repositories)
    {
        var listed = folders.OfType<JsonObject>()
            .Select(f => f["path"] is JsonValue v && v.TryGetValue<string>(out var p) ? Normalize(p) : null)
            .Where(p => p is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return repositories.Where(r => !listed.Contains(r)).ToList();

        static string Normalize(string path)
        {
            var p = path.Replace('\\', '/').TrimEnd('/');
            return p.StartsWith("./") ? p[2..] : p;
        }
    }

    /* ----------------------------- worker folders ----------------------------- */

    /// <summary>
    /// The work directories of Foreman workers on this computer: what the
    /// worker of the machine and every named instance remember
    /// (%APPDATA%\Foreman\…\worker.json), and the default ~/foreman-work(-*)
    /// folders that exist.
    /// </summary>
    public static IReadOnlyList<string> KnownWorkerFolders()
    {
        var folders = new List<string>();
        var settings = new List<string> { WorkerSettings.DefaultPath };
        var instances = Path.Combine(WorkerSettings.Folder(null), "instances");
        if (Directory.Exists(instances))
            settings.AddRange(Directory.EnumerateDirectories(instances).Select(d => Path.Combine(d, "worker.json")));
        foreach (var file in settings)
            if (WorkerSettings.Load(file).WorkDirectory is { Length: > 0 } remembered)
                try
                {
                    folders.Add(Path.GetFullPath(Environment.ExpandEnvironmentVariables(remembered)));
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Directory.Exists(home))
            folders.AddRange(Directory.EnumerateDirectories(home, "foreman-work*")
                .Where(d => Path.GetFileName(d) == "foreman-work" || Path.GetFileName(d).StartsWith("foreman-work-")));
        return folders.Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The worker folder the path lies in (or is): a known one, or any with a worker's state (".foreman" with its lock or token).</summary>
    private string? WorkerFolderAt(string path)
    {
        var real = RealPath(path);
        if (workerFolders.FirstOrDefault(w => IsInside(real, RealPath(w)) || IsInside(path, w)) is { } known) return known;
        for (var folder = real; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var state = Path.Combine(folder, ".foreman");
            if (File.Exists(Path.Combine(state, "worker.lock")) || File.Exists(Path.Combine(state, "credentials.json"))) return folder;
        }
        return null;
    }

    /// <summary>A known worker folder inside the path: the checkout would swallow it.</summary>
    private string? WorkerFolderWithin(string path) =>
        workerFolders.FirstOrDefault(w => IsInside(RealPath(w), RealPath(path)));

    private static bool IsInside(string path, string folder)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return p.Equals(f, PathComparison) || p.StartsWith(f + Path.DirectorySeparatorChar, PathComparison);
    }

    private static bool SamePath(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), PathComparison);

    private static bool IsLink(string folder) => new DirectoryInfo(folder).LinkTarget is not null;

    /// <summary>The path with every link (symlink, junction) on the way followed, as far as it exists.</summary>
    internal static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var real = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, part);
            try
            {
                if (Directory.Exists(real) && new DirectoryInfo(real).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    real = Path.GetFullPath(target.FullName);
            }
            catch (IOException)
            {
                // A link that leads nowhere: taken as it is.
            }
        }
        return real;
    }

    /* --------------------------------- VS Code -------------------------------- */

    /// <summary>
    /// A vscode://file link to the workspace, in a window of its own. Through the
    /// link rather than the "code" command: nothing goes through a shell, and it
    /// works wherever VS Code is installed, also without "code" on the PATH.
    /// </summary>
    public static string VsCodeUri(string file)
    {
        var slashed = Path.GetFullPath(file).Replace('\\', '/');
        var drive = slashed.Length >= 2 && slashed[1] == ':' ? "/" + slashed[..2] : "";
        var rest = drive.Length > 0 ? slashed[2..] : slashed;
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString);
        return "vscode://file" + drive + "/" + string.Join('/', parts) + "?windowId=_blank";
    }

    public static bool OpenInVsCode(string file)
    {
        try
        {
            Process.Start(new ProcessStartInfo(VsCodeUri(file)) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
