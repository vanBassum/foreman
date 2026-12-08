using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <summary>What an open VS Code window in the folder would share it with.</summary>
public enum VsCodeWarning
{
    /// <summary>The session's agent works (or is about to work) in the same checkout.</summary>
    AgentActive,
    /// <summary>The environment is switching its checkout to another ref.</summary>
    EnvironmentSwitching,
}

/// <summary>
/// A checkout opened in VS Code on its worker: the folder, the workspace file
/// the worker keeps beside it (one root per repository), and the vscode:// link
/// to it. The link opens only in a VS Code on that worker's own machine.
/// </summary>
public sealed record VsCodeDto(
    Guid WorkerId,
    string WorkerName,
    bool WorkerOnline,
    string Folder,
    string WorkspaceFile,
    string Uri,
    VsCodeWarning? Warning);

/// <summary>
/// Opening a session's checkout, or the project's environment, in VS Code on
/// the worker itself: no checkout of its own, the very folders the agent and
/// the environment use. Only the worker's owner gets the link: only they sit
/// at that machine (as with apps: <see cref="MayOpenApp"/>).
/// </summary>
public sealed partial class WorkspaceService
{
    public async Task<VsCodeDto> SessionVsCode(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        var checkout = await db.Checkouts.AsNoTracking().SingleOrDefaultAsync(c => c.Id == session.CheckoutId, ct)
            ?? throw WorkspaceException.Conflict("session_has_no_checkout");
        var worker = await OwnWorker(acting, checkout.WorkerId, ct);
        var agentActive = await db.AgentSessions.AnyAsync(s => s.CheckoutId == checkout.Id
            && (s.Status == AgentSessionStatus.Queued || s.Status == AgentSessionStatus.Running || s.Status == AgentSessionStatus.Waiting), ct);
        return VsCodeFor(worker, checkout.Path, agentActive ? VsCodeWarning.AgentActive : null);
    }

    public async Task<VsCodeDto> EnvironmentVsCode(Acting acting, Guid projectId, CancellationToken ct)
    {
        await CheckProject(acting, projectId, ct);
        var environment = await environments.Dto(projectId, ct);
        if (environment.WorkerId is not { } workerId) throw WorkspaceException.Conflict("environment_has_no_worker");
        var worker = await OwnWorker(acting, workerId, ct);
        var folder = environments.Folder(workerId, projectId) ?? throw WorkspaceException.Conflict("environment_folder_unknown");
        return VsCodeFor(worker, folder, environment.Status == EnvironmentStatus.Applying ? VsCodeWarning.EnvironmentSwitching : null);
    }

    /// <summary>The worker, when it is the user's own; someone else's they see is refused, others are not found.</summary>
    private async Task<Worker> OwnWorker(Acting acting, Guid workerId, CancellationToken ct)
    {
        var worker = await VisibleWorkers(acting).AsNoTracking().SingleOrDefaultAsync(w => w.Id == workerId, ct)
            ?? throw WorkspaceException.NotFound("worker");
        return worker.OwnerUserId == acting.UserId
            ? worker
            : throw new WorkspaceException(StatusCodes.Status403Forbidden, "worker_owner_only");
    }

    private VsCodeDto VsCodeFor(Worker worker, string folder, VsCodeWarning? warning)
    {
        var file = VsCodeLinks.WorkspaceFile(folder);
        var uri = VsCodeLinks.FileUri(file) ?? throw WorkspaceException.Conflict("folder_not_local");
        return new VsCodeDto(worker.Id, worker.Name, worker.LastSeenAt > Now - OnlineWindow, folder, file,
            uri + VsCodeLinks.NewWindow, warning);
    }
}

public static class VsCodeLinks
{
    /// <summary>
    /// Opens the link in a window of its own: without it VS Code may replace
    /// the workspace of the window last used, where other work is open.
    /// </summary>
    public const string NewWindow = "?windowId=_blank";

    /// <summary>
    /// The workspace file the worker keeps beside a checkout folder
    /// (daemon/Foreman.Daemon/VsCodeWorkspace.cs): keep the two alike.
    /// </summary>
    public static string WorkspaceFile(string folder) => folder.TrimEnd('/', '\\') + ".code-workspace";

    /// <summary>
    /// A vscode://file link to an absolute path on the worker: a Windows path
    /// ("C:\work\x") or a Unix one ("/home/x"). Every part is percent-encoded,
    /// so spaces, "#" and "%" survive; the drive's colon stays as VS Code
    /// expects it. Null for anything else, such as a network share.
    /// </summary>
    public static string? FileUri(string path)
    {
        var slashed = path.Replace('\\', '/');
        string drive;
        string rest;
        if (slashed.Length >= 3 && char.IsAsciiLetter(slashed[0]) && slashed[1] == ':' && slashed[2] == '/')
        {
            drive = "/" + slashed[0] + ":";
            rest = slashed[2..];
        }
        else if (slashed.StartsWith('/') && !slashed.StartsWith("//"))
        {
            drive = "";
            rest = slashed;
        }
        else
        {
            return null;
        }
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Any(char.IsControl))) return null;
        return "vscode://file" + drive + "/" + string.Join('/', parts.Select(Uri.EscapeDataString));
    }
}
