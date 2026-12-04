using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace Foreman.Daemon;

/// <summary>
/// Lets the worker's owner open the apps that run on this machine (a dev
/// server on localhost:5173) through Foreman: the daemon keeps a WebSocket
/// open to Foreman, and forwards each request that comes through it to
/// localhost. Nothing listens on the network here; Foreman lets only the
/// worker's owner in.
/// </summary>
public sealed class AppTunnel(DaemonOptions options, ForemanClient client, ILogger<AppTunnel> logger)
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly HttpClient _local = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = (context, ct) => ConnectLoopback(context.DnsEndPoint.Port, ct),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// A connection to the app on this machine. "localhost" is tried as ::1
    /// first, and Windows takes two seconds to give up on a loopback address
    /// nobody listens on: an app on 127.0.0.1 only (Python's http.server, which
    /// also closes every connection) then answered each request two seconds
    /// late. So both are tried at once, and the first to answer is used.
    /// </summary>
    internal static async ValueTask<Stream> ConnectLoopback(int port, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = new List<Task<Socket>> { Connect(IPAddress.Loopback, port, race.Token), Connect(IPAddress.IPv6Loopback, port, race.Token) };
        Exception? failure = null;
        while (attempts.Count > 0)
        {
            var done = await Task.WhenAny(attempts);
            attempts.Remove(done);
            try
            {
                var socket = await done;
                await race.CancelAsync();
                // A loser may still connect before it sees the cancel: close it then.
                foreach (var other in attempts)
                    _ = other.ContinueWith(t => t.Result.Dispose(), CancellationToken.None,
                        TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                failure ??= e;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw failure!;
    }

    private static async Task<Socket> Connect(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Keeps the tunnel open until stopped, connecting again when it drops.</summary>
    public async Task Run(CancellationToken ct)
    {
        var url = new UriBuilder(options.ApiUrl + "/api/worker/tunnel");
        url.Scheme = url.Scheme == "https" ? "wss" : "ws";
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", $"Bearer {client.Token}");
                // Ping every 15 seconds and drop the socket when no pong comes in 15 more:
                // after a network outage a half-open connection would otherwise hang for minutes.
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
                await socket.ConnectAsync(url.Uri, ct);
                logger.LogInformation("Apps on this machine can be opened through Foreman.");
                backoff = TimeSpan.FromSeconds(1);
                TunnelMux? mux = null;
                mux = new TunnelMux(socket) { OnOpen = (open, frames) => _ = Task.Run(() => Serve(mux!, open, frames, ct), CancellationToken.None) };
                await mux.Run(ct);
                if (!ct.IsCancellationRequested) logger.LogInformation("The tunnel to Foreman closed; opening it again.");
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug("No tunnel to Foreman: {Error}", e.Message);
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task Serve(TunnelMux mux, Frame open, ChannelReader<Frame> frames, CancellationToken ct)
    {
        try
        {
            var head = open.Json<OpenHead>();
            if (head.WebSocket) await WebSocket(mux, open.Stream, head, frames, ct);
            else await Http(mux, open.Stream, head, frames, ct);
        }
        catch (Exception e)
        {
            logger.LogDebug("Forwarding failed: {Error}", e.Message);
            await mux.Abort(open.Stream);
        }
    }

    private static string Target(OpenHead head, string scheme) => $"{scheme}://localhost:{head.Port}{head.Path}";

    private async Task Http(TunnelMux mux, Guid id, OpenHead head, ChannelReader<Frame> frames, CancellationToken ct)
    {
        // The request's body first (dev apps send small ones), then the request.
        using var body = new MemoryStream();
        while (true)
        {
            var frame = await TunnelMux.Next(frames, ct);
            if (frame is null or { Kind: FrameKind.Abort }) return;
            if (frame.Value.Kind == FrameKind.End) break;
            if (frame.Value.Kind == FrameKind.Body) body.Write(frame.Value.Payload.Span);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // An Abort from Foreman (the browser left) stops the request here too.
        _ = Task.Run(async () =>
        {
            while (await TunnelMux.Next(frames, CancellationToken.None) is { } frame)
                if (frame.Kind == FrameKind.Abort) break;
            try
            {
                await stop.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The request was done already.
            }
        }, CancellationToken.None);

        using var request = new HttpRequestMessage(new HttpMethod(head.Method), Target(head, "http"));
        if (body.Length > 0) request.Content = new ByteArrayContent(body.ToArray());
        foreach (var header in head.Headers)
        {
            if (header.Length != 2 || TunnelMux.HopByHop.Contains(header[0])) continue;
            if (!request.Headers.TryAddWithoutValidation(header[0], header[1]))
                request.Content?.Headers.TryAddWithoutValidation(header[0], header[1]);
        }
        // As if the browser were on this machine: dev servers check the host
        // (Vite's allowedHosts), and some refuse a write from another origin.
        request.Headers.Host = $"localhost:{head.Port}";
        if (request.Headers.Contains("Origin"))
        {
            request.Headers.Remove("Origin");
            request.Headers.TryAddWithoutValidation("Origin", $"http://localhost:{head.Port}");
        }

        HttpResponseMessage response;
        try
        {
            response = await _local.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
        }
        catch (HttpRequestException e)
        {
            await mux.SendJson(id, FrameKind.Head, new ResponseHead(502, [["Content-Type", "text/plain; charset=utf-8"]]), ct);
            await mux.Send(id, FrameKind.Body, System.Text.Encoding.UTF8.GetBytes($"Nothing answers on port {head.Port} of this worker ({e.Message})."), ct);
            await mux.Send(id, FrameKind.End, ct);
            mux.Unregister(id);
            return;
        }

        using (response)
        {
            var headers = response.Headers.Concat(response.Content.Headers)
                .SelectMany(h => h.Value.Select(v => new[] { h.Key, v }))
                .ToList();
            await mux.SendJson(id, FrameKind.Head, new ResponseHead((int)response.StatusCode, headers), stop.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(stop.Token);
            var buffer = new byte[TunnelMux.Chunk];
            int read;
            while ((read = await stream.ReadAsync(buffer, stop.Token)) > 0)
                await mux.Send(id, FrameKind.Body, buffer.AsMemory(0, read), stop.Token);
            await mux.Send(id, FrameKind.End, stop.Token);
            mux.Unregister(id);
        }
    }

    private async Task WebSocket(TunnelMux mux, Guid id, OpenHead head, ChannelReader<Frame> frames, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", $"http://localhost:{head.Port}");
        foreach (var protocol in head.Protocols ?? []) socket.Options.AddSubProtocol(protocol);
        foreach (var header in head.Headers)
            if (header.Length == 2 && header[0].Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                socket.Options.SetRequestHeader("Cookie", header[1]);
        try
        {
            // Through the same handler: it connects to whichever loopback address answers.
            await socket.ConnectAsync(new Uri(Target(head, "ws")), _local, ct);
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException)
        {
            await mux.SendJson(id, FrameKind.Head, new ResponseHead(502, []), ct);
            mux.Unregister(id);
            return;
        }
        await mux.SendJson(id, FrameKind.Head, new ResponseHead(101, [], socket.SubProtocol), ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = Task.Run(async () =>
        {
            while (await TunnelMux.ReceiveMessage(socket, stop.Token) is { } message)
                await mux.Send(id, FrameKind.WsMessage, TunnelMux.WsPayload(message.Type, message.Data), stop.Token);
            await mux.Send(id, FrameKind.WsClose, stop.Token);
        }, stop.Token);
        var down = Task.Run(async () =>
        {
            while (await TunnelMux.Next(frames, stop.Token) is { Kind: FrameKind.WsMessage } frame)
            {
                var (type, data) = TunnelMux.WsData(frame.Payload);
                await socket.SendAsync(data, type, true, stop.Token);
            }
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token);
        }, stop.Token);
        await Task.WhenAny(up, down);
        await stop.CancelAsync();
        await Task.WhenAll(up, down).ContinueWith(_ => { }, TaskScheduler.Default);
        await mux.Abort(id);
    }
}
