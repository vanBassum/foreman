using System.Collections.Concurrent;
using Foreman.Api.Storage;

namespace Foreman.Api.Tests;

/// <summary>An object store in memory, in place of MinIO.</summary>
public sealed class MemoryObjectStore : IObjectStore
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new();

    public async Task Put(string key, Stream content, long length, string contentType, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        Assert.Equal(length, copy.Length);
        Objects[key] = copy.ToArray();
    }

    public Task<Stream?> Open(string key, CancellationToken ct) =>
        Task.FromResult<Stream?>(Objects.TryGetValue(key, out var data) ? new MemoryStream(data, writable: false) : null);
}
