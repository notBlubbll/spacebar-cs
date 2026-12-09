// SPDX-License-Identifier: AGPL-3.0-or-later
// Native in-repo broker transport (Spacebar.Broker). Binary WebSocket frames, big-endian:
//   0x01 SUBSCRIBE  u16 count, repeated [u16 len, UTF8 topic]; "-"/"*" means all
//   0x02 SUBSCRIBED same shape (effective topics)
//   0x03 PUBLISH    u16 topic len, topic, u32 ttlMs, u32 payload len, payload
//   0x04 EVENT      u16 topic len, topic, u32 payload len, payload
//   0x05 PING       0x06 PONG       0x07 ERROR u16 len, UTF8
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;

namespace Spacebar.Server;

internal static class NativeBrokerFrames
{
    internal const byte OpSubscribe = 0x01, OpSubscribed = 0x02, OpPublish = 0x03, OpEvent = 0x04, OpPing = 0x05, OpPong = 0x06, OpError = 0x07;
    internal const int MaxFrameBytes = 10 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] SubscribeFrame(IReadOnlyCollection<string> topics)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(OpSubscribe);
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

    internal static byte[] PingFrame() => [OpPing];
    internal static byte[] PongFrame() => [OpPong];

    internal static bool TryReadEvent(ReadOnlyMemory<byte> body, out string topic, out ReadOnlyMemory<byte> payload)
    {
        topic = string.Empty; payload = default;
        var span = body.Span;
        if (span.Length < 2) return false;
        int topicLength = BinaryPrimitives.ReadUInt16BigEndian(span);
        int offset = 2;
        if (topicLength == 0 || span.Length - offset < topicLength + 4) return false;
        try { topic = Utf8.GetString(span.Slice(offset, topicLength)); }
        catch (DecoderFallbackException) { return false; }
        offset += topicLength;
        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(span[offset..]); offset += 4;
        if (payloadLength > MaxFrameBytes || span.Length - offset != payloadLength) return false;
        payload = body.Slice(offset, (int)payloadLength);
        return true;
    }

    internal static bool TryReadError(ReadOnlyMemory<byte> body, out string message)
    {
        message = string.Empty;
        var span = body.Span;
        if (span.Length < 2) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(span);
        if (span.Length - 2 != length) return false;
        try { message = Utf8.GetString(span[2..]); }
        catch (DecoderFallbackException) { return false; }
        return true;
    }
}

// One broker WebSocket connection: direct (locked) writes and a receive loop that dispatches
// EVENT payloads to the gateway replication router.
internal sealed class NativeBrokerClient : IAsyncDisposable
{
    private readonly Uri broker;
    private readonly string? token;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task> receive;
    private readonly ILogger? log;
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private ClientWebSocket? socket;
    private Task? reading;
    private TaskCompletionSource? subscribed;

    internal NativeBrokerClient(Uri broker, string? token, Func<ReadOnlyMemory<byte>, CancellationToken, Task> receive, ILogger? log)
    {
        this.broker = broker; this.token = token; this.receive = receive; this.log = log;
    }

    internal Task Lost => lost.Task;

    internal async Task Open(CancellationToken ct)
    {
        socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        if (!string.IsNullOrEmpty(token)) socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(broker, timeout.Token);
        reading = ReceiveLoop(lifetime.Token);
    }

    internal async Task Subscribe(IReadOnlyCollection<string> topics, CancellationToken ct, bool wait = true)
    {
        Task acknowledged = Task.CompletedTask;
        if (wait)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            subscribed = completion;
            acknowledged = completion.Task;
        }
        await Send(NativeBrokerFrames.SubscribeFrame(topics), ct);
        if (!wait) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await acknowledged.WaitAsync(timeout.Token);
    }

    internal Task Publish(string topic, uint ttlMs, byte[] payload, CancellationToken ct) =>
        Send(NativeBrokerFrames.PublishFrame(topic, ttlMs, payload), ct);

    private async Task Send(byte[] frame, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket!.SendAsync(frame, WebSocketMessageType.Binary, true, timeout.Token);
        }
        finally { sendLock.Release(); }
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (socket!.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Binary) return;
                    if (message.Length + result.Count > NativeBrokerFrames.MaxFrameBytes) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                await Handle(message.GetBuffer().AsMemory(0, (int)message.Length), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
        finally { lost.TrySetResult(); }
    }

    private async Task Handle(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (frame.Length == 0) return;
        switch (frame.Span[0])
        {
            case NativeBrokerFrames.OpSubscribed:
                subscribed?.TrySetResult();
                subscribed = null;
                return;
            case NativeBrokerFrames.OpEvent:
                if (!NativeBrokerFrames.TryReadEvent(frame[1..], out _, out var payload)) return;
                try { await receive(payload, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception e)
                {
                    log?.LogWarning("Native broker event delivery failed ({Type}).", e.GetType().Name);
                    lost.TrySetResult();
                }
                return;
            case NativeBrokerFrames.OpPing:
                try { await Send(NativeBrokerFrames.PongFrame(), ct); }
                catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
                return;
            case NativeBrokerFrames.OpError:
                if (NativeBrokerFrames.TryReadError(frame[1..], out string text))
                    log?.LogDebug("Native broker reported: {Error}", text);
                return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (socket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
            catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
        socket?.Dispose();
        if (reading != null)
            try { await reading; }
            catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
        sendLock.Dispose();
        lifetime.Dispose();
    }
}

// Default native mode: every host subscribes to all ("-") and publishes to all. The broker is a
// non-durable fan-out, exactly like the upstream AMQP fanout exchange; the gateway database
// remains the source of truth and a broker gap triggers client resync.
internal sealed class NativeBrokerEventLink : IGatewayEventLink
{
    private static readonly string[] All = ["-"];
    private readonly NativeBrokerClient client;

    internal NativeBrokerEventLink(Uri broker, string? token, Func<ReadOnlyMemory<byte>, CancellationToken, Task> receive, ILogger? log = null) =>
        client = new NativeBrokerClient(broker, token, receive, log);

    public Task Lost => client.Lost;

    public async Task Open(CancellationToken ct)
    {
        await client.Open(ct);
        await client.Subscribe(All, ct);
    }

    public Task Publish(byte[] bytes, CancellationToken ct) => client.Publish("-", 0, bytes, ct);

    public ValueTask DisposeAsync() => client.DisposeAsync();
}
