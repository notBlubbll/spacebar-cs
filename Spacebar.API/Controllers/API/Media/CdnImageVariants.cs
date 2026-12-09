// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/cdn/util/imageVariants.ts.
// Resizing and conversion use SkiaSharp, which the server already references through Previews/Previews.props;
// no new package was added. SkiaSharp has no animated WebP or AVIF encoder, so those requests keep the
// original bytes, exactly as upstream does whenever sharp cannot produce the requested variant.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Spacebar.Server;

internal enum ImageFormat { Gif, Webp, Png, Jpeg, Avif }

internal readonly record struct ImageVariant(ImageFormat? Format, int? Size, bool Animated, bool Lossless);

internal static class CdnImageVariants
{
    internal const int SizeMin = 16, SizeMax = 4096;
    private const int CacheBytes = 64 * 1024 * 1024, CacheEntryBytes = 16 * 1024 * 1024, RenderConcurrency = 2, RenderQueueMax = 64;

    internal static string Mime(ImageFormat format) => format switch {
        ImageFormat.Gif => "image/gif", ImageFormat.Webp => "image/webp", ImageFormat.Png => "image/png", ImageFormat.Jpeg => "image/jpeg", _ => "image/avif" };

    private static ImageFormat? Extension(string? extension) => extension?.ToLowerInvariant() switch {
        "gif" => ImageFormat.Gif, "webp" => ImageFormat.Webp, "png" => ImageFormat.Png, "jpg" or "jpeg" => ImageFormat.Jpeg, "avif" => ImageFormat.Avif, _ => null };

    // Sources sharp can decode; anything else (SVG, video, ...) is returned unchanged.
    private static bool Renderable(string mime) => mime is "image/gif" or "image/webp" or "image/png" or "image/apng" or "image/jpeg" or "image/avif";

    // Upstream can only keep an animation when the target is GIF or WebP and the source is a decodable sequence.
    private static bool Animatable(ImageFormat format) => format is ImageFormat.Gif or ImageFormat.Webp;

    internal static ImageVariant Parse(string filename, IQueryCollection query)
    {
        string? Query(string key) => query[key].ToString();
        var match = Regex.Match(filename, @"\.([a-z0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var format = match.Success ? Extension(match.Groups[1].Value) : null;
        int? size = int.TryParse(Query("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested) && requested > 0 ? Math.Clamp(requested, SizeMin, SizeMax) : null;
        string? animatedQuery = Query("animated");
        bool animated = format switch { null => true, ImageFormat.Gif => animatedQuery != "false", ImageFormat.Webp => animatedQuery == "true", _ => false };
        return new(format, size, animated, Query("quality") == "lossless");
    }

    internal static bool IsAnimated(ReadOnlySpan<byte> b, string mime) => mime switch {
        "image/gif" or "image/gifv" => GifFrames(b) > 1,
        // Upstream pngIsAnimated handles both image/png and image/apng: an acTL chunk before IDAT/IEND.
        "image/apng" or "image/png" => PngAnimated(b),
        "image/webp" => b.Length >= 21 && b.Slice(12, 4).SequenceEqual("VP8X"u8) && (b[20] & 0x02) != 0,
        "image/avif" => AvifAnimated(b),
        _ => false };

    private static bool PngAnimated(ReadOnlySpan<byte> b)
    {
        if (b.Length < 8 || b[0] != 137 || b[1] != 80 || b[2] != 78 || b[3] != 71 || b[4] != 13 || b[5] != 10 || b[6] != 26 || b[7] != 10) return false;
        for (int offset = 8; offset + 8 <= b.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(b[offset..]);
            var type = b.Slice(offset + 4, 4);
            if (type.SequenceEqual("acTL"u8)) return true;
            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8) || length < 0 || length > b.Length - offset - 12) return false;
            offset += length + 12;
        }
        return false;
    }

    internal static int GifFrames(ReadOnlySpan<byte> b)
    {
        if (b.Length < 13 || !b[..3].SequenceEqual("GIF"u8)) return 0;
        int offset = 13;
        if ((b[10] & 0x80) != 0) offset += 3 * (1 << ((b[10] & 0x07) + 1));
        int frames = 0;
        while (offset < b.Length)
        {
            byte block = b[offset];
            if (block == 0x3b) break;
            if (block == 0x21)
            {
                // Extension blocks: skip the introducer, the label, then every length-prefixed sub-block.
                offset += 2;
                while (offset < b.Length && b[offset] != 0) offset += b[offset] + 1;
                offset++;
                continue;
            }
            if (block != 0x2c || offset + 10 > b.Length) break;
            frames++;
            if (frames >= 2) break;
            byte packed = b[offset + 9];
            offset += 10;
            if ((packed & 0x80) != 0) offset += 3 * (1 << ((packed & 0x07) + 1));
            offset++;
            while (offset < b.Length && b[offset] != 0) offset += b[offset] + 1;
            offset++;
        }
        return frames;
    }

    private static bool AvifAnimated(ReadOnlySpan<byte> b)
    {
        if (b.Length < 16 || !b.Slice(4, 4).SequenceEqual("ftyp"u8)) return false;
        int end = (int)Math.Min(b.Length, (long)BinaryPrimitives.ReadUInt32BigEndian(b));
        for (int offset = 8; offset + 4 <= end; offset += 4) if (b.Slice(offset, 4).SequenceEqual("avis"u8)) return true;
        return false;
    }

    /// <summary>Content identifier: MD5 of the original bytes with an <c>a_</c> prefix for animated images (upstream imageHash).</summary>
    internal static string Hash(byte[] data, string? mime) => (IsAnimated(data, mime ?? "") ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(data));

    internal readonly record struct Rendered(byte[] Body, string Mime);

    private static readonly ConcurrentDictionary<string, LinkedListNode<(string Key, Rendered Image)>> cache = new();
    private static readonly LinkedList<(string Key, Rendered Image)> order = new();
    private static readonly ConcurrentDictionary<string, Task<Rendered>> pending = new();
    private static readonly object gate = new();
    private static long cachedBytes;
    private static int rendering, waiting;

    // Test hook for contract verification of the byte-level LRU cache.
    internal static long CacheBytesUsed { get { lock (gate) return cachedBytes; } }
    internal static int CacheEntryCount { get { lock (gate) return cache.Count; } }
    internal static void ClearCache() { lock (gate) { cache.Clear(); order.Clear(); cachedBytes = 0; } }
    internal static void SeedCache(int count, int size)
    {
        if (count < 0 || size <= 0 || size > CacheEntryBytes) return;
        for (int i = 0; i < count; i++) Remember($"test-seed:{Guid.NewGuid()}", new Rendered(new byte[size], "image/png"));
    }
    private static readonly List<TaskCompletionSource> waiters = new();

    internal static async Task<Rendered> Render(string key, byte[] source, ImageVariant variant, CancellationToken ct)
    {
        string mime = MediaContent.Detect(source).Mime;
        var original = new Rendered(source, MediaContent.SafeMime(mime));
        if (variant.Format is not { } format || !Renderable(mime)) return original;
        bool sourceAnimated = IsAnimated(source, mime);
        bool animated = variant.Animated && sourceAnimated && Animatable(format);
        // A sequence that cannot be decoded frame by frame keeps its original bytes (upstream SEQUENCE_DECODABLE).
        if (animated && mime is not ("image/gif" or "image/webp")) return original;
        // SkiaSharp has no animated WebP or AVIF encoder. Upstream also serves the original bytes when
        // sharp cannot produce the requested variant, so pass the source through unchanged: every frame is
        // kept and the response keeps the source MIME type, never the requested extension's.
        if (sourceAnimated && variant.Animated && format is (ImageFormat.Webp or ImageFormat.Avif)) return original;
        string fingerprint = $"{source.Length}:{Convert.ToHexStringLower(source.AsSpan(Math.Max(0, source.Length - 32)))}";
        string cacheKey = $"{key}:{fingerprint}:{format}:{variant.Size ?? 0}:{variant.Animated}:{variant.Lossless}";
        lock (gate)
        {
            if (cache.TryGetValue(cacheKey, out var hit))
            {
                // Re-insert at the tail so the least recently used entry is always evicted first.
                order.Remove(hit);
                order.AddLast(hit);
                return hit.Value.Image;
            }
        }
        if (pending.TryGetValue(cacheKey, out var inflight)) return await inflight;
        var task = RenderQueued(source, format, variant, animated, original, cacheKey, ct);
        pending[cacheKey] = task;
        try { return await task; }
        finally { pending.TryRemove(cacheKey, out _); }
    }

    // LRU eviction: entries leave oldest-first once the byte budget is exceeded.
    private static void Remember(string cacheKey, Rendered image)
    {
        if (image.Body.Length > CacheEntryBytes) return;
        lock (gate)
        {
            if (cache.ContainsKey(cacheKey)) return;
            var node = order.AddLast((cacheKey, image));
            cache[cacheKey] = node;
            cachedBytes += image.Body.Length;
            while (cachedBytes > CacheBytes && order.First is { } oldest)
            {
                cache.TryRemove(oldest.Value.Key, out _);
                order.RemoveFirst();
                cachedBytes -= oldest.Value.Image.Body.Length;
            }
        }
    }

    // Mirrors upstream withRenderSlot: at most RenderConcurrency renders at once; up to RenderQueueMax requests wait,
    // anything beyond that gets the original bytes instead of an unbounded queue.
    private static async Task<Rendered> RenderQueued(byte[] source, ImageFormat format, ImageVariant variant, bool animated, Rendered original, string cacheKey, CancellationToken ct)
    {
        TaskCompletionSource? waiter = null;
        lock (gate)
        {
            if (rendering < RenderConcurrency) { rendering++; }
            else if (waiting >= RenderQueueMax) return original;
            else { waiting++; waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); waiters.Add(waiter); }
        }
        if (waiter != null)
        {
            using var registration = ct.Register(() => waiter.TrySetCanceled());
            try { await waiter.Task; }
            catch (OperationCanceledException)
            {
                lock (gate)
                {
                    if (waiters.Remove(waiter)) waiting--;
                }
                throw;
            }
        }
        try
        {
            // Upstream RENDER_TIMEOUT_SECONDS: a render that outlives the deadline serves the original.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var rendered = await Task.Run(() => RenderNow(source, format, variant, animated), CancellationToken.None).WaitAsync(deadline.Token);
            Remember(cacheKey, rendered);
            return rendered;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return original;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A failed render serves the original, as upstream does; never fail the request.
            return original;
        }
        finally
        {
            lock (gate)
            {
                if (waiters.Count > 0)
                {
                    var next = waiters[0];
                    waiters.RemoveAt(0);
                    waiting--;
                    next.TrySetResult();
                }
                else rendering--;
            }
        }
    }

    private static Rendered RenderNow(byte[] source, ImageFormat format, ImageVariant variant, bool animated)
    {
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Undecodable image.");
        int width = codec.Info.Width, height = codec.Info.Height;
        if (width < 1 || height < 1) throw new InvalidDataException("Image has no pixels.");
        string sourceMime = MediaContent.Detect(source).Mime;
        bool sourceAnimated = IsAnimated(source, sourceMime);
        // Upstream never enlarges: both sides scale by min(1, size / max(width, height)).
        double scale = variant.Size is int size ? Math.Min(1, (double)size / Math.Max(width, height)) : 1;
        if (scale == 1 && Mime(format) == (sourceMime == "image/apng" ? "image/png" : sourceMime) && animated == sourceAnimated) return new(source, MediaContent.SafeMime(sourceMime));
        int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));

        if (animated) return new(GifAnimation.Encode(codec, w, h), "image/gif");

        // A static request for an animated source renders the first frame only (upstream pages: 1).
        using var decoded = SKBitmap.Decode(codec, new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)) ?? throw new InvalidDataException("Undecodable image.");
        using var scaled = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (!decoded.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear))) throw new InvalidDataException("Resize failed.");
        int quality = variant.Lossless ? 100 : 90;
        // SkiaSharp has no GIF encoder; a single-frame GIF is written by the managed writer instead.
        if (format == ImageFormat.Gif) return new(GifWriter.Write(new[] { (scaled, 100) }, 1), "image/gif");
        using var image = SKImage.FromBitmap(scaled) ?? throw new InvalidDataException("Resize failed.");
        SKData encoded;
        if (format == ImageFormat.Jpeg)
        {
            // JPEG has no alpha; upstream flattens onto black.
            using var flat = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(flat)) { canvas.DrawColor(SKColors.Black); canvas.DrawImage(image, 0, 0, new SKSamplingOptions()); }
            using var flattened = SKImage.FromBitmap(flat) ?? throw new InvalidDataException("Resize failed.");
            encoded = flattened.Encode(SKEncodedImageFormat.Jpeg, quality) ?? throw new InvalidDataException("JPEG encoder unavailable.");
        }
        else encoded = format switch {
            ImageFormat.Webp => image.Encode(SKEncodedImageFormat.Webp, variant.Lossless ? 100 : 90),
            ImageFormat.Png => image.Encode(SKEncodedImageFormat.Png, 100),
            _ => null };
        if (encoded == null) throw new InvalidDataException("Encoder unavailable.");
        return new(encoded.ToArray(), Mime(format));
    }
}

/// <summary>Managed GIF re-encoder: decodes every frame, scales each and writes a GIF89a stream with the source timing.</summary>
internal static class GifAnimation
{
    internal static byte[] Encode(SKCodec codec, int width, int height)
    {
        var frames = new List<(SKBitmap Bitmap, int Duration)>();
        var source = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        try
        {
            var timing = codec.FrameInfo;
            int count = Math.Max(codec.FrameCount, 1);
            for (int index = 0; index < count; index++)
            {
                using var full = new SKBitmap(source);
                // A frame that fails to decode ends the animation at the last good frame.
                if (codec.GetPixels(source, full.GetPixels(), new SKCodecOptions(index)) != SKCodecResult.Success && index > 0) break;
                var scaled = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
                if (!full.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear))) { scaled.Dispose(); throw new InvalidDataException("Resize failed."); }
                int duration = index < timing.Length && timing[index].Duration > 0 ? timing[index].Duration : 100;
                frames.Add((scaled, duration));
            }
            if (frames.Count == 0) throw new InvalidDataException("No animation frames.");
            return GifWriter.Write(frames, codec.RepetitionCount);
        }
        finally { foreach (var (bitmap, _) in frames) bitmap.Dispose(); }
    }
}

internal static class GifWriter
{
    // 6 levels per channel = 216 colours; index 0 stays reserved for transparency.
    private const int Levels = 6, Step = 51;

    internal static byte[] Write(IReadOnlyList<(SKBitmap Bitmap, int Duration)> frames, int repetition)
    {
        using var output = new MemoryStream();
        output.Write("GIF89a"u8);
        Write16(output, frames[0].Bitmap.Width);
        Write16(output, frames[0].Bitmap.Height);
        output.WriteByte(0x70); // no global colour table, 4-bit colour resolution
        output.WriteByte(0);
        output.WriteByte(0);
        // NETSCAPE2.0 loop extension; a count of 1 means "play once" and needs no extension.
        if (repetition != 1)
        {
            output.Write([0x21, 0xff, 0x0b]);
            output.Write("NETSCAPE2.0"u8);
            output.Write([0x03, 0x01]);
            Write16(output, (ushort)Math.Max(0, repetition - 1));
            output.WriteByte(0);
        }
        foreach (var frame in frames) WriteFrame(output, frame.Bitmap, frame.Duration);
        output.WriteByte(0x3b);
        return output.ToArray();
    }

    private static void WriteFrame(Stream output, SKBitmap bitmap, int duration)
    {
        var pixels = bitmap.Pixels;
        var palette = new List<byte[]> { new byte[] { 0, 0, 0 } };
        var lookup = new Dictionary<int, byte>();
        var indices = new byte[pixels.Length];
        bool anyTransparent = false;
        for (int i = 0; i < pixels.Length; i++)
        {
            var colour = pixels[i];
            if (colour.Alpha < 128) { indices[i] = 0; anyTransparent = true; continue; }
            byte r = Quantize(colour.Red), g = Quantize(colour.Green), b = Quantize(colour.Blue);
            int key = r << 16 | g << 8 | b;
            if (!lookup.TryGetValue(key, out byte slot))
            {
                if (palette.Count >= 256) { indices[i] = 0; anyTransparent = true; continue; }
                slot = (byte)palette.Count;
                lookup[key] = slot;
                palette.Add(new byte[] { r, g, b });
            }
            indices[i] = slot;
        }
        int tableBits = 1;
        while (1 << tableBits < palette.Count) tableBits++;
        int minCodeSize = Math.Max(2, tableBits);

        output.Write([0x21, 0xf9, 0x04]);                      // Graphic Control Extension
        output.WriteByte((byte)(anyTransparent ? 0x01 : 0x00)); // transparent flag, disposal 1
        Write16(output, (ushort)Math.Max(2, duration / 10));   // centiseconds
        output.WriteByte(0);                                    // transparent index
        output.WriteByte(0);                                    // terminator

        output.WriteByte(0x2c); // image descriptor
        Write16(output, 0);
        Write16(output, 0);
        Write16(output, (ushort)bitmap.Width);
        Write16(output, (ushort)bitmap.Height);
        output.WriteByte((byte)(0x80 | ((tableBits - 1) << 4) | (tableBits - 1)));
        for (int i = 0; i < 1 << tableBits; i++) output.Write(i < palette.Count ? palette[i] : new byte[] { 0, 0, 0 });
        output.WriteByte((byte)minCodeSize);
        var bytes = Lzw(indices, minCodeSize);
        for (int offset = 0; offset < bytes.Count; offset += 255)
        {
            int count = Math.Min(255, bytes.Count - offset);
            output.WriteByte((byte)count);
            var block = new byte[count];
            bytes.CopyTo(offset, block, 0, count);
            output.Write(block);
        }
        output.WriteByte(0);
    }

    private static byte Quantize(byte value) => (byte)(Math.Min(Levels - 1, (value + Step / 2) / Step) * Step);

    private static void Write16(Stream output, int value)
    {
        output.WriteByte((byte)(value & 0xff));
        output.WriteByte((byte)((value >> 8) & 0xff));
    }

    /// <summary>GIF LZW: a clear code first, a 12-bit code-width ceiling, and a clear code whenever the table is full.</summary>
    private static List<byte> Lzw(byte[] indices, int minCodeSize)
    {
        int clear = 1 << minCodeSize, end = clear + 1;
        var codes = new List<int>(indices.Length + 2) { clear };
        var table = new Dictionary<int, int>();
        int codeSize = minCodeSize + 1, next = end + 1, pos = 0;
        while (pos < indices.Length)
        {
            int current = indices[pos], length = 1;
            // Longest match: keys pack (prefix code, next byte) so each lookup is a single integer.
            while (pos + length < indices.Length && table.TryGetValue(current << 8 | indices[pos + length], out int longer)) { current = longer; length++; }
            codes.Add(current);
            if (pos + length < indices.Length)
            {
                if (next < 4096)
                {
                    table[current << 8 | indices[pos + length]] = next++;
                    if (next - 1 == 1 << codeSize && codeSize < 12) codeSize++;
                }
                else
                {
                    codes.Add(clear);
                    table.Clear();
                    codeSize = minCodeSize + 1;
                    next = end + 1;
                }
            }
            pos += length;
        }
        codes.Add(end);

        var bytes = new List<byte>(indices.Length + 16);
        uint buffer = 0;
        int bits = 0, size = minCodeSize + 1, reserved = end + 1;
        foreach (var code in codes)
        {
            buffer |= (uint)code << bits;
            bits += size;
            while (bits >= 8) { bytes.Add((byte)(buffer & 0xff)); buffer >>= 8; bits -= 8; }
            if (code == clear) { size = minCodeSize + 1; reserved = end + 1; continue; }
            if (code == end) break;
            // The decoder adds one table entry per emitted code (after its first), so widen alongside it.
            if (reserved == 1 << size && size < 12) size++;
            reserved++;
        }
        if (bits > 0) bytes.Add((byte)(buffer & 0xff));
        return bytes;
    }
}
