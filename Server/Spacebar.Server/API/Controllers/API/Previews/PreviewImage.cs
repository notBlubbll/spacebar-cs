// SPDX-License-Identifier: AGPL-3.0-or-later
using SkiaSharp;

namespace Spacebar.Server;

internal static class PreviewImage
{
    internal static bool Supports(string mime) => mime is "image/jpeg" or "image/png" or "image/apng" or "image/gif" or "image/webp";
    private static SKCodec Codec(SKData bytes, string mime)
    {
        var codec = SKCodec.Create(bytes) ?? throw new PreviewFailure(415);
        bool matches = codec.EncodedFormat switch {
            SKEncodedImageFormat.Jpeg => mime == "image/jpeg", SKEncodedImageFormat.Png => mime is "image/png" or "image/apng",
            SKEncodedImageFormat.Gif => mime == "image/gif", SKEncodedImageFormat.Webp => mime == "image/webp", _ => false
        };
        if (!matches) { codec.Dispose(); throw new PreviewFailure(415); }
        var info = codec.Info;
        if (info.Width is < 1 or > 8192 || info.Height is < 1 or > 8192 || (long)info.Width * info.Height > 12_000_000)
        { codec.Dispose(); throw new PreviewFailure(413); }
        return codec;
    }

    internal static (int Width, int Height) Dimensions(PreviewDocument doc)
    {
        using var data = SKData.CreateCopy(doc.Bytes);
        using var codec = Codec(data, doc.Mime);
        return (codec.Info.Width, codec.Info.Height);
    }

    internal static (byte[] Bytes, string Mime) Scale(PreviewDocument doc, int width, int height, CancellationToken ct)
    {
        if (width is < 1 or > 2048 || height is < 1 or > 2048) throw new PreviewFailure(400);
        using var data = SKData.CreateCopy(doc.Bytes);
        using var codec = Codec(data, doc.Mime);
        ct.ThrowIfCancellationRequested();
        // SKBitmap.Decode(codec) handles the source's real pixel/palette format itself; a manual
        // GetPixels(Bgra8888) call can reject a valid file whose native format needs conversion first.
        using var bitmap = SKBitmap.Decode(codec) ?? throw new PreviewFailure(415);
        ct.ThrowIfCancellationRequested();
        double ratio = Math.Min((double)width / bitmap.Width, (double)height / bitmap.Height);
        int w = Math.Clamp((int)Math.Round(bitmap.Width * ratio), 1, width), h = Math.Clamp((int)Math.Round(bitmap.Height * ratio), 1, height);
        using var scaled = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (!bitmap.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear))) throw new PreviewFailure(415);
        using var image = SKImage.FromBitmap(scaled);
        // Re-encode the first frame rather than serving origin bytes, embedded metadata, or active formats.
        bool jpeg = doc.Mime == "image/jpeg";
        using var encoded = image.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 85);
        if (encoded == null || encoded.Size > PreviewPolicy.ProxyLimit) throw new PreviewFailure(413);
        ct.ThrowIfCancellationRequested();
        return (encoded.ToArray(), jpeg ? "image/jpeg" : "image/png");
    }
}
