using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <summary>A file of an agent's conversation, as the worker compares it with its own.</summary>
public sealed record TranscriptFileDto(string Path, long Size, string Sha256);

/// <summary>A file of one of a session's agent conversations, for the people in the project.</summary>
public sealed record SessionTranscriptDto(string AgentSessionId, string Path, long Size, string Sha256, DateTime UpdatedAt);

/// <summary>A transcript file to download, uncompressed.</summary>
public sealed record TranscriptDownload(string Name, string ContentType, Stream Content);

/// <summary>
/// The agent's full conversation, kept apart from the worker it ran on: Claude
/// Code's transcript of a session ("&lt;id&gt;.jsonl") and the files in its
/// folder ("&lt;id&gt;/subagents/…", "&lt;id&gt;/tool-results/…"). The worker
/// uploads them gzipped after each turn to the object store; Foreman keeps
/// what they are (<see cref="SessionTranscriptFile"/>). Another worker that
/// takes up the session downloads them to go on with the conversation, and
/// the people in the project can download them. A transcript holds whatever
/// the agent read or ran, so it is the project's, like its sessions.
/// </summary>
public static partial class Transcripts
{
    public const int AgentSessionIdMaxLength = 100;

    /// <summary>The largest file, uncompressed: a long conversation with images is tens of megabytes.</summary>
    public const long MaxFileSize = 512L * 1024 * 1024;

    /// <summary>The largest upload, gzipped.</summary>
    public const long MaxUploadSize = 128L * 1024 * 1024;

    public const int MaxFilesPerSession = 5000;

    private const int MaxDepth = 4;

    /// <summary>Claude Code's session ids are UUIDs; anything of letters, digits and dashes will do.</summary>
    public static string ValidAgentSessionId(string? raw) =>
        raw is { Length: > 0 and <= AgentSessionIdMaxLength } && AgentSessionIdPattern().IsMatch(raw)
            ? raw
            : throw WorkspaceException.Invalid("agent_session_id_invalid");

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex AgentSessionIdPattern();

    /// <summary>
    /// A path of the conversation's files, relative to Claude Code's project
    /// folder: "&lt;id&gt;.jsonl", or below the folder "&lt;id&gt;/". Plain
    /// names only, joined by '/': nothing that climbs out ("..") or is rooted,
    /// so the worker can write it where it belongs and nowhere else.
    /// </summary>
    public static string ValidPath(string agentSessionId, string? raw)
    {
        if (raw is null || raw.Length > SessionTranscriptFile.PathMaxLength) throw WorkspaceException.Invalid("transcript_path_invalid");
        if (raw == agentSessionId + ".jsonl") return raw;
        var parts = raw.Split('/');
        if (parts.Length < 2 || parts.Length > MaxDepth || parts[0] != agentSessionId || !parts.All(PathPart().IsMatch))
            throw WorkspaceException.Invalid("transcript_path_invalid");
        return raw;
    }

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]*$")]
    private static partial Regex PathPart();

    public static string BlobKeyOf(Guid projectId, Guid sessionId, string agentSessionId, string path) =>
        $"projects/{projectId}/sessions/{sessionId}/transcripts/{agentSessionId}/{path}.gz";

    public static TranscriptFileDto ToDto(SessionTranscriptFile f) => new(f.Path, f.Size, Convert.ToHexStringLower(f.Sha256));

    /// <summary>
    /// The size and SHA-256 of gzipped content, uncompressed, read to its end.
    /// Refused when it is no gzip or comes out larger than <see cref="MaxFileSize"/>.
    /// </summary>
    public static async Task<(long Size, byte[] Sha256)> Inspect(Stream gzipped, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        try
        {
            await using var content = new GZipStream(gzipped, CompressionMode.Decompress, leaveOpen: true);
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > MaxFileSize) throw TooLarge();
                hash.AppendData(buffer, 0, read);
            }
        }
        catch (InvalidDataException)
        {
            throw WorkspaceException.Invalid("transcript_invalid");
        }
        return (size, hash.GetHashAndReset());
    }

    public static WorkspaceException TooLarge() =>
        new(StatusCodes.Status413PayloadTooLarge, "transcript_too_large");

    private static string ContentTypeOf(string path) => Path.GetExtension(path) switch
    {
        ".jsonl" => "application/x-ndjson",
        ".json" => "application/json",
        _ => "text/plain; charset=utf-8",
    };

    /// <summary>The stored file, uncompressed, to download.</summary>
    public static TranscriptDownload Download(SessionTranscriptFile file, Stream gzipped) =>
        new(file.Path[(file.Path.LastIndexOf('/') + 1)..], ContentTypeOf(file.Path), new GZipStream(gzipped, CompressionMode.Decompress));
}

public sealed partial class WorkspaceService
{
    /// <summary>The files of the session's agent conversations, for anyone in its project.</summary>
    public async Task<List<SessionTranscriptDto>> ListTranscripts(Acting acting, Guid sessionId, CancellationToken ct)
    {
        await FindSession(acting, sessionId, ct);
        var files = await db.SessionTranscriptFiles.AsNoTracking().Where(f => f.SessionId == sessionId).ToListAsync(ct);
        return files
            .OrderBy(f => f.AgentSessionId, StringComparer.Ordinal).ThenBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => new SessionTranscriptDto(f.AgentSessionId, f.Path, f.Size, Convert.ToHexStringLower(f.Sha256), f.UpdatedAt))
            .ToList();
    }

    /// <summary>One file of the session's agent conversations, uncompressed, for anyone in its project.</summary>
    public async Task<TranscriptDownload> ReadTranscript(Acting acting, Guid sessionId, string? agentSessionId, string? path, CancellationToken ct)
    {
        await FindSession(acting, sessionId, ct);
        var file = await db.SessionTranscriptFiles.AsNoTracking()
            .SingleOrDefaultAsync(f => f.SessionId == sessionId && f.AgentSessionId == agentSessionId && f.Path == path, ct)
            ?? throw WorkspaceException.NotFound("transcript_file");
        if (objects is null) throw WorkspaceException.ObjectStoreUnavailable();
        var content = await objects.Open(file.BlobKey, ct) ?? throw WorkspaceException.NotFound("transcript_file");
        return Transcripts.Download(file, content);
    }
}
