using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Storage;

namespace Foreman.Api.Workspace;

/// <param name="Image">A PNG, JPEG, GIF or WebP by its bytes: the UI shows it, the agent reads it as an image.</param>
public sealed record AttachmentDto(Guid Id, string Name, string ContentType, long Size, bool Image);

/// <summary>
/// A file of a session's message and where the worker puts it: <see cref="RelativePath"/>
/// in the session's folder (the agent's working folder), <see cref="WorkerPath"/> the
/// same on the worker once it has a folder for the session.
/// </summary>
/// <param name="HandledByAgent">The agent has had the message: the worker saved its files when that turn started.</param>
public sealed record SessionAttachmentDto(
    Guid Id, string Name, string ContentType, long Size, bool Image, string Sha256,
    long MessageId, string RelativePath, string? WorkerPath, bool HandledByAgent);

/// <summary>An attachment with its bytes, to serve or hand on.</summary>
public sealed record AttachmentFile(AttachmentDto Attachment, byte[] Data);

/// <summary>
/// Files that go with a message: uploaded first (the UI as you add them, an AI
/// through an upload link, a URL Foreman fetches, or inline), then sent with
/// the message by their ids. Until then an upload is its uploader's alone and
/// goes after <see cref="PendingLifetime"/>; once sent, everyone in the project
/// sees it, and the worker that runs the session gets it in the session's
/// folder. The bytes are kept in the object store when there is one (MinIO),
/// else in the database; the record is gone with the session.
/// </summary>
public static partial class Attachments
{
    public const long MaxSize = 20 * 1024 * 1024;
    public const int MaxPerMessage = 10;
    public const long MaxPerMessageTotal = 50 * 1024 * 1024;

    /// <summary>What one person may have uploaded and not sent yet, all projects together.</summary>
    public const long MaxPendingTotal = 200 * 1024 * 1024;

    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(24);

    private static readonly FileExtensionContentTypeProvider Extensions = new();

    /// <summary>
    /// A name safe on any file system and in a header: the last part of a
    /// path only, without control or formatting characters (a right-to-left
    /// override can hide the real extension) or characters Windows refuses,
    /// not a device name, at most <see cref="Attachment.NameMaxLength"/> long
    /// with its extension kept. The worker applies the same rules again.
    /// </summary>
    public static string SafeName(string? raw)
    {
        var name = (raw ?? "").Normalize(NormalizationForm.FormC).Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var safe = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
            safe.Append(c is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? '_' : c);
        }
        name = safe.ToString().Trim().Trim('.').Trim();
        if (name.Length == 0) return "file";
        if (DeviceName().IsMatch(name)) name = "_" + name;
        if (name.Length <= Attachment.NameMaxLength) return name;
        var extension = Path.GetExtension(name);
        if (extension.Length is 0 or > 20) return name[..Attachment.NameMaxLength].TrimEnd('.', ' ');
        return name[..(Attachment.NameMaxLength - extension.Length)].TrimEnd('.', ' ') + extension;
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();

    /// <summary>The image type its bytes say, or null: an image is never taken on the uploader's word.</summary>
    public static string? SniffImage(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((byte[])[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (data.StartsWith((byte[])[0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    /// <summary>
    /// What to call the bytes: the sniffed image type, else what the uploader
    /// said when it is a plain type that does not claim to be an image, else
    /// what the extension says, else octet-stream. Only images are ever shown
    /// inline; everything else is served as a download.
    /// </summary>
    public static string ContentTypeFor(string name, string? declared, string? sniffed)
    {
        if (sniffed is not null) return sniffed;
        var type = declared?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (type is { Length: > 0 and <= Attachment.ContentTypeMaxLength } && PlainType().IsMatch(type)
            && !type.StartsWith("image/") && type != "application/octet-stream")
            return type;
        return Extensions.TryGetContentType(name, out var guessed) && !guessed.StartsWith("image/") ? guessed : "application/octet-stream";
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9!#$&^_.+-]*/[a-z0-9][a-z0-9!#$&^_.+-]*$")]
    private static partial Regex PlainType();

    /// <summary>
    /// Reads a body up to <see cref="MaxSize"/>: one byte more and it is
    /// refused, without reading the rest into memory.
    /// </summary>
    public static async Task<byte[]> ReadLimited(Stream body, CancellationToken ct, long max = MaxSize)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) throw TooLarge();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public static WorkspaceException TooLarge() =>
        new(StatusCodes.Status413PayloadTooLarge, "attachment_too_large");

    public static AttachmentDto ToDto(Attachment a) => new(a.Id, a.Name, a.ContentType, a.Size, a.IsImage);

    public static string BlobKeyOf(Attachment a) => $"projects/{a.ProjectId}/attachments/{a.Id}";

    /// <summary>
    /// Stores the bytes of a new attachment: in the object store when there
    /// is one, else in the database, saved with the attachment.
    /// </summary>
    public static async Task StoreData(ForemanDbContext db, IObjectStore? objects, Attachment attachment, byte[] data, CancellationToken ct)
    {
        if (objects is null)
        {
            db.AttachmentContents.Add(new AttachmentContent { AttachmentId = attachment.Id, Data = data });
            return;
        }
        var key = BlobKeyOf(attachment);
        using var content = new MemoryStream(data, writable: false);
        await objects.Put(key, content, data.Length, "application/octet-stream", ct);
        attachment.BlobKey = key;
    }

    /// <summary>
    /// The bytes of an attachment: from the object store when they were put
    /// there, else, or when the store lost them, from the database.
    /// </summary>
    public static async Task<byte[]> ReadData(ForemanDbContext db, IObjectStore? objects, Attachment attachment, CancellationToken ct)
    {
        if (attachment.BlobKey is not null)
        {
            if (objects is null) throw WorkspaceException.ObjectStoreUnavailable();
            await using var stream = await objects.Open(attachment.BlobKey, ct);
            if (stream is not null) return await ReadLimited(stream, ct);
        }
        return await db.AttachmentContents.Where(c => c.AttachmentId == attachment.Id).Select(c => c.Data).SingleOrDefaultAsync(ct)
            ?? throw WorkspaceException.NotFound("attachment_content");
    }

    /// <summary>The daemon's folder for a session's files (SessionAttachments.FolderName).</summary>
    public const string WorkerFolderName = ".attachments";

    /// <summary>
    /// The names a message's files get on the worker, in their order: as the
    /// daemon names them (SessionAttachments.Unique), "a.png", then "a (2).png"
    /// for a second file of the same name in the message, case aside.
    /// </summary>
    public static List<string> WorkerNames(IEnumerable<string> names)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in names)
        {
            var name = SafeName(raw);
            var candidate = name;
            for (var n = 2; !taken.Add(candidate); n++)
                candidate = $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
            result.Add(candidate);
        }
        return result;
    }
}

public sealed partial class WorkspaceService
{
    /// <summary>
    /// Stores a file someone is about to send in the project: theirs alone
    /// until it goes with a message. Uploads nobody sent go after a day.
    /// </summary>
    public async Task<AttachmentDto> Upload(Acting acting, Guid projectId, string? name, string? contentType, byte[] data, CancellationToken ct)
    {
        if (!await Projects(acting).AnyAsync(p => p.Id == projectId, ct))
            throw WorkspaceException.NotFound("project");
        if (data.Length == 0) throw WorkspaceException.Invalid("attachment_empty");
        if (data.Length > Attachments.MaxSize) throw Attachments.TooLarge();

        var now = Now;
        var expired = now - Attachments.PendingLifetime;
        await db.Attachments.Where(a => a.MessageId == null && a.CreatedAt < expired).ExecuteDeleteAsync(ct);
        var pending = await db.Attachments.Where(a => a.UploadedByUserId == acting.UserId && a.MessageId == null).SumAsync(a => a.Size, ct);
        if (pending + data.Length > Attachments.MaxPendingTotal)
            throw new WorkspaceException(StatusCodes.Status413PayloadTooLarge, "attachment_quota_exceeded");

        var safeName = Attachments.SafeName(name);
        var sniffed = Attachments.SniffImage(data);
        var attachment = new Attachment
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            UploadedByUserId = acting.UserId,
            UploadedByClient = acting.Client,
            Name = safeName,
            ContentType = Attachments.ContentTypeFor(safeName, contentType, sniffed),
            Size = data.Length,
            IsImage = sniffed is not null,
            Sha256 = SHA256.HashData(data),
            CreatedAt = now,
        };
        await Attachments.StoreData(db, objects, attachment, data, ct);
        db.Attachments.Add(attachment);
        await db.SaveChangesAsync(ct);
        return Attachments.ToDto(attachment);
    }

    /// <summary>
    /// An attachment with its bytes: one sent with a message, for anyone in its
    /// project; one not sent yet, for its uploader alone.
    /// </summary>
    public async Task<AttachmentFile> ReadAttachment(Acting acting, Guid id, CancellationToken ct)
    {
        var projects = Projects(acting).Select(p => p.Id);
        var attachment = await db.Attachments.AsNoTracking()
            .Where(a => a.Id == id && projects.Contains(a.ProjectId) && (a.MessageId != null || a.UploadedByUserId == acting.UserId))
            .SingleOrDefaultAsync(ct)
            ?? throw WorkspaceException.NotFound("attachment");
        return new AttachmentFile(Attachments.ToDto(attachment), await Attachments.ReadData(db, objects, attachment, ct));
    }

    /// <summary>Takes back an upload not sent yet (removed before sending).</summary>
    public async Task DeletePendingAttachment(Acting acting, Guid id, CancellationToken ct)
    {
        var deleted = await db.Attachments
            .Where(a => a.Id == id && a.UploadedByUserId == acting.UserId && a.MessageId == null)
            .ExecuteDeleteAsync(ct);
        if (deleted == 0) throw WorkspaceException.NotFound("attachment");
    }

    /// <summary>
    /// The files of a session's messages, oldest first, each with where the
    /// worker saves it: the session's folder on the worker, as it reported it,
    /// then ".attachments/&lt;message&gt;/&lt;name&gt;", as the daemon lays it out.
    /// </summary>
    public async Task<List<SessionAttachmentDto>> ListSessionAttachments(Acting acting, Guid sessionId, CancellationToken ct)
    {
        var session = await FindSession(acting, sessionId, ct);
        var folder = session.CheckoutId is { } checkoutId
            ? await db.Checkouts.Where(c => c.Id == checkoutId).Select(c => c.Path).SingleOrDefaultAsync(ct)
            : null;
        // The worker's own separator: a Windows worker reports "C:\…".
        var separator = folder is not null && folder.Contains('\\') && !folder.Contains('/') ? '\\' : '/';
        var attachments = await db.Attachments.AsNoTracking()
            .Where(a => a.SessionId == sessionId && a.MessageId != null)
            .ToListAsync(ct);
        var result = new List<SessionAttachmentDto>();
        foreach (var message in attachments.GroupBy(a => a.MessageId!.Value).OrderBy(g => g.Key))
        {
            var files = message.OrderBy(a => a.Position).ToList();
            var names = Attachments.WorkerNames(files.Select(a => a.Name));
            for (var i = 0; i < files.Count; i++)
            {
                var a = files[i];
                var parts = new[] { Attachments.WorkerFolderName, message.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), names[i] };
                result.Add(new SessionAttachmentDto(
                    a.Id, a.Name, a.ContentType, a.Size, a.IsImage, Convert.ToHexStringLower(a.Sha256), message.Key,
                    string.Join('/', parts),
                    folder is null ? null : folder.TrimEnd('/', '\\') + separator + string.Join(separator, parts),
                    message.Key <= session.HandledThroughMessageId));
            }
        }
        return result;
    }

    /// <summary>
    /// The user's own uploads of this project, not sent yet, to go with a
    /// message. Anything else is not found: someone else's, another project's,
    /// one sent already.
    /// </summary>
    private async Task<List<Attachment>> PendingAttachments(Acting acting, Guid projectId, IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        if (ids is null || ids.Count == 0) return [];
        var wanted = ids.Distinct().ToList();
        if (wanted.Count > Attachments.MaxPerMessage) throw WorkspaceException.Invalid("too_many_attachments");
        var found = await db.Attachments
            .Where(a => wanted.Contains(a.Id) && a.ProjectId == projectId && a.UploadedByUserId == acting.UserId && a.MessageId == null)
            .ToListAsync(ct);
        if (found.Count != wanted.Count) throw WorkspaceException.NotFound("attachment");
        if (found.Sum(a => a.Size) > Attachments.MaxPerMessageTotal) throw Attachments.TooLarge();
        return wanted.Select(id => found.Single(a => a.Id == id)).ToList();
    }

    /// <summary>The uploads go with the message, in the order they were given.</summary>
    private static void Attach(List<Attachment> attachments, Guid sessionId, SessionMessage message)
    {
        for (var i = 0; i < attachments.Count; i++)
        {
            attachments[i].SessionId = sessionId;
            attachments[i].Position = i;
            message.Attachments.Add(attachments[i]);
        }
    }

    private async Task<Dictionary<long, List<AttachmentDto>>> AttachmentsOf(IReadOnlyCollection<long> messageIds, CancellationToken ct)
    {
        if (messageIds.Count == 0) return [];
        var attachments = await db.Attachments.AsNoTracking()
            .Where(a => a.MessageId != null && messageIds.Contains(a.MessageId.Value))
            .ToListAsync(ct);
        return attachments
            .GroupBy(a => a.MessageId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a.Position).Select(Attachments.ToDto).ToList());
    }
}
