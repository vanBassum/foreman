using Microsoft.EntityFrameworkCore;
using Foreman.Api.Data;
using Foreman.Api.Workspace;

namespace Foreman.Api.Storage;

/// <summary>
/// Copies the bytes of attachments that are only in the database (from before
/// the object store) to the object store, once at startup. A copy only adds:
/// the database row stays, so going back to a version without the object
/// store loses nothing. Several API instances may copy the same attachment;
/// they write the same bytes under the same key.
/// </summary>
public sealed class AttachmentCopier(IServiceScopeFactory scopes, ILogger<AttachmentCopier> log) : BackgroundService
{
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            var objects = scope.ServiceProvider.GetRequiredService<IObjectStore>();
            var copied = await CopyAll(db, objects, stoppingToken);
            if (copied > 0) log.LogInformation("Copied {Count} attachments from the database to the object store.", copied);
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            // The rest are read from the database meanwhile; the next start tries again.
            log.LogWarning(e, "Copying attachments to the object store stopped.");
        }
    }

    /// <returns>How many it copied.</returns>
    public static async Task<int> CopyAll(ForemanDbContext db, IObjectStore objects, CancellationToken ct)
    {
        var copied = 0;
        while (true)
        {
            var batch = await db.Attachments.AsNoTracking()
                .Where(a => a.BlobKey == null && db.AttachmentContents.Any(c => c.AttachmentId == a.Id))
                .OrderBy(a => a.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0) return copied;
            foreach (var attachment in batch)
            {
                var data = await db.AttachmentContents.Where(c => c.AttachmentId == attachment.Id).Select(c => c.Data).SingleOrDefaultAsync(ct);
                // Deleted meanwhile, with its session or as an expired upload.
                if (data is null) continue;
                var key = Attachments.BlobKeyOf(attachment);
                using (var content = new MemoryStream(data, writable: false))
                    await objects.Put(key, content, data.Length, "application/octet-stream", ct);
                copied += await db.Attachments.Where(a => a.Id == attachment.Id && a.BlobKey == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.BlobKey, key), ct);
            }
        }
    }
}
