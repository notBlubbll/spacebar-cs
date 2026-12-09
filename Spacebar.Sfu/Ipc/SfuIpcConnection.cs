// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Threading.Channels;

namespace Spacebar.Server;

/// <summary>
/// One length-prefixed JSON IPC connection: 4-byte big-endian length, UTF-8 body, 10 MiB cap,
/// request-id correlation, serialized writes. Malformed JSON is logged and skipped; an
/// oversized frame closes the connection, exactly like the Go listener.
///
/// Reads and writes are decoupled: the read loop only enqueues outbound frames, and one
/// writer task drains them in order. A client that writes the next request before reading
/// the previous response can therefore never wedge the read loop on a blocked pipe write.
/// </summary>
public sealed class SfuIpcConnection : IDisposable
{
    private readonly Stream stream;
    private readonly SfuOptions options;
    private readonly SfuEngine engine;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Channel<SfuIpcEnvelope> outbound = Channel.CreateBounded<SfuIpcEnvelope>(
        new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

    public SfuIpcConnection(Stream stream, SfuOptions options, SfuEngine engine)
    {
        this.stream = stream;
        this.options = options;
        this.engine = engine;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var writer = WriteLoopAsync(ct);
        var header = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(header, ct)) break;
                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length > options.MaxFrameBytes)
                {
                    options.WriteLog($"SFU IPC frame of {length} bytes exceeds the {options.MaxFrameBytes}-byte cap; closing.");
                    break;
                }

                var body = ArrayPool<byte>.Shared.Rent((int)Math.Max(length, 1));
                try
                {
                    if (!await ReadExactAsync(body.AsMemory(0, (int)length), ct)) break;
                    SfuIpcEnvelope? message;
                    try
                    {
                        message = JsonSerializer.Deserialize(body.AsSpan(0, (int)length), SfuIpcJsonContext.Default.SfuIpcEnvelope);
                    }
                    catch (JsonException e)
                    {
                        options.WriteLog("Discarding malformed SFU IPC frame: " + e.Message);
                        continue;
                    }
                    if (message is null) continue;

                    // The C# client also sends a bare envelope type "ping"; answer it as "pong".
                    if (message.Type == "ping")
                    {
                        Enqueue(new SfuIpcEnvelope
                        {
                            Id = message.Id,
                            Type = "pong",
                            Payload = new SfuIpcPayload { Type = "pong", ClientId = message.Payload.ClientId },
                        });
                        continue;
                    }

                    var result = await engine.HandleAsync(message, ct);
                    if (!result.Silent) EnqueueResponse(message, result);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(body);
                }
            }
        }
        finally
        {
            outbound.Writer.TryComplete();
            try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* the writer is best effort once the connection is closing */ }
        }
    }

    public Task SendResponseAsync(SfuIpcEnvelope request, SfuIpcResult result, CancellationToken ct)
    {
        EnqueueResponse(request, result);
        return Task.CompletedTask;
    }

    public Task SendUnsolicitedAsync(SfuIpcPayload payload, CancellationToken ct)
    {
        Enqueue(new SfuIpcEnvelope { Id = "", Type = "response", Payload = payload });
        return Task.CompletedTask;
    }

    private void EnqueueResponse(SfuIpcEnvelope request, SfuIpcResult result) =>
        Enqueue(new SfuIpcEnvelope
        {
            Id = request.Id,
            Type = "response",
            Payload = result.Payload ?? new SfuIpcPayload { Type = request.Payload.Type, ClientId = request.Payload.ClientId },
            Error = result.Error,
        });

    private void Enqueue(SfuIpcEnvelope message)
    {
        if (!outbound.Writer.TryWrite(message))
            options.WriteLog($"SFU IPC outbound queue is full; dropping {message.Payload?.Type} response for id {message.Id}.");
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in outbound.Reader.ReadAllAsync(ct))
            {
                try
                {
                    await WriteDirectAsync(message, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e)
                {
                    options.WriteLog("SFU IPC write failed: " + e.Message);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task WriteDirectAsync(SfuIpcEnvelope message, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, SfuIpcJsonContext.Default.SfuIpcEnvelope);
        if (body.Length > options.MaxFrameBytes)
            throw new InvalidOperationException("Outbound SFU IPC frame exceeds the configured cap.");
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)body.Length);

        await writeGate.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task<bool> ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        writeGate.Dispose();
    }
}
