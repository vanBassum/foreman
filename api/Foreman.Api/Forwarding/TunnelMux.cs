using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Foreman.Api.Forwarding;

// The tunnel between Foreman and a daemon, one WebSocket carrying many
// streams. The same file is in the daemon (Foreman.Daemon/TunnelMux.cs): keep
// the two alike.
//
// Every WebSocket message is one frame: 16 bytes stream id, 1 byte kind, the
// payload. Foreman opens a stream per forwarded request (Open, with the
// request's head; then Body frames and End), the daemon answers on it (Head,
// Body frames, End). A WebSocket request becomes a stream of WsMessage frames
// after the Head (status 101), until WsClose. Abort ends a stream from either
// side.

public enum FrameKind : byte
{
    Open = 1,
    Body = 2,
    End = 3,
    Head = 4,
    Abort = 5,
    WsMessage = 6,
    WsClose = 7,
}

public readonly record struct Frame(Guid Stream, FrameKind Kind, ReadOnlyMemory<byte> Payload)
{
    public T Json<T>() => JsonSerializer.Deserialize<T>(Payload.Span, TunnelMux.JsonOptions)!;
}

/// <summary>What Foreman asks the daemon to forward to localhost:Port.</summary>
public sealed record OpenHead(int Port, string Method, string Path, List<string[]> Headers, bool WebSocket, string[]? Protocols);

/// <summary>The daemon's answer: status and headers (101 and the subprotocol for a WebSocket).</summary>
public sealed record ResponseHead(int Status, List<string[]> Headers, string? Protocol = null);

public sealed class TunnelMux(WebSocket socket)
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Largest frame: body chunks are smaller; a WebSocket message may be this big.</summary>
    public const int MaxFrame = 4 * 1024 * 1024;
    public const int Chunk = 64 * 1024;
    private const int HeaderSize = 17;

    private readonly ConcurrentDictionary<Guid, Channel<Frame>> _streams = new();
    private readonly SemaphoreSlim _send = new(1, 1);

    /// <summary>For the side that answers (the daemon): called on every Open, with the stream's other frames.</summary>
    public Action<Frame, ChannelReader<Frame>>? OnOpen { get; init; }

    public bool IsOpen => socket.State == WebSocketState.Open;

    public ChannelReader<Frame> Register(Guid stream)
    {
        var channel = Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions { SingleReader = true });
        _streams[stream] = channel;
        return channel.Reader;
    }

    public void Unregister(Guid stream)
    {
        if (_streams.TryRemove(stream, out var channel)) channel.Writer.TryComplete();
    }

    public Task Send(Guid stream, FrameKind kind, CancellationToken ct) => Send(stream, kind, ReadOnlyMemory<byte>.Empty, ct);

    public Task SendJson<T>(Guid stream, FrameKind kind, T value, CancellationToken ct) =>
        Send(stream, kind, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), ct);

    public async Task Send(Guid stream, FrameKind kind, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(HeaderSize + payload.Length);
        try
        {
            stream.TryWriteBytes(buffer);
            buffer[16] = (byte)kind;
            payload.Span.CopyTo(buffer.AsSpan(HeaderSize));
            await _send.WaitAsync(ct);
            try
            {
                await socket.SendAsync(buffer.AsMemory(0, HeaderSize + payload.Length), WebSocketMessageType.Binary, true, ct);
            }
            finally
            {
                _send.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Sends Abort and forgets the stream, without failing: the tunnel may be gone already.</summary>
    public async Task Abort(Guid stream)
    {
        Unregister(stream);
        try
        {
            if (IsOpen) await Send(stream, FrameKind.Abort, CancellationToken.None);
        }
        catch (Exception)
        {
            // The tunnel closed in between: nothing left to tell.
        }
    }

    /// <summary>Drops the tunnel at once: <see cref="Run"/> ends, and with it every stream.</summary>
    public void Close() => socket.Abort();

    /// <summary>Reads frames until the socket closes; then every open stream ends.</summary>
    public async Task Run(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > MaxFrame + HeaderSize) throw new InvalidDataException("Frame too large.");
                }
                while (!result.EndOfMessage);
                if (message.Length < HeaderSize) continue;

                var bytes = message.GetBuffer();
                var frame = new Frame(new Guid(bytes.AsSpan(0, 16)), (FrameKind)bytes[16], bytes.AsSpan(HeaderSize, (int)message.Length - HeaderSize).ToArray());
                if (frame.Kind == FrameKind.Open && OnOpen is not null)
                {
                    OnOpen(frame, Register(frame.Stream));
                }
                else if (_streams.TryGetValue(frame.Stream, out var channel))
                {
                    channel.Writer.TryWrite(frame);
                    if (frame.Kind == FrameKind.Abort) Unregister(frame.Stream);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            // The tunnel is gone; the streams end below.
        }
        finally
        {
            foreach (var id in _streams.Keys)
                if (_streams.TryRemove(id, out var channel))
                    channel.Writer.TryComplete(new IOException("The tunnel to the worker closed."));
        }
    }

    /// <summary>The next frame of a stream; null when the stream or the tunnel ended.</summary>
    public static async Task<Frame?> Next(ChannelReader<Frame> reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadAsync(ct);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>A WebSocket message as a WsMessage payload: one byte text (0) or binary (1), then the data.</summary>
    public static byte[] WsPayload(WebSocketMessageType type, ReadOnlySpan<byte> data)
    {
        var payload = new byte[data.Length + 1];
        payload[0] = type == WebSocketMessageType.Text ? (byte)0 : (byte)1;
        data.CopyTo(payload.AsSpan(1));
        return payload;
    }

    public static (WebSocketMessageType Type, ReadOnlyMemory<byte> Data) WsData(ReadOnlyMemory<byte> payload) =>
        (payload.Span[0] == 0 ? WebSocketMessageType.Text : WebSocketMessageType.Binary, payload[1..]);

    /// <summary>Reads one whole WebSocket message, or null on close.</summary>
    public static async Task<(WebSocketMessageType Type, byte[] Data)?> ReceiveMessage(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxFrame) throw new InvalidDataException("WebSocket message too large.");
        }
        while (!result.EndOfMessage);
        return (result.MessageType, message.ToArray());
    }

    /// <summary>Headers that belong to one connection and are not passed on.</summary>
    public static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "Proxy-Connection",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",
        "Sec-WebSocket-Key", "Sec-WebSocket-Version", "Sec-WebSocket-Extensions", "Sec-WebSocket-Accept", "Sec-WebSocket-Protocol",
    };
}
