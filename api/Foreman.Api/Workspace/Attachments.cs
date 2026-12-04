using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;

namespace Foreman.Api.Workspace;

/// <param name="Image">A PNG, JPEG, GIF or WebP by its bytes: the UI shows it, the agent reads it as an image.</param>
public sealed record AttachmentDto(Guid Id, string Name, string ContentType, long Size, bool Image);

/// <summary>An attachment with its bytes, to serve or hand on.</summary>
public sealed record AttachmentFile(AttachmentDto Attachment, byte[] Data);

/// <summary>
/// Files that go with a message: uploaded first (the UI as you add them, an AI
/// through an upload link, a URL Foreman fetches, or inline), then sent with
/// the message by their ids. Until then an upload is its uploader's alone and
/// goes after <see cref="PendingLifetime"/>; once sent, everyone in the project
/// sees it, and the worker that runs the session gets it in the session's
/// folder. Kept in the database: no volume to set up, gone with the session.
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
        db.Attachments.Add(attachment);
        db.AttachmentContents.Add(new AttachmentContent { AttachmentId = attachment.Id, Data = data });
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
        var data = await db.AttachmentContents.Where(c => c.AttachmentId == id).Select(c => c.Data).SingleAsync(ct);
        return new AttachmentFile(Attachments.ToDto(attachment), data);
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
