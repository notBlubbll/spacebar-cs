// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild widget PNG rendering, ported from discord-oss 5ca66ac3
// src/api/routes/guilds/#guild_id/widget.png.ts (layouts, colours and text placement are the upstream
// ones; upstream composites with jimp + its bundled bitmap fonts, this port draws with SkiaSharp --
// already referenced through Previews/Previews.props -- and falls back to a pure-code PNG encoder
// with a built-in 5x7 bitmap font when no Skia surface or font is available on the host).
using SkiaSharp;

namespace Spacebar.Server;

internal static class GuildWidgetRenderer
{
    private const uint Blurple = 0x5865f2, Dark = 0x2b2d31, Grey = 0x555555;

    private sealed record Layout(int Width, int Height, int Icon, int X, int Y, bool Join = false, int Hero = 0);

    private static readonly Dictionary<string, Layout> Layouts = new(StringComparer.Ordinal)
    {
        ["banner1"] = new(320, 82, 50, 16, 16, Join: true),
        ["banner2"] = new(320, 76, 36, 14, 20, Join: true),
        ["banner3"] = new(320, 68, 50, 9, 9),
        ["banner4"] = new(320, 194, 50, 16, 130, Hero: 116),
    };

    internal static byte[] Render(string style, string guildName, int online, CancellationToken ct, byte[]? guildIcon = null)
    {
        ct.ThrowIfCancellationRequested();
        string presence = $"{online} Online";
        try
        {
            var skia = RenderSkia(style, guildName, presence, guildIcon);
            if (skia != null) return skia;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Any Skia failure (no native library, no fonts) falls through to the managed encoder.
        }
        return RenderManaged(style, guildName, presence);
    }

    private static byte[]? RenderSkia(string style, string guildName, string presence, byte[]? guildIcon)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1, 1));
        if (surface == null) return null;
        // Verdana is upstream's badge font; fall back to the platform default rather than the
        // managed 5x7 bitmap so the widget still uses real font metrics when Verdana is absent.
        using var typeface = SKTypeface.FromFamilyName("Verdana", SKFontStyle.Normal) ?? SKTypeface.Default;
        if (typeface == null) return null;

        if (style == "shield")
        {
            using var small = new SKFont(typeface, 8f);
            float left = Measure(small, "Discord") + 12, right = Measure(small, presence) + 12;
            using var image = new SKBitmap((int)Math.Ceiling(left + right), 20);
            Fill(image, Grey);
            Fill(image, Blurple, (int)Math.Ceiling(left), 0, (int)Math.Ceiling(right), 20);
            Draw(image, small, "Discord", 6, 5);
            Draw(image, small, presence, left + 6, 5);
            return Encode(image);
        }

        var layout = Layouts[style];
        using var medium = new SKFont(typeface, 16f);
        using var large = new SKFont(typeface, 32f);
        using var smallFont = new SKFont(typeface, 8f);
        using var banner = new SKBitmap(layout.Width, layout.Height);
        Fill(banner, layout.Hero != 0 ? Dark : Blurple);
        if (layout.Hero != 0)
        {
            Fill(banner, Blurple, 0, 0, layout.Width, layout.Hero);
            Draw(banner, large, Fit("Join my server", large, layout.Width - 32), 16, layout.Hero / 2f - 18);
        }
        int joinWidth = layout.Join ? 64 : 0;
        if (layout.Join)
        {
            Fill(banner, 0x33ffffff, layout.Width - joinWidth, (int)Math.Round(layout.Height / 2d - 14), joinWidth - 12, 28, alpha: true);
            Draw(banner, smallFont, "Join", layout.Width - joinWidth + 15, (float)Math.Round(layout.Height / 2d - 6));
        }
        using var icon = Icon(layout.Icon, guildIcon);
        using var canvas = new SKCanvas(banner);
        canvas.DrawBitmap(icon, layout.X, layout.Y);
        canvas.Flush();
        float textX = layout.X + layout.Icon + 12, textWidth = layout.Width - textX - joinWidth - 12;
        float textY = layout.Y + (float)Math.Round(layout.Icon / 2d) - 16;
        Draw(banner, medium, Fit(guildName, medium, textWidth), textX, textY);
        Draw(banner, smallFont, Fit(presence, smallFont, textWidth), textX, textY + 20);
        return Encode(banner);
    }

    private static SKBitmap Icon(int size, byte[]? guildIcon)
    {
        // Upstream: the guild icon cropped to a circle, or a flat #4e5058 disc when there is no icon.
        var icon = new SKBitmap(size, size);
        if (guildIcon != null)
        {
            using var decoded = SKBitmap.Decode(guildIcon);
            if (decoded != null)
            {
                using var canvas = new SKCanvas(icon);
                using var circle = new SKPath();
                circle.AddCircle(size / 2f, size / 2f, size / 2f);
                canvas.ClipPath(circle, SKClipOperation.Intersect, antialias: true);
                canvas.DrawBitmap(decoded, new SKRect(0, 0, size, size), new SKSamplingOptions(SKFilterMode.Linear));
                canvas.Flush();
                return icon;
            }
        }
        Fill(icon, 0x4e5058);
        return icon;
    }

    private static float Measure(SKFont font, string text) => font.MeasureText(text);

    private static string Fit(string text, SKFont font, float width)
    {
        if (Measure(font, text) <= width) return text;
        string cut = text;
        while (cut.Length > 1 && Measure(font, cut + "...") > width) cut = cut[..^1];
        return cut + "...";
    }

    private static void Fill(SKBitmap bitmap, uint color, int x = 0, int y = 0, int? width = null, int? height = null, bool alpha = false)
    {
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = alpha ? new SKColor(0x33, 0xff, 0xff, 0xff) : new SKColor(color), IsAntialias = false };
        canvas.DrawRect(new SKRect(x, y, x + (width ?? bitmap.Width), y + (height ?? bitmap.Height)), paint);
        canvas.Flush();
    }

    private static void Draw(SKBitmap bitmap, SKFont font, string text, float x, float y)
    {
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(text, x, y, font, paint);
        canvas.Flush();
    }

    private static byte[] Encode(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    // ---- pure managed fallback -----------------------------------------------------------------------------

    private static byte[] RenderManaged(string style, string guildName, string presence)
    {
        if (style == "shield")
        {
            int left = TextWidth("Discord") + 12, right = TextWidth(presence) + 12;
            var shield = new Canvas(left + right, 20);
            shield.Rect(0, 0, left + right, 20, Grey);
            shield.Rect(left, 0, right, 20, Blurple);
            shield.Text("Discord", 6, 5);
            shield.Text(presence, left + 6, 5);
            return shield.Png();
        }
        var layout = Layouts[style];
        var banner = new Canvas(layout.Width, layout.Height);
        banner.Rect(0, 0, layout.Width, layout.Height, layout.Hero != 0 ? Dark : Blurple);
        if (layout.Hero != 0)
        {
            banner.Rect(0, 0, layout.Width, layout.Hero, Blurple);
            banner.Text(Fit("Join my server", layout.Width - 32), 16, layout.Hero / 2 - 18, scale: 4);
        }
        int joinWidth = layout.Join ? 64 : 0;
        if (layout.Join) banner.Text("Join", layout.Width - joinWidth + 15, (int)Math.Round(layout.Height / 2d - 6));
        banner.Disc(layout.X, layout.Y, layout.Icon);
        int textX = layout.X + layout.Icon + 12, textWidth = layout.Width - textX - joinWidth - 12;
        int textY = layout.Y + (int)Math.Round(layout.Icon / 2d) - 16;
        banner.Text(Fit(guildName, textWidth, 2), textX, textY, scale: 2);
        banner.Text(Fit(presence, textWidth), textX, textY + 20);
        return banner.Png();
    }

    private static int CharWidth(char c) => c == ' ' ? 3 : c == '.' ? 1 : 5;
    private static int TextWidth(string text, int scale = 1)
    {
        int width = 0;
        foreach (char c in text) width += (CharWidth(c) + 1) * scale;
        return Math.Max(0, width - scale);
    }

    private static string Fit(string text, int width, int scale = 1)
    {
        if (TextWidth(text, scale) <= width) return text;
        string cut = text;
        while (cut.Length > 1 && TextWidth(cut + "...", scale) > width) cut = cut[..^1];
        return cut + "...";
    }

    // Classic public-domain 5x7 bitmap font (ASCII 32..126). One 35-character string per glyph:
    // seven rows of five columns, "#" lit and "." blank.
    private static readonly string[] Glyphs =
    [
        "...................................", "..#....#....#....#....#.........#..", ".#.#..#.#..#.#.....................", ".#.#..#.#.#####.#.#.#####.#.#..#.#.",
        "..#...#####.#...###...#.#####...#..", "##...##..#...#...#...#...#..##...##", ".##..#..#.#.#...#...#.#.##..#..##.#", ".##....#...#.......................",
        "...#...#...#....#....#.....#.....#.", ".#.....#.....#....#....#...#...#...", ".......#..#.#.#.###.#.#.#..#.......", ".......#....#..#####..#....#.......",
        "......................#...#.....#..", "...............#####...............", "..........................##...##..", ".........#...#...#...#...#.........",
        ".###.#...##..###.#.###..##...#.###.", "..#...##....#....#....#....#...###.", ".###.#...#....#...#...#...#...#####", "#####...#...#.....#.....##...#.###.",
        "...#...##..#.#.#..#.#####...#....#.", "######....####.....#....##...#.###.", "..##..#...#....####.#...##...#.###.", "#####....#...#...#...#....#....#...",
        ".###.#...##...#.###.#...##...#.###.", ".###.#...##...#.####....#...#..##..", "......##...##........##...##.......", "......##...##........##....#...#...",
        "...#...#...#...#.....#.....#.....#.", ".......#..#####..#..#####..#.......", ".#.....#.....#.....#...#...#...#...", ".###.#...#....#...#...#.........#..",
        ".###.#...#....#.##.##.#.##.#.#.###.", ".###.#...##...##...#######...##...#", "####.#...##...#####.#...##...#####.", ".###.#...##....#....#....#...#.###.",
        "###..#..#.#...##...##...##..#.###..", "######....#....####.#....#....#####", "######....#....####.#....#....#....", ".###.#...##....#.####...##...#.####",
        "#...##...##...#######...##...##...#", ".###...#....#....#....#....#...###.", "..###...#....#....#....#.#..#..##..", "#...##..#.#.#..##...#.#..#..#.#...#",
        "#....#....#....#....#....#....#####", "#...###.###.#.##.#.##...##...##...#", "#...##...###..##.#.##..###...##...#", ".###.#...##...##...##...##...#.###.",
        "####.#...##...#####.#....#....#....", ".###.#...##...##...##.#.##..#..##.#", "####.#...##...#####.#.#..#..#.#...#", ".#####....#.....###.....#....#####.",
        "#####..#....#....#....#....#....#..", "#...##...##...##...##...##...#.###.", "#...##...##...##...##...#.#.#...#..", "#...##...##...##.#.##.#.##.#.#.#.#.",
        "#...##...#.#.#...#...#.#.#...##...#", "#...##...##...#.#.#...#....#....#..", "#####....#...#...#...#...#....#####", ".###..#....#....#....#....#....###.",
        ".....#.....#.....#.....#.....#.....", ".###....#....#....#....#....#..###.", "..#...#.#.#...#....................", "..............................#####",
        ".#.....#.....#.....................", "...........###.....#.#####...#.####", "#....#....#.##.##..##...##...#####.", "...........###.#....#....#...#.###.",
        "....#....#.##.##..###...##...#.####", "...........###.#...#######.....###.", "..##..#..#.#...###...#....#....#...", "......#####...##...#.####....#.###.",
        "#....#....#.##.##..##...##...##...#", "..#........##....#....#....#...###.", "...#........##....#....#.#..#..##..", "#....#....#..#.#.#..##...#.#..#..#.",
        ".##....#....#....#....#....#...###.", "..........##.#.#.#.##.#.##...##...#", "..........#.##.##..##...##...##...#", "...........###.#...##...##...#.###.",
        "..........####.#...#####.#....#....", "...........##.##..##.####....#....#", "..........#.##.##..##....#....#....", "...........###.#.....###.....#####.",
        ".#....#...###...#....#....#..#..##.", "..........#...##...##...##..##.##.#", "..........#...##...##...#.#.#...#..", "..........#...##...##.#.##.#.#.#.#.",
        "..........#...#.#.#...#...#.#.#...#", "..........#...##...#.####....#.###.", "..........#####...#...#...#...#####", "...#...#....#...#.....#....#.....#.",
        "..#....#....#....#....#....#....#..", ".#.....#....#.....#...#....#...#...", "...........#...#.#.#...#..........."
    ];
    private static int? GlyphIndex(char c) => c is >= (char)32 and <= (char)126 ? c - 32 : null;

    private sealed class Canvas(int width, int height)
    {
        private readonly uint[] pixels = new uint[width * height];

        internal void Rect(int x, int y, int w, int h, uint color)
        {
            for (int row = Math.Max(0, y); row < Math.Min(height, y + h); row++)
                for (int col = Math.Max(0, x); col < Math.Min(width, x + w); col++) pixels[row * width + col] = color;
        }

        // Filled circle; the caller's (x,y) is the top-left of its bounding box.
        internal void Disc(int x, int y, int size)
        {
            double cx = x + size / 2d - 0.5, cy = y + size / 2d - 0.5, r = size / 2d - 0.5;
            for (int row = y; row < y + size; row++)
                for (int col = x; col < x + size; col++)
                    if ((col - cx) * (col - cx) + (row - cy) * (row - cy) <= r * r) Rect(col, row, 1, 1, 0x4e5058);
        }

        internal void Text(string text, int x, int y, int scale = 1)
        {
            int cursor = x;
            foreach (char c in text)
            {
                if (GlyphIndex(c) is int index && c != ' ')
                {
                    string glyph = Glyphs[index];
                    for (int row = 0; row < 7; row++)
                        for (int col = 0; col < 5; col++)
                            if (glyph[row * 5 + col] == '#') Rect(cursor + col * scale, y + row * scale, scale, scale, 0xffffff);
                }
                cursor += (CharWidth(c) + 1) * scale;
            }
        }

        // Minimal PNG: 8-bit RGBA, no interlace, one IDAT with zlib-deflated scanlines (filter byte 0).
        internal byte[] Png()
        {
            var raw = new byte[(width * 4 + 1) * height];
            for (int row = 0; row < height; row++)
            {
                raw[row * (width * 4 + 1)] = 0;
                for (int col = 0; col < width; col++)
                {
                    uint color = pixels[row * width + col];
                    int at = row * (width * 4 + 1) + 1 + col * 4;
                    raw[at] = (byte)((color >> 16) & 0xff);
                    raw[at + 1] = (byte)((color >> 8) & 0xff);
                    raw[at + 2] = (byte)(color & 0xff);
                    raw[at + 3] = 0xff;
                }
            }
            byte[] deflated;
            using (var output = new MemoryStream())
            {
                using (var zlib = new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Optimal))
                    zlib.Write(raw);
                deflated = output.ToArray();
            }
            var png = new List<byte>();
            png.AddRange("\u0089PNG\r\n\u001a\n"u8);
            Chunk(png, "IHDR", BigEndian(width).Concat(BigEndian(height)).Concat(new byte[] { 8, 6, 0, 0, 0 }).ToArray());
            Chunk(png, "IDAT", deflated);
            Chunk(png, "IEND", []);
            return png.ToArray();
        }

        private static IEnumerable<byte> BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

        private static void Chunk(List<byte> png, string type, byte[] data)
        {
            png.AddRange(BigEndian(data.Length));
            byte[] kind = System.Text.Encoding.ASCII.GetBytes(type);
            png.AddRange(kind);
            png.AddRange(data);
            uint crc = 0xffffffff;
            foreach (byte b in kind.Concat(data)) crc = Crc(crc, b);
            png.AddRange(BigEndian((int)(crc ^ 0xffffffff)));
        }

        private static uint Crc(uint crc, byte b)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            return crc;
        }
    }
}
