using Foreman.Api.Storage;

namespace Foreman.Api.Tests;

/// <summary>
/// The S3 client against a real MinIO, when one is given; else these pass
/// without doing anything. To run them:
/// <code>
/// docker run -d -p 19000:9000 -e MINIO_ROOT_USER=foremantest -e MINIO_ROOT_PASSWORD=foremantest-secret minio/minio server /data
/// mc mb …/foreman
/// FOREMAN_TEST_S3=http://localhost:19000|foreman|foremantest|foremantest-secret dotnet test
/// </code>
/// </summary>
public sealed class S3ObjectStoreTests
{
    private static S3ObjectStore? Store()
    {
        var parts = Environment.GetEnvironmentVariable("FOREMAN_TEST_S3")?.Split('|');
        if (parts is not { Length: 4 }) return null;
        return S3ObjectStore.Create(new ObjectStoreSettings { ServiceUrl = parts[0], Bucket = parts[1], AccessKey = parts[2], SecretKey = parts[3] });
    }

    [Fact]
    public async Task What_is_put_comes_back_and_a_second_put_takes_its_place()
    {
        if (Store() is not { } store) return;
        var key = $"tests/{Guid.NewGuid()}/a.jsonl.gz";

        Assert.Null(await store.Open(key, CancellationToken.None));

        foreach (var data in new[] { new byte[] { 1, 2, 3 }, Enumerable.Range(0, 3 * 1024 * 1024).Select(i => (byte)i).ToArray() })
        {
            using (var content = new MemoryStream(data))
                await store.Put(key, content, data.Length, "application/gzip", CancellationToken.None);
            await using var stream = await store.Open(key, CancellationToken.None);
            using var copy = new MemoryStream();
            await stream!.CopyToAsync(copy);
            Assert.Equal(data, copy.ToArray());
        }
    }
}
