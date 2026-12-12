// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire behavior: spacebar/server fb69198a, gateway/events/{Connection,Message} and gateway/util/Send.
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text.Json;
using ZstdSharp;

namespace Spacebar.Server;

internal sealed class GatewayCodec : IDisposable
{
    internal const int MaxInbound = 64 * 1024;
    private readonly bool etf;
    private readonly MemoryStream output = new();
    private readonly MemoryStream input = new();
    private readonly ZLibStream? deflate;
    private readonly ZLibStream? inflate;
    private readonly CompressionStream? zstd;
    private readonly Decompressor? unzstd;

    public GatewayCodec(IQueryCollection query)
    {
        string encoding = query["encoding"].ToString();
        if (encoding is not ("" or "json" or "etf")) throw new GatewayError(4002, "Unknown encoding");
        etf = encoding == "etf";
        // The pinned TS gateway reads 'version', not the common client query 'v'.
        if (query["version"].ToString() is not ("" or "8")) throw new GatewayError(4012, "Invalid API version");
        switch (query["compress"].ToString())
        {
            case "": break;
            case "zlib-stream":
                deflate = new(output, CompressionLevel.Fastest, leaveOpen: true);
                inflate = new(input, CompressionMode.Decompress, leaveOpen: true);
                break;
            case "zstd-stream":
                // One stream for the connection: a fresh frame per send leaves the client's streaming
                // decoder waiting for a header it has already consumed, so it never sees READY.
                zstd = new(output, 6, leaveOpen: true);
                unzstd = new();
                break;
            default: throw new GatewayError(4002, "Unknown compression");
        }
    }

    public async ValueTask SendAsync(WebSocket socket, object frame, CancellationToken ct)
    {
        var payload = etf ? GatewayEtf.Encode(JsonSerializer.SerializeToElement(frame)) : JsonSerializer.SerializeToUtf8Bytes(frame);
        ReadOnlyMemory<byte> message = payload;
        if (deflate is not null)
        {
            output.SetLength(0);
            deflate.Write(payload);
            deflate.Flush();
            message = output.GetBuffer().AsMemory(0, checked((int)output.Length));
        }
        else if (zstd is not null)
        {
            output.SetLength(0);
            zstd.Write(payload);
            zstd.Flush();
            message = output.GetBuffer().AsMemory(0, checked((int)output.Length));
        }

        var type = etf || deflate is not null || zstd is not null ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
        await socket.SendAsync(message, type, true, ct);
    }

    public JsonElement Decode(byte[] bytes, WebSocketMessageType type)
    {
        try
        {
            if (bytes.Length == 0) throw new InvalidDataException();
            // Uncompressed client payloads are valid when outbound compression was negotiated.
            if (type == WebSocketMessageType.Text || bytes[0] == '{') return JsonSerializer.Deserialize<JsonElement>(bytes);
            if (etf && bytes[0] == 131) return GatewayEtf.Decode(bytes);
            if (inflate is not null)
            {
                input.SetLength(0);
                input.Write(bytes);
                input.Position = 0;
                var buffer = new byte[MaxInbound + 1];
                var count = inflate.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (count > MaxInbound) throw new InvalidDataException();
                bytes = buffer[..count];
            }
            else if (unzstd is not null)
            {
                var buffer = new byte[MaxInbound];
                bytes = buffer[..unzstd.Unwrap(bytes, buffer.AsSpan())];
            }
            return etf ? GatewayEtf.Decode(bytes) : JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or ZstdException or ArgumentException or EndOfStreamException or FormatException)
        {
            throw new GatewayError(4002, "Invalid payload");
        }
    }

    public void Dispose()
    {
        deflate?.Dispose();
        inflate?.Dispose();
        zstd?.Dispose();
        unzstd?.Dispose();
        input.Dispose();
        output.Dispose();
    }
}

internal sealed class GatewayError(int code, string reason) : Exception(reason)
{
    public int Code { get; } = code;
}
