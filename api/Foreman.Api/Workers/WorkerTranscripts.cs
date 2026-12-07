using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Workers;

/// <summary>
/// The agent's conversation for the daemon (see <see cref="Transcripts"/>):
/// only of a session this worker runs now, to keep it after a turn or to get
/// it back before one.
/// </summary>
public sealed partial class WorkerService
{
    /// <summary>The daemon keeps and gets back the agent's conversation (TranscriptFiles, SaveTranscriptFile).</summary>
    public const string TranscriptsFeature = "transcripts";

    public async Task<List<TranscriptFileDto>> TranscriptFiles(Guid workerId, Guid sessionId, string? agentSessionId, CancellationToken ct)
    {
        var id = Transcripts.ValidAgentSessionId(agentSessionId);
        await RunningHere(workerId, sessionId, ct);
        var files = await db.SessionTranscriptFiles.AsNoTracking()
            .Where(f => f.SessionId == sessionId && f.AgentSessionId == id)
            .ToListAsync(ct);
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(Transcripts.ToDto).ToList();
    }

    /// <summary>A stored file of the conversation, gzipped as the worker uploaded it.</summary>
    public async Task<Stream> ReadTranscriptFile(Guid workerId, Guid sessionId, string? agentSessionId, string? path, CancellationToken ct)
    {
        var id = Transcripts.ValidAgentSessionId(agentSessionId);
        await RunningHere(workerId, sessionId, ct);
        var file = await db.SessionTranscriptFiles.AsNoTracking()
            .SingleOrDefaultAsync(f => f.SessionId == sessionId && f.AgentSessionId == id && f.Path == path, ct)
            ?? throw WorkspaceException.NotFound("transcript_file");
        if (objects is null) throw WorkspaceException.ObjectStoreUnavailable();
        return await objects.Open(file.BlobKey, ct) ?? throw WorkspaceException.NotFound("transcript_file");
    }

    /// <summary>
    /// Keeps a file of the conversation, gzipped, in place of what was kept
    /// of it before. Checked whole before it is stored: a valid gzip, not too
    /// large. Its size and SHA-256 are what came out, not what the worker says.
    /// </summary>
    public async Task<TranscriptFileDto> SaveTranscriptFile(Guid workerId, Guid sessionId, string? agentSessionId, string? path, Stream gzipped,
        CancellationToken ct)
    {
        var id = Transcripts.ValidAgentSessionId(agentSessionId);
        var validPath = Transcripts.ValidPath(id, path);
        if (objects is null) throw WorkspaceException.ObjectStoreUnavailable();
        var session = await RunningHere(workerId, sessionId, ct);
        var file = await db.SessionTranscriptFiles
            .SingleOrDefaultAsync(f => f.SessionId == sessionId && f.AgentSessionId == id && f.Path == validPath, ct);
        if (file is null && await db.SessionTranscriptFiles.CountAsync(f => f.SessionId == sessionId, ct) >= Transcripts.MaxFilesPerSession)
            throw WorkspaceException.Conflict("too_many_transcript_files");

        // On disk, not in memory: an upload can be a hundred megabytes, the API has a few hundred.
        await using var buffer = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await CopyLimited(gzipped, buffer, Transcripts.MaxUploadSize, ct);
        buffer.Position = 0;
        var (size, sha256) = await Transcripts.Inspect(buffer, ct);
        buffer.Position = 0;
        var key = Transcripts.BlobKeyOf(session.ProjectId, sessionId, id, validPath);
        await objects.Put(key, buffer, buffer.Length, "application/gzip", ct);

        if (file is null)
        {
            file = new SessionTranscriptFile { Id = Guid.CreateVersion7(), SessionId = sessionId, AgentSessionId = id, Path = validPath, Sha256 = sha256, BlobKey = key };
            db.SessionTranscriptFiles.Add(file);
        }
        file.Size = size;
        file.Sha256 = sha256;
        file.BlobKey = key;
        file.WorkerId = workerId;
        file.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return Transcripts.ToDto(file);
    }

    private static async Task CopyLimited(Stream from, Stream to, long max, CancellationToken ct)
    {
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(chunk, ct)) > 0)
        {
            total += read;
            if (total > max) throw Transcripts.TooLarge();
            await to.WriteAsync(chunk.AsMemory(0, read), ct);
        }
    }
}
