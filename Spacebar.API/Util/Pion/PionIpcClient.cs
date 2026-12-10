// SPDX-License-Identifier: AGPL-3.0-or-later
// Native IPC port of @spacebarchat/pion-webrtc (f5ec90bd9a16e324fb910605e0864f639d9f82ad)
// pion-signaling/src/IpcClient.ts, matched against the peer Go wire format in
// pion-sfu/ipc.go (4-byte big-endian length prefix, JSON {id,type,payload,error}).
// This process only ever connects to an operator-configured local endpoint; it
// never spawns, dials, or forwards a client-supplied path, host, or command.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spacebar.Server.Pion;

public enum PionLogLevel { Information, Warning, Error }

/// <summary>
/// A minimal, dependency-free logging seam so the core adapter (this file and
/// PionSignalingAdapter.cs) needs no package beyond the BCL — only the host-hosted pieces
/// (PionRegistration.cs, PionSfuProcess.cs) take a real <c>Microsoft.Extensions.Logging.ILogger</c>
/// and bridge it in. See Pion/tests/Spacebar.Pion.Verify, which compiles and exercises the
/// core two files standalone against this same seam.
/// </summary>
public delegate void PionLogger(PionLogLevel level, string message, Exception? exception = null);

public static class PionLog
{
    public static readonly PionLogger None = (_, _, _) => { };
}

/// <summary>Where the operator's Pion Go SFU process listens for this native adapter.</summary>
public enum PionIpcTransport { UnixSocket, WindowsNamedPipe }

/// <summary>
/// Operator-only configuration: a single local endpoint for the already-running (or
/// optionally host-launched, see <see cref="PionSfuProcess"/>) SFU process. Never derived
/// from a request.
/// </summary>
public sealed record PionIpcEndpoint(PionIpcTransport Transport, string Path)
{
    /// <summary>
    /// The upstream Node adapter hardcodes a Unix socket at <c>/tmp/sfu-ipc.sock</c> on
    /// non-Windows and a named pipe at <c>\\.\pipe\sfu-ipc</c> on Windows (the latter is not
    /// implemented by the pinned Go listener: <c>pion-sfu/ipc.go:getListener</c> returns an
    /// error for <c>GOOS=="windows"</c>). This mirrors only the non-Windows default; Windows
    /// callers must supply a real, tested endpoint and must not assume the upstream binary runs there.
    /// </summary>
    public static PionIpcEndpoint Default => OperatingSystem.IsWindows()
        ? new(PionIpcTransport.WindowsNamedPipe, "sfu-ipc")
        : new(PionIpcTransport.UnixSocket, "/tmp/sfu-ipc.sock");
}

public enum PionIpcState { Disconnected, Connecting, Connected }

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PionIpcEnvelope))]
internal sealed partial class PionIpcJson : JsonSerializerContext;

/// <summary>Wire-identical to Go's <c>IpcMessage</c> and the TS <c>IpcMessage</c>/<c>IPCPayload</c>.</summary>
public sealed class PionIpcEnvelope
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("type")] public required string Type { get; init; } // request | response | ping | pong
    [JsonPropertyName("payload")] public required PionIpcPayload Payload { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

public sealed class PionIpcPayload
{
    [JsonPropertyName("type")] public required string Type { get; init; } // join|leave|offer|publish|stop-publish|subscribe|unsubscribe|native|moderate|keyframe
    [JsonPropertyName("clientId")] public required string ClientId { get; init; }
    [JsonPropertyName("sdp")] public string? Sdp { get; init; }
    [JsonPropertyName("trackType")] public string? TrackType { get; init; } // "audio" | "video"
    [JsonPropertyName("publisherId")] public string? PublisherId { get; init; }
    [JsonPropertyName("ssrc")] public uint? Ssrc { get; init; }
    // publish(video): the publisher's media and retransmission ssrcs (ipc.go SignalMessage.SSRC/RtxSSRC).
    [JsonPropertyName("rtxSsrc")] public uint? RtxSsrc { get; init; }
    // moderate (ipc.go:40-42): server mute / stage suppression / server deafen.
    [JsonPropertyName("blockAudio")] public bool? BlockAudio { get; init; }
    [JsonPropertyName("blockVideo")] public bool? BlockVideo { get; init; }
    [JsonPropertyName("deaf")] public bool? Deaf { get; init; }
    // native (ipc.go:43-50): UDP voice transport, encryption mode, base64 key and payload types.
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("key")] public string? Key { get; init; }
    [JsonPropertyName("audioPayloadType")] public int? AudioPayloadType { get; init; }
    [JsonPropertyName("videoPayloadType")] public int? VideoPayloadType { get; init; }
    [JsonPropertyName("rtxPayloadType")] public int? RtxPayloadType { get; init; }
    // DAVE/E2EE: the RTP payload is opaque end-to-end encrypted media. Optional and
    // null-suppressed, so frames for clear-media sessions stay byte-identical.
    [JsonPropertyName("encrypted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Encrypted { get; init; }
    // offer answer: the video codec the SFU selected. Not sent by the current media worker;
    // accept both the camelCase wire name and the snake_case spelling used in design notes.
    // Null-suppressed so outgoing Pion frames stay byte-identical to before.
    [JsonPropertyName("videoCodec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VideoCodec { get; init; }
    [JsonPropertyName("video_codec"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VideoCodecSnake { get; init; }
}

/// <summary>Thrown for a Go-side handler error (matches the TS <c>reject(new Error(message.error))</c> path).</summary>
public sealed class PionIpcRemoteException(string message) : Exception(message);

/// <summary>Thrown when a request is attempted while the transport is not connected.</summary>
public sealed class PionIpcDisconnectedException() : IOException("Pion SFU IPC endpoint is not connected.");

/// <summary>
/// Length-prefixed JSON client/reconnector for the operator's Pion Go SFU IPC endpoint.
/// One frame is exactly a 4-byte big-endian length followed by that many UTF-8 JSON bytes,
/// matching <c>pion-sfu/ipc.go:handleConnection</c> exactly (including its 10 MiB message
/// ceiling; this client additionally refuses to originate or accept an oversized frame).
/// </summary>
public sealed class PionIpcClient : IAsyncDisposable
{
    public const int MaxFrameBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    private readonly PionIpcEndpoint endpoint;
    private readonly PionLogger log;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PionIpcPayload>> pending = new();
    private readonly Task pump;
    private volatile Stream? stream;
    private volatile Socket? socket;

    public event Action<string>? ClientConnected; // payload.type == "connected"
    public event Action<PionIpcState>? StateChanged;
    public PionIpcState State { get; private set; } = PionIpcState.Disconnected;

    public PionIpcClient(PionIpcEndpoint endpoint, PionLogger? log = null)
    {
        this.endpoint = endpoint;
        this.log = log ?? PionLog.None;
        pump = Task.Run(() => RunAsync(lifetime.Token));
    }

    /// <summary>Awaits the next successful connection, or throws if shutdown first. Used by
    /// callers (e.g. join) that need a connected transport rather than a bounded wait.</summary>
    public async Task WaitConnectedAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        while (State != PionIpcState.Connected)
        {
            linked.Token.ThrowIfCancellationRequested();
            await Task.Delay(50, linked.Token);
        }
    }

    public async Task<PionIpcPayload> RequestAsync(PionIpcPayload payload, TimeSpan timeout, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<PionIpcPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, tcs)) throw new InvalidOperationException("Duplicate IPC request id.");
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token, timeoutSource.Token);
        await using var registration = linked.Token.Register(() => pending.TryRemove(id, out _));
        try
        {
            await SendFrameAsync(new PionIpcEnvelope { Id = id, Type = "request", Payload = payload }, linked.Token);
            return await tcs.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException($"Pion SFU IPC request '{payload.Type}' timed out after {timeout}.");
        }
        finally { pending.TryRemove(id, out _); }
    }

    public Task SendAsync(PionIpcPayload payload, CancellationToken ct) =>
        SendFrameAsync(new PionIpcEnvelope { Id = Guid.NewGuid().ToString("N"), Type = "request", Payload = payload }, ct);

    private async Task SendFrameAsync(PionIpcEnvelope message, CancellationToken ct)
    {
        var active = stream ?? throw new PionIpcDisconnectedException();
        var body = JsonSerializer.SerializeToUtf8Bytes(message, PionIpcJson.Default.PionIpcEnvelope);
        if (body.Length > MaxFrameBytes) throw new InvalidOperationException("Outbound Pion IPC frame too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);
        await writeGate.WaitAsync(ct);
        try
        {
            await active.WriteAsync(header, ct);
            await active.WriteAsync(body, ct);
            await active.FlushAsync(ct);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
        {
            throw new PionIpcDisconnectedException();
        }
        finally { writeGate.Release(); }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(PionIpcState.Connecting);
            try
            {
                await using var connection = await ConnectAsync(ct);
                stream = connection;
                attempt = 0;
                SetState(PionIpcState.Connected);
                await ReceiveLoopAsync(connection, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { log(PionLogLevel.Warning, $"Pion SFU IPC connection to {endpoint.Path} failed", e); }
            finally
            {
                stream = null;
                socket?.Dispose();
                socket = null;
                SetState(PionIpcState.Disconnected);
                FailAllPending(new PionIpcDisconnectedException());
            }
            if (ct.IsCancellationRequested) break;
            var delay = Backoff[Math.Min(attempt++, Backoff.Length - 1)];
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        if (endpoint.Transport == PionIpcTransport.UnixSocket)
        {
            var created = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await created.ConnectAsync(new UnixDomainSocketEndPoint(endpoint.Path), ct);
                socket = created;
                return new NetworkStream(created, ownsSocket: true);
            }
            catch { created.Dispose(); throw; }
        }
        // Windows named pipe: supported by this client for forward compatibility, but the
        // pinned upstream Go listener does not implement one (see PionIpcEndpoint.Default doc).
        var pipe = new NamedPipeClientStream(".", endpoint.Path, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(5000, ct); }
        catch { await pipe.DisposeAsync(); throw; }
        return pipe;
    }

    private async Task ReceiveLoopAsync(Stream connection, CancellationToken ct)
    {
        var header = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            await ReadExactAsync(connection, header, ct);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > MaxFrameBytes) throw new InvalidDataException("Pion SFU IPC frame exceeds the bounded size.");
            var body = new byte[length];
            await ReadExactAsync(connection, body, ct);
            PionIpcEnvelope? message;
            try { message = JsonSerializer.Deserialize(body, PionIpcJson.Default.PionIpcEnvelope); }
            catch (JsonException e) { log(PionLogLevel.Warning, "Discarding malformed Pion SFU IPC frame", e); continue; }
            if (message is null) continue;
            await DispatchAsync(message, ct);
        }
    }

    private static async Task ReadExactAsync(Stream connection, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await connection.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0) throw new EndOfStreamException("Pion SFU IPC endpoint closed the connection.");
            offset += read;
        }
    }

    private async Task DispatchAsync(PionIpcEnvelope message, CancellationToken ct)
    {
        if (message.Type == "response" && pending.TryRemove(message.Id, out var waiting))
        {
            if (message.Error is { Length: > 0 }) waiting.TrySetException(new PionIpcRemoteException(message.Error));
            else waiting.TrySetResult(message.Payload);
            return;
        }
        if (message.Type == "ping")
        {
            try { await SendFrameAsync(new() { Id = message.Id, Type = "pong", Payload = new() { Type = "pong", ClientId = message.Payload.ClientId } }, ct); }
            catch (PionIpcDisconnectedException) { }
            return;
        }
        if (message.Payload.Type == "connected") ClientConnected?.Invoke(message.Payload.ClientId);
    }

    private void FailAllPending(Exception error)
    {
        foreach (var key in pending.Keys.ToArray())
            if (pending.TryRemove(key, out var waiting)) waiting.TrySetException(error);
    }

    private void SetState(PionIpcState value) { State = value; StateChanged?.Invoke(value); }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await pump; } catch { /* observed via logging in RunAsync */ }
        FailAllPending(new ObjectDisposedException(nameof(PionIpcClient)));
        if (stream is not null) await stream.DisposeAsync();
        socket?.Dispose();
        lifetime.Dispose();
        writeGate.Dispose();
    }
}
