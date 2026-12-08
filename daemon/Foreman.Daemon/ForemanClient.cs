using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Foreman.Daemon;

/* -------------------------------------------------------------------------- */
/*  The API's shapes, as the daemon uses them                                 */
/*  (api/Foreman.Api/Workers/WorkerService.cs).                               */
/* -------------------------------------------------------------------------- */

public sealed record PairingStart(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string VerificationUriComplete,
    int ExpiresIn,
    int Interval);

public sealed record PairingToken(string Token, Guid WorkerId, string WorkerName);

public sealed record Repository(Guid Id, string Name, string Url);

public sealed record Checkout(Guid Id, Guid ProjectId, Guid WorkerId, string Branch, string Path);

/// <summary>A file that came with a message; <see cref="Sha256"/> in hex, to check the download against.</summary>
public sealed record JobAttachment(Guid Id, string Name, string ContentType, long Size, bool Image, string Sha256);

/// <summary>A file of the agent's conversation as Foreman keeps it; size and <see cref="Sha256"/> (hex) uncompressed.</summary>
public sealed record TranscriptFile(string Path, long Size, string Sha256);

public sealed record JobMessage(long Id, string From, string Text, IReadOnlyList<JobAttachment>? Attachments = null);

public sealed record Job(
    Guid SessionId,
    string ProjectName,
    IReadOnlyList<Repository> Repositories,
    Checkout? Checkout,
    string? AgentSessionId,
    IReadOnlyList<JobMessage> Messages,
    string? Title = null,
    Guid ProjectId = default,
    string? Model = null,
    int? ContextLimit = null,
    string? Effort = null,
    WorkerTelemetry? Telemetry = null)
{
    /// <summary>The project's id; a Foreman from before it was sent gives the session's, so each session is a project of its own.</summary>
    public Guid Project => ProjectId == Guid.Empty ? SessionId : ProjectId;
}

/// <summary>What the person asked for in the UI: "stop", "restart" or "remove" a process.</summary>
public sealed record ProcessCommand(Guid ProcessId, string Action);

/// <summary>A repository of a project's environment, and the ref it should run: a branch, tag or commit; null for the default branch.</summary>
public sealed record EnvironmentRepository(Guid Id, string Name, string Url, string? Ref);

/// <summary>A process of a project's environment. <see cref="Directory"/>: relative to its folder, "." for the folder itself.</summary>
public sealed record EnvironmentProcessSpec(string Name, string Command, string Directory);

/// <summary>A project's environment as it should be at <see cref="Generation"/> (api/Foreman.Api/Workspace/Environments.cs).</summary>
public sealed record EnvironmentSpec(
    Guid ProjectId,
    string ProjectName,
    int Generation,
    IReadOnlyList<EnvironmentRepository> Repositories,
    IReadOnlyList<EnvironmentProcessSpec> Processes);

public enum EnvironmentState
{
    Applying,
    Running,
    Failed,
}

/// <summary>A repository as the environment has it: the commit checked out, and the ref it came from.</summary>
public sealed record EnvironmentRepositoryReport(Guid Id, string? Commit, string? Ref);

/// <summary>
/// An environment as this worker runs it. <see cref="Generation"/>: the one
/// it switched to (Running), tried and went back from (Failed), or is
/// switching to (Applying). <see cref="Folder"/>: where it runs on this worker.
/// </summary>
public sealed record EnvironmentReport(
    Guid ProjectId,
    int Generation,
    EnvironmentState State,
    string? Error,
    IReadOnlyList<EnvironmentRepositoryReport> Repositories,
    string? Folder = null);

/// <summary>Where a change a session asked of its project's environment runs: on this worker (<see cref="Here"/>), or on <see cref="WorkerName"/>.</summary>
public sealed record EnvironmentHost(bool Here, string? WorkerName, int Generation);

/// <summary>
/// An orchestrator's request to integrate a session's work (api/Foreman.Api/Workspace/Integrations.cs): merge
/// <see cref="Branch"/> into <see cref="Target"/> in every repository; the session's folder is <see cref="Folder"/>.
/// </summary>
public sealed record IntegrationJob(
    Guid IntegrationId,
    Guid SessionId,
    string Folder,
    string Branch,
    string Target,
    string Message,
    IReadOnlyList<Repository> Repositories);

public enum IntegrationRepositoryState
{
    /// <summary>Merged into the target, and pushed.</summary>
    Merged,
    /// <summary>The target has all of the session's commits already: nothing to merge.</summary>
    UpToDate,
    /// <summary>The merge conflicts in <see cref="IntegrationRepositoryReport.Files"/>; nothing was merged.</summary>
    Conflict,
    /// <summary>The session's folder has changes nobody committed (<see cref="IntegrationRepositoryReport.Files"/>); nothing was merged.</summary>
    Uncommitted,
    /// <summary>Merges cleanly, but was not pushed: another repository could not be integrated.</summary>
    HeldBack,
    /// <summary>Origin refused the push: the target moved meanwhile. Nothing was overwritten.</summary>
    Rejected,
    Failed,
}

/// <param name="SessionCommit">The session's commit that was to be integrated.</param>
/// <param name="TargetCommit">The target's commit after: the merge once pushed, else the target as it was.</param>
public sealed record IntegrationRepositoryReport(
    Guid Id,
    string Name,
    IntegrationRepositoryState State,
    string? SessionCommit = null,
    string? TargetCommit = null,
    IReadOnlyList<string>? Files = null,
    string? Error = null);

/// <param name="Stops">Sessions this worker runs that someone stopped in Foreman.</param>
/// <param name="Environments">The projects' environments this worker is to run; null from a Foreman without environments.</param>
/// <param name="Integrations">Sessions to integrate whose folder is on this worker.</param>
public sealed record PollResult(Guid WorkerId, string WorkerName, IReadOnlyList<Job> Jobs, IReadOnlyList<ProcessCommand>? Commands = null,
    IReadOnlyList<Guid>? Stops = null, IReadOnlyList<EnvironmentSpec>? Environments = null, IReadOnlyList<IntegrationJob>? Integrations = null);

/// <summary>One worker build Foreman offers (api/Foreman.Api/Workers/WorkerReleases.cs).</summary>
public sealed record WorkerReleaseFile(string Rid, string Url, string Sha256, long Size);

/// <summary>The worker version Foreman serves; Version is null when it serves none.</summary>
public sealed record WorkerRelease(string? Version, IReadOnlyList<WorkerReleaseFile> Files);

/// <summary>The API refused the daemon's token: the worker was removed, or its owner blocked.</summary>
public sealed class UnpairedException() : Exception("The worker's token is no longer valid.");

/// <summary>The daemon's calls to Foreman.</summary>
public sealed class ForemanClient(HttpClient http)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // As the API writes and reads its enums: "running", not 0.
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string? Token { get; set; }

    public async Task<PairingStart> StartPairing(string name, CancellationToken ct) =>
        await Send<PairingStart>(HttpMethod.Post, "/api/worker/pair", new { name }, ct);

    /// <summary>The token once allowed; null while still pending. Throws on a denied or expired pairing.</summary>
    public async Task<PairingToken?> PollPairing(string deviceCode, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("/api/worker/pair/token", new { deviceCode }, Json, ct);
        if (response.IsSuccessStatusCode)
            return (await response.Content.ReadFromJsonAsync<PairingToken>(Json, ct))!;
        var error = response.StatusCode == HttpStatusCode.BadRequest
            ? (await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("error").GetString()
            : null;
        return error == "authorization_pending" ? null : throw new InvalidOperationException($"Pairing failed: {error ?? response.StatusCode.ToString()}.");
    }

    /// <summary>
    /// Asks for work, and tells which sessions run, which processes there are,
    /// how far the environments are, and the subscription's usage limits as
    /// last known (for the owner alone).
    /// </summary>
    public Task<PollResult> Poll(int capacity, IReadOnlyCollection<Guid> running, IReadOnlyList<DevProcessReport> processes, UsageReport? usage, CancellationToken ct,
        IReadOnlyList<EnvironmentReport>? environments = null) =>
        Send<PollResult>(HttpMethod.Post, "/api/worker/poll", new { capacity, running, processes, usage, features = Features, environments }, ct);

    /// <summary>
    /// What this daemon can do, so Foreman sends what it can take: files with
    /// messages, integrations, and the conversation of a session that ran on another worker.
    /// </summary>
    public static readonly string[] Features = ["attachments", "integrations", "transcripts"];

    private static string TranscriptPath(Guid sessionId, string agentSessionId) =>
        $"/api/worker/sessions/{sessionId}/transcripts/{Uri.EscapeDataString(agentSessionId)}";

    /// <summary>What Foreman keeps of the agent's conversation (see <see cref="SessionTranscripts"/>).</summary>
    public Task<List<TranscriptFile>> TranscriptFiles(Guid sessionId, string agentSessionId, CancellationToken ct) =>
        Send<List<TranscriptFile>>(HttpMethod.Get, TranscriptPath(sessionId, agentSessionId), body: null, ct);

    /// <summary>Writes a file of the conversation, uncompressed, to the stream; more than <paramref name="max"/> bytes is refused.</summary>
    public async Task DownloadTranscriptFile(Guid sessionId, string agentSessionId, string path, Stream into, long max, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{TranscriptPath(sessionId, agentSessionId)}/file?path={Uri.EscapeDataString(path)}");
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Unauthorized && Token is not null) throw new UnpairedException();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GET transcript file: {(int)response.StatusCode}", null, response.StatusCode);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var gzip = new System.IO.Compression.GZipStream(body, System.IO.Compression.CompressionMode.Decompress);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await gzip.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if ((total += read) > max) throw new InvalidDataException("larger than a worker takes");
            await into.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
    }

    /// <summary>Keeps a file of the conversation, gzipped, in place of what Foreman had of it.</summary>
    public async Task UploadTranscriptFile(Guid sessionId, string agentSessionId, string path, Stream gzipped, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{TranscriptPath(sessionId, agentSessionId)}/file?path={Uri.EscapeDataString(path)}")
        {
            Content = new StreamContent(gzipped) { Headers = { ContentType = new MediaTypeHeaderValue("application/gzip") } },
        };
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized && Token is not null) throw new UnpairedException();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PUT transcript file: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}", null, response.StatusCode);
    }

    /// <summary>Writes a file of a message of a session this worker runs to the stream; more than <paramref name="max"/> bytes is refused.</summary>
    public async Task DownloadAttachment(Guid attachmentId, Stream into, long max, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/worker/attachments/{attachmentId}");
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.Unauthorized && Token is not null) throw new UnpairedException();
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GET attachment: {(int)response.StatusCode}", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("larger than a worker takes");
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if ((total += read) > max) throw new InvalidDataException("larger than a worker takes");
            await into.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
    }

    /// <summary>The session's agent adds a process to its project's environment, or changes it.</summary>
    public Task<EnvironmentHost> SetEnvironmentProcess(Guid sessionId, string name, string command, string? directory, CancellationToken ct) =>
        Send<EnvironmentHost>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/environment/processes", new { name, command, directory }, ct);

    /// <summary>The session's agent has its project's environment run a ref; null: the session's own branch.</summary>
    public Task<EnvironmentHost> RunInEnvironment(Guid sessionId, string? @ref, CancellationToken ct) =>
        Send<EnvironmentHost>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/environment/run", new { @ref }, ct);

    public Task<Checkout> ReportCheckout(Guid sessionId, string path, string branch, CancellationToken ct) =>
        Send<Checkout>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/checkout", new { path, branch }, ct);

    public Task AddMessage(Guid sessionId, string text, IReadOnlyList<string> steps, CancellationToken ct, int? contextTokens = null) =>
        Send<JsonElement>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/messages", new { text, steps, contextTokens }, ct);

    public Task Finish(Guid sessionId, long handledThrough, string? agentSessionId, bool failed, string? error, CancellationToken ct,
        int? contextTokens = null, int? contextWindow = null, TurnUsage? usage = null, bool stopped = false, long? agentMs = null) =>
        Send<JsonElement?>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/finish",
            new { handledThrough, agentSessionId, failed, error, contextTokens, contextWindow, usage, stopped, agentMs }, ct);

    /// <summary>The agent names its session anew.</summary>
    public Task SetTitle(Guid sessionId, string title, CancellationToken ct) =>
        Send<JsonElement?>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/title", new { title }, ct);

    /// <summary>The agent reports the work done: a signal for an orchestrator, not a status.</summary>
    public Task ReportDone(Guid sessionId, string summary, CancellationToken ct) =>
        Send<JsonElement>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/done", new { summary }, ct);

    /// <summary>How an integration went, per repository.</summary>
    public Task ReportIntegration(Guid integrationId, IReadOnlyList<IntegrationRepositoryReport> repositories, CancellationToken ct) =>
        Send<JsonElement?>(HttpMethod.Post, $"/api/worker/integrations/{integrationId}", new { repositories }, ct);

    /// <summary>The worker version Foreman serves (open: no token needed).</summary>
    public async Task<WorkerRelease> GetRelease(CancellationToken ct) =>
        (await http.GetFromJsonAsync<WorkerRelease>("/api/worker/release", Json, ct))!;

    /// <summary>Writes a worker build (a path from <see cref="GetRelease"/>) to the stream.</summary>
    public async Task Download(string path, Stream into, CancellationToken ct)
    {
        // A build is tens of megabytes: not bound by the client's 30-second timeout.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        await body.CopyToAsync(into, timeout.Token);
    }

    private async Task<T> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized && Token is not null) throw new UnpairedException();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"{method} {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}", null, response.StatusCode);
        if (response.StatusCode == HttpStatusCode.NoContent) return default!;
        return (await response.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }
}
