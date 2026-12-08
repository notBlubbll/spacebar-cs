// SPDX-License-Identifier: AGPL-3.0-or-later
// Public help-centre pages served to browsers outside /api (discord-oss
// 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes_toplevel/support.ts and the support half of
// src/api/util/utility/sitePages.ts): authenticated "never", so no session is needed.
//   GET  /support                         home: categories with published-article counts + promoted articles
//   GET  /support/search?q=               search published articles (title/body), promoted first
//   GET  /support/categories/{slug}       one category: its sections and their published articles
//   GET  /support/articles/{slug}         one published article, Markdown rendered, with the vote form
//   POST /support/articles/{slug}/vote    ?helpful=yes|no: count the vote, set the vote cookie, 303 back
//
// Content comes from dbo.help_categories / help_sections / help_articles (Database/0024_publishing_help.sql),
// authored through Admin/AdminHelp.cs. The page shell and Markdown helpers are shared with
// Community/PublicBlog.cs.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class PublicSupport
{
    public static void MapPublicSupport(this WebApplication app)
    {
        // Literal routes before the parameterised ones, so "search" is never treated as a category slug.
        app.MapGet("/support/search", SearchRoute);
        app.MapGet("/support/categories/{slug}", CategoryRoute);
        app.MapGet("/support/articles/{slug}", ArticleRoute);
        app.MapPost("/support/articles/{slug}/vote", Vote);
        app.MapGet("/support", HomeRoute);
    }

    internal const string VoteCookie = "help_votes";
    private const int VotesPerHour = 30;
    private const int SearchResults = 50;
    private const int SidebarArticles = 10;
    private const int RelatedArticles = 5;

    // ---- row types -------------------------------------------------------------------------
    private sealed record Category(long Id, string Name, string Slug, string Description, string Icon, string? IconImage);
    private sealed record Section(long Id, long CategoryId, string Name);
    private sealed record Article(long Id, long SectionId, string Title, string Slug, string Body, bool Published, bool Promoted, int HelpfulYes, int HelpfulNo, DateTime UpdatedAt);

    private const string ArticleColumns = "id,section_id,title,slug,body,published,promoted,helpful_yes,helpful_no,updated_at";
    private static Article ReadArticle(SqlDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6), r.GetInt32(7), r.GetInt32(8), r.GetDateTime(9));

    private static async Task<List<T>> Rows<T>(SqlConnection db, string sql, Func<SqlDataReader, T> read, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, null, args);
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(read(reader));
        return rows;
    }

    private static string Text(InstanceSettings settings, string text) => AdminPublishing.EscapeMarkup(text).Replace("{instance}", AdminPublishing.EscapeMarkup(settings.Name), StringComparison.Ordinal);
    private static string PlainText(InstanceSettings settings, string text) => text.Replace("{instance}", settings.Name, StringComparison.Ordinal);
    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];

    private static string ArticleUrl(Article article) => "/support/articles/" + article.Slug;
    private static string CategoryUrl(Category category) => "/support/categories/" + category.Slug;

    private static string CategoryIcon(InstanceSettings settings, Category category) => category.IconImage is { } image
        ? $$"""<span class="category-art" aria-hidden="true"><img src="{{AdminPublishing.EscapeMarkup(AdminPublishing.SiteImageUrl(image, settings.Cdn))}}" alt="" loading="lazy"></span>"""
        : $$"""<span class="category-art" aria-hidden="true">{{AdminPublishing.EscapeMarkup(category.Icon.Trim().Length > 0 ? category.Icon : "\U0001F4D6")}}</span>""";

    private static string HelpTitle(InstanceSettings settings) => $"{settings.Name} Help Centre";

    private static string SupportHero(string title) =>
        $$"""<section class="hero help-hero"><div class="container"><h1 class="display">{{title}}</h1>{{PublicBlog.SearchForm()}}</div></section>""";

    private static string LikePattern(string query) => "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    // ---- GET /support ----------------------------------------------------------------------
    private static async Task<IResult> HomeRoute(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var categories = await Rows(db, "SELECT id,name,slug,description,icon,icon_image FROM dbo.help_categories ORDER BY position,name;",
            r => new Category(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ct);
        // Published-article count per category, summed over its sections.
        var counts = await Rows(db, """
            SELECT s.category_id, COUNT(*) FROM dbo.help_articles a JOIN dbo.help_sections s ON s.id=a.section_id
            WHERE a.published=1 GROUP BY s.category_id;
            """, r => (CategoryId: r.GetInt64(0), Count: Convert.ToInt32(r.GetValue(1))), ct);
        var promoted = await Rows(db, $"SELECT TOP (10) {ArticleColumns} FROM dbo.help_articles WHERE published=1 AND promoted=1 ORDER BY updated_at DESC;", ReadArticle, ct);

        var grid = categories.Count > 0
            ? $$"""<section class="container"><ul class="grid grid-3" style="list-style:none;padding:0">{{string.Concat(categories.Select(c =>
                {
                    var count = counts.Where(x => x.CategoryId == c.Id).Sum(x => x.Count);
                    return $$"""<li><a class="card" href="{{CategoryUrl(c)}}">{{CategoryIcon(settings, c)}}<span class="card-text"><h3>{{Text(settings, c.Name)}}</h3><p>{{Text(settings, c.Description)}}</p><small>{{count}} {{(count == 1 ? "article" : "articles")}}</small></span></a></li>""";
                }))}}</ul></section>"""
            : """<div class="container"><div class="empty-state">There's nothing in the help centre yet.</div></div>""";
        var popular = promoted.Count > 0
            ? $$"""<section class="container"><h2>Popular articles</h2><ul>{{string.Concat(promoted.Select(a => $$"""<li><a href="{{ArticleUrl(a)}}">{{Text(settings, a.Title)}}</a></li>"""))}}</ul></section>"""
            : "";
        var content = $$"""<section class="container"><h2>How can we help?</h2><p>{{Text(settings, "Guides for your account, encryption, notifications and servers on {instance}. Pick a topic or search for what you need.")}}</p></section>{{grid}}{{popular}}""";
        return PublicBlog.Page(PublicBlog.RenderPage(http, settings, "support", HelpTitle(settings),
            $"Guides and answers for {settings.Name}: accounts, encryption, notifications and servers.", "/support", SupportHero("Help Centre"), content));
    }

    // ---- GET /support/categories/{slug} ----------------------------------------------------
    private static async Task<IResult> CategoryRoute(string slug, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        slug = SlugParam(slug);
        var category = (await Rows(db, "SELECT id,name,slug,description,icon,icon_image FROM dbo.help_categories WHERE slug=@slug;",
            r => new Category(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ct, ("slug", slug))).FirstOrDefault();
        if (category is null) return PublicBlog.NotFoundPage(http, settings, "support", "That category doesn't exist.");
        var sections = await Rows(db, "SELECT id,category_id,name FROM dbo.help_sections WHERE category_id=@id ORDER BY position,name;",
            r => new Section(r.GetInt64(0), r.GetInt64(1), r.GetString(2)), ct, ("id", category.Id));
        var sectionIds = JsonSerializer.Serialize(sections.Select(s => s.Id).ToArray());
        var articles = sections.Count == 0 ? [] : await Rows(db, $"SELECT {ArticleColumns} FROM dbo.help_articles WHERE published=1 AND section_id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids)) ORDER BY position,title;",
            ReadArticle, ct, ("ids", sectionIds));
        var tree = new StringBuilder();
        foreach (var section in sections)
        {
            var list = articles.Where(a => a.SectionId == section.Id).ToList();
            if (list.Count == 0) continue;
            var items = string.Concat(list.Select(a =>
                $$"""<li>{{(a.Promoted ? """<span class="promoted-mark" role="img" aria-label="Popular">★</span> """ : "")}}<a href="{{ArticleUrl(a)}}">{{Text(settings, a.Title)}}</a></li>"""));
            tree.Append($$"""<section id="section-{{section.Id}}" aria-labelledby="section-title-{{section.Id}}"><h2 id="section-title-{{section.Id}}">{{Text(settings, section.Name)}}</h2><ul>{{items}}</ul></section>""");
        }
        var description = category.Description.Trim().Length > 0 ? $"<p>{Text(settings, category.Description)}</p>" : "";
        var content = $$"""<div class="container"><div class="sub-nav">{{PublicBlog.Crumbs(("Help Centre", "/support"), (Text(settings, category.Name), null))}}{{PublicBlog.SearchForm()}}</div><header><h1>{{Text(settings, category.Name)}}</h1>{{description}}</header>{{(tree.Length > 0 ? $"""<div class="section-tree">{tree}</div>""" : """<div class="empty-state">There are no articles here yet.</div>""")}}</div>""";
        return PublicBlog.Page(PublicBlog.RenderPage(http, settings, "support", $"{PlainText(settings, category.Name)} | {HelpTitle(settings)}",
            category.Description.Trim().Length > 0 ? PlainText(settings, category.Description) : $"Help articles about {PlainText(settings, category.Name)}.", CategoryUrl(category), "", content));
    }

    private static string SlugParam(string slug)
    {
        slug = slug.ToLowerInvariant();
        return AdminPublishing.IsSlug(slug) ? slug : "-";
    }

    // ---- GET /support/articles/{slug} ------------------------------------------------------
    private static async Task<IResult> ArticleRoute(string slug, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        slug = SlugParam(slug);
        await using var db = await database.OpenAsync(ct);
        var article = (await Rows(db, $"SELECT TOP (1) id FROM dbo.help_articles WHERE slug=@slug AND published=1;", r => r.GetInt64(0), ct, ("slug", slug))).FirstOrDefault();
        var voted = article != 0 && VotedArticles(http.Request.Cookies[VoteCookie]).Contains(article);
        return await ArticlePage(http, db, settings, slug, voted);
    }

    /// <summary>
    /// support.ts votedArticles: the ids in the help_votes cookie ("1.2.3"). Request.Cookies already
    /// decoded the value, so a bare "1.2.3" is the normal input; a raw "help_votes=1.2.3; other=x"
    /// header (what the upstream parser reads) is accepted too.
    /// </summary>
    internal static HashSet<long> VotedArticles(string? header)
    {
        var result = new HashSet<long>();
        var raw = header ?? "";
        var named = raw.Split(';').Select(part => part.Trim()).FirstOrDefault(part => part.StartsWith(VoteCookie + "=", StringComparison.Ordinal));
        var value = named is null ? raw : named[(VoteCookie.Length + 1)..];
        foreach (var id in value.Split('.', StringSplitOptions.RemoveEmptyEntries))
            // Upstream's regex allows up to 20 digits, which overflows a 64-bit id: ignore anything unparseable
            // rather than letting a hand-crafted cookie turn the page into a 500.
            if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) result.Add(parsed);
        return result;
    }

    /// <summary>supportArticlePage: the article, a sidebar of its section, and related articles.</summary>
    private static async Task<IResult> ArticlePage(HttpContext http, SqlConnection db, InstanceSettings settings, string slug, bool voted)
    {
        var article = (await Rows(db, $"SELECT TOP (1) {ArticleColumns} FROM dbo.help_articles WHERE slug=@slug AND published=1;", ReadArticle, http.RequestAborted, ("slug", slug))).FirstOrDefault();
        if (article is null) return PublicBlog.NotFoundPage(http, settings, "support", "This article doesn't exist or hasn't been published yet.");
        var section = (await Rows(db, "SELECT id,category_id,name FROM dbo.help_sections WHERE id=@id;", r => new Section(r.GetInt64(0), r.GetInt64(1), r.GetString(2)), http.RequestAborted, ("id", article.SectionId))).FirstOrDefault();
        if (section is null) return PublicBlog.NotFoundPage(http, settings, "support", "This article doesn't exist or hasn't been published yet.");
        var category = (await Rows(db, "SELECT id,name,slug,description,icon,icon_image FROM dbo.help_categories WHERE id=@id;",
            r => new Category(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), http.RequestAborted, ("id", section.CategoryId))).FirstOrDefault();
        if (category is null) return PublicBlog.NotFoundPage(http, settings, "support", "This article doesn't exist or hasn't been published yet.");

        // Sidebar: this section's published articles (10), always including the current one.
        var siblings = await Rows(db, $"SELECT TOP ({SidebarArticles + 1}) {ArticleColumns} FROM dbo.help_articles WHERE section_id=@id AND published=1 ORDER BY position,title;", ReadArticle, http.RequestAborted, ("id", section.Id));
        var sidebarList = siblings.Take(SidebarArticles).ToList();
        if (!sidebarList.Any(a => a.Id == article.Id)) sidebarList.Add(article);
        var sectionLinks = new StringBuilder();
        foreach (var entry in sidebarList)
            sectionLinks.Append($$"""<li><a href="{{ArticleUrl(entry)}}"{{(entry.Id == article.Id ? " aria-current=\"page\"" : "")}}>{{Text(settings, entry.Title)}}</a></li>""");
        if (siblings.Count > SidebarArticles) sectionLinks.Append($$"""<a class="see-all" href="{{CategoryUrl(category)}}#section-{{section.Id}}">See more</a>""");
        var sidebar = $$"""<aside class="sidebar" aria-labelledby="sidebar-title"><span class="sidebar-title" id="sidebar-title">Articles in this section</span><ul>{{sectionLinks}}</ul></aside>""";

        // Related: published articles from the category's OTHER sections, then promoted ones, up to five.
        var shown = sidebarList.Select(a => a.Id).ToHashSet();
        var nearby = await Rows(db, $"SELECT TOP ({RelatedArticles}) {ArticleColumns} FROM dbo.help_articles WHERE published=1 AND section_id IN (SELECT id FROM dbo.help_sections WHERE category_id=@category AND id<>@section) ORDER BY position,title;",
            ReadArticle, http.RequestAborted, ("category", category.Id), ("section", section.Id));
        var popular = nearby.Count < RelatedArticles
            ? await Rows(db, $"SELECT TOP ({RelatedArticles + shown.Count}) {ArticleColumns} FROM dbo.help_articles WHERE published=1 AND promoted=1 ORDER BY updated_at DESC;", ReadArticle, http.RequestAborted)
            : [];
        var related = nearby.Concat(popular.Where(p => !shown.Contains(p.Id) && !nearby.Any(n => n.Id == p.Id))).Take(RelatedArticles).ToList();

        var total = article.HelpfulYes + article.HelpfulNo;
        var votes = $$"""<section class="votes" id="feedback" aria-labelledby="feedback-title"><h2 id="feedback-title">Was this article helpful?</h2>{{(voted ? "<p>Thanks for your feedback.</p>"
            : $$"""<form method="post" action="{{ArticleUrl(article)}}/vote"><button type="submit" name="helpful" value="yes" formaction="{{ArticleUrl(article)}}/vote?helpful=yes">Yes</button><button type="submit" name="helpful" value="no" formaction="{{ArticleUrl(article)}}/vote?helpful=no">No</button></form>""")}}{{(total > 0 ? $"<small>{article.HelpfulYes} out of {total} found this helpful</small>" : "")}}</section>""";
        var email = settings.Get("CorrespondenceEmail")?.Trim();
        var instanceHtml = AdminPublishing.EscapeMarkup(settings.Name);
        var moreHelp = email is { Length: > 0 }
            ? $"""<p class="more-help">Have more questions? <a href="mailto:{AdminPublishing.EscapeMarkup(email)}">Contact the people who run {instanceHtml}</a></p>"""
            : """<p class="more-help">Have more questions? <a href="/support">Browse the help centre</a></p>""";
        var relatedList = related.Count > 0
            ? $$"""<div class="related-help"><section aria-labelledby="related-help-title"><h2 id="related-help-title">Related articles</h2><ul>{{string.Concat(related.Select(a => $$"""<li><a href="{{ArticleUrl(a)}}">{{Text(settings, a.Title)}}</a></li>"""))}}</ul></section></div>"""
            : "";
        var body = AdminPublishing.RenderSiteMarkdown(article.Body, settings.Name, AdminPublishing.SiteImageOrigins(settings));
        var content = $$"""<div class="container"><div class="article-layout">{{sidebar}}<article class="article"><div class="sub-nav">{{PublicBlog.Crumbs(("Help Centre", "/support"), (Text(settings, category.Name), CategoryUrl(category)), (Text(settings, section.Name), $"{CategoryUrl(category)}#section-{section.Id}"))}}{{PublicBlog.SearchForm()}}</div><header class="article-header"><h1>{{Text(settings, article.Title)}}</h1><div class="article-meta"><span class="article-author">{{PublicBlog.BrandIcon(settings)}}<span>{{instanceHtml}}</span></span><p class="article-date"><time datetime="{{AdminPublishing.UtcIso(article.UpdatedAt)}}">{{AdminPublishing.FormatDate(article.UpdatedAt)}}</time> · Updated</p></div></header><div class="prose">{{body}}</div>{{votes}}{{moreHelp}}{{relatedList}}</article></div></div>""";
        return PublicBlog.Page(PublicBlog.RenderPage(http, settings, "support", $"{PlainText(settings, article.Title)} | {HelpTitle(settings)}",
            PlainText(settings, Clip(AdminPublishing.MarkdownText(article.Body), 220)), ArticleUrl(article), "", content));
    }

    // ---- GET /support/search ---------------------------------------------------------------
    private static async Task<IResult> SearchRoute(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var query = http.Request.Query.TryGetValue("q", out var raw) ? Clip(raw.ToString(), PublicBlog.SearchQueryMax).Trim() : "";
        var results = query.Length == 0 ? [] : await Rows(db, """
            SELECT TOP (50) id,section_id,title,slug,body,published,promoted,helpful_yes,helpful_no,updated_at FROM dbo.help_articles
            WHERE published=1 AND (title COLLATE Latin1_General_100_CI_AS LIKE @pattern ESCAPE '\' OR body COLLATE Latin1_General_100_CI_AS LIKE @pattern ESCAPE '\')
            ORDER BY promoted DESC, updated_at DESC;
            """, ReadArticle, ct, ("pattern", LikePattern(query)));
        var sectionIds = JsonSerializer.Serialize(results.Select(a => a.SectionId).Distinct().ToArray());
        var sections = results.Count == 0 ? [] : await Rows(db, "SELECT id,category_id,name FROM dbo.help_sections WHERE id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));",
            r => new Section(r.GetInt64(0), r.GetInt64(1), r.GetString(2)), ct, ("ids", sectionIds));
        var categoryIds = JsonSerializer.Serialize(sections.Select(s => s.CategoryId).Distinct().ToArray());
        var categories = sections.Count == 0 ? [] : await Rows(db, "SELECT id,name,slug,description,icon,icon_image FROM dbo.help_categories WHERE id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));",
            r => new Category(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ct, ("ids", categoryIds));
        var rows = new StringBuilder();
        foreach (var article in results)
        {
            var section = sections.FirstOrDefault(s => s.Id == article.SectionId);
            var category = section is null ? null : categories.FirstOrDefault(c => c.Id == section.CategoryId);
            var pathLabel = string.Join(" › ", new[] { category?.Name, section?.Name }.Where(part => part is not null).Select(part => Text(settings, part!)));
            // highlight() wraps each piece in instanceText, which substitutes {instance}. Substituting first
            // would hide the token and shift the match window (and drop the <mark>) for a hit inside it.
            rows.Append($$"""<li><h2><a href="{{ArticleUrl(article)}}">{{Text(settings, article.Title)}}</a></h2>{{(pathLabel.Length > 0 ? $"""<span class="path">{pathLabel}</span>""" : "")}}<p>{{Highlight(settings, AdminPublishing.MarkdownText(article.Body), query)}}</p></li>""");
        }
        var shown = AdminPublishing.EscapeMarkup(query);
        var summary = query.Length == 0 ? "Type a word or two to search every published article."
            : results.Count > 0 ? $"{(results.Count == SearchResults ? $"The first {SearchResults}" : results.Count.ToString(CultureInfo.InvariantCulture))} {(results.Count == 1 ? "result" : "results")} for \u201c{shown}\u201d"
            : $"No articles match \u201c{shown}\u201d. Try fewer or different words.";
        var content = $$"""<div class="container"><div class="sub-nav">{{PublicBlog.Crumbs(("Help Centre", "/support"), ("Search results", null))}}{{PublicBlog.SearchForm(query, query.Length == 0)}}</div><header><h1>Search results</h1><p role="status">{{summary}}</p></header>{{(rows.Length > 0 ? $"""<ol class="results">{rows}</ol>""" : "")}}</div>""";
        return PublicBlog.Page(PublicBlog.RenderPage(http, settings, "support", $"{(query.Length > 0 ? query + " | " : "")}Search | {HelpTitle(settings)}",
            $"Search the {settings.Name} help centre.", "/support/search", "", content));
    }

    /// <summary>sitePages.ts highlight: a ~220-character window around the first match, with the match in &lt;mark&gt;.</summary>
    private static string Highlight(InstanceSettings settings, string text, string query)
    {
        var index = query.Length == 0 ? -1 : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var start = index < 0 ? 0 : Math.Max(0, index - 80);
        var snippet = Clip(text[start..], 220);
        var prefix = start > 0 ? "\u2026" : "";
        var suffix = start + 220 < text.Length ? "\u2026" : "";
        if (index < 0 || query.Length == 0) return prefix + Text(settings, snippet) + suffix;
        var local = index - start;
        return $"{prefix}{Text(settings, snippet[..local])}<mark>{Text(settings, Clip(snippet[local..], query.Length))}</mark>{Text(settings, snippet[(local + query.Length)..])}{suffix}";
    }

    // ---- POST /support/articles/{slug}/vote ------------------------------------------------
    /// <summary>
    /// Records a yes/no vote once per article per browser (help_votes cookie), at most 30 votes an hour per
    /// client address, then redirects (303) back to the article. An unknown article is a plain-text 404.
    /// </summary>
    private static async Task<IResult> Vote(string slug, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        slug = SlugParam(slug);
        await using var db = await database.OpenAsync(ct);
        var article = (await Rows(db, "SELECT TOP (1) id,slug FROM dbo.help_articles WHERE slug=@slug AND published=1;", r => (Id: r.GetInt64(0), Slug: r.GetString(1)), ct, ("slug", slug))).FirstOrDefault();
        if (article == default) return Results.Text("This article doesn't exist.", "text/plain", statusCode: 404);
        var helpful = http.Request.Query["helpful"].ToString() switch { "yes" => true, "no" => false, _ => (bool?)null };
        var voted = VotedArticles(http.Request.Cookies[VoteCookie]);
        if (helpful is { } vote && !voted.Contains(article.Id))
        {
            // Upstream hashes the voter address before using it as a rate-limit key; never store the raw address.
            var address = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var voter = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("help-vote:" + address)));
            if (await RateLimitReserve(db, voter, ct))
            {
                await using var update = AccountSql.Command(db, helpful.Value
                    ? "UPDATE dbo.help_articles SET helpful_yes=helpful_yes+1 WHERE id=@id;"
                    : "UPDATE dbo.help_articles SET helpful_no=helpful_no+1 WHERE id=@id;", null, ("id", article.Id));
                await update.ExecuteNonQueryAsync(ct);
            }
            voted.Add(article.Id);
            http.Response.Cookies.Append(VoteCookie, string.Join('.', voted.Select(id => id.ToString(CultureInfo.InvariantCulture)).TakeLast(100)),
                new CookieOptions { Path = "/support", MaxAge = TimeSpan.FromDays(365), HttpOnly = true, SameSite = SameSiteMode.Lax });
        }
        // support.ts res.redirect(303): See Other, so a browser follows with GET.
        // Results.Redirect only emits 302 or 307, never 303.
        http.Response.Headers.Location = $"/support/articles/{article.Slug}#feedback";
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    /// <summary>
    /// A small fixed-window limiter: `bucket` is the hashed voter, the window key the current hour. Admits
    /// at most `VotesPerHour` votes; the single UPDATE...OUTPUT is atomic, so concurrent votes cannot exceed it.
    /// </summary>
    private static async Task<bool> RateLimitReserve(SqlConnection db, string voter, CancellationToken ct)
    {
        // One row per voter-hour; the key is a SHA-256 of voter+hour so no address is stored.
        var hour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(voter + ":" + hour.ToString(CultureInfo.InvariantCulture))));
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.help_vote_limits WITH (HOLDLOCK) AS target USING (SELECT @key AS [key]) AS source ON target.[key]=source.[key]
            WHEN MATCHED AND target.[count] < @limit THEN UPDATE SET [count]=[count]+1, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT ([key],[count]) VALUES (@key,1) OUTPUT 1 AS admitted;
            """, null, ("key", key), ("limit", VotesPerHour));
        var admitted = await cmd.ExecuteScalarAsync(ct) is not null;
        if (admitted)
        {
            // Only the current hour can still be admitted to; older windows are dead. Prune on an admitted vote.
            await using var prune = AccountSql.Command(db, "DELETE dbo.help_vote_limits WHERE [key]<>@key AND updated_at<DATEADD(hour,-2,SYSUTCDATETIME());", null, ("key", key));
            await prune.ExecuteNonQueryAsync(ct);
        }
        return admitted;
    }
}
