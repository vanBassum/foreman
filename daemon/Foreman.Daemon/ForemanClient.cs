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
    string? Effort = null)
{
    /// <summary>The project's id; a Foreman from before it was sent gives the session's, so each session is a project of its own.</summary>
    public Guid Project => ProjectId == Guid.Empty ? SessionId : ProjectId;
}

/// <summary>What the person asked for in the UI: "stop", "restart" or "remove" a process.</summary>
public sealed record ProcessCommand(Guid ProcessId, string Action);

/// <param name="Stops">Sessions this worker runs that someone stopped in Foreman.</param>
public sealed record PollResult(Guid WorkerId, string WorkerName, IReadOnlyList<Job> Jobs, IReadOnlyList<ProcessCommand>? Commands = null,
    IReadOnlyList<Guid>? Stops = null);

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
    /// and the subscription's usage limits as last known (for the owner alone).
    /// </summary>
    public Task<PollResult> Poll(int capacity, IReadOnlyCollection<Guid> running, IReadOnlyList<DevProcessReport> processes, UsageReport? usage, CancellationToken ct) =>
        Send<PollResult>(HttpMethod.Post, "/api/worker/poll", new { capacity, running, processes, usage, features = Features }, ct);

    /// <summary>What this daemon can do, so Foreman sends what it can take: files with messages.</summary>
    public static readonly string[] Features = ["attachments"];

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

    public Task<Checkout> ReportCheckout(Guid sessionId, string path, string branch, CancellationToken ct) =>
        Send<Checkout>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/checkout", new { path, branch }, ct);

    public Task AddMessage(Guid sessionId, string text, IReadOnlyList<string> steps, CancellationToken ct, int? contextTokens = null) =>
        Send<JsonElement>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/messages", new { text, steps, contextTokens }, ct);

    public Task Finish(Guid sessionId, long handledThrough, string? agentSessionId, bool failed, string? error, CancellationToken ct,
        int? contextTokens = null, int? contextWindow = null, TurnUsage? usage = null, bool stopped = false) =>
        Send<JsonElement?>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/finish",
            new { handledThrough, agentSessionId, failed, error, contextTokens, contextWindow, usage, stopped }, ct);

    /// <summary>The agent names its session anew.</summary>
    public Task SetTitle(Guid sessionId, string title, CancellationToken ct) =>
        Send<JsonElement?>(HttpMethod.Post, $"/api/worker/sessions/{sessionId}/title", new { title }, ct);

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

    private async Task<T> Send<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Json) };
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
