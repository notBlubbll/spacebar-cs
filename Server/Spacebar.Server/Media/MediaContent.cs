// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;

namespace Spacebar.Server;

internal readonly record struct MediaContent(string Mime, int? Width = null, int? Height = null, bool Animated = false)
{
    private static ReadOnlySpan<byte> Png => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static MediaContent Detect(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 33 && b.StartsWith(Png) && b.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            bool animated = false;
            for (int p = 8; p <= b.Length - 12;)
            {
                var type = b.Slice(p + 4, 4);
                if (type.SequenceEqual("acTL"u8)) { animated = true; break; }
                int size = BinaryPrimitives.ReadInt32BigEndian(b[p..]);
                if (type.SequenceEqual("IDAT"u8) || size < 0 || size > b.Length - p - 12) break;
                p += size + 12;
            }
            return new(animated ? "image/apng" : "image/png", BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]), animated);
        }
        if (b.Length >= 13 && (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8)))
            return new("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]), true);
        if (b.Length >= 4 && b[0] == 255 && b[1] == 216 && b[2] == 255)
        {
            for (int p = 2; p <= b.Length - 9 && b[p] == 255;)
            {
                int marker = b[p + 1], len = BinaryPrimitives.ReadUInt16BigEndian(b[(p + 2)..]);
                if (marker is 0xda or 0xd9 || len < 2 || len > b.Length - p - 2) break;
                if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3)
                    return new("image/jpeg", BinaryPrimitives.ReadUInt16BigEndian(b[(p + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(p + 5)..]));
                p += len + 2;
            }
            return new("image/jpeg");
        }
        if (b.Length >= 20 && b.StartsWith("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            if (b.Length >= 30 && b.Slice(12, 4).SequenceEqual("VP8X"u8))
                return new("image/webp", 1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
            return new("image/webp");
        }
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8)) return new("video/mp4");
        if (b.StartsWith("OggS"u8)) return new("audio/ogg");
        if (b.StartsWith("%PDF-"u8)) return new("application/pdf");
        return new("application/octet-stream");
    }

    // Drop the metadata segments without decoding or recompressing pixels/animation frames.
    // Adapted from the exif-be-gone transform used by upstream FileStorage.set.
    internal byte[] StripMetadata(byte[] data)
    {
        bool png = Mime is "image/png" or "image/apng", webp = Mime == "image/webp";
        if (!png && !webp && Mime != "image/jpeg") return data;
        int p = png ? 8 : webp ? 12 : 2;
        using var output = new MemoryStream();
        output.Write(data, 0, p);
        while (p < data.Length)
        {
            var chunk = data.AsSpan(p);
            bool skip;
            long size;
            if (png || webp)
            {
                if (chunk.Length < (png ? 12 : 8)) throw new BadHttpRequestException("Truncated image.");
                var type = png ? chunk.Slice(4, 4) : chunk[..4];
                size = png ? BinaryPrimitives.ReadUInt32BigEndian(chunk) : BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                size += png ? 12 : 8 + size % 2;
                skip = type.SequenceEqual("eXIf"u8) || type.SequenceEqual("iTXt"u8) || type.SequenceEqual("tEXt"u8) || type.SequenceEqual("zTXt"u8) || type.SequenceEqual("EXIF"u8) || type.SequenceEqual("XMP "u8);
                if (webp && type.SequenceEqual("VP8X"u8) && chunk.Length >= 9) chunk[8] &= 0xf3;
            }
            else
            {
                if (chunk.Length < 2 || chunk[0] != 255) throw new BadHttpRequestException("Invalid JPEG segment.");
                if (chunk[1] is 0xda or 0xd9) { output.Write(chunk); break; }
                if (chunk[1] == 255) { output.WriteByte(255); p++; continue; }
                if (chunk.Length < 4) throw new BadHttpRequestException("Truncated JPEG segment.");
                size = 2 + BinaryPrimitives.ReadUInt16BigEndian(chunk[2..]);
                if (size < 4) throw new BadHttpRequestException("Invalid JPEG segment.");
                skip = chunk[1] is 0xe1 or 0xed or 0xfe;
            }
            if (size > chunk.Length) throw new BadHttpRequestException("Truncated image segment.");
            if (!skip) output.Write(chunk[..(int)size]);
            p += (int)size;
        }
        var clean = output.ToArray();
        if (webp) BinaryPrimitives.WriteInt32LittleEndian(clean.AsSpan(4), clean.Length - 8);
        return clean;
    }

    internal static async Task<IResult> Serve(HttpContext ctx, Stream? file, string? download = null, bool isPrivate = false)
    {
        if (file == null) return Results.NotFound();
        try
        {
            var prefix = new byte[(int)Math.Min(65536, file.Length)];
            await file.ReadExactlyAsync(prefix, ctx.RequestAborted);
            file.Position = 0;
            var info = Detect(prefix);
            var h = ctx.Response.Headers;
            h.CacheControl = isPrivate ? "private, no-store" : "public, max-age=21600, immutable";
            h.XContentTypeOptions = "nosniff";
            h.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(file, info.Mime, fileDownloadName: info.Mime is "application/octet-stream" or "application/pdf" ? download ?? "file" : null, enableRangeProcessing: true);
        }
        catch { await file.DisposeAsync(); throw; }
    }
}
