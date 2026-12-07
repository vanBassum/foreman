using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Foreman.Daemon;

/// <summary>
/// The agent's conversation, kept in Foreman so the session does not depend on
/// this worker (api/Foreman.Api/Workspace/Transcripts.cs). Claude Code writes
/// it to "&lt;claude&gt;/projects/&lt;folder, encoded&gt;/&lt;id&gt;.jsonl", with
/// the files of its subagents and tool results under "&lt;id&gt;/". After each
/// turn the changed files are uploaded; before a turn that goes on with a
/// conversation this worker does not have, they are downloaded. Neither fails
/// the turn: what cannot be kept is logged, what cannot be had starts a new conversation.
/// </summary>
public sealed partial class SessionTranscripts(ForemanClient client, ILogger<SessionTranscripts> logger, string? claudeDirectory = null)
{
    /// <summary>As Foreman's own limits (Transcripts.MaxFileSize, SessionTranscriptFile.PathMaxLength).</summary>
    public const long MaxFileSize = 512L * 1024 * 1024;

    private const int PathMaxLength = 300;
    private const int MaxDepth = 4;

    /// <summary>Where Claude Code keeps its state: CLAUDE_CONFIG_DIR, as Claude Code itself reads it, or ~/.claude.</summary>
    private string ClaudeDirectory
    {
        get
        {
            if (claudeDirectory is not null) return claudeDirectory;
            if (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured) return configured;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }
    }

    /// <summary>Claude Code's folder for a working folder: every character but a letter or digit becomes '-'.</summary>
    internal string ProjectDirectory(string folder) =>
        Path.Combine(ClaudeDirectory, "projects", NotLetterOrDigit().Replace(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), "-"));

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NotLetterOrDigit();

    /// <summary>Uploads what changed of the conversation since Foreman last had it.</summary>
    public async Task Keep(Guid sessionId, string? agentSessionId, string folder, CancellationToken ct)
    {
        if (!ValidAgentSessionId(agentSessionId)) return;
        try
        {
            if (FindProjectDirectory(folder, agentSessionId!) is not { } directory)
            {
                logger.LogWarning("Session {Session}: conversation {Conversation} not found to keep", sessionId, agentSessionId);
                return;
            }
            var stored = (await client.TranscriptFiles(sessionId, agentSessionId!, ct)).ToDictionary(f => f.Path, f => f.Sha256);
            foreach (var (path, file) in LocalFiles(directory, agentSessionId!))
            {
                if (new FileInfo(file).Length > MaxFileSize) continue;
                if (stored.GetValueOrDefault(path) is { } sha && string.Equals(sha, await Sha256(file, ct), StringComparison.OrdinalIgnoreCase)) continue;
                await Upload(sessionId, agentSessionId!, path, file, ct);
            }
        }
        catch (Exception e) when (e is not UnpairedException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning("Session {Session}: conversation {Conversation} not kept: {Error}", sessionId, agentSessionId, e.Message);
        }
    }

    /// <summary>
    /// Whether Claude Code can go on with the conversation here: it is on this
    /// worker, or it could be downloaded from Foreman into the folder Claude
    /// Code looks in. Its main file is enough; the other files are a bonus.
    /// </summary>
    public async Task<bool> Restore(Guid sessionId, string agentSessionId, string folder, CancellationToken ct)
    {
        if (!ValidAgentSessionId(agentSessionId)) return false;
        var directory = ProjectDirectory(folder);
        var main = agentSessionId + ".jsonl";
        if (File.Exists(Path.Combine(directory, main))) return true;
        try
        {
            var stored = await client.TranscriptFiles(sessionId, agentSessionId, ct);
            if (!stored.Any(f => f.Path == main)) return false;
            // The main file last: until it is there, a retry downloads everything again.
            foreach (var file in stored.Where(f => ValidPath(agentSessionId, f.Path)).OrderBy(f => f.Path == main))
            {
                try
                {
                    await Download(sessionId, agentSessionId, file, directory, ct);
                }
                catch (Exception e) when (file.Path != main && e is not UnpairedException && !(e is OperationCanceledException && ct.IsCancellationRequested))
                {
                    logger.LogWarning("Session {Session}: {Path} of the conversation not restored: {Error}", sessionId, file.Path, e.Message);
                }
            }
            logger.LogInformation("Session {Session}: conversation {Conversation} restored from Foreman", sessionId, agentSessionId);
            return true;
        }
        catch (Exception e) when (e is not UnpairedException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning("Session {Session}: conversation {Conversation} not restored: {Error}", sessionId, agentSessionId, e.Message);
            return false;
        }
    }

    /// <summary>
    /// The project folder that has the conversation: the one for the working
    /// folder, else any (Claude Code shortens a very long folder name its own way).
    /// </summary>
    private string? FindProjectDirectory(string folder, string agentSessionId)
    {
        var expected = ProjectDirectory(folder);
        if (File.Exists(Path.Combine(expected, agentSessionId + ".jsonl"))) return expected;
        var projects = Path.Combine(ClaudeDirectory, "projects");
        if (!Directory.Exists(projects)) return null;
        return Directory.EnumerateDirectories(projects)
            .Where(d => File.Exists(Path.Combine(d, agentSessionId + ".jsonl")))
            .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, agentSessionId + ".jsonl")))
            .FirstOrDefault();
    }

    /// <summary>The conversation's files as Foreman names them ("&lt;id&gt;.jsonl", "&lt;id&gt;/…"), with where they are; others are left out.</summary>
    internal static IEnumerable<(string Path, string File)> LocalFiles(string directory, string agentSessionId)
    {
        yield return (agentSessionId + ".jsonl", Path.Combine(directory, agentSessionId + ".jsonl"));
        var own = Path.Combine(directory, agentSessionId);
        if (!Directory.Exists(own)) yield break;
        foreach (var file in Directory.EnumerateFiles(own, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var path = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            if (ValidPath(agentSessionId, path)) yield return (path, file);
        }
    }

    private async Task Upload(Guid sessionId, string agentSessionId, string path, string file, CancellationToken ct)
    {
        await using var gzipped = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        // Claude Code may still append to a file while it is read (a process it left behind): what was read is kept, the rest next turn.
        await using (var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        await using (var gzip = new GZipStream(gzipped, CompressionLevel.Optimal, leaveOpen: true))
            await source.CopyToAsync(gzip, ct);
        gzipped.Position = 0;
        await client.UploadTranscriptFile(sessionId, agentSessionId, path, gzipped, ct);
    }

    private async Task Download(Guid sessionId, string agentSessionId, TranscriptFile file, string directory, CancellationToken ct)
    {
        var target = SessionAttachments.Inside(Path.GetFullPath(directory), file.Path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        try
        {
            await using (var into = File.Create(part))
                await client.DownloadTranscriptFile(sessionId, agentSessionId, file.Path, into, MaxFileSize, ct);
            if (!string.Equals(await Sha256(part, ct), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("its checksum does not match");
            File.Move(part, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(part)) File.Delete(part);
        }
    }

    private static async Task<string> Sha256(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    /// <summary>Foreman's rules for a conversation's id and paths, applied here too: a path never leads out of Claude Code's folder.</summary>
    internal static bool ValidAgentSessionId(string? id) => id is { Length: > 0 and <= 100 } && AgentSessionIdPattern().IsMatch(id);

    internal static bool ValidPath(string agentSessionId, string path)
    {
        if (path.Length > PathMaxLength) return false;
        if (path == agentSessionId + ".jsonl") return true;
        var parts = path.Split('/');
        return parts.Length is >= 2 and <= MaxDepth && parts[0] == agentSessionId && parts.All(PathPart().IsMatch);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex AgentSessionIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]*$")]
    private static partial Regex PathPart();
}
