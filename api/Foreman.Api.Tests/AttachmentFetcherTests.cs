using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Foreman.Api.Workspace;

namespace Foreman.Api.Tests;

/// <summary>A URL an AI gives must not make Foreman reach what sits beside it (SSRF).</summary>
public sealed class AttachmentFetcherTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:a00:1::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:0:a00:1::1", false)]
    public void Only_public_addresses_count(string address, bool isPublic) =>
        Assert.Equal(isPublic, SafeHttpFetcher.IsPublic(IPAddress.Parse(address)));

    private static SafeHttpFetcher Fetcher(params string[] addresses) =>
        new(NullLogger<SafeHttpFetcher>.Instance, (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()));

    private static async Task<string> Refusal(SafeHttpFetcher fetcher, string url) =>
        (await Assert.ThrowsAsync<WorkspaceException>(() => fetcher.Fetch(url, CancellationToken.None))).Code;

    [Theory]
    [InlineData("http://example.com/a.png")]
    [InlineData("ftp://example.com/a.png")]
    [InlineData("https://example.com:8443/a.png")]
    [InlineData("https://user:secret@example.com/a.png")]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("https://[::1]/a.png")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("/mnt/data/a.png")]
    [InlineData("file:///etc/passwd")]
    public async Task Only_https_urls_on_the_public_internet_are_fetched(string url)
    {
        using var fetcher = Fetcher("93.184.216.34");
        Assert.Equal("url_not_allowed", await Refusal(fetcher, url));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("93.184.216.34", "192.168.0.1")]
    public async Task A_name_that_resolves_to_a_private_address_is_not_fetched(params string[] addresses)
    {
        // localhost.example.com and friends: the address is checked when connecting, so DNS cannot change it in between.
        using var fetcher = Fetcher(addresses);
        Assert.Equal("url_fetch_failed", await Refusal(fetcher, "https://files.example.com/a.png"));
    }
}
