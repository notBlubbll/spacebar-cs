// SPDX-License-Identifier: AGPL-3.0-or-later
// Protocol projections follow fb69198a src/api/util/utility/EmbedHandlers.ts.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Spacebar.Server;

internal sealed partial class PreviewGenerator(PreviewPolicy policy, PublicPreviewHttp http)
{
    [GeneratedRegex("`+[^`]*`+|<https?://[^<>\\s]+>|https?://[^<>`\\s\\\"']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Links();
    internal IEnumerable<Uri> Extract(string content)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Do not slice a URL or unclosed code span at the budget boundary and then fetch a different target.
        if (content.Length > 1024 * 1024) yield break;
        foreach (Match match in Links().Matches(content))
        {
            if (match.ValueSpan[0] is '`' or '<' || match.Length > PreviewPolicy.MaxUrlLength) continue;
            var target = policy.Target(match.Value.TrimEnd('.', ',', ';', '!', '?'));
            if (target == null || !seen.Add(target.AbsoluteUri)) continue;
            yield return target;
            if (seen.Count >= policy.MaxEmbeds) yield break;
        }
    }

    internal async Task<JsonObject?> Generate(Uri source, CancellationToken ct)
    {
        var doc = await http.Get(source, false, ct);
        if (PreviewImage.Supports(doc.Mime))
        {
            var (imageWidth, imageHeight) = PreviewImage.Dimensions(doc);
            return new JsonObject { ["url"] = source.AbsoluteUri, ["type"] = "image", ["thumbnail"] = Image(doc.Url, imageWidth, imageHeight) };
        }
        var parser = new HtmlParser(); // A parser, not a browser: never load scripts, frames, CSS, or subresources.
        using var page = await parser.ParseDocumentAsync(Encoding.UTF8.GetString(doc.Bytes), ct);
        var metas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in page.QuerySelectorAll("meta").Take(256))
        {
            string? name = e.GetAttribute("property") ?? e.GetAttribute("name");
            if (name is { Length: > 0 and <= 80 } && Clean(e.GetAttribute("content"), 4096) is string value) metas.TryAdd(name, value);
        }
        string? Meta(string key) => metas.GetValueOrDefault(key);
        string? title = Clean(Meta("og:title") ?? page.Title, 256);
        string? description = Clean(Meta("og:description") ?? Meta("description"), 2048);
        string? imageText = Meta("og:image") ?? Meta("twitter:image") ?? page.QuerySelector("image[src]")?.GetAttribute("src");
        if (imageText == null && doc.Url.IdnHost.StartsWith("www.amazon.", StringComparison.Ordinal))
        {
            var item = page.QuerySelector("#landingImage,#imgBlkFront,.a-dynamic-image");
            imageText = item?.GetAttribute("data-old-hires") ?? item?.GetAttribute("src");
        }
        var media = policy.Target(imageText, doc.Url);
        var host = doc.Url.IdnHost;
        string type = Meta("og:type") switch { "article" or "object" => "article", "rich" => "rich", _ => "link" };
        var card = new JsonObject { ["url"] = source.AbsoluteUri, ["type"] = type };
        if (title != null) card["title"] = title;
        if (description != null) card["description"] = description;
        if (Clean(Meta("og:site_name"), 256) is string site) card["provider"] = Provider(site, doc.Url.GetLeftPart(UriPartial.Authority));
        int w = ParseDimension(Meta("og:image:width")), h = ParseDimension(Meta("og:image:height"));
        bool dedicatedImage = host is "giphy.com" or "media4.giphy.com" or "tenor.com" or "c.tenor.com" or "media.tenor.com" or "media1.tenor.com";
        string key = "thumbnail";
        switch (host)
        {
            case "facebook.com": case "www.facebook.com":
                card["type"] = "link"; card["color"] = 16777215; w = h = 640; break;
            case "open.spotify.com":
                card["type"] = "link"; card["provider"] = Provider("Spotify", "https://spotify.com"); w = h = 640; break;
            case "pixiv.net": case "www.pixiv.net":
                card["type"] = "image"; card["provider"] = Provider("Pixiv", "https://pixiv.net"); key = "image"; break;
            case "store.steampowered.com":
                card["type"] = "rich"; card["provider"] = Provider("Steam", "https://store.steampowered.com"); key = "image"; w = 460; h = 215;
                card["fields"] = SteamFields(page); break;
            case "reddit.com": case "www.reddit.com":
                card["color"] = 16777215; card["provider"] = Provider("reddit", null); break;
            case "youtu.be": case "youtube.com": case "www.youtube.com": case "music.youtube.com":
                card["provider"] = Provider("YouTube", "https://www.youtube.com"); card["color"] = 16711680;
                if (Clean(Meta("article:author"), 256) is string author) card["author"] = new JsonObject { ["name"] = author };
                if (policy.Target(Meta("og:video:secure_url"), doc.Url) is Uri player && player.IdnHost is "www.youtube.com" or "www.youtube-nocookie.com" && player.AbsolutePath.StartsWith("/embed/", StringComparison.Ordinal))
                { card["type"] = "video"; card["video"] = new JsonObject { ["url"] = player.AbsoluteUri, ["width"] = w, ["height"] = h }; }
                else card["type"] = "link";
                break;
            case "www.xkcd.com": case "xkcd.com":
                card["type"] = "rich"; card["title"] = Clean("xkcd: " + title, 256); key = "image";
                if (Clean(page.QuerySelector("#comic img")?.GetAttribute("title"), 2048) is string hover) card["footer"] = new JsonObject { ["text"] = hover };
                break;
            case "twitter.com": case "www.twitter.com": return null; // No Twitter bearer credential is forwarded by this service.
        }
        if (media != null)
        {
            if (w == 0 || h == 0)
            {
                try { (w, h) = PreviewImage.Dimensions(await http.Get(media, true, ct)); }
                catch (Exception ex) when (ex is PreviewFailure or HttpRequestException) { w = h = 0; }
            }
            if (w > 0 && h > 0) card[key] = Image(media, w, h);
        }
        if (dedicatedImage) return card["thumbnail"] is {} thumb ? new JsonObject { ["type"] = "image", ["url"] = source.AbsoluteUri, ["thumbnail"] = thumb.DeepClone() } : null;
        return card[key] == null && (title == null || description == null) ? null : card;
    }

    private JsonObject Image(Uri url, int w, int h) => new() { ["url"] = url.AbsoluteUri, ["width"] = w, ["height"] = h, ["proxy_url"] = policy.ImageUrl(url, w, h) };
    private static JsonObject Provider(string name, string? url) => url == null ? new() { ["name"] = name } : new() { ["name"] = name, ["url"] = url };
    private static int ParseDimension(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 8192 ? n : 0;
    private static string? Clean(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = string.Concat(value.Trim().Take(limit).Where(c => c is '\n' or '\t' || !char.IsControl(c)));
        return s.Length == 0 ? null : s;
    }
    private static JsonArray SteamFields(IDocument page)
    {
        var fields = new JsonArray();
        void Add(string name, string value) => fields.Add(new JsonObject { ["name"] = name, ["value"] = value, ["inline"] = true });
        if (Clean(page.QuerySelector("#review_summary_num_reviews")?.GetAttribute("value"), 64) is string reviews) Add("Reviews", reviews);
        if (long.TryParse(page.QuerySelector(".game_purchase_price.price")?.GetAttribute("data-price-final"), out long price) && price > 0) Add("Price", "$" + (price / 100m).ToString(CultureInfo.InvariantCulture));
        if (Clean(page.QuerySelector(".release_date .date")?.TextContent, 64) is string date && (!DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) || d > DateTime.UtcNow)) Add("Release Date", date);
        return fields;
    }
}
