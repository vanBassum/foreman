using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Foreman.Api.Workspace;

/// <summary>A file Foreman fetched from a URL, for an attachment.</summary>
public sealed record FetchedFile(string? Name, string? ContentType, byte[] Data);

/// <summary>Fetches a file an AI gave the URL of (ChatGPT's download_url of a user's file, a public link).</summary>
public interface IAttachmentFetcher
{
    /// <exception cref="WorkspaceException">url_not_allowed, url_fetch_failed or attachment_too_large.</exception>
    Task<FetchedFile> Fetch(string url, CancellationToken ct);
}

/// <summary>
/// Fetches from the public internet only, so a URL cannot make Foreman reach
/// what sits beside it (SSRF): https on port 443 only, no credentials in the
/// URL; every address a name resolves to must be public, and the connection
/// goes to the address that was checked, so DNS cannot change its answer in
/// between (rebinding). Redirects are followed by hand, each checked again,
/// at most <see cref="MaxRedirects"/>. No cookies, no proxy, nothing of the
/// user's goes along. At most <see cref="Attachments.MaxSize"/>, within
/// <see cref="Timeout"/>. The log names only the host: a URL's query may be
/// a signature that works as a password.
/// </summary>
public sealed class SafeHttpFetcher : IAttachmentFetcher, IDisposable
{
    public const int MaxRedirects = 3;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger<SafeHttpFetcher> _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    public SafeHttpFetcher(ILogger<SafeHttpFetcher> logger) : this(logger, (host, ct) => Dns.GetHostAddressesAsync(host, ct)) { }

    /// <param name="resolve">How host names resolve: the system's DNS, or a test's.</param>
    public SafeHttpFetcher(ILogger<SafeHttpFetcher> logger, Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        _logger = logger;
        _resolve = resolve;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = Connect,
        })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Foreman-Attachments/1.0");
    }

    public void Dispose() => _http.Dispose();

    public async Task<FetchedFile> Fetch(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var target = Check(url);
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects) throw Failed("too many redirects", target);
                    target = Check(new Uri(target, location).ToString());
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw Failed($"status {(int)response.StatusCode}", target);
                if (response.Content.Headers.ContentLength > Attachments.MaxSize) throw Attachments.TooLarge();

                await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                var data = await Attachments.ReadLimited(body, timeout.Token);
                return new FetchedFile(NameOf(response.Content.Headers.ContentDisposition, target), response.Content.Headers.ContentType?.MediaType, data);
            }
        }
        catch (WorkspaceException)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw Failed(e is OperationCanceledException ? "timed out" : e.GetType().Name, target);
        }
    }

    private WorkspaceException Failed(string why, Uri target)
    {
        _logger.LogInformation("Attachment import from {Host} failed: {Why}", target.Host, why);
        return WorkspaceException.Invalid("url_fetch_failed");
    }

    /// <summary>A URL Foreman may fetch at all: https, port 443, no user name or password in it.</summary>
    private static Uri Check(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port != 443 || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
            throw WorkspaceException.Invalid("url_not_allowed");
        // An address in the URL itself is checked here already; a name when connecting.
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && !IsPublic(address))
            throw WorkspaceException.Invalid("url_not_allowed");
        return uri;
    }

    private async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await _resolve(host, ct);
        // All public, or none used: a name with one private address among public ones is someone's trick.
        if (addresses.Length == 0 || !addresses.All(IsPublic))
        {
            _logger.LogWarning("Attachment import refused: {Host} resolves to an address that is not public", host);
            throw new HttpRequestException("not a public address");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string? NameOf(ContentDispositionHeaderValue? disposition, Uri target)
    {
        var name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (!string.IsNullOrWhiteSpace(name)) return name;
        var last = Uri.UnescapeDataString(target.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return last.Length > 0 ? last : null;
    }

    /// <summary>
    /// Whether an address is on the public internet: not loopback, private,
    /// link-local (the cloud metadata service), shared (CGNAT), multicast,
    /// reserved or for documentation, and no IPv6 form that carries an IPv4
    /// address inside (mapped, compatible, 6to4, Teredo, NAT64).
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 or >= 224
                || b[0] == 100 && (b[1] & 0xC0) == 64          // 100.64.0.0/10
                || b[0] == 169 && b[1] == 254                  // link-local, metadata
                || b[0] == 172 && (b[1] & 0xF0) == 16          // 172.16.0.0/12
                || b[0] == 192 && b[1] == 168
                || b[0] == 192 && b[1] == 0 && b[2] is 0 or 2  // IETF, TEST-NET-1
                || b[0] == 192 && b[1] == 88 && b[2] == 99     // 6to4 relay
                || b[0] == 198 && (b[1] & 0xFE) == 18          // benchmarking
                || b[0] == 198 && b[1] == 51 && b[2] == 100    // TEST-NET-2
                || b[0] == 203 && b[1] == 0 && b[2] == 113);   // TEST-NET-3
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        // Global unicast is 2000::/3; everything else (loopback, ::, ULA, link-local, multicast) is not.
        if ((b[0] & 0xE0) != 0x20) return false;
        return !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8  // documentation
            || b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00    // Teredo
            || b[0] == 0x20 && b[1] == 0x02);                                  // 6to4
    }
}
