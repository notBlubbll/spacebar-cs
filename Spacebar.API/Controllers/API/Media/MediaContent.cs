// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Text.RegularExpressions;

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
        // WebM is EBML with a "webm" DocType; Matroska shares the magic but is not accepted for uploads.
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3 && b[..Math.Min(b.Length, 64)].IndexOf("webm"u8) >= 0) return new("video/webm");
        // ISO-BMFF: AVIF/AVIS share the ftyp box with MP4, so the major brand decides the type.
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            bool avif = b.Slice(8, 4).SequenceEqual("avif"u8), avis = b.Slice(8, 4).SequenceEqual("avis"u8);
            if (avif || avis) return new("image/avif", Animated: avis);
            return new("video/mp4");
        }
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

    // Upstream safeMediaType: only formats a browser can render without running script are served inline.
    internal static readonly Regex InlineMedia = new(@"^(image/(png|jpeg|gif|webp|avif|apng|bmp|x-icon|vnd\.microsoft\.icon)|video/[\w.+-]+|audio/[\w.+-]+|application/json|application/pdf|font/[\w.+-]+|text/plain)(;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static string SafeMime(string? mime) => mime is not null && InlineMedia.IsMatch(mime) ? mime : "application/octet-stream";

    // Upstream CDN_CONTENT_SECURITY_POLICY (responseSafety.ts).
    internal const string CdnContentSecurityPolicy = "sandbox; default-src 'none'; img-src 'self' data: blob:; media-src 'self' blob:; style-src 'unsafe-inline'; frame-ancestors 'none'";

    // Upstream setCacheControl for CDN reads.
    internal const string CacheControl = "public, max-age=21600, s-maxage=21600, immutable";
    internal const string NotFoundCacheControl = "no-store";

    // cdn/util/responseSafety.ts cdnResponseSafety: reject traversal segments before looking anything up.
    internal static bool HasUnsafePathSegment(string path) => path.Split('?')[0].Split('/').Any(segment => {
        string decoded;
        try { decoded = Uri.UnescapeDataString(segment); } catch (UriFormatException) { return true; }
        return decoded is "." or ".." || decoded.Any(c => c is '/' or '\\' or '\0');
    });

    internal static IResult NotFound(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = NotFoundCacheControl;
        string path = ctx.Request.Path.Value ?? "";
        return Results.Text(path[..Math.Min(path.Length, 256)] + " not found", statusCode: 404);
    }

    // Applies ?size= and format conversion (upstream sendImage) then serves the result.
    internal static async Task<IResult> ServeImage(HttpContext ctx, string key, Stream? file, bool isPrivate = false)
    {
        if (file == null) return NotFound(ctx);
        byte[] bytes;
        try { bytes = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted); }
        finally { await file.DisposeAsync(); }
        return await ServeImage(ctx, key, bytes, isPrivate);
    }

    internal static async Task<IResult> ServeImage(HttpContext ctx, string key, byte[] bytes, bool isPrivate = false)
    {
        var variant = CdnImageVariants.Parse(ctx.Request.Path.Value?.Split('/').Last() ?? "", ctx.Request.Query);
        var image = await CdnImageVariants.Render(key, bytes, variant, ctx.RequestAborted);
        ctx.Response.Headers.CacheControl = isPrivate ? "private, no-store" : CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.ContentSecurityPolicy = CdnContentSecurityPolicy;
        return Results.Bytes(image.Body, image.Mime);
    }

    // True when the URL's extension names a renderable image format that the stored bytes are not already in.
    private static bool FormatDiffers(string filename, Stream file)
    {
        if (CdnImageVariants.Parse(filename, new QueryCollection()).Format is not { } format) return false;
        try
        {
            var position = file.Position;
            var prefix = new byte[(int)Math.Min(65536, file.Length)];
            file.Position = 0;
            int read = 0;
            while (read < prefix.Length) { int n = file.Read(prefix, read, prefix.Length - read); if (n <= 0) break; read += n; }
            file.Position = position;
            string stored = Detect(prefix.AsSpan(0, read)).Mime;
            return CdnImageVariants.Mime(format) != (stored == "image/apng" ? "image/png" : stored);
        }
        catch (IOException) { return false; }
    }

    internal static async Task<IResult> Serve(HttpContext ctx, Stream? file, string? download = null, bool isPrivate = false)
    {
        if (file == null) return Results.NotFound();
        // Upstream sendImage: ?size= or a format other than the stored one renders a variant; every other read
        // streams the stored bytes unchanged (with range support), exactly as before.
        if (ctx.Request.Query.ContainsKey("size") || ctx.Request.Query.ContainsKey("animated") || ctx.Request.Query.ContainsKey("quality") || FormatDiffers(ctx.Request.Path.Value?.Split('/').Last() ?? "", file))
            return await ServeImage(ctx, ctx.Request.Path.Value ?? "", file, isPrivate);
        try
        {
            var prefix = new byte[(int)Math.Min(65536, file.Length)];
            await file.ReadExactlyAsync(prefix, ctx.RequestAborted);
            file.Position = 0;
            var info = Detect(prefix);
            // discord-oss cdn/routes/attachments.ts ?format on a video: extract a JPEG frame or
            // answer 415. There is no native video decoder, so the failure path is the behavior.
            if (ctx.Request.Query.ContainsKey("format") && info.Mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                && (ctx.Request.Path.Value?.Contains("/attachments/", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                await file.DisposeAsync();
                return Results.Text("Unable to render a preview frame", statusCode: 415);
            }
            var h = ctx.Response.Headers;
            h.CacheControl = isPrivate ? "private, no-store" : "public, max-age=21600, immutable";
            h.XContentTypeOptions = "nosniff";
            h.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(file, info.Mime, fileDownloadName: info.Mime is "application/octet-stream" or "application/pdf" ? download ?? "file" : null, enableRangeProcessing: true);
        }
        catch { await file.DisposeAsync(); throw; }
    }
}
