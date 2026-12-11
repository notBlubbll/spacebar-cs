using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Spacebar.Server;

// RFC 6455 WebSocket over a raw HTTP/1.1 upgraded stream (IHttpUpgradeFeature).
// ASP.NET Core's built-in WebSocket answers ping frames internally and never
// surfaces them, so a client whose gateway heartbeat is a WS ping (Phoenix /
// libdiscord, Gravecord) looks idle to GatewayConnection and used to be closed
// 4009 "Session timed out" 45s after connect (route-probe log, 2026-12-11).
// This transport handles control frames itself and stamps every inbound frame
// (data, ping, pong, close) so the gateway idle timer can count wire activity.
// No extensions are negotiated, matching the previous AcceptWebSocketAsync()
// handshake, which offered none either. HTTP/2 keeps the built-in transport.
internal sealed class RawWebSocket : WebSocket
{
    private const int MaxFramePayload = 16 * 1024 * 1024;
    private const string Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private readonly Stream stream;
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly long startTimestamp = Stopwatch.GetTimestamp();
    private long lastFrameTimestamp;
    private WebSocketState state = WebSocketState.Open;
    private WebSocketCloseStatus? closeStatus;
    private string? closeStatusDescription;
    private bool closeSent;
    private WebSocketMessageType currentType = WebSocketMessageType.Binary;
    private byte[]? pendingPayload;
    private int pendingOffset;
    private bool pendingFin;

    internal RawWebSocket(Stream stream)
    {
        this.stream = stream;
        lastFrameTimestamp = startTimestamp;
    }

    // Elapsed since this socket was created at the most recent inbound frame.
    internal TimeSpan LastFrameElapsed => ElapsedBetween(startTimestamp, Interlocked.Read(ref lastFrameTimestamp));

    private static TimeSpan ElapsedBetween(long from, long to) =>
        TimeSpan.FromTicks((to - from) * TimeSpan.TicksPerSecond / Stopwatch.Frequency);

    internal static string AcceptKey(string key) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + Guid)));

    public override WebSocketCloseStatus? CloseStatus => closeStatus;
    public override string? CloseStatusDescription => closeStatusDescription;
    public override WebSocketState State => state;
    public override string? SubProtocol => null;

    public override void Abort()
    {
        state = WebSocketState.Closed;
        try { stream.Dispose(); } catch { }
    }

    public override void Dispose()
    {
        state = WebSocketState.Closed;
        try { stream.Dispose(); } catch { }
        sendGate.Dispose();
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
        SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await ReceiveAsync(buffer.AsMemory(), cancellationToken);
        return new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        int opcode = messageType switch
        {
            WebSocketMessageType.Text => 1,
            WebSocketMessageType.Binary => 2,
            WebSocketMessageType.Close => 8,
            _ => 2,
        };
        await SendFrameAsync(opcode, endOfMessage, buffer, cancellationToken);
    }

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        if (closeSent) return;
        closeSent = true;
        var reason = Encoding.UTF8.GetBytes(statusDescription ?? "");
        if (reason.Length > 123) reason = reason[..123];
        var payload = new byte[2 + reason.Length];
        payload[0] = (byte)((int)closeStatus >> 8);
        payload[1] = (byte)(int)closeStatus;
        reason.CopyTo(payload, 2);
        state = WebSocketState.CloseSent;
        await SendFrameAsync(8, true, payload, cancellationToken);
    }

    public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        await CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        state = WebSocketState.Closed;
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (pendingPayload != null) return DrainPending(buffer);
        var head = new byte[2];
        while (true)
        {
            try { await stream.ReadExactlyAsync(head.AsMemory(), cancellationToken); }
            catch (EndOfStreamException) { state = WebSocketState.Closed; return CloseResult(); }
            bool fin = (head[0] & 0x80) != 0;
            int rsv = head[0] & 0x70;
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            long length = head[1] & 0x7F;
            try
            {
                if (length == 126) { length = await ReadLengthAsync(2, cancellationToken); }
                else if (length == 127) { length = await ReadLengthAsync(8, cancellationToken); }
                if (rsv != 0 || !masked) return await FailAsync((WebSocketCloseStatus)1002, cancellationToken);
                if (length > MaxFramePayload) return await FailAsync((WebSocketCloseStatus)1009, cancellationToken);
                byte[]? mask = null;
                if (masked)
                {
                    mask = new byte[4];
                    await stream.ReadExactlyAsync(mask.AsMemory(), cancellationToken);
                }
                var payload = new byte[(int)length];
                if (payload.Length > 0) await stream.ReadExactlyAsync(payload.AsMemory(), cancellationToken);
                if (mask != null)
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];
                Interlocked.Exchange(ref lastFrameTimestamp, Stopwatch.GetTimestamp());
                switch (opcode)
                {
                    case 9:
                        await SendFrameAsync(10, true, payload, cancellationToken);
                        continue;
                    case 10:
                        continue;
                    case 8:
                        if (payload.Length >= 2)
                        {
                            closeStatus = (WebSocketCloseStatus)((payload[0] << 8) | payload[1]);
                            closeStatusDescription = payload.Length > 2 ? Encoding.UTF8.GetString(payload, 2, payload.Length - 2) : "";
                        }
                        else closeStatus = (WebSocketCloseStatus)1005;
                        state = WebSocketState.CloseReceived;
                        return CloseResult();
                    case 1:
                    case 2:
                    case 0:
                        var type = opcode == 0 ? currentType : opcode == 1 ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                        if (opcode != 0) currentType = type;
                        if (payload.Length <= buffer.Length)
                        {
                            payload.AsSpan().CopyTo(buffer.Span);
                            return new ValueWebSocketReceiveResult(payload.Length, type, fin);
                        }
                        payload.AsSpan(0, buffer.Length).CopyTo(buffer.Span);
                        pendingPayload = payload;
                        pendingOffset = buffer.Length;
                        pendingFin = fin;
                        return new ValueWebSocketReceiveResult(buffer.Length, type, false);
                    default:
                        return await FailAsync((WebSocketCloseStatus)1002, cancellationToken);
                }
            }
            catch (EndOfStreamException) { state = WebSocketState.Closed; return CloseResult(); }
        }
    }

    private ValueWebSocketReceiveResult DrainPending(Memory<byte> buffer)
    {
        var payload = pendingPayload!;
        int remaining = payload.Length - pendingOffset;
        if (remaining <= buffer.Length)
        {
            payload.AsSpan(pendingOffset, remaining).CopyTo(buffer.Span);
            bool fin = pendingFin;
            pendingPayload = null;
            pendingOffset = 0;
            return new ValueWebSocketReceiveResult(remaining, currentType, fin);
        }
        payload.AsSpan(pendingOffset, buffer.Length).CopyTo(buffer.Span);
        pendingOffset += buffer.Length;
        return new ValueWebSocketReceiveResult(buffer.Length, currentType, false);
    }

    private async Task<long> ReadLengthAsync(int bytes, CancellationToken ct)
    {
        var buf = new byte[bytes];
        await stream.ReadExactlyAsync(buf.AsMemory(), ct);
        long value = 0;
        foreach (byte b in buf) value = (value << 8) | b;
        return value;
    }

    private static ValueWebSocketReceiveResult CloseResult() => new(0, WebSocketMessageType.Close, true);

    private async Task<ValueWebSocketReceiveResult> FailAsync(WebSocketCloseStatus code, CancellationToken ct)
    {
        try { await CloseOutputAsync(code, null, CancellationToken.None); } catch { }
        state = WebSocketState.CloseReceived;
        return CloseResult();
    }

    private async Task SendFrameAsync(int opcode, bool fin, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await sendGate.WaitAsync(ct);
        try
        {
            byte[] header = new byte[10];
            header[0] = (byte)((fin ? 0x80 : 0) | opcode);
            int headerLength;
            if (payload.Length < 126) { header[1] = (byte)payload.Length; headerLength = 2; }
            else if (payload.Length <= ushort.MaxValue)
            {
                header[1] = 126;
                header[2] = (byte)(payload.Length >> 8);
                header[3] = (byte)payload.Length;
                headerLength = 4;
            }
            else
            {
                header[1] = 127;
                ulong length = (ulong)payload.Length;
                for (int i = 0; i < 8; i++) header[2 + i] = (byte)(length >> (56 - 8 * i));
                headerLength = 10;
            }
            await stream.WriteAsync(header.AsMemory(0, headerLength), ct);
            if (payload.Length > 0) await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }
        finally { sendGate.Release(); }
    }
}