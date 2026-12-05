using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Endpoints;

/// <summary>A link an AI uploads files to, for its user, in one project, until it expires.</summary>
public sealed record UploadLinkDto(string Url, DateTimeOffset ExpiresAt, long MaxSize, string HowTo);

/// <summary>
/// Upload links for AI clients that can send a file over HTTP themselves (an
/// agent with a shell): the link says who uploads to which project, signed
/// and time-limited (Data Protection), so it needs no other sign-in. It only
/// adds uploads the user then sends by id; it reads nothing.
/// </summary>
public sealed class UploadLinks(IDataProtectionProvider protection, TimeProvider clock, IOptions<AuthSettings> auth)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    public const string Path = "/api/attachments/upload";

    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("Foreman.Attachments.UploadLink.v1").ToTimeLimitedDataProtector();

    private sealed record Payload(Guid User, string? Client, Guid Project);

    public UploadLinkDto Create(Acting acting, Guid projectId)
    {
        var expires = clock.GetUtcNow() + Lifetime;
        var token = _protector.Protect(JsonSerializer.Serialize(new Payload(acting.UserId, acting.Client, projectId)), expires);
        var url = $"{auth.Value.PublicOrigin}{Path}/{token}";
        return new UploadLinkDto(url, expires, Attachments.MaxSize,
            $"POST the file as multipart form data (curl -F \"file=@screenshot.png\" '{url}'), or as the raw body with ?name=<file name>. " +
            "The answer has the attachment's id: pass it in attachments ([{\"attachmentId\": \"…\"}]) to start_session or send_message.");
    }

    /// <summary>Who uploads to which project; null for a link that is forged, altered or expired.</summary>
    public (Acting Acting, Guid ProjectId)? Read(string token)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(token, out var expires));
            if (payload is null || expires < clock.GetUtcNow()) return null;
            return (new Acting(payload.User, payload.Client), payload.Project);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Attachments for the UI: upload one file to a project (shown with progress,
/// so one request per file), read one (an image inline, anything else as a
/// download), take back one not sent yet. The upload link for AI clients
/// takes no cookie: the link itself says who uploads where.
/// </summary>
public static class AttachmentEndpoints
{
    /// <summary>Room for the multipart envelope around a file of the largest size.</summary>
    private const long BodyLimit = Attachments.MaxSize + 1024 * 1024;

    public static IEndpointRouteBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Attachments").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (WorkspaceException e)
                {
                    return Results.Problem(statusCode: e.Status, title: e.Code);
                }
            });

        group.MapPost("/projects/{id:guid}/attachments", async (Guid id, string? name, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                var (fileName, type, data) = await ReadFile(http.Request, name, ct);
                return Results.Ok(await ws.Upload(Acting.From(http.User), id, fileName, type, data, ct));
            })
            .WithName("Attachment_Upload")
            .WithMetadata(new RequestSizeLimitAttribute(BodyLimit))
            .Produces<AttachmentDto>();

        group.MapGet("/attachments/{id:guid}", async (Guid id, bool? download, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
                Serve(http, await ws.ReadAttachment(Acting.From(http.User), id, ct), download == true))
            .WithName("Attachment_Get");

        group.MapDelete("/attachments/{id:guid}", async (Guid id, HttpContext http, WorkspaceService ws, CancellationToken ct) =>
            {
                await ws.DeletePendingAttachment(Acting.From(http.User), id, ct);
                return Results.NoContent();
            })
            .WithName("Attachment_Delete");

        // An AI's upload link (see UploadLinks): no cookie, no CSRF header; the link is the right.
        app.MapPost($"{UploadLinks.Path}/{{token}}", async (string token, string? name, HttpContext http, UploadLinks links,
                ForemanDbContext db, WorkspaceService ws, CancellationToken ct) =>
            {
                if (links.Read(token) is not { } link)
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "upload_link_invalid");
                var (acting, projectId) = link;
                // A blocked user's links stop with them.
                if (!await db.Users.AnyAsync(u => u.Id == acting.UserId && u.DisabledAt == null, ct))
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "upload_link_invalid");
                try
                {
                    var (fileName, type, data) = await ReadFile(http.Request, name, ct);
                    return Results.Ok(await ws.Upload(acting, projectId, fileName, type, data, ct));
                }
                catch (WorkspaceException e)
                {
                    return Results.Problem(statusCode: e.Status, title: e.Code);
                }
            })
            .WithTags("Attachments")
            .WithName("Attachment_UploadByLink")
            .AllowAnonymous()
            .WithMetadata(new RequestSizeLimitAttribute(BodyLimit))
            .Produces<AttachmentDto>();

        return app;
    }

    /// <summary>
    /// The file in a request: the first file of a multipart form, or the raw
    /// body with its name in the query and its type in Content-Type. Only
    /// multipart is a form: a raw body labelled urlencoded (curl's
    /// --data-binary without a type) is the file, not fields to parse.
    /// </summary>
    private static async Task<(string? Name, string? Type, byte[] Data)> ReadFile(HttpRequest request, string? name, CancellationToken ct)
    {
        if (request.HasFormContentType && request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = BodyLimit }, ct);
            }
            catch (Exception e) when (e is InvalidDataException or IOException && !ct.IsCancellationRequested)
            {
                throw WorkspaceException.Invalid("attachment_invalid");
            }
            var file = form.Files.FirstOrDefault() ?? throw WorkspaceException.Invalid("attachment_empty");
            if (file.Length > Attachments.MaxSize) throw Attachments.TooLarge();
            await using var stream = file.OpenReadStream();
            return (string.IsNullOrWhiteSpace(name) ? file.FileName : name, file.ContentType, await Attachments.ReadLimited(stream, ct));
        }
        if (request.ContentLength > Attachments.MaxSize) throw Attachments.TooLarge();
        return (name, request.ContentType, await Attachments.ReadLimited(request.Body, ct));
    }

    /// <summary>
    /// An image inline (the UI shows it), anything else, or an image asked for
    /// as a download, as an attachment. Never sniffed, never run: nosniff and
    /// a sandboxing CSP come with every answer (SecurityHeadersMiddleware).
    /// </summary>
    private static IResult Serve(HttpContext http, AttachmentFile file, bool download)
    {
        var a = file.Attachment;
        var disposition = new ContentDispositionHeaderValue(a.Image && !download ? "inline" : "attachment");
        disposition.SetHttpFileName(a.Name);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        // Its bytes never change; private: only this user's browser keeps it.
        http.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(file.Data, a.ContentType);
    }
}
