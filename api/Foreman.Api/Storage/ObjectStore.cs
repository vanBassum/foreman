using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Foreman.Api.Storage;

/// <summary>
/// Where Foreman keeps files apart from its database: attachments and the
/// agents' transcripts, by key. Objects are written whole and overwritten
/// whole; nothing here deletes.
/// </summary>
public interface IObjectStore
{
    /// <param name="length">The content's length in bytes, from its current position.</param>
    Task Put(string key, Stream content, long length, string contentType, CancellationToken ct);

    /// <summary>The object's content, or null when there is none under the key.</summary>
    Task<Stream?> Open(string key, CancellationToken ct);
}

/// <summary>
/// The bucket of an S3-compatible store (MinIO). Without all four settings
/// there is no object store: attachments then stay in the database, as
/// before, and transcripts are not kept.
/// </summary>
public sealed class ObjectStoreSettings
{
    public const string Section = "BlobStorage:S3";

    /// <summary>The store's address, e.g. http://minio:9000.</summary>
    public string? ServiceUrl { get; set; }
    public string? Bucket { get; set; }
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ServiceUrl) && !string.IsNullOrWhiteSpace(Bucket)
        && !string.IsNullOrWhiteSpace(AccessKey) && !string.IsNullOrWhiteSpace(SecretKey);
}

public sealed class S3ObjectStore(IAmazonS3 s3, string bucket) : IObjectStore
{
    public static S3ObjectStore Create(ObjectStoreSettings settings)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = settings.ServiceUrl,
            // MinIO serves buckets by path, not as subdomains.
            ForcePathStyle = true,
            // MinIO ignores the region, but the SDK signs with one.
            AuthenticationRegion = "us-east-1",
            // Older MinIO releases refuse the newer default checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        var client = new AmazonS3Client(new BasicAWSCredentials(settings.AccessKey, settings.SecretKey), config);
        return new S3ObjectStore(client, settings.Bucket!);
    }

    public async Task Put(string key, Stream content, long length, string contentType, CancellationToken ct)
    {
        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false,
            ContentType = contentType,
            // Plain signed upload: MinIO behind a proxy does not always take the chunked encoding.
            UseChunkEncoding = false,
        };
        request.Headers.ContentLength = length;
        await s3.PutObjectAsync(request, ct);
    }

    public async Task<Stream?> Open(string key, CancellationToken ct)
    {
        try
        {
            var response = await s3.GetObjectAsync(bucket, key, ct);
            return response.ResponseStream;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}

public static class ObjectStoreRegistration
{
    /// <summary>An <see cref="IObjectStore"/> only when one is configured; services take it as optional.</summary>
    public static IServiceCollection AddForemanObjectStore(this IServiceCollection services, IConfiguration config)
    {
        var settings = config.GetSection(ObjectStoreSettings.Section).Get<ObjectStoreSettings>() ?? new ObjectStoreSettings();
        if (!settings.IsConfigured) return services;
        services.AddSingleton<IObjectStore>(S3ObjectStore.Create(settings));
        services.AddHostedService<AttachmentCopier>();
        return services;
    }
}
