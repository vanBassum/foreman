using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Foreman.Daemon;

/// <summary>A file of a message, as the turn has it: where it was saved, or why it could not be.</summary>
public sealed record SavedAttachment(JobAttachment Attachment, string? Path, string? Error = null);

/// <summary>
/// The files that came with a turn's messages, downloaded into the session's
/// own folder, "&lt;session&gt;/.attachments/&lt;message&gt;/&lt;name&gt;": beside
/// the repositories, not in one, so nothing is committed by accident, and in
/// no other session's folder. Each is checked against the SHA-256 Foreman
/// gave; one already there from an earlier try of the turn is kept. A file
/// that cannot be had is reported to the agent rather than failing the turn.
/// </summary>
public sealed partial class SessionAttachments(ForemanClient client, ILogger<SessionAttachments> logger)
{
    public const string FolderName = ".attachments";

    /// <summary>As Foreman's own limit: a larger file is not taken, whatever is said.</summary>
    public const long MaxSize = 20 * 1024 * 1024;

    public const int NameMaxLength = 120;

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<SavedAttachment>>> Save(Job job, string folder, CancellationToken ct)
    {
        var saved = new Dictionary<long, IReadOnlyList<SavedAttachment>>();
        foreach (var message in job.Messages)
        {
            if (message.Attachments is not { Count: > 0 } attachments) continue;
            var directory = Path.GetFullPath(Path.Combine(folder, FolderName, message.Id.ToString(CultureInfo.InvariantCulture)));
            Directory.CreateDirectory(directory);
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<SavedAttachment>();
            foreach (var attachment in attachments)
            {
                var path = Inside(directory, Unique(SafeName(attachment.Name), taken));
                try
                {
                    await Download(attachment, path, ct);
                    files.Add(new SavedAttachment(attachment, path));
                }
                catch (Exception e) when (e is not UnpairedException && !(e is OperationCanceledException && ct.IsCancellationRequested))
                {
                    logger.LogWarning("Session {Session}: attachment {Attachment} not downloaded: {Error}", job.SessionId, attachment.Id, e.Message);
                    files.Add(new SavedAttachment(attachment, null, e.Message));
                }
            }
            saved[message.Id] = files;
        }
        return saved;
    }

    private async Task Download(JobAttachment attachment, string path, CancellationToken ct)
    {
        if (File.Exists(path) && await Matches(path, attachment.Sha256, ct)) return;
        if (attachment.Size > MaxSize) throw new InvalidOperationException("larger than a worker takes");
        var part = path + ".part";
        try
        {
            await using (var file = File.Create(part))
                await client.DownloadAttachment(attachment.Id, file, MaxSize, ct);
            if (!await Matches(part, attachment.Sha256, ct)) throw new InvalidDataException("its checksum does not match");
            File.Move(part, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(part)) File.Delete(part);
        }
    }

    private static async Task<bool> Matches(string path, string sha256, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return string.Equals(Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)), sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The path in the folder, or nothing: a name never leads out of it, whatever Foreman sent.</summary>
    internal static string Inside(string directory, string name)
    {
        var path = Path.GetFullPath(Path.Combine(directory, name));
        if (!path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"Not a file name: {name}");
        return path;
    }

    /// <summary>"a.png", then "a (2).png" for a second file of the same name in the message.</summary>
    internal static string Unique(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var n = 2; !taken.Add(candidate); n++)
            candidate = $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
        return candidate;
    }

    /// <summary>
    /// Foreman's rules for a file name, applied again here: the last part of a
    /// path only, no control or formatting characters, none Windows refuses,
    /// no device name, at most <see cref="NameMaxLength"/> with the extension kept.
    /// </summary>
    internal static string SafeName(string? raw)
    {
        var name = (raw ?? "").Normalize(NormalizationForm.FormC).Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var safe = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            safe.Append(c is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? '_' : c);
        }
        name = safe.ToString().Trim().Trim('.').Trim();
        if (name.Length == 0) return "file";
        if (DeviceName().IsMatch(name)) name = "_" + name;
        if (name.Length <= NameMaxLength) return name;
        var extension = Path.GetExtension(name);
        if (extension.Length is 0 or > 20) return name[..NameMaxLength].TrimEnd('.', ' ');
        return name[..(NameMaxLength - extension.Length)].TrimEnd('.', ' ') + extension;
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();

    /// <summary>What the agent reads under a message: where its files are, and to look at the images.</summary>
    internal static string Describe(IReadOnlyList<SavedAttachment> files)
    {
        var text = new StringBuilder("Attached files, saved in your session folder (beside the repositories, not in one):");
        foreach (var file in files)
        {
            var a = file.Attachment;
            text.Append("\n- ");
            if (file.Path is { } path) text.Append(path).Append($" ({a.ContentType}, {Size(a.Size)})");
            else text.Append($"{a.Name}: could not be downloaded ({file.Error})");
        }
        if (files.Any(f => f.Path is not null && f.Attachment.Image))
            text.Append("\nOpen each image with the Read tool to see it.");
        return text.ToString();
    }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
    };
}
