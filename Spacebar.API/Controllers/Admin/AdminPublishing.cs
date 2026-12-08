// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 admin publishing API:
//   /api/admin/blog/categories      GET, POST, PATCH (reorder)  + PATCH, DELETE /{id}
//   /api/admin/blog/posts           GET, POST                  + GET, PATCH, DELETE /{id}
//   /api/admin/changelogs           GET, POST                  + GET, PATCH, DELETE /{id}
//   /api/admin/site/images          POST
//   /api/admin/site/preview         POST
// Ported from src/api/routes/admin/{blog,changelogs,site}/** and
// src/api/util/utility/{siteAdmin,sitePages,changelogs}.ts (all OPERATOR-only upstream).
//
// Shared site helpers (Markdown rendering, slugs, markup escaping, site-image validation,
// request/error plumbing) live in this file as internal members because
// Community/PublicBlog.cs, Community/PublicSupport.cs and Admin/AdminHelp.cs render the
// same Markdown with the same rules. The renderer is a direct port of
// src/util/util/Markdown.ts: a deliberately small hand-written renderer (not CommonMark)
// that escapes every HTML-significant character of author text before wrapping it in
// tags the renderer itself emits, so blog/help bodies can never inject markup.
//
// Auth convention mirrors Community/AdminAutomod.cs: InstanceEndpoints.RequireSession
// plus an OPERATOR rights filter returning {code:50013,message:"Missing Permissions"}.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AdminPublishing
{
    public static void MapAdminPublishing(this WebApplication app)
    {
        var blogCategories = app.MapGroup("/api/admin/blog/categories").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var blogPosts = app.MapGroup("/api/admin/blog/posts").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var changelogs = app.MapGroup("/api/admin/changelogs").AddEndpointFilter(InstanceEndpoints.RequireSession);
        var site = app.MapGroup("/api/admin/site").AddEndpointFilter(InstanceEndpoints.RequireSession);

        blogCategories.MapGet("/", ListBlogCategoriesRoute).AddEndpointFilter(RequireOperator);
        blogCategories.MapPost("/", CreateBlogCategory).AddEndpointFilter(RequireOperator);
        blogCategories.MapPatch("/", ReorderBlogCategories).AddEndpointFilter(RequireOperator);
        blogCategories.MapPatch("/{id:long}", UpdateBlogCategory).AddEndpointFilter(RequireOperator);
        blogCategories.MapDelete("/{id:long}", DeleteBlogCategory).AddEndpointFilter(RequireOperator);

        blogPosts.MapGet("/", ListBlogPosts).AddEndpointFilter(RequireOperator);
        blogPosts.MapPost("/", CreateBlogPost).AddEndpointFilter(RequireOperator);
        blogPosts.MapGet("/{id:long}", GetBlogPost).AddEndpointFilter(RequireOperator);
        blogPosts.MapPatch("/{id:long}", UpdateBlogPost).AddEndpointFilter(RequireOperator);
        blogPosts.MapDelete("/{id:long}", DeleteBlogPost).AddEndpointFilter(RequireOperator);

        changelogs.MapGet("/", ListChangelogs).AddEndpointFilter(RequireOperator);
        changelogs.MapPost("/", CreateChangelog).AddEndpointFilter(RequireOperator);
        changelogs.MapGet("/{id:long}", GetChangelog).AddEndpointFilter(RequireOperator);
        changelogs.MapPatch("/{id:long}", UpdateChangelog).AddEndpointFilter(RequireOperator);
        changelogs.MapDelete("/{id:long}", DeleteChangelog).AddEndpointFilter(RequireOperator);

        site.MapPost("/images", UploadSiteImage).AddEndpointFilter(RequireOperator);
        site.MapPost("/preview", PreviewMarkdown).AddEndpointFilter(RequireOperator);
    }

    // ========================================================================
    // Rights / request / error plumbing (same shapes as AdminAutomod.cs)
    // ========================================================================
    private const long OperatorRight = 1L << 0;

    /// <summary>OPERATOR-only gate, shared with Admin/AdminHelp.cs.</summary>
    internal static async ValueTask<object?> RequireOperator(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var userId = ClientCompatibility.UserId(http);
        var rights = await EfProtocolReads.Rights(EfProtocolReads.Context(http), userId, http.RequestAborted);
        if ((rights & OperatorRight) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        return await next(context);
    }

    /// <summary>Thrown by handlers; Site() turns it into the {code,message} JSON every admin file emits.</summary>
    internal sealed class SiteError(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public IResult ToResult() => Status == 404
            ? Results.Json(new { message = Message, code = 404 }, statusCode: 404)
            : Results.Json(new { code = 50035, message = Message }, statusCode: Status);
    }

    internal static SiteError Bad(string message) => new(400, message);
    internal static SiteError Missing(string message) => new(404, message);

    /// <summary>Wraps a handler so SiteError becomes a JSON response instead of a 500.</summary>
    internal static Task<IResult> Site(Func<Task<IResult>> handle) => Run(handle);

    private static async Task<IResult> Run(Func<Task<IResult>> handle)
    {
        try { return await handle(); }
        catch (SiteError error) { return error.ToResult(); }
        // Malformed JSON is a 400 like upstream's AJV rejection, never a 500. Bodies that are valid JSON but
        // not an object are rejected by ObjectBody before anything else reads them.
        catch (JsonException) { return Bad("Invalid request body").ToResult(); }

    }

    /// <summary>Parses a JSON object body; anything else is a 400 through SiteError.</summary>
    internal static JsonObject ObjectBody(JsonElement body) =>
        JsonNode.Parse(body.GetRawText()) is JsonObject json ? json : throw Bad("Expected a JSON object");

    internal static long Id(JsonNode? node, string field)
    {
        var text = Str(node);
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) throw Bad($"{field} must be a decimal snowflake");
        return id;
    }

    internal static string Str(JsonNode? node) => node switch
    {
        null => "", JsonValue v when v.TryGetValue<string>(out var s) => s, _ => node.ToJsonString(),
    };

    /// <summary>String field: absent -> null, otherwise must be a string no longer than `max` characters.</summary>
    internal static string? OptText(JsonObject body, string key, int max)
    {
        if (body[key] is not { } node) return null;
        if (node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw Bad($"{key} must be a string");
        if (s.Length > max) throw Bad($"{key} must be at most {max} characters");
        return s;
    }

    /// <summary>Overload for a detached node (same rule as the body-key form).</summary>
    internal static string? OptText(JsonNode? node, string key, int max)
    {
        if (node is null) return null;
        if (node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw Bad($"{key} must be a string");
        if (s.Length > max) throw Bad($"{key} must be at most {max} characters");
        return s;
    }

    /// <summary>Boolean field: absent -> null (leave unchanged), otherwise must be a boolean.</summary>
    internal static bool? OptBool(JsonObject body, string key)
    {
        if (body[key] is not { } node) return null;
        if (node is not JsonValue v || !v.TryGetValue<bool>(out var b)) throw Bad($"{key} must be a boolean");
        return b;
    }

    /// <summary>`ids` for the reorder routes (AdminSiteOrderSchema: 1..500 strings of at most 20 chars).</summary>
    internal static string[] OrderIds(JsonObject body)
    {
        if (body["ids"] is not JsonArray arr) throw Bad("ids must be an array");
        var ids = arr.Select(item => item is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).ToArray();
        if (ids.Length is < 1 or > 500 || ids.Any(string.IsNullOrEmpty) || ids.Any(i => i!.Length > 20)) throw Bad("ids must list 1 to 500 identifiers");
        return ids!;
    }

    /// <summary>True when `slug` is already used in `table.slug` by a row other than `except` (siteAdmin.ts `taken`).</summary>
    internal static async Task<bool> SlugTaken(SqlConnection db, string table, string slug, long? except, CancellationToken ct)
    {
        var sql = $"SELECT COUNT(*) FROM {table} WHERE slug=@slug AND (@except IS NULL OR id<>@except);";
        return Convert.ToInt32(await AccountSql.Command(db, sql, null, ("slug", slug), ("except", except)).ExecuteScalarAsync(ct)) > 0;
    }

    internal static string UtcIso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static async Task<JsonObject> ReadBody(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        if (JsonNode.Parse(await reader.ReadToEndAsync(ct)) is JsonObject body) return body;
        throw Bad("Invalid request body");
    }

    // ========================================================================
    // Site helpers -- direct ports of src/util/util/Markdown.ts and siteAdmin.ts
    // ========================================================================

    /// <summary>Markdown.ts escapeMarkup: every HTML-significant character becomes a numeric entity.</summary>
    internal static string EscapeMarkup(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var c in text)
            sb.Append(c is '<' or '>' or '&' or '"' or '\'' ? "&#" + ((int)c).ToString(CultureInfo.InvariantCulture) + ";" : c.ToString());
        return sb.ToString();
    }

    internal const int SlugMaxLength = 80;

    /// <summary>Markdown.ts slugify: NFKD-normalise, drop combining marks, lowercase, alphanumerics joined by dashes.</summary>
    internal static string Slugify(string text, int maxLength = SlugMaxLength)
    {
        var sb = new StringBuilder(text.Length);
        var pendingDash = false;
        var started = false;
        foreach (var c in text.Normalize(NormalizationForm.FormKD))
        {
            if (c >= '\u0300' && c <= '\u036F') continue;
            var lowered = char.ToLowerInvariant(c);
            if (char.IsAsciiLetterOrDigit(lowered))
            {
                if (pendingDash) { sb.Append('-'); pendingDash = false; }
                sb.Append(lowered);
                started = true;
            }
            else if (started) pendingDash = true;
        }
        var slug = sb.ToString();
        if (slug.Length <= maxLength) return slug;
        return slug[..maxLength].TrimEnd('-');
    }

    /// <summary>Markdown.ts isSlug: 1..80 lowercase alphanumerics joined by single dashes.</summary>
    internal static bool IsSlug(string value) => value.Length is > 0 and <= SlugMaxLength && SlugRegex.IsMatch(value);

    private static readonly Regex SlugRegex = new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Markdown.ts uniqueSlug: slugify the title (or the fallback) and append -2, -3, ... while taken.</summary>
    internal static async Task<string> UniqueSlug(string wanted, string fallback, Func<string, Task<bool>> taken)
    {
        var baseUrl = Slugify(wanted);
        if (baseUrl.Length == 0) baseUrl = fallback;
        if (!await taken(baseUrl)) return baseUrl;
        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var room = SlugMaxLength - suffix.ToString(CultureInfo.InvariantCulture).Length - 1;
            var candidate = $"{baseUrl[..Math.Min(room, baseUrl.Length)].TrimEnd('-')}-{suffix}";
            if (!await taken(candidate)) return candidate;
        }
        return $"{baseUrl[..Math.Min(SlugMaxLength - 14, baseUrl.Length)].TrimEnd('-')}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x", CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// siteAdmin.ts resolveSlug. Returns null when the caller supplied no slug (the handler then derives one from the
    /// title through UniqueSlug); otherwise the validated, available slug.
    /// </summary>
    internal static async Task<string?> ResolveSlug(string? wanted, Func<string, Task<bool>> taken)
    {
        if (wanted is null || wanted.Trim().Length == 0) return null;
        var slug = Slugify(wanted.Trim());
        if (!IsSlug(slug)) throw Bad("A slug needs at least one letter or digit");
        if (await taken(slug)) throw Bad($"The slug \"{slug}\" is already in use");
        return slug;
    }

    /// <summary>
    /// siteAdmin.ts resolveSlug for PATCH: absent leaves the slug unchanged (null); a blank value regenerates a
    /// unique slug from the title; otherwise the supplied slug is validated and checked for availability.
    /// </summary>
    internal static async Task<string?> ResolvePatchSlug(JsonObject body, string? wanted, string title, Func<string, Task<bool>> taken)
    {
        if (body["slug"] is not { } node || node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw Bad("slug must be a string");
        if (s.Trim().Length == 0) return await UniqueSlug(title, "item", taken);
        return await ResolveSlug(s, taken);
    }

    // ---- renderMarkdown (Markdown.ts) -----------------------------------------------------

    private const int MaxBlockDepth = 6;
    private const int MaxInlineDepth = 6;
    private const int DelimiterWindow = 4000;

    private static readonly Regex UnsafeUrlCharacters = new(@"[\s\\<>""'`\p{Cc}]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HttpRegex = new(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RelativeRegex = new(@"^(\/|#|\.\.?\/)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TitledRegex = new(@"^(\S+)\s+""[^""]*""$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AutolinkRegex = new(@"^https?://[^\s<>""'`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TrailingPunctuation = new(@"[.,;:!?)\]]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ListItemRegex = new(@"^( {0,3})([-*+]|\d{1,9}[.)])( +|$)(.*)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex FenceRegex = new(@"^ {0,3}(`{3,}|~{3,})\s*([\w+-]*)\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HeadingRegex = new(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RuleRegex = new(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex QuoteRegex = new(@"^ {0,3}> ?(.*)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DashLineRegex = new(@"^ {0,3}-+\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ParagraphRegex = new(@"<p>([\s\S]*?)</p>", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Punctuation = new(@"[!""#$%&'()*+,\-./:;<=>?@\[\\\]^_`{|}~]", RegexOptions.CultureInvariant);

    private static string? SafeLinkUrl(string value)
    {
        var url = value.Trim();
        if (url.Length == 0 || url.Length > 2048 || UnsafeUrlCharacters.IsMatch(url)) return null;
        if (HttpRegex.IsMatch(url)) return Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.AbsoluteUri : null;
        if (url.StartsWith("//", StringComparison.Ordinal)) return null;
        return RelativeRegex.IsMatch(url) ? url : null;
    }

    private static string? SafeImageUrl(string value, IReadOnlyList<string> origins)
    {
        var url = value.Trim();
        if (url.Length == 0 || url.Length > 2048 || UnsafeUrlCharacters.IsMatch(url)) return null;
        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) return url;
        if (!HttpRegex.IsMatch(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return null;
        var origin = parsed.GetLeftPart(UriPartial.Authority);
        foreach (var allowed in origins)
            if (Uri.TryCreate(allowed, UriKind.Absolute, out var a) && a.GetLeftPart(UriPartial.Authority) == origin) return url;
        return null;
    }

    private static int FindClosingBracket(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length && i < start + DelimiterWindow; i++)
        {
            var c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '[') depth++;
            else if (c == ']') { if (depth == 0) return i; depth--; }
        }
        return -1;
    }

    private static (string Url, int End)? ParseDestination(string text, int start)
    {
        if (start >= text.Length || text[start] != '(') return null;
        var depth = 0;
        for (var i = start + 1; i < text.Length && i < start + 2100; i++)
        {
            var c = text[i];
            if (c == '\\') { i++; continue; }
            if (c == '(') depth++;
            else if (c == ')')
            {
                if (depth != 0) { depth--; continue; }
                var inner = text[(start + 1)..i].Trim();
                var titled = TitledRegex.Match(inner);
                return (titled.Success ? titled.Groups[1].Value : inner, i + 1);
            }
        }
        return null;
    }

    private static int FindCloser(string text, string delimiter, int from, bool wordBound)
    {
        var index = from;
        var limit = from + DelimiterWindow;
        while (index < text.Length && index < limit)
        {
            var found = text.IndexOf(delimiter, index, StringComparison.Ordinal);
            if (found < 0 || found > limit) return -1;
            var flanking = found > 0 && !char.IsWhiteSpace(text[found - 1]);
            var after = found + delimiter.Length;
            var bounded = !wordBound || after >= text.Length || !(char.IsLetter(text[after]) || char.IsDigit(text[after]));
            if (found > from && flanking && bounded) return found;
            index = found + 1;
        }
        return -1;
    }

    private sealed record InlineContext(IReadOnlyList<string> ImageOrigins, int Depth, bool InLink);

    private static string RenderInline(string text, InlineContext context)
    {
        if (context.Depth > MaxInlineDepth) return EscapeMarkup(text);
        string Nested(string inner, bool inLink) => RenderInline(inner, context with { Depth = context.Depth + 1, InLink = inLink });
        var output = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && Punctuation.IsMatch(text[i + 1].ToString()))
            {
                output.Append(EscapeMarkup(text[i + 1].ToString()));
                i += 2;
                continue;
            }
            if (c == '`')
            {
                var run = 1;
                while (i + run < text.Length && text[i + run] == '`') run++;
                var fence = new string('`', run);
                var close = text.IndexOf(fence, i + run, StringComparison.Ordinal);
                if (close > 0)
                {
                    output.Append("<code>").Append(EscapeMarkup(text[(i + run)..close].Trim())).Append("</code>");
                    i = close + run;
                    continue;
                }
                output.Append(EscapeMarkup(fence));
                i += run;
                continue;
            }
            if (c == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                var close = FindClosingBracket(text, i + 2);
                var destination = close > 0 ? ParseDestination(text, close + 1) : null;
                if (destination is { } dest)
                {
                    var alt = text[(i + 2)..close];
                    var src = SafeImageUrl(dest.Url, context.ImageOrigins);
                    if (src is not null)
                        output.Append("<img src=\"").Append(EscapeMarkup(src)).Append("\" alt=\"").Append(EscapeMarkup(alt)).Append("\" loading=\"lazy\" decoding=\"async\">");
                    else output.Append(EscapeMarkup(alt));
                    i = dest.End;
                    continue;
                }
            }
            if (c == '[' && !context.InLink)
            {
                var close = FindClosingBracket(text, i + 1);
                var destination = close > 0 ? ParseDestination(text, close + 1) : null;
                if (destination is { } dest)
                {
                    var label = Nested(text[(i + 1)..close], true);
                    var href = SafeLinkUrl(dest.Url);
                    if (href is not null)
                    {
                        output.Append("<a href=\"").Append(EscapeMarkup(href)).Append('"');
                        if (HttpRegex.IsMatch(href)) output.Append(" rel=\"nofollow noopener noreferrer\"");
                        output.Append('>').Append(label).Append("</a>");
                    }
                    else output.Append(label);
                    i = dest.End;
                    continue;
                }
            }
            if (c == '<' && !context.InLink)
            {
                var close = text.IndexOf('>', i);
                var candidate = close > 0 ? text[(i + 1)..close] : "";
                if (candidate.Length > 0 && AutolinkRegex.Match(candidate) is { Success: true } whole && whole.Value == candidate && SafeLinkUrl(candidate) is not null)
                {
                    output.Append("<a href=\"").Append(EscapeMarkup(candidate)).Append("\" rel=\"nofollow noopener noreferrer\">").Append(EscapeMarkup(candidate)).Append("</a>");
                    i = close + 1;
                    continue;
                }
            }
            if ((c == 'h' || c == 'H') && !context.InLink && (i == 0 || text[i - 1] is ' ' or '('))
            {
                var slice = text.Substring(i, Math.Min(2100, text.Length - i));
                var match = AutolinkRegex.Match(slice);
                if (match.Success)
                {
                    var url = TrailingPunctuation.Replace(match.Value, "");
                    if (SafeLinkUrl(url) is not null)
                    {
                        output.Append("<a href=\"").Append(EscapeMarkup(url)).Append("\" rel=\"nofollow noopener noreferrer\">").Append(EscapeMarkup(url)).Append("</a>");
                        i += url.Length;
                        continue;
                    }
                }
            }
            if (c == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var close = FindCloser(text, "~~", i + 2, false);
                if (close > i + 2 && !char.IsWhiteSpace(text[i + 2]))
                {
                    output.Append("<del>").Append(Nested(text[(i + 2)..close], context.InLink)).Append("</del>");
                    i = close + 2;
                    continue;
                }
            }
            if (c is '*' or '_')
            {
                var wordBound = c == '_';
                var opensWord = !wordBound || i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                var strong = i + 1 < text.Length && text[i + 1] == c;
                var delimiter = strong ? new string(c, 2) : c.ToString();
                var start = i + delimiter.Length;
                if (opensWord && start < text.Length && !char.IsWhiteSpace(text[start]))
                {
                    var close = FindCloser(text, delimiter, start, wordBound);
                    if (close > start)
                    {
                        var tag = strong ? "strong" : "em";
                        output.Append('<').Append(tag).Append('>').Append(Nested(text[start..close], context.InLink)).Append("</").Append(tag).Append('>');
                        i = close + delimiter.Length;
                        continue;
                    }
                }
                output.Append(EscapeMarkup(delimiter));
                i += delimiter.Length;
                continue;
            }
            if (c == '\n')
            {
                // Upstream: a line ending in two spaces or a backslash is a hard <br>; otherwise trim and keep the newline.
                var endsWithBackslash = output.Length > 0 && output[^1] == '\\';
                var spaces = 0;
                while (spaces < output.Length && output[output.Length - 1 - spaces] == ' ') spaces++;
                var endsWithSpaces = spaces >= 2;
                if (endsWithBackslash || endsWithSpaces)
                {
                    output.Length -= endsWithBackslash ? 1 : spaces;
                    output.Append("<br>\n");
                }
                else
                {
                    while (output.Length > 0 && char.IsWhiteSpace(output[^1])) output.Length--;
                    output.Append('\n');
                }
                i++;
                continue;
            }
            output.Append(EscapeMarkup(c.ToString()));
            i++;
        }
        return output.ToString();
    }

    private static bool StartsBlock(string line) => FenceRegex.IsMatch(line) || HeadingRegex.IsMatch(line) || RuleRegex.IsMatch(line) || QuoteRegex.IsMatch(line) || ListItemRegex.IsMatch(line);

    private static int IndentOf(string line) => line.Length - line.TrimStart().Length;

    private static string HeadingId(string text, Dictionary<string, int> ids)
    {
        var prefix = Slugify(text, 60);
        var baseUrl = prefix.Length > 0 ? prefix : "section";
        var seen = ids.GetValueOrDefault(baseUrl);
        ids[baseUrl] = seen + 1;
        return seen == 0 ? baseUrl : $"{baseUrl}-{seen + 1}";
    }

    private sealed record ListMatch(int Indent, string Marker, string Content);

    private static ListMatch? ListItem(string line)
    {
        var match = ListItemRegex.Match(line);
        return match.Success ? new(match.Groups[1].Value.Length, match.Groups[2].Value, match.Groups[4].Value) : null;
    }

    private static string RenderBlocks(string[] lines, IReadOnlyList<string> imageOrigins, int depth, Dictionary<string, int> ids)
    {
        string Inline(string text) => RenderInline(text, new(imageOrigins, 0, false));
        var output = new List<string>();
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count > 0) output.Add($"<p>{Inline(string.Join('\n', paragraph).Trim())}</p>");
            paragraph.Clear();
        }
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) { Flush(); i++; continue; }
            var fence = FenceRegex.Match(line);
            if (fence.Success)
            {
                Flush();
                var marker = fence.Groups[1].Value;
                var body = new List<string>();
                i++;
                var closer = new Regex($"^ {{0,3}}{(marker[0] == '`' ? "`" : "~")}{{{marker.Length},}}\\s*$", RegexOptions.CultureInvariant);
                while (i < lines.Length && !closer.IsMatch(lines[i])) body.Add(lines[i++]);
                i++;
                var language = fence.Groups[2].Value.Length > 0 ? $" class=\"language-{EscapeMarkup(fence.Groups[2].Value.ToLowerInvariant())}\"" : "";
                output.Add($"<pre><code{language}>{EscapeMarkup(string.Join('\n', body))}</code></pre>");
                continue;
            }
            var heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                Flush();
                var level = Math.Min(heading.Groups[1].Value.Length + 1, 6);
                var text = heading.Groups[2].Value;
                output.Add($"<h{level} id=\"{EscapeMarkup(HeadingId(text, ids))}\">{Inline(text)}</h{level}>");
                i++;
                continue;
            }
            if (RuleRegex.IsMatch(line) && !(paragraph.Count > 0 && DashLineRegex.IsMatch(line)))
            {
                Flush();
                output.Add("<hr>");
                i++;
                continue;
            }
            if (QuoteRegex.IsMatch(line))
            {
                Flush();
                var quoted = new List<string>();
                while (i < lines.Length && lines[i].Trim().Length > 0)
                {
                    var q = QuoteRegex.Match(lines[i]);
                    if (!q.Success) break;
                    quoted.Add(q.Groups[1].Value);
                    i++;
                }
                output.Add(depth < MaxBlockDepth
                    ? $"<blockquote>{RenderBlocks([.. quoted], imageOrigins, depth + 1, ids)}</blockquote>"
                    : $"<blockquote><p>{Inline(string.Join('\n', quoted))}</p></blockquote>");
                continue;
            }
            var item = ListItem(line);
            if (item is not null && (paragraph.Count == 0 || item.Marker is "1." or "1)" or "-" or "*" or "+"))
            {
                Flush();
                var ordered = char.IsAsciiDigit(item.Marker[0]);
                var start = ordered ? int.Parse(item.Marker.TrimEnd('.', ')'), CultureInfo.InvariantCulture) : 1;
                var baseIndent = item.Indent;
                var items = new List<List<string>>();
                var loose = false;
                while (i < lines.Length)
                {
                    var current = ListItem(lines[i]);
                    if (current is null || current.Indent != baseIndent || char.IsAsciiDigit(current.Marker[0]) != ordered) break;
                    // contentIndent = indent + marker + max(space run, 1); the regex's group 3 is " +" or "" (end of line).
                    var spaceRun = ListItemRegex.Match(lines[i]).Groups[3].Value.Length;
                    var contentIndent = current.Indent + current.Marker.Length + Math.Max(spaceRun, 1);
                    var content = new List<string> { current.Content };
                    i++;
                    var blank = false;
                    while (i < lines.Length)
                    {
                        var next = lines[i];
                        if (next.Trim().Length == 0) { blank = true; content.Add(""); i++; continue; }
                        if (IndentOf(next) >= Math.Min(contentIndent, baseIndent + 2))
                        {
                            if (blank) loose = true;
                            blank = false;
                            content.Add(next[Math.Min(IndentOf(next), contentIndent)..]);
                            i++;
                            continue;
                        }
                        if (!blank && !StartsBlock(next)) { content.Add(next.Trim()); i++; continue; }
                        break;
                    }
                    while (content.Count > 0 && content[^1].Trim().Length == 0) content.RemoveAt(content.Count - 1);
                    items.Add(content);
                    if (i < lines.Length && blank)
                    {
                        var following = ListItem(lines[i]);
                        if (following is not null && following.Indent == baseIndent && char.IsAsciiDigit(following.Marker[0]) == ordered) loose = true;
                    }
                }
                var rendered = items.Select(content =>
                {
                    var body = depth < MaxBlockDepth ? RenderBlocks([.. content], imageOrigins, depth + 1, ids) : $"<p>{Inline(string.Join('\n', content))}</p>";
                    return $"<li>{(loose ? body : ParagraphRegex.Replace(body, "$1"))}</li>";
                }).ToList();
                var tag = ordered ? "ol" : "ul";
                output.Add($"<{tag}{(ordered && start != 1 ? $" start=\"{start}\"" : "")}>{string.Concat(rendered)}</{tag}>");
                continue;
            }
            paragraph.Add(line);
            i++;
        }
        Flush();
        return string.Join('\n', output);
    }

    /// <summary>
    /// sitePages.ts renderSiteMarkdown: renderMarkdown(source, {imageOrigins}) then {instance} replacement.
    /// `imageOrigins` are the origins whose absolute http(s) image URLs may be embedded; relative paths always may.
    /// </summary>
    internal static string RenderSiteMarkdown(string source, string instanceName, IReadOnlyList<string> imageOrigins)
    {
        var lines = source.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\t", "    ").Replace("\0", "\uFFFD").Split('\n');
        return RenderBlocks(lines, imageOrigins, 0, []).Replace("{instance}", EscapeMarkup(instanceName));
    }

    private static readonly Regex FenceLineRegex = new(@"^ {0,3}(`{3,}|~{3,}).*$", RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ImageLinkRegex = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PrefixRegex = new(@"^ {0,3}(#{1,6}|>|[-*+]|\d{1,9}[.)])\s+", RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex EmphasisRegex = new(@"[*_~`#>]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Markdown.ts markdownText: the plain-text excerpt used for summaries and the Atom &lt;summary&gt;.</summary>
    internal static string MarkdownText(string source)
    {
        var text = source.Replace("\r\n", "\n").Replace('\r', '\n');
        text = FenceLineRegex.Replace(text, "");
        text = ImageLinkRegex.Replace(text, "$1");
        text = LinkRegex.Replace(text, "$1");
        text = PrefixRegex.Replace(text, "");
        text = EmphasisRegex.Replace(text, "");
        return WhitespaceRegex.Replace(text, " ").Trim();
    }

    /// <summary>siteAdmin.ts SITE_IMAGE_FILE: the file name the CDN hands back for a site image.</summary>
    internal static readonly Regex SiteImageFile = new(@"^[0-9a-f]{32}\.(png|jpg|webp|avif|gif)$", RegexOptions.CultureInvariant);
    /// <summary>siteAdmin.ts SITE_IMAGE_DATA_URI.</summary>
    internal static readonly Regex SiteImageDataUri = new(@"^data:image/(png|jpeg|webp|avif|gif);base64,[A-Za-z0-9+/]+=*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// siteAdmin.ts siteImageField. Returns null when the property is absent (field left unchanged), null or "";
    /// otherwise it must name an already-uploaded site image.
    /// </summary>
    internal static string? SiteImageField(JsonObject body, string key)
    {
        if (body[key] is not { } node) return null;
        if (node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw Bad($"{key} must be a string or null");
        if (s.Length == 0) return null;
        if (!SiteImageFile.IsMatch(s)) throw Bad("Upload the image first, then use the file name it returns");
        return s;
    }

    /// <summary>
    /// siteAdmin.ts parseOptionalDate: absent -> null (field untouched); null/"" -> null; otherwise an ISO 8601 instant.
    /// A supplied value that does not parse is a 400.
    /// </summary>
    internal static DateTime? ParseOptionalDate(JsonObject body, string key)
    {
        if (body[key] is not { } node) return null;
        if (node.GetValueKind() == JsonValueKind.Null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) throw Bad("Dates must be ISO 8601 timestamps");
        if (s.Length == 0) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            throw Bad("Dates must be ISO 8601 timestamps");
        return parsed.UtcDateTime;
    }

    // `published_at: ""` and an omitted `published_at` both map to null above, but they mean different things to
    // PATCH (clear vs. leave alone), so the PATCH handlers consult the key directly before calling this.

    /// <summary>sitePages.ts siteImageUrl.</summary>
    internal static string SiteImageUrl(string file, string cdn) => cdn.TrimEnd('/') + "/site-images/" + file;

    /// <summary>sitePages.ts siteImageOrigins: CDN, API and server-name origins allowed for absolute image URLs.</summary>
    internal static string[] SiteImageOrigins(InstanceSettings settings)
    {
        var result = new List<string>();
        foreach (var value in new[] { settings.Cdn, settings.Api.Split("/api/", 2)[0] })
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") result.Add(uri.GetLeftPart(UriPartial.Authority));
        return [.. result];
    }

    /// <summary>Human date used on blog/support pages: e.g. "December 3, 2026" (en-US, UTC), "" for an unset date.</summary>
    internal static string FormatDate(DateTime? value) => value is { } date
        ? DateTime.SpecifyKind(date, DateTimeKind.Utc).ToString("MMMM d, yyyy", CultureInfo.InvariantCulture) : "";

    // ========================================================================
    // Blog categories
    // ========================================================================
    private sealed record Category(long Id, string Name, string Slug, string Description, int Position, DateTime CreatedAt, int? Posts);

    private static Category ReadCategory(SqlDataReader reader, bool withCount)
    {
        var offset = withCount ? 1 : 0;
        return new(reader.GetInt64(offset), reader.GetString(offset + 1), reader.GetString(offset + 2), reader.GetString(offset + 3),
            reader.GetInt32(offset + 4), reader.GetDateTime(offset + 5), withCount ? reader.GetInt32(0) : null);
    }

    private static object CategoryJson(Category c) => new
    {
        id = AccountSql.Id(c.Id), name = c.Name, slug = c.Slug, description = c.Description, position = c.Position,
        posts = c.Posts, created_at = UtcIso(c.CreatedAt),
    };

    /// <summary>Upstream listCategories: ordered categories with their post counts.</summary>
    private static async Task<List<Category>> ListCategories(SqlConnection db, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT (SELECT COUNT(*) FROM dbo.blog_posts p WHERE p.category_id=c.id), c.id, c.name, c.slug, c.description, c.position, c.created_at
            FROM dbo.blog_categories c ORDER BY c.position, c.name;
            """, null);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<Category>();
        while (await reader.ReadAsync(ct)) list.Add(ReadCategory(reader, true));
        return list;
    }

    private static async Task<IResult> ListBlogCategoriesRoute(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json((await ListCategories(db, ct)).Select(c => CategoryJson(c) as object));
    }

    private static async Task<IResult> CreateBlogCategory(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var name = RequiredName(json, "name", 60, "A category needs a name").Trim();
        await using var db = await database.OpenAsync(ct);
        var slug = await ResolveSlug(OptText(json, "slug", 80), IsTaken(db, "dbo.blog_categories", "slug", null, ct))
            ?? await UniqueSlug(name, "category", IsTaken(db, "dbo.blog_categories", "slug", null, ct));
        var position = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.blog_categories;", null).ExecuteScalarAsync(ct));
        var category = new Category(snowflakes.Next(), name, slug, (OptText(json, "description", 300) ?? "").Trim(), position, DateTime.UtcNow, 0);
        await using (var insert = AccountSql.Command(db, "INSERT dbo.blog_categories (id,name,slug,description,position,created_at) VALUES (@id,@name,@slug,@description,@position,@created);", null,
            ("id", category.Id), ("name", category.Name), ("slug", category.Slug), ("description", category.Description), ("position", category.Position), ("created", category.CreatedAt)))
            await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(CategoryJson(category), statusCode: 201);
    });

    private static async Task<IResult> ReorderBlogCategories(JsonElement body, SpacebarDatabase database, CancellationToken ct) => await Site(async () =>
    {
        var ids = OrderIds(AdminPublishing.ObjectBody(body));
        await using var db = await database.OpenAsync(ct);
        await ApplyOrder(db, "dbo.blog_categories", ids, ct);
        return Results.Json((await ListCategories(db, ct)).Select(c => CategoryJson(c) as object));
    });

    private static async Task<IResult> UpdateBlogCategory(long id, JsonElement body, SpacebarDatabase database, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        var category = (await ListCategories(db, ct)).SingleOrDefault(c => c.Id == id) ?? throw Missing("Unknown blog category");
        var name = json["name"] is { } ? RequiredName(json, "name", 60, "A category needs a name").Trim() : category.Name;
        var slug = await ResolvePatchSlug(json, OptText(json, "slug", 80), name, IsTaken(db, "dbo.blog_categories", "slug", id, ct)) ?? category.Slug;
        var description = json.ContainsKey("description") ? (OptText(json, "description", 300) ?? "").Trim() : category.Description;
        await using (var update = AccountSql.Command(db, "UPDATE dbo.blog_categories SET name=@name, slug=@slug, description=@description WHERE id=@id;", null,
            ("name", name), ("slug", slug), ("description", description), ("id", id)))
            await update.ExecuteNonQueryAsync(ct);
        var posts = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.blog_posts WHERE category_id=@id;", null, ("id", id)).ExecuteScalarAsync(ct));
        return Results.Json(CategoryJson(category with { Name = name, Slug = slug, Description = description, Posts = posts }));
    });

    private static async Task<IResult> DeleteBlogCategory(long id, SpacebarDatabase database, CancellationToken ct) => await Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var found = await AccountSql.Command(db, "SELECT 1 FROM dbo.blog_categories WITH (UPDLOCK, HOLDLOCK) WHERE id=@id;", tx, ("id", id)).ExecuteScalarAsync(ct);
        if (found is null) { await tx.DisposeAsync(); throw Missing("Unknown blog category"); }
        // Posts stay and lose their category. The FK is ON DELETE SET NULL, but set it first exactly as upstream does
        // so the handler and the constraint agree even if the constraint is ever dropped.
        await AccountSql.Command(db, "UPDATE dbo.blog_posts SET category_id=NULL WHERE category_id=@id; DELETE dbo.blog_categories WHERE id=@id;", tx, ("id", id)).ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    });

    private static string RequiredName(JsonObject json, string key, int max, string missing)
    {
        var text = OptText(json, key, max);
        if (text is null || text.Trim().Length == 0) throw Bad(missing);
        return text;
    }

    /// <summary>True when `value` is already used in `table.column` by a row other than `except`.</summary>
    private static Func<string, Task<bool>> IsTaken(SqlConnection db, string table, string column, long? except, CancellationToken ct) => async value =>
        Convert.ToInt32(await AccountSql.Command(db, $"SELECT COUNT(*) FROM {table} WHERE {column}=@value AND (@except IS NULL OR id<>@except);", null, ("value", value), ("except", except)).ExecuteScalarAsync(ct)) > 0;

    /// <summary>
    /// siteAdmin.ts applyOrder: rows are sorted with the listed ids first (in list order), unlisted rows after them
    /// in their existing position order, and every row whose index changed is rewritten. `where` narrows the
    /// row set to one parent (a category's sections, a section's articles); `@parent` is its parameter value.
    /// </summary>
    internal static async Task ApplyOrder(SqlConnection db, string table, string[] ids, CancellationToken ct, string? where = null, long? parent = null)
    {
        // ids come from the request: parse defensively. A non-numeric, zero-padded or duplicate id must not
        // throw (that would be a 500); unparseable ones simply take no part in the ordering.
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < ids.Length; index++) order.TryAdd(ids[index], index);
        var rows = new List<(long Id, int Position)>();
        await using (var select = where is null
            ? AccountSql.Command(db, $"SELECT id,position FROM {table};", null)
            : AccountSql.Command(db, $"SELECT id,position FROM {table} WHERE {where};", null, ("parent", parent)))
        {
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetInt32(1)));
        }
        int Rank((long Id, int Position) row)
        {
            var key = row.Id.ToString(CultureInfo.InvariantCulture);
            return order.TryGetValue(key, out var index) ? index : ids.Length + row.Position;
        }
        var sorted = rows.OrderBy(Rank).ToList();
        for (var index = 0; index < sorted.Count; index++)
        {
            if (sorted[index].Position == index) continue;
            await using var update = AccountSql.Command(db, $"UPDATE {table} SET position=@position WHERE id=@id;", null, ("position", index), ("id", sorted[index].Id));
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// The first id of a reorder request, as a positive snowflake. A malformed id yields null so the caller
    /// can answer "Unknown ..." (400) instead of failing.
    /// </summary>
    internal static long? FirstId(string[] ids) =>
        long.TryParse(ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    // ========================================================================
    // Blog posts
    // ========================================================================
    private sealed record Post(long Id, string Title, string Slug, string Excerpt, string Body, string? CoverImage, long? CategoryId, string AuthorName,
        bool Published, DateTime? PublishedAt, bool Featured, DateTime CreatedAt, DateTime UpdatedAt);

    private static readonly string[] PostColumns = ["id", "title", "slug", "excerpt", "body", "cover_image", "category_id", "author_name", "published", "published_at", "featured", "created_at", "updated_at"];
    private const string PostSelect = "id,title,slug,excerpt,body,cover_image,category_id,author_name,published,published_at,featured,created_at,updated_at";

    private static Post ReadPost(SqlDataReader reader) => new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.GetString(7), reader.GetBoolean(8),
        reader.IsDBNull(9) ? null : reader.GetDateTime(9), reader.GetBoolean(10), reader.GetDateTime(11), reader.GetDateTime(12));

    private static object PostJson(Post post, bool withBody, InstanceSettings settings) => new
    {
        id = AccountSql.Id(post.Id), title = post.Title, slug = post.Slug, excerpt = post.Excerpt,
        body = withBody ? post.Body : null, cover_image = post.CoverImage, cover_image_url = post.CoverImage is { } cover ? SiteImageUrl(cover, settings.Cdn) : null,
        category_id = post.CategoryId is { } category ? AccountSql.Id(category) : null, author_name = post.AuthorName, published = post.Published,
        published_at = post.PublishedAt is { } at ? UtcIso(at) : null, featured = post.Featured, created_at = UtcIso(post.CreatedAt), updated_at = UtcIso(post.UpdatedAt),
        url = $"/blog/{post.Slug}",
    };

    /// <summary>Upstream serializeBlogPost omits `body` entirely unless withBody is set.</summary>
    private static JsonObject PostDictionary(Post post, bool withBody, InstanceSettings settings)
    {
        var json = JsonSerializer.SerializeToNode(PostJson(post, withBody, settings))!.AsObject();
        if (!withBody) json.Remove("body");
        return json;
    }

    private static async Task<Post?> FindPost(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, $"SELECT {PostSelect} FROM dbo.blog_posts WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadPost(reader) : null;
    }

    private static async Task<IResult> ListBlogPosts(HttpRequest request, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        var limit = PageNumber(request.Query["limit"], 100, 1, 200);
        var offset = PageNumber(request.Query["offset"], 0, 0, int.MaxValue);
        await using var db = await database.OpenAsync(ct);
        var total = Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.blog_posts;", null).ExecuteScalarAsync(ct));
        await using var cmd = AccountSql.Command(db, """
            SELECT id,title,slug,excerpt,cover_image,category_id,author_name,published,published_at,featured,created_at,updated_at
            FROM dbo.blog_posts ORDER BY created_at DESC, id DESC OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;
            """, null, ("offset", offset), ("limit", limit));
        var posts = new List<Post>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            posts.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), "", reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetString(6), reader.GetBoolean(7), reader.IsDBNull(8) ? null : reader.GetDateTime(8),
                reader.GetBoolean(9), reader.GetDateTime(10), reader.GetDateTime(11)));
        return Results.Json(new { total, posts = posts.Select(p => PostDictionary(p, false, settings)).ToList() });
    }

    private static int PageNumber(string value, int fallback, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Clamp(number, min, max) : fallback;

    private static async Task<bool> CategoryExists(SqlConnection db, long? id, CancellationToken ct) =>
        id is null || Convert.ToInt32(await AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.blog_categories WHERE id=@id;", null, ("id", id.Value)).ExecuteScalarAsync(ct)) == 1;

    private static async Task<IResult> CreateBlogPost(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var title = RequiredName(json, "title", 200, "A post needs a title").Trim();
        await using var db = await database.OpenAsync(ct);
        var categoryId = json["category_id"] is { } c && c.GetValueKind() != JsonValueKind.Null && Str(c).Length > 0 ? Id(c, "category_id") : (long?)null;
        if (!await CategoryExists(db, categoryId, ct)) throw Bad("Unknown blog category");
        var published = OptBool(json, "published") ?? false;
        var now = DateTime.UtcNow;
        var slug = await ResolveSlug(OptText(json, "slug", 80), IsTaken(db, "dbo.blog_posts", "slug", null, ct))
            ?? await UniqueSlug(title, "post", IsTaken(db, "dbo.blog_posts", "slug", null, ct));
        var publishedAt = ParseOptionalDate(json, "published_at") ?? (published ? now : null);
        var post = new Post(snowflakes.Next(), title, slug, (OptText(json, "excerpt", 500) ?? "").Trim(), OptText(json, "body", 100000) ?? "", SiteImageField(json, "cover_image"),
            categoryId, (OptText(json, "author_name", 80) ?? "").Trim(), published, publishedAt, OptBool(json, "featured") ?? false, now, now);
        await using (var insert = AccountSql.Command(db, """
            INSERT dbo.blog_posts (id,title,slug,excerpt,body,cover_image,category_id,author_name,published,published_at,featured,created_at,updated_at)
            VALUES (@id,@title,@slug,@excerpt,@body,@cover,@category,@author,@published,@publishedAt,@featured,@created,@updated);
            """, null, ("id", post.Id), ("title", post.Title), ("slug", post.Slug), ("excerpt", post.Excerpt), ("body", post.Body), ("cover", post.CoverImage),
            ("category", post.CategoryId), ("author", post.AuthorName), ("published", post.Published), ("publishedAt", post.PublishedAt), ("featured", post.Featured),
            ("created", post.CreatedAt), ("updated", post.UpdatedAt)))
            await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(PostDictionary(post, true, settings), statusCode: 201);
    });

    private static async Task<IResult> GetBlogPost(long id, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        var post = await FindPost(db, id, ct) ?? throw Missing("Unknown blog post");
        return Results.Json(PostDictionary(post, true, settings));
    });

    private static async Task<IResult> UpdateBlogPost(long id, JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        var post = await FindPost(db, id, ct) ?? throw Missing("Unknown blog post");
        if (json["title"] is { } t && t.GetValueKind() != JsonValueKind.Null)
        {
            var title = RequiredName(json, "title", 200, "A post needs a title").Trim();
            if (title.Length == 0) throw Bad("A post needs a title");
            post = post with { Title = title };
        }
        var patchedSlug = await ResolvePatchSlug(json, OptText(json, "slug", 80), post.Title, IsTaken(db, "dbo.blog_posts", "slug", id, ct));
        if (patchedSlug is not null) post = post with { Slug = patchedSlug };
        if (json.ContainsKey("excerpt")) post = post with { Excerpt = (OptText(json, "excerpt", 500) ?? "").Trim() };
        if (json.ContainsKey("body")) post = post with { Body = OptText(json, "body", 100000) ?? "" };
        if (json.ContainsKey("cover_image")) post = post with { CoverImage = SiteImageField(json, "cover_image") };
        if (json["category_id"] is { } c)
        {
            var categoryId = c.GetValueKind() == JsonValueKind.Null || Str(c).Length == 0 ? (long?)null : Id(c, "category_id");
            if (!await CategoryExists(db, categoryId, ct)) throw Bad("Unknown blog category");
            post = post with { CategoryId = categoryId };
        }
        if (json.ContainsKey("author_name")) post = post with { AuthorName = (OptText(json, "author_name", 80) ?? "").Trim() };
        if (json.ContainsKey("featured")) post = post with { Featured = OptBool(json, "featured") ?? post.Featured };
        if (json.ContainsKey("published_at")) post = post with { PublishedAt = ParseOptionalDate(json, "published_at") };
        if (json.ContainsKey("published")) post = post with { Published = OptBool(json, "published") ?? post.Published };
        if (post.Published && post.PublishedAt is null) post = post with { PublishedAt = DateTime.UtcNow };
        post = post with { UpdatedAt = DateTime.UtcNow };
        await using (var update = AccountSql.Command(db, """
            UPDATE dbo.blog_posts SET title=@title, slug=@slug, excerpt=@excerpt, body=@body, cover_image=@cover, category_id=@category, author_name=@author,
                published=@published, published_at=@publishedAt, featured=@featured, updated_at=@updated WHERE id=@id;
            """, null, ("title", post.Title), ("slug", post.Slug), ("excerpt", post.Excerpt), ("body", post.Body), ("cover", post.CoverImage), ("category", post.CategoryId),
            ("author", post.AuthorName), ("published", post.Published), ("publishedAt", post.PublishedAt), ("featured", post.Featured), ("updated", post.UpdatedAt), ("id", id)))
            await update.ExecuteNonQueryAsync(ct);
        return Results.Json(PostDictionary(post, true, settings));
    });

    private static async Task<IResult> DeleteBlogPost(long id, SpacebarDatabase database, CancellationToken ct) => await Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        if (await AccountSql.Command(db, "DELETE dbo.blog_posts WHERE id=@id;", null, ("id", id)).ExecuteNonQueryAsync(ct) == 0) throw Missing("Unknown blog post");
        return Results.NoContent();
    });

    // ========================================================================
    // Changelogs
    // ========================================================================
    private sealed record Changelog(long Id, string Title, string Date, string Body, string? Image, string? Video, bool Published, bool ShowOnStartup, DateTime CreatedAt, DateTime UpdatedAt);
    private const string ChangelogSelect = "id,title,[date],body,image,youtube_video_id,published,show_on_startup,created_at,updated_at";

    private static Changelog ReadChangelog(SqlDataReader reader) => new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetDateTime(8), reader.GetDateTime(9));

    private static object ChangelogJson(Changelog c, InstanceSettings settings)
    {
        var today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new
        {
            id = AccountSql.Id(c.Id), title = c.Title, date = c.Date, body = c.Body, image = c.Image, image_url = c.Image is { } image ? SiteImageUrl(image, settings.Cdn) : null,
            youtube_video_id = c.Video, published = c.Published, scheduled = c.Published && string.CompareOrdinal(c.Date, today) > 0,
            show_on_startup = c.ShowOnStartup, created_at = UtcIso(c.CreatedAt), updated_at = UtcIso(c.UpdatedAt),
        };
    }

    private static readonly Regex DateRegex = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex YoutubeIdRegex = new(@"^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>changelogs.ts parseChangelogDate: a real YYYY-MM-DD calendar day.</summary>
    private static string? ParseChangelogDate(JsonObject body)
    {
        if (body["date"] is not { } node) return null;
        var value = OptText(body, "date", 10);
        if (string.IsNullOrEmpty(value)) return null;
        var valid = DateRegex.IsMatch(value) && DateTime.TryParseExact(value + "T00:00:00Z", "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed)
            && parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == value;
        if (!valid) throw Bad("Dates look like 2026-11-12");
        return value;
    }

    /// <summary>changelogs.ts parseYoutubeVideo: an 11-character id, a youtu.be/watch/shorts/embed URL, or blank.</summary>
    private static string? ParseYoutubeVideo(JsonObject body)
    {
        if (body["youtube_video_id"] is not { } node) return null;
        var text = (OptText(body, "youtube_video_id", 200) ?? "").Trim();
        if (text.Length == 0) return null;
        if (YoutubeIdRegex.IsMatch(text)) return text;
        if (Uri.TryCreate(text, UriKind.Absolute, out var url))
        {
            var host = Regex.Replace(url.Host.ToLowerInvariant(), @"^www\.|^m\.", "");
            string? id = host == "youtu.be" ? url.AbsolutePath.Trim('/')
                : host is "youtube.com" or "youtube-nocookie.com" ? QueryValue(url.Query, "v") ?? Regex.Match(url.AbsolutePath, @"^/(?:embed|shorts|live)/([^/]+)/?").Groups[1].Value
                : null;
            if (id is { Length: 11 } && YoutubeIdRegex.IsMatch(id)) return id;
        }
        throw Bad("Paste a YouTube link or an 11-character video id");
    }

    private static async Task<Changelog?> FindChangelog(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, $"SELECT {ChangelogSelect} FROM dbo.changelogs WHERE id=@id;", null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadChangelog(reader) : null;
    }

    private static async Task<IResult> ListChangelogs(SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, $"SELECT TOP (500) {ChangelogSelect} FROM dbo.changelogs ORDER BY [date] DESC, id DESC;", null);
        var list = new List<Changelog>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(ReadChangelog(reader));
        return Results.Json(list.Select(c => ChangelogJson(c, settings) as object).ToList());
    }

    private static async Task<IResult> CreateChangelog(JsonElement body, SpacebarDatabase database, SpacebarSnowflake snowflakes, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var image = SiteImageField(json, "image");
        var video = ParseYoutubeVideo(json);
        if (image is not null && video is not null) throw Bad("Pick an image or a video, not both");
        var now = DateTime.UtcNow;
        var changelog = new Changelog(snowflakes.Next(), RequiredName(json, "title", 200, "A changelog needs a title").Trim(),
            ParseChangelogDate(json) ?? now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), OptText(json, "body", 100000) ?? "", image, video,
            OptBool(json, "published") ?? false, OptBool(json, "show_on_startup") ?? true, now, now);
        await using var db = await database.OpenAsync(ct);
        await using (var insert = AccountSql.Command(db, """
            INSERT dbo.changelogs (id,title,[date],body,image,youtube_video_id,published,show_on_startup,created_at,updated_at)
            VALUES (@id,@title,@date,@body,@image,@video,@published,@startup,@created,@updated);
            """, null, ("id", changelog.Id), ("title", changelog.Title), ("date", changelog.Date), ("body", changelog.Body), ("image", changelog.Image), ("video", changelog.Video),
            ("published", changelog.Published), ("startup", changelog.ShowOnStartup), ("created", changelog.CreatedAt), ("updated", changelog.UpdatedAt)))
            await insert.ExecuteNonQueryAsync(ct);
        return Results.Json(ChangelogJson(changelog, settings), statusCode: 201);
    });

    private static async Task<IResult> GetChangelog(long id, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(ChangelogJson(await FindChangelog(db, id, ct) ?? throw Missing("Unknown changelog"), settings));
    });

    private static async Task<IResult> UpdateChangelog(long id, JsonElement body, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        await using var db = await database.OpenAsync(ct);
        var changelog = await FindChangelog(db, id, ct) ?? throw Missing("Unknown changelog");
        if (json["title"] is { } t && t.GetValueKind() != JsonValueKind.Null)
        {
            var title = RequiredName(json, "title", 200, "A changelog needs a title").Trim();
            if (title.Length == 0) throw Bad("A changelog needs a title");
            changelog = changelog with { Title = title };
        }
        if (ParseChangelogDate(json) is { } date) changelog = changelog with { Date = date };
        if (json.ContainsKey("body")) changelog = changelog with { Body = OptText(json, "body", 100000) ?? "" };
        if (json.ContainsKey("image")) changelog = changelog with { Image = SiteImageField(json, "image") };
        if (json.ContainsKey("youtube_video_id")) changelog = changelog with { Video = ParseYoutubeVideo(json) };
        if (changelog.Image is not null && changelog.Video is not null) throw Bad("Pick an image or a video, not both");
        if (json.ContainsKey("published")) changelog = changelog with { Published = OptBool(json, "published") ?? changelog.Published };
        if (json.ContainsKey("show_on_startup")) changelog = changelog with { ShowOnStartup = OptBool(json, "show_on_startup") ?? changelog.ShowOnStartup };
        changelog = changelog with { UpdatedAt = DateTime.UtcNow };
        await using (var update = AccountSql.Command(db, """
            UPDATE dbo.changelogs SET title=@title,[date]=@date,body=@body,image=@image,youtube_video_id=@video,published=@published,show_on_startup=@startup,updated_at=@updated WHERE id=@id;
            """, null, ("title", changelog.Title), ("date", changelog.Date), ("body", changelog.Body), ("image", changelog.Image), ("video", changelog.Video),
            ("published", changelog.Published), ("startup", changelog.ShowOnStartup), ("updated", changelog.UpdatedAt), ("id", id)))
            await update.ExecuteNonQueryAsync(ct);
        return Results.Json(ChangelogJson(changelog, settings));
    });

    private static async Task<IResult> DeleteChangelog(long id, SpacebarDatabase database, CancellationToken ct) => await Site(async () =>
    {
        await using var db = await database.OpenAsync(ct);
        if (await AccountSql.Command(db, "DELETE dbo.changelogs WHERE id=@id;", null, ("id", id)).ExecuteNonQueryAsync(ct) == 0) throw Missing("Unknown changelog");
        return Results.NoContent();
    });

    // ========================================================================
    // Site images + Markdown preview
    // ========================================================================

    /// <summary>Upstream CDN: the stored object key is "site-images/&lt;md5 of the bytes&gt;.&lt;ext&gt;" (src/cdn/routes/site-images.ts).</summary>
    internal const string SiteImagePrefix = "site-images/";

    /// <summary>
    /// POST /api/admin/site/images. Validates the data: URI against SITE_IMAGE_DATA_URI, sniffs the real image
    /// type from the bytes (never the declared MIME), and stores the object under the same content-addressed
    /// name the upstream CDN uses so public pages can link {cdn}/site-images/{file}.
    /// </summary>
    private static async Task<IResult> UploadSiteImage(JsonElement body, HttpContext http, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var image = OptText(json, "image", 10000000) ?? "";
        if (!SiteImageDataUri.IsMatch(image)) throw Bad("image must be a PNG, JPEG, WebP, AVIF or GIF data: URI");
        var comma = image.IndexOf(',');
        byte[] bytes;
        try { bytes = Convert.FromBase64String(image[(comma + 1)..]); } catch (FormatException) { throw Bad("image must be a PNG, JPEG, WebP, AVIF or GIF data: URI"); }
        var info = MediaContent.Detect(bytes);
        // MediaContent.Detect reports "video/mp4" for any ISO-BMFF "ftyp" box and "application/octet-stream"
        // when it recognises nothing, so an AVIF still image (which starts with ftyp) is sniffed here.
        var mime = info.Mime is "application/octet-stream" or "video/mp4" && IsAvif(bytes) ? "image/avif" : info.Mime;
        var extension = mime switch
        {
            "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/avif" => "avif", "image/gif" => "gif", _ => null,
        };
        // Content ID only (upstream CDN: md5 of the buffer); not used for authentication.
        var file = extension is null ? null : Convert.ToHexStringLower(MD5.HashData(bytes)) + "." + extension;
        if (file is null || !SiteImageFile.IsMatch(file)) throw Bad("The CDN refused the image");
        var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.Write(SiteImagePrefix + file, info.StripMetadata(bytes), ct);
        return Results.Json(new { id = file, url = SiteImageUrl(file, settings.Cdn) }, statusCode: 201);
    });

    /// <summary>An ISO-BMFF "ftyp" box whose major brand or compatible brands include avif/avis (a still or animated AVIF).</summary>
    private static bool IsAvif(byte[] b)
    {
        if (b.Length < 16 || !b.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return false;
        bool Brand(int at) => b.AsSpan(at, 4).SequenceEqual("avif"u8) || b.AsSpan(at, 4).SequenceEqual("avis"u8);
        if (Brand(8)) return true;
        for (var at = 16; at + 4 <= Math.Min(b.Length, 64); at += 4)
            if (Brand(at)) return true;
        return false;
    }

    /// <summary>First value of `key` in a URL query string, decoded; null when absent.</summary>
    private static string? QueryValue(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]).Equals(key, StringComparison.OrdinalIgnoreCase))
                return parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "";
        }
        return null;
    }

    private static async Task<IResult> PreviewMarkdown(JsonElement body, InstanceSettings settings, CancellationToken ct) => await Site(async () =>
    {
        var json = AdminPublishing.ObjectBody(body);
        var markdown = json["markdown"] is { } node && node.GetValueKind() == JsonValueKind.String ? OptText(node, "markdown", 100000) : null;
        if (markdown is null) throw Bad("markdown must be a string");
        return Results.Json(new { html = RenderSiteMarkdown(markdown, settings.Name, SiteImageOrigins(settings)) });
    });
}
