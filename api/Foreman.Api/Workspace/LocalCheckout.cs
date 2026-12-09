using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Foreman.Api.Workspace;

/// <summary>
/// A repository of a personal checkout: its address as the person's own git
/// clones it (without credentials), or why it cannot be cloned there.
/// </summary>
public sealed record LocalRepositoryDto(string Name, string? Url, string? Problem);

/// <summary>
/// A personal checkout of the project on the person's own computer: the
/// foreman-local:// link that "foreman-worker local" (daemon/Foreman.Daemon/LocalCheckout.cs)
/// opens there, and the same as a command to run. The folder lies under the root
/// that computer has set up, "&lt;root&gt;/&lt;folder&gt;"; Foreman does not know it.
/// </summary>
public sealed record LocalCheckoutDto(
    string ProjectName,
    string Folder,
    string? Branch,
    IReadOnlyList<LocalRepositoryDto> Repositories,
    string Link,
    string Command);

/// <summary>
/// Opening a project in VS Code on the person's own computer, in a checkout of
/// their own, never in a worker's folders: those belong to the agents and the
/// environment. Everyone in the project may: the link holds nothing the
/// project's settings do not show them, and the person's own git decides what
/// they may clone.
/// </summary>
public sealed partial class WorkspaceService
{
    public async Task<LocalCheckoutDto> ProjectLocalCheckout(Acting acting, Guid projectId, CancellationToken ct)
    {
        var project = await Projects(acting).AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw WorkspaceException.NotFound("project");
        return await LocalCheckoutFor(project.Id, project.Name, null, ct);
    }

    /// <summary>The session's project, with the session's branch to mention: the checkout itself is the project's.</summary>
    public async Task<LocalCheckoutDto> SessionLocalCheckout(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        var name = await db.Projects.Where(p => p.Id == session.ProjectId).Select(p => p.Name).SingleAsync(ct);
        var branch = session.CheckoutId is { } checkoutId
            ? await db.Checkouts.Where(c => c.Id == checkoutId).Select(c => c.Branch).SingleOrDefaultAsync(ct)
            : null;
        return await LocalCheckoutFor(session.ProjectId, name, branch, ct);
    }

    private async Task<LocalCheckoutDto> LocalCheckoutFor(Guid projectId, string name, string? branch, CancellationToken ct)
    {
        var repositories = (await db.Repositories.AsNoTracking().Where(r => r.ProjectId == projectId).ToListAsync(ct))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => LocalCheckoutLinks.CloneUrl(r.Url) is var (url, problem) ? new LocalRepositoryDto(r.Name, url, problem) : null!)
            .ToList();
        if (repositories.Count == 0) throw WorkspaceException.Conflict("project_has_no_repositories");
        var folder = LocalCheckoutLinks.Slug(name);
        var link = LocalCheckoutLinks.Link(projectId, name, folder, branch, repositories);
        return new LocalCheckoutDto(name, folder, branch, repositories, link, $"foreman-worker local open \"{link}\"");
    }
}

public static partial class LocalCheckoutLinks
{
    public const string Scheme = "foreman-local";

    /// <summary>What the link's data looks like: a worker reads only the version it knows.</summary>
    public const int Version = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// "foreman-local://open?d=&lt;base64url JSON&gt;": the project, its folder name
    /// and the repositories that can be cloned. Nothing secret: no token, no
    /// worker path, no credentials in an address.
    /// </summary>
    public static string Link(Guid projectId, string name, string folder, string? branch, IEnumerable<LocalRepositoryDto> repositories)
    {
        var payload = new
        {
            v = Version,
            project = projectId,
            name,
            folder,
            branch,
            repositories = repositories.Where(r => r.Url is not null).Select(r => new { name = r.Name, url = r.Url }),
        };
        var data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload, Json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Scheme}://open?d={data}";
    }

    /// <summary>
    /// The address as someone else's git clones it, or why it cannot:
    /// "worker_path" for a path (only that worker has it), "unsupported_address"
    /// for a scheme other than https, http, ssh or git. Credentials in an http(s)
    /// address are dropped (a token may be the user name too), and a password in
    /// any other: the person's own git brings theirs.
    /// </summary>
    public static (string? Url, string? Problem) CloneUrl(string url)
    {
        if (url.Contains("://"))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return (null, "unsupported_address");
            if (uri.Scheme == "file") return (null, "worker_path");
            if (uri.Scheme is not ("https" or "http" or "ssh" or "git")) return (null, "unsupported_address");
            if (uri.UserInfo.Length == 0) return (url, null);
            var builder = new UriBuilder(uri) { Password = "" };
            if (uri.Scheme is "https" or "http") builder.UserName = "";
            return (builder.Uri.ToString(), null);
        }
        // "git@github.com:me/x.git": a host of two characters or more before the colon, so "C:\x" is a path.
        var colon = url.IndexOf(':');
        var host = colon > 0 ? url[..colon].Split('@')[^1] : "";
        return host.Length > 1 && !url[..colon].Contains('/') && !url[..colon].Contains('\\') && !url.Contains("::")
            ? (url, null)
            : (null, "worker_path");
    }

    /// <summary>
    /// A folder name from a project name: "Why am I broke" gives "why-am-i-broke".
    /// As a worker names the project's folder (daemon/Foreman.Daemon/SessionFolders.cs):
    /// keep the two alike.
    /// </summary>
    public static string Slug(string name)
    {
        var slug = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        var result = slug.ToString().Trim('-');
        result = result[..Math.Min(result.Length, 60)].TrimEnd('-');
        // CON, NUL, COM1 and the like are no folder on Windows; the worker refuses them.
        if (ReservedName().IsMatch(result)) result += "-project";
        return result.Length == 0 ? "project" : result;
    }

    [GeneratedRegex("^(con|prn|aux|nul|com[0-9]|lpt[0-9]|conin|conout)$")]
    private static partial Regex ReservedName();
}
