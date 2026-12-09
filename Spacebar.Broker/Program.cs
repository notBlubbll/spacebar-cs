// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar.Broker: in-repo, non-durable event fan-out for Spacebar gateway hosts.
// Replaces the external RabbitMQ service. The binary WebSocket protocol is documented in README.md.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Spacebar.Server;

internal static class BrokerProgram
{
    private const string DefaultUrl = "http://127.0.0.1:8787";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Loopback by default. --urls (or ASPNETCORE_URLS) overrides it, for example to expose the
        // broker to other hosts in a multi-host deployment.
        if (!args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
            builder.WebHost.UseUrls(DefaultUrl);

        builder.Services.AddSingleton<BrokerHub>();
        var app = builder.Build();
        app.UseWebSockets();
        var hub = app.Services.GetRequiredService<BrokerHub>();
        string? token = app.Configuration["Spacebar:Broker:Token"] ?? Environment.GetEnvironmentVariable("SPACEBAR_BROKER_TOKEN");
        if (string.IsNullOrEmpty(token)) token = null;

        // /healthz is the container/probe surface and carries no secrets.
        app.MapGet("/healthz", () => Results.Json(hub.Stats()));
        // /stats has the same body but is only for the loopback operator or a bearer-token caller.
        app.MapGet("/stats", (HttpContext context) =>
            BrokerSecurity.StatsAllowed(context, token) ? Results.Json(hub.Stats()) : Results.Unauthorized());

        app.Map("/events", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!BrokerSecurity.EventsAllowed(context, token))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await hub.Serve(socket, context.RequestAborted);
        });

        await app.RunAsync();
    }
}

// Authorization is either the configured bearer token or, when no token is configured, a
// loopback peer. /stats additionally always accepts loopback. Tokens are compared in constant
// time and never logged.
internal static class BrokerSecurity
{
    internal static bool EventsAllowed(HttpContext context, string? token) =>
        token != null ? HasToken(context, token) : IsLoopback(context);

    internal static bool StatsAllowed(HttpContext context, string? token) =>
        IsLoopback(context) || token != null && HasToken(context, token);

    private static bool IsLoopback(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);

    private static bool HasToken(HttpContext context, string token)
    {
        const string prefix = "Bearer ";
        string header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(header[prefix.Length..]), Encoding.UTF8.GetBytes(token));
    }
}

// Registry of connected clients plus the process-wide counters reported by /healthz and /stats.
internal sealed class BrokerHub
{
    private readonly ConcurrentDictionary<Guid, BrokerClient> clients = new();
    private long published;
    private long dropped;

    internal object Stats()
    {
        var topics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var client in clients.Values)
            foreach (var topic in client.EffectiveTopics()) topics.Add(topic);
        return new
        {
            status = "ok",
            clients = clients.Count,
            topics = topics.Count,
            published = Interlocked.Read(ref published),
            dropped = Interlocked.Read(ref dropped)
        };
    }

    // One receive loop and one send loop per client. The socket itself is owned by the request.
    internal async Task Serve(WebSocket socket, CancellationToken ct)
    {
        var client = new BrokerClient(Guid.NewGuid(), socket, count => Interlocked.Add(ref dropped, count));
        clients[client.Id] = client;
        try
        {
            Task sending = client.SendLoop(ct);
            try { await client.ReceiveLoop(this, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
            client.Complete();
            try { await sending; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
        }
        finally
        {
            clients.TryRemove(client.Id, out _);
        }
    }

    internal void Publish(string topic, uint ttlMs, ReadOnlyMemory<byte> payload)
    {
        Interlocked.Increment(ref published);
        byte[] frame = BrokerFrames.Event(topic, payload);
        // No persistence: TTL only prunes a frame that is still waiting in a client's outbound
        // queue when it expires. A live consumer receives it immediately.
        long expires = ttlMs == 0 ? 0 : Environment.TickCount64 + ttlMs;
        foreach (var client in clients.Values)
            if (client.Matches(topic)) client.Enqueue(frame, expires);
    }

    internal void Handle(BrokerClient client, ReadOnlyMemory<byte> frame)
    {
        if (frame.Length == 0) { client.EnqueueError("empty frame"); return; }
        switch (frame.Span[0])
        {
            case BrokerFrames.OpSubscribe:
                if (!BrokerFrames.TryReadTopics(frame[1..].Span, out var topics, out string? subscribeError)) { client.EnqueueError(subscribeError!); return; }
                client.Subscribe(topics);
                client.Enqueue(BrokerFrames.Subscribed(client.EffectiveTopics()), 0);
                return;
            case BrokerFrames.OpPublish:
                if (!BrokerFrames.TryReadPublish(frame[1..], out string topic, out uint ttl, out var payload, out string? publishError)) { client.EnqueueError(publishError!); return; }
                Publish(topic, ttl, payload);
                return;
            case BrokerFrames.OpPing:
                client.Enqueue(BrokerFrames.PongFrame(), 0);
                return;
            default:
                client.EnqueueError("unsupported opcode");
                return;
        }
    }
}

internal sealed class BrokerClient(Guid id, WebSocket socket, Action<int> dropped)
{
    // Capacity 8192. The channel carries stamped frames: 8 expiry ticks followed by the wire
    // bytes, so the declared element type stays byte[] while a queued frame can expire.
    private readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8192)
    { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Lock gate = new();
    private HashSet<string> topics = new(StringComparer.Ordinal);
    private int slowNotice;

    internal Guid Id { get; } = id;

    internal void Subscribe(IReadOnlyList<string> values)
    {
        lock (gate) topics = new HashSet<string>(values, StringComparer.Ordinal);
    }

    internal string[] EffectiveTopics()
    {
        lock (gate) return topics.Contains("-") || topics.Contains("*") ? ["-"] : topics.Order(StringComparer.Ordinal).ToArray();
    }

    internal bool Matches(string topic)
    {
        lock (gate) return topics.Contains("-") || topics.Contains("*") || topics.Contains(topic);
    }

    // Drop-oldest on overflow, with one ERROR notice per client. Expired frames are counted as
    // dropped by the send loop.
    internal void Enqueue(byte[] frame, long expiresAt)
    {
        byte[] stamped = BrokerFrames.Stamp(frame, expiresAt);
        if (outbound.Writer.TryWrite(stamped)) return;
        if (outbound.Reader.TryRead(out _)) dropped(1);
        if (Interlocked.Exchange(ref slowNotice, 1) == 0)
        {
            byte[] notice = BrokerFrames.Stamp(BrokerFrames.Error("slow consumer: outbound queue overflow"), 0);
            while (!outbound.Writer.TryWrite(notice) && outbound.Reader.TryRead(out _)) dropped(1);
        }
        if (!outbound.Writer.TryWrite(stamped)) dropped(1);
    }

    internal void EnqueueError(string message) => Enqueue(BrokerFrames.Error(message), 0);

    internal void Complete() => outbound.Writer.TryComplete();

    internal async Task SendLoop(CancellationToken ct)
    {
        try
        {
            await foreach (byte[] item in outbound.Reader.ReadAllAsync(ct))
            {
                long expires = BrokerFrames.Expiry(item);
                if (expires != 0 && Environment.TickCount64 > expires) { dropped(1); continue; }
                await socket.SendAsync(item.AsMemory(8), WebSocketMessageType.Binary, true, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
    }

    internal async Task ReceiveLoop(BrokerHub hub, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    await Close(WebSocketCloseStatus.InvalidMessageType, "binary frames only");
                    return;
                }
                if (message.Length + result.Count > BrokerFrames.MaxFrameBytes)
                {
                    await Close(WebSocketCloseStatus.MessageTooBig, "frame too large");
                    return;
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            hub.Handle(this, message.GetBuffer().AsMemory(0, (int)message.Length));
        }
    }

    private async Task Close(WebSocketCloseStatus status, string reason)
    {
        try { await socket.CloseOutputAsync(status, reason, CancellationToken.None); }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
    }
}

// Wire format (big-endian):
//   0x01 SUBSCRIBE  u16 count, repeated [u16 len, UTF8 topic]
//   0x02 SUBSCRIBED same shape (effective topics)
//   0x03 PUBLISH    u16 topic len, topic, u32 ttlMs, u32 payload len, payload
//   0x04 EVENT      u16 topic len, topic, u32 payload len, payload
//   0x05 PING       0x06 PONG       0x07 ERROR u16 len, UTF8
internal static class BrokerFrames
{
    internal const byte OpSubscribe = 0x01, OpSubscribed = 0x02, OpPublish = 0x03, OpEvent = 0x04, OpPing = 0x05, OpPong = 0x06, OpError = 0x07;
    internal const int MaxFrameBytes = 10 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] SubscribeFrame(IReadOnlyList<string> topics) => Topics(OpSubscribe, topics);
    internal static byte[] Subscribed(IReadOnlyList<string> topics) => Topics(OpSubscribed, topics);

    internal static byte[] PublishFrame(string topic, uint ttlMs, ReadOnlySpan<byte> payload)
    {
        byte[] topicBytes = Utf8.GetBytes(topic);
        var frame = new byte[1 + 2 + topicBytes.Length + 4 + 4 + payload.Length];
        int offset = 0;
        frame[offset++] = OpPublish;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(offset), checked((ushort)topicBytes.Length)); offset += 2;
        topicBytes.CopyTo(frame, offset); offset += topicBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), ttlMs); offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), checked((uint)payload.Length)); offset += 4;
        payload.CopyTo(frame.AsSpan(offset));
        return frame;
    }

    internal static byte[] Event(string topic, ReadOnlyMemory<byte> payload)
    {
        byte[] topicBytes = Utf8.GetBytes(topic);
        var frame = new byte[1 + 2 + topicBytes.Length + 4 + payload.Length];
        int offset = 0;
        frame[offset++] = OpEvent;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(offset), checked((ushort)topicBytes.Length)); offset += 2;
        topicBytes.CopyTo(frame, offset); offset += topicBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), checked((uint)payload.Length)); offset += 4;
        payload.Span.CopyTo(frame.AsSpan(offset));
        return frame;
    }

    internal static byte[] PingFrame() => [OpPing];
    internal static byte[] PongFrame() => [OpPong];

    internal static byte[] Error(string message)
    {
        byte[] text = Utf8.GetBytes(message);
        var frame = new byte[1 + 2 + text.Length];
        frame[0] = OpError;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), checked((ushort)text.Length));
        text.CopyTo(frame, 3);
        return frame;
    }

    internal static byte[] Stamp(byte[] frame, long expiresAt)
    {
        var stamped = new byte[8 + frame.Length];
        BinaryPrimitives.WriteInt64BigEndian(stamped, expiresAt);
        frame.CopyTo(stamped, 8);
        return stamped;
    }

    internal static long Expiry(byte[] stamped) => BinaryPrimitives.ReadInt64BigEndian(stamped);

    private static byte[] Topics(byte opcode, IReadOnlyList<string> topics)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(opcode);
        Span<byte> number = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(number, checked((ushort)topics.Count));
        stream.Write(number);
        foreach (string topic in topics)
        {
            byte[] bytes = Utf8.GetBytes(topic);
            BinaryPrimitives.WriteUInt16BigEndian(number, checked((ushort)bytes.Length));
            stream.Write(number);
            stream.Write(bytes);
        }
        return stream.ToArray();
    }

    internal static bool TryReadTopics(ReadOnlySpan<byte> body, out List<string> topics, out string? error)
    {
        topics = [];
        if (body.Length < 2) { error = "truncated subscribe"; return false; }
        int count = BinaryPrimitives.ReadUInt16BigEndian(body);
        int offset = 2;
        for (int i = 0; i < count; i++)
        {
            if (body.Length - offset < 2) { error = "truncated topic length"; return false; }
            int length = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            offset += 2;
            if (length == 0 || body.Length - offset < length) { error = "truncated topic"; return false; }
            try { topics.Add(Utf8.GetString(body.Slice(offset, length))); }
            catch (DecoderFallbackException) { error = "invalid UTF-8 topic"; return false; }
            offset += length;
        }
        if (offset != body.Length) { error = "trailing bytes in subscribe"; return false; }
        error = null;
        return true;
    }

    internal static bool TryReadPublish(ReadOnlyMemory<byte> body, out string topic, out uint ttlMs, out ReadOnlyMemory<byte> payload, out string? error)
    {
        topic = string.Empty; ttlMs = 0; payload = default;
        var span = body.Span;
        if (span.Length < 2) { error = "truncated publish"; return false; }
        int topicLength = BinaryPrimitives.ReadUInt16BigEndian(span);
        int offset = 2;
        if (topicLength == 0 || span.Length - offset < topicLength + 8) { error = "truncated publish"; return false; }
        try { topic = Utf8.GetString(span.Slice(offset, topicLength)); }
        catch (DecoderFallbackException) { error = "invalid UTF-8 topic"; return false; }
        offset += topicLength;
        ttlMs = BinaryPrimitives.ReadUInt32BigEndian(span[offset..]); offset += 4;
        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(span[offset..]); offset += 4;
        if (payloadLength > MaxFrameBytes || span.Length - offset != payloadLength) { error = "invalid payload length"; return false; }
        payload = body.Slice(offset, (int)payloadLength);
        error = null;
        return true;
    }
}