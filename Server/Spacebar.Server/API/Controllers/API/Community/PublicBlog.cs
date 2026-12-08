// SPDX-License-Identifier: AGPL-3.0-or-later
// Public blog pages served to browsers outside /api (discord-oss
// 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes_toplevel/blog.ts and the blog half of
// src/api/util/utility/sitePages.ts): authenticated "never", so no session is needed.
//   GET /blog                      listing (page 1: featured + 13 posts; later pages: 12) or, with ?q=, search
//   GET /blog/feed.atom            Atom feed of the 30 newest published posts
//   GET /blog/category/{slug}      listing filtered to one category
//   GET /blog/{slug}               one published post, its Markdown rendered
//
// Content comes from dbo.blog_categories / dbo.blog_posts (Database/0024_publishing_help.sql), which
// staff author through Admin/AdminPublishing.cs. Only posts that are published and whose
// published_at has passed are shown, exactly like upstream's publishedWhere().
//
// Shared helpers (RenderSiteMarkdown, MarkdownText, EscapeMarkup, FormatDate, SiteImageUrl) live in
// Admin/AdminPublishing.cs; the page shell lives in this file and is reused by Community/PublicSupport.cs.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Primitives;

namespace Spacebar.Server;

public static partial class PublicBlog
{
    public static void MapPublicBlog(this WebApplication app)
    {
        // Longest literal routes first so /feed.atom can never be captured by /{slug}.
        app.MapGet("/blog/feed.atom", Feed);
        app.MapGet("/blog/category/{slug}", Category);
        app.MapGet("/blog/{slug}", Post);
        app.MapGet("/blog", Listing);
    }

    // ---- paging constants from sitePages.ts -------------------------------------------------
    private const int BlogFirstPage = 13;
    private const int BlogPageSize = 12;
    private const int BlogSearchResults = 48;
    private const int RelatedArticles = 5;
    internal const int SearchQueryMax = 100;

    internal static IResult Page(string html, int status = 200)
    {
        // Upstream sends every site page with Cache-Control: no-cache.
        return new HeaderResult(Results.Text(html, "text/html; charset=utf-8", statusCode: status), "no-cache");
    }

    /// <summary>Wraps an IResult to add a Cache-Control header without touching shared infrastructure.</summary>
    private sealed class HeaderResult(IResult inner, string cacheControl) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            http.Response.Headers.CacheControl = cacheControl;
            await inner.ExecuteAsync(http);
        }
    }

    private static int PageNumber(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page is >= 1 and <= 10000 ? page : 1;

    // ---- the page shell (sitePages.ts renderPage + brandPage) ------------------------------
    private const string Shell = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>__PAGE_TITLE__</title>
        <meta name="description" content="__META_DESCRIPTION__">
        __OPEN_GRAPH__
        __FEED_LINK__
        <style>
        :root{color-scheme:dark;--blurple:#5865f2;--night:#000105;--deep:#151b72;--dusk:#2c36b0;--lavender:#e0e3ff;--muted:#b5bac1;--ink:#2e3338;
        --display:"ABC Ginto Discord Nord","ABC Ginto Nord","gg sans","Noto Sans","Helvetica Neue",Helvetica,Arial,sans-serif;
        --text:"ABC Ginto Discord","gg sans","Noto Sans","Helvetica Neue",Helvetica,Arial,sans-serif;--mono:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}
        *{box-sizing:border-box}html{-webkit-font-smoothing:antialiased;-moz-osx-font-smoothing:grayscale}
        body{margin:0;overflow-x:clip;background:var(--night);color:#fff;font-family:var(--text);font-size:16px;line-height:1.5}
        a{color:inherit;text-decoration:none}a:hover{text-decoration:underline}
        .container{width:min(1120px,100% - 2rem);margin-inline:auto}
        header.site{position:sticky;top:0;z-index:5;background:rgba(0,1,5,.85);backdrop-filter:blur(12px);border-bottom:1px solid rgba(255,255,255,.08)}
        .nav{display:flex;align-items:center;gap:1rem;justify-content:space-between;padding:.75rem 0}
        .brand{display:flex;align-items:center;gap:.6rem;font-family:var(--display);font-weight:800;font-size:1.1rem}
        .brand-icon{width:28px;height:28px;border-radius:50%;background:var(--blurple);display:inline-flex;align-items:center;justify-content:center;color:#fff;font-weight:800}
        nav ul{display:flex;gap:1.25rem;list-style:none;margin:0;padding:0}
        nav a[aria-current=page]{color:#fff;font-weight:600}nav a{color:var(--muted)}
        .nav-cta{background:#fff;color:#000;padding:.45rem .9rem;border-radius:2rem;font-weight:600;font-size:.9rem}
        main{min-height:60vh}h1,h2,h3{font-family:var(--display);line-height:1.15;margin:0 0 .6rem}
        .display{font-size:clamp(2.2rem,5vw,3.6rem);font-weight:800}
        .hero{background:linear-gradient(135deg,var(--deep),var(--dusk) 55%,var(--blurple));padding:4.5rem 0;color:#fff}
        .hero p{max-width:60ch;color:var(--lavender)}
        .kicker{display:block;font-size:.8rem;text-transform:uppercase;letter-spacing:.08em;color:var(--muted);font-weight:700;margin-bottom:.3rem}
        .grid{display:grid;gap:1.25rem;margin:2rem 0}.grid-2{grid-template-columns:repeat(auto-fill,minmax(260px,1fr))}
        .grid-3{grid-template-columns:repeat(auto-fill,minmax(220px,1fr))}
        .card{display:flex;flex-direction:column;gap:.7rem;background:rgba(255,255,255,.04);border:1px solid rgba(255,255,255,.08);border-radius:.6rem;overflow:hidden;transition:transform .12s}
        .card:hover{text-decoration:none;transform:translateY(-2px)}
        .cover{display:block;aspect-ratio:2/1;background:var(--deep);overflow:hidden}.cover img{width:100%;height:100%;object-fit:cover;display:block}
        .cover-mark{display:flex;align-items:center;justify-content:center;height:100%}
        .card-text{padding:.25rem 1rem 1rem}.card-title{font-weight:700;font-size:1.05rem}
        .featured{display:grid;grid-template-columns:1.1fr 1fr;gap:1.5rem;align-items:center;margin-top:2rem}
        .featured-info h2{font-size:clamp(1.4rem,3vw,2.2rem)}
        .pill{display:inline-block;border:1px solid rgba(255,255,255,.25);padding:.45rem .95rem;border-radius:2rem;font-weight:600;font-size:.9rem}
        .pager{display:flex;gap:.8rem;flex-wrap:wrap;margin:1.5rem 0}
        .empty-state{padding:3rem 1rem;text-align:center;color:var(--muted)}
        .dock{position:sticky;top:4.2rem;z-index:4;background:rgba(0,1,5,.92);border-bottom:1px solid rgba(255,255,255,.08)}
        .dock-bar{display:flex;align-items:center;gap:1rem;padding:.6rem 0;flex-wrap:wrap}
        .dock-menu summary{list-style:none;cursor:pointer;font-weight:700;padding:.4rem .8rem;border:1px solid rgba(255,255,255,.15);border-radius:2rem}
        .dock-menu summary::-webkit-details-marker{display:none}
        .dock-list{display:flex;flex-wrap:wrap;gap:.4rem;padding:.6rem 0}
        .dock-list a{padding:.3rem .7rem;border-radius:2rem;color:var(--muted)}.dock-list a[aria-current=page]{background:var(--blurple);color:#fff}
        .dock-search{display:flex;align-items:center;gap:.4rem;margin-left:auto}
        .dock-search input,.search input{background:rgba(255,255,255,.08);border:1px solid rgba(255,255,255,.15);color:#fff;padding:.5rem .8rem;border-radius:2rem;font:inherit}
        .search{display:flex;align-items:center;gap:.5rem}
        .crumbs{display:flex;gap:.4rem;flex-wrap:wrap;list-style:none;margin:0;padding:0;font-size:.9rem;color:var(--muted)}
        .crumbs li+li::before{content:"/";margin-right:.4rem}
        .sub-nav{display:flex;justify-content:space-between;gap:1rem;align-items:center;padding:1rem 0;flex-wrap:wrap}
        .post-body{padding:2.5rem 0}.post-container{width:min(760px,100% - 2rem);margin-inline:auto}
        .post-head{background:linear-gradient(135deg,var(--deep),var(--dusk));padding:3rem 0}
        .post-title{margin:1.2rem 0 .8rem}.post-kicker{color:var(--lavender);font-weight:700;font-size:.85rem;text-transform:uppercase}
        .byline{display:flex;gap:1rem;align-items:center;color:var(--muted)}
        .byline-author{display:flex;align-items:center;gap:.5rem}
        .prose{line-height:1.7}.prose h2,.prose h3{margin-top:2rem}.prose pre{background:#0b0d12;border:1px solid rgba(255,255,255,.1);border-radius:.5rem;padding:1rem;overflow:auto}
        .prose code{font-family:var(--mono);font-size:.9em}.prose blockquote{border-left:4px solid var(--blurple);margin:1rem 0;padding:.2rem 1rem;color:var(--muted)}
        .prose img{max-width:100%;border-radius:.5rem}.prose a{color:var(--lavender)}.prose mark{background:var(--blurple);color:#fff}
        .post-end{margin:3rem 0;color:var(--muted)}.author-card{display:flex;gap:.9rem;align-items:center;margin-top:1rem}
        .author-card span{display:block;color:var(--muted);font-size:.9rem}
        .related{padding:2rem 0 4rem}
        footer.site{border-top:1px solid rgba(255,255,255,.08);padding:2rem 0;color:var(--muted);font-size:.9rem}
        footer ul{display:flex;gap:1.25rem;list-style:none;margin:0;padding:0;flex-wrap:wrap}
        .sr-only{position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0,0,0,0)}
        @media(max-width:760px){.featured{grid-template-columns:1fr}.nav nav{display:none}}
        </style>
        </head>
        <body class="__BODY_CLASS__">
        <header class="site"><div class="container nav"><a class="brand" href="/">__INSTANCE_LOGO__</a><nav aria-label="Site"><ul>__NAV_LINKS__</ul></nav><a class="nav-cta" href="/channels/@me">__NAV_ACTION__</a></div></header>
        __HERO__
        __DOCK__
        <main>__CONTENT__</main>
        <footer class="site"><div class="container"><ul><li><a href="/">Home</a></li><li><a href="/blog">Blog</a></li><li><a href="/support">Support</a></li>__CONTACT__</ul></div></footer>
        </body>
        </html>
        """;

    /// <summary>
    /// sitePages.ts renderPage: fill the shell with this page's title, description, Open Graph tags, feed link,
    /// body class, nav, hero, content and dock. Instance name and icon go through brandPage.
    /// </summary>
    internal static string RenderPage(HttpContext http, InstanceSettings settings, string section, string title, string description, string url,
        string hero, string content, string? dock = null, string? bodyClass = null, string? image = null, bool feed = false)
    {
        var origin = RequestOrigin(http, settings);
        var instance = AdminPublishing.EscapeMarkup(settings.Name);
        var desc = AdminPublishing.EscapeMarkup(description.Length > 300 ? description[..300] : description);
        var pageUrl = new Uri(new Uri(origin), url).AbsoluteUri;
        var imageUrl = new Uri(new Uri(origin), image ?? "/static/logo.png").AbsoluteUri;
        var openGraph = string.Join("\n    ",
        [
            $$"""<meta property="og:type" content="website">""",
            $$"""<meta property="og:site_name" content="{{instance}}">""",
            $$"""<meta property="og:title" content="{{AdminPublishing.EscapeMarkup(title)}}">""",
            $$"""<meta property="og:description" content="{{desc}}">""",
            $$"""<meta property="og:url" content="{{AdminPublishing.EscapeMarkup(pageUrl)}}">""",
            $$"""<meta property="og:image" content="{{AdminPublishing.EscapeMarkup(imageUrl)}}">""",
            $$"""<meta name="twitter:card" content="summary">""",
            $$"""<meta name="twitter:title" content="{{AdminPublishing.EscapeMarkup(title)}}">""",
            $$"""<meta name="twitter:description" content="{{desc}}">""",
            $$"""<meta name="twitter:image" content="{{AdminPublishing.EscapeMarkup(imageUrl)}}">""",
        ]);
        var feedLink = feed ? $$"""<link rel="alternate" type="application/atom+xml" title="{{instance}} Blog" href="/blog/feed.atom">""" : "";
        var nav = new[] { ("Home", "/", false), ("Blog", "/blog", section == "blog"), ("Support", "/support", section == "support") }
            .Select(link => link.Item3
                ? $$"""<li><a href="{{link.Item2}}" aria-current="page">{{link.Item1}}</a></li>"""
                : $$"""<li><a href="{{link.Item2}}">{{link.Item1}}</a></li>""")
            .ToList();
        var logo = $$"""<span class="brand-icon" aria-hidden="true">i</span><span>{{instance}}</span>""";
        var fill = new Dictionary<string, string>
        {
            ["__PAGE_TITLE__"] = AdminPublishing.EscapeMarkup(title), ["__META_DESCRIPTION__"] = desc, ["__OPEN_GRAPH__"] = openGraph,
            ["__FEED_LINK__"] = feedLink, ["__BODY_CLASS__"] = bodyClass is null ? section : $"{section} {bodyClass}",
            ["__NAV_LINKS__"] = string.Concat(nav), ["__NAV_ACTION__"] = $"Open {instance}", ["__INSTANCE_LOGO__"] = logo,
            ["__HERO__"] = hero, ["__CONTENT__"] = content, ["__DOCK__"] = dock ?? "",
            ["__CONTACT__"] = settings.Get("CorrespondenceEmail") is { Length: > 0 } email ? $$"""<li><a href="mailto:{{AdminPublishing.EscapeMarkup(email.Trim())}}">Contact</a></li>""" : "",
        };
        // One pass over the template, like upstream's single regex replace: a placeholder written inside
        // author text (a post body containing "__DOCK__") is never expanded into page chrome.
        return PlaceholderRegex.Replace(Shell, match => fill.TryGetValue(match.Value, out var value) ? value : match.Value);
    }

    private static readonly Regex PlaceholderRegex = new(@"__([A-Z_]+)__", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>OpenGraph.ts requestOrigin: the configured public API endpoint, else this request's own origin.</summary>
    internal static string RequestOrigin(HttpContext http, InstanceSettings settings)
    {
        var api = settings.Api;
        if (Uri.TryCreate(api, UriKind.Absolute, out var configured)) return configured.GetLeftPart(UriPartial.Authority);
        return $"{http.Request.Scheme}://{http.Request.Host}";
    }

    private static string EscapeAttribute(string text) => AdminPublishing.EscapeMarkup(text);

    // ---- data access -----------------------------------------------------------------------
    private sealed record PostRow(long Id, string Title, string Slug, string Excerpt, string Body, string? CoverImage, long? CategoryId, string AuthorName,
        DateTime? PublishedAt, DateTime UpdatedAt);
    private sealed record CategoryRow(long Id, string Name, string Slug, string Description);

    /// <summary>Upstream publishedWhere(): published and published_at <= now.</summary>
    private const string Published = "p.published=1 AND p.published_at<=SYSUTCDATETIME()";
    private const string PostFields = "p.id,p.title,p.slug,p.excerpt,p.body,p.cover_image,p.category_id,p.author_name,p.published_at,p.updated_at";

    private static PostRow ReadPost(SqlDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        r.IsDBNull(6) ? null : r.GetInt64(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.GetDateTime(9));

    // Callers pass either "" or a fragment that may start with " AND "; normalize so the
    // published predicate is never followed by a dangling/doubled AND.
    private static string Clause(string where)
    {
        where = where.Trim();
        if (where.StartsWith("AND ", StringComparison.OrdinalIgnoreCase)) where = where[4..].Trim();
        return where.Length == 0 ? Published : $"{Published} AND {where}";
    }

    private static async Task<List<PostRow>> Query(SqlConnection db, string where, string order, int take, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = AccountSql.Command(db, $"SELECT TOP ({take}) {PostFields} FROM dbo.blog_posts p WHERE {Clause(where)} ORDER BY {order};", null, args);
        var posts = new List<PostRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) posts.Add(ReadPost(reader));
        return posts;
    }

    /// <summary>Like <see cref="Query"/>, but paged with OFFSET/FETCH. SQL Server rejects TOP combined with OFFSET,
    /// so this must not go through the TOP(n) form.</summary>
    private static async Task<List<PostRow>> QueryPage(SqlConnection db, string where, string order, int skip, int take, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = AccountSql.Command(db, $"SELECT {PostFields} FROM dbo.blog_posts p WHERE {Clause(where)} ORDER BY {order} OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", null, [.. args, ("skip", skip), ("take", take)]);
        var posts = new List<PostRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) posts.Add(ReadPost(reader));
        return posts;
    }

    private static async Task<(List<CategoryRow> All, Dictionary<long, CategoryRow> ById)> Categories(SqlConnection db, CancellationToken ct)
    {
        var categories = new List<CategoryRow>();
        await using var cmd = AccountSql.Command(db, "SELECT id,name,slug,description FROM dbo.blog_categories ORDER BY position,name;", null);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) categories.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return (categories, categories.ToDictionary(c => c.Id));
    }

    /// <summary>sitePages.ts postExcerpt: the authored excerpt, else the first 220 characters of plain Markdown.</summary>
    private static string Excerpt(PostRow post) => post.Excerpt.Trim().Length > 0 ? post.Excerpt.Trim() : Clip(AdminPublishing.MarkdownText(post.Body), 220);

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>sitePages.ts instanceText: escape, then substitute {instance} with the escaped instance name.</summary>
    private static string Text(InstanceSettings settings, string text) => AdminPublishing.EscapeMarkup(text).Replace("{instance}", AdminPublishing.EscapeMarkup(settings.Name), StringComparison.Ordinal);
    private static string PlainText(InstanceSettings settings, string text) => text.Replace("{instance}", settings.Name, StringComparison.Ordinal);

    // ---- HTML fragments (sitePages.ts) ------------------------------------------------------
    private const string SearchIcon = """<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>""";
    private const string Chevron = """<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m7 10 5 5 5-5"/></svg>""";

    internal static string SearchForm(string query = "", bool autofocus = false) =>
        $$"""<form class="search" role="search" action="/support/search" method="get">{{SearchIcon}}<label class="sr-only" for="support-search">Search the help centre</label><input id="support-search" type="search" name="q" maxlength="{{SearchQueryMax}}" value="{{AdminPublishing.EscapeMarkup(query)}}" placeholder="Search" autocomplete="off"{{(autofocus ? " autofocus" : "")}}></form>""";

    private static string BlogSearchForm(string query) =>
        $$"""<form class="dock-search" role="search" action="/blog" method="get"><button type="submit" aria-label="Search">{{SearchIcon}}</button><label class="sr-only" for="blog-search">Search the blog</label><input id="blog-search" type="search" name="q" maxlength="{{SearchQueryMax}}" value="{{AdminPublishing.EscapeMarkup(query)}}" placeholder="Search..." autocomplete="off"></form>""";

    private static string DockMenu(string label, string navLabel, string links) =>
        $$"""<details class="dock-menu"><summary><span>{{label}}</span>{{Chevron}}</summary><nav class="dock-list" aria-label="{{navLabel}}">{{links}}</nav></details>""";

    private static string Dock(string menu, string query = "") =>
        $$"""<div class="dock"><div class="dock-bar">{{menu}}{{(menu.Length > 0 ? """<span class="dock-line" aria-hidden="true"></span>""" : "")}}{{BlogSearchForm(query)}}</div></div>""";

    /// <summary>Breadcrumbs: every item but the last is a link; the last is the current page.</summary>
    internal static string Crumbs(params (string Label, string? Href)[] items)
    {
        var parts = new List<string>();
        for (var i = 0; i < items.Length; i++)
            parts.Add(items[i].Href is { } href && i < items.Length - 1
                ? $$"""<li><a href="{{AdminPublishing.EscapeMarkup(href)}}">{{items[i].Label}}</a></li>"""
                : $$"""<li aria-current="page">{{items[i].Label}}</li>""");
        return $$"""<nav aria-label="Breadcrumbs"><ol class="crumbs">{{string.Concat(parts)}}</ol></nav>""";
    }

    internal static string BrandIcon(InstanceSettings settings) => $$"""<span class="brand-icon" aria-hidden="true">{{AdminPublishing.EscapeMarkup(settings.Name.Length > 0 ? settings.Name[..1].ToUpperInvariant() : "i")}}</span>""";

    private static string Cover(InstanceSettings settings, PostRow post, bool eager = false) => post.CoverImage is { } cover
        ? $$"""<span class="cover"><img class="cover-image" src="{{AdminPublishing.EscapeMarkup(AdminPublishing.SiteImageUrl(cover, settings.Cdn))}}" alt=""{{(eager ? "" : " loading=\"lazy\"")}} decoding="async"></span>"""
        : $$"""<span class="cover"><span class="cover-mark">{{BrandIcon(settings)}}</span></span>""";

    private static string Card(InstanceSettings settings, PostRow post, Dictionary<long, CategoryRow> categories)
    {
        var category = post.CategoryId is { } id ? categories.GetValueOrDefault(id) : null;
        var kicker = category is null ? "" : $"<span class=\"kicker\">{Text(settings, category.Name)}</span>";
        return $"<a class=\"card\" href=\"/blog/{AdminPublishing.EscapeMarkup(post.Slug)}\">{Cover(settings, post)}<span class=\"card-text\">{kicker}<span class=\"card-title\">{Text(settings, post.Title)}</span></span></a>";
    }

    private static string FeaturedCard(InstanceSettings settings, PostRow post, Dictionary<long, CategoryRow> categories)
    {
        var category = post.CategoryId is { } id ? categories.GetValueOrDefault(id) : null;
        var kicker = category is null ? "" : $"<span class=\"kicker\">{Text(settings, category.Name)}</span>";
        return $"<a class=\"featured\" href=\"/blog/{AdminPublishing.EscapeMarkup(post.Slug)}\">{Cover(settings, post, true)}<span class=\"featured-info\">{kicker}<h2>{Text(settings, post.Title)}</h2><p>{Text(settings, Excerpt(post))}</p></span></a>";
    }

    private static string CategoryMenu(InstanceSettings settings, List<CategoryRow> categories, CategoryRow? current)
    {
        var links = new StringBuilder();
        links.Append($$"""<a href="/blog"{{(current is null ? " aria-current=\"page\"" : "")}}><span>Featured</span></a>""");
        foreach (var category in categories)
            links.Append($$"""<a href="/blog/category/{{AdminPublishing.EscapeMarkup(category.Slug)}}"{{(category.Id == current?.Id ? " aria-current=\"page\"" : "")}}><span>{{Text(settings, category.Name)}}</span></a>""");
        return DockMenu(current is null ? "Featured" : Text(settings, current.Name), "Blog categories", links.ToString());
    }

    /// <summary>notFoundPage: a 404 page in the blog or support style, with a link back to that section.</summary>
    internal static IResult NotFoundPage(HttpContext http, InstanceSettings settings, string section, string message)
    {
        var blog = section == "blog";
        var title = blog ? "Post not found" : "Page not found";
        var back = blog ? """<a class="pill" href="/blog">Back to the blog</a>""" : """<a class="pill" href="/support">Back to the help centre</a>""";
        var name = AdminPublishing.EscapeMarkup(settings.Name);
        var hero = blog
            ? $$"""<section class="hero"><div class="container"><header><h1 class="display">{{title}}</h1><p>{{AdminPublishing.EscapeMarkup(message)}}</p></header><div class="pager">{{back}}</div></div></section>"""
            : "";
        var content = blog ? "" : $$"""<div class="help-page"><div class="sub-nav">{{SearchForm()}}</div><header><h1>{{title}}</h1><p>{{AdminPublishing.EscapeMarkup(message)}}</p></header><div class="pager">{{back}}</div></div>""";
        return Page(RenderPage(http, settings, section, blog ? $"{title} | {name} Blog" : $"{title} | {name} Help Centre", message, blog ? "/blog" : "/support", hero, content), 404);
    }

    // ---- GET /blog and GET /blog/category/{slug} --------------------------------------------
    private static async Task<IResult> Listing(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // With ?q= this is the search page (blog.ts: `if (typeof req.query.q === "string")`).
        if (http.Request.Query.TryGetValue("q", out var rawQuery) && StringValues.IsNullOrEmpty(rawQuery) == false)
            return Page(await Search(http, db, settings, Clip(rawQuery.ToString(), SearchQueryMax)));
        return await ListingPage(http, db, settings, PageNumber(http.Request.Query["page"]), null, ct);
    }

    private static async Task<IResult> Category(string slug, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        slug = slug.ToLowerInvariant();
        return await ListingPage(http, db, settings, PageNumber(http.Request.Query["page"]), AdminPublishing.IsSlug(slug) ? slug : "-", ct);
    }

    /// <summary>blogListingPage: featured post plus a grid; page 1 holds 13 posts, later pages 12.</summary>
    private static async Task<IResult> ListingPage(HttpContext http, SqlConnection db, InstanceSettings settings, int page, string? categorySlug, CancellationToken ct)
    {
        var (categories, byId) = await Categories(db, ct);
        var category = categorySlug is null ? null : categories.FirstOrDefault(c => c.Slug == categorySlug);
        if (categorySlug is not null && category is null) return NotFoundPage(http, settings, "blog", "That category doesn't exist.");

        var scope = category is null ? "" : " AND p.category_id=@category";
        var args = category is null ? [] : new (string, object?)[] { ("category", category.Id) };
        // The featured post is the newest featured one, else simply the newest one.
        var featured = (await Query(db, scope + " AND p.featured=1", "p.published_at DESC", 1, ct, args)).FirstOrDefault()
            ?? (await Query(db, scope, "p.published_at DESC", 1, ct, args)).FirstOrDefault();
        var restWhere = scope + (featured is null ? "" : " AND p.id<>@except");
        var restArgs = args.Concat(featured is null ? [] : new (string, object?)[] { ("except", featured.Id) }).ToArray();
        var total = Convert.ToInt32(await AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.blog_posts p WHERE {Clause(restWhere)};", null, restArgs).ExecuteScalarAsync(ct));
        var skip = page <= 1 ? 0 : BlogFirstPage + (page - 2) * BlogPageSize;
        var take = page <= 1 ? BlogFirstPage : BlogPageSize;
        var posts = await QueryPage(db, restWhere, "p.published_at DESC, p.id DESC", skip, take, ct, restArgs);
        if (page > 1 && posts.Count == 0) return NotFoundPage(http, settings, "blog", "There are no posts on this page.");
        var baseUrl = category is null ? "/blog" : "/blog/category/" + category.Slug;
        var heading = category is null ? $"{AdminPublishing.EscapeMarkup(settings.Name)} Blog" : Text(settings, category.Name);
        var intro = category is { Description: var d } && d.Trim().Length > 0 ? $"<p>{Text(settings, d)}</p>" : "";
        var hero = $$"""<section class="hero"><div class="container"><header><h1 class="display">{{heading}}</h1>{{intro}}</header>{{(page <= 1 && featured is not null ? FeaturedCard(settings, featured, byId) : "")}}</div></section>""";

        var twoColumn = page <= 1 ? posts.Take(4) : [];
        var explore = page <= 1 ? posts.Skip(4) : posts;
        var hasMore = skip + posts.Count < total;
        var pager = (page > 1 ? $"""<a class="pill" href="{(page == 2 ? baseUrl : baseUrl + "?page=" + (page - 1))}">Newer posts</a>""" : "")
            + (hasMore ? $"""<a class="pill" href="{baseUrl}?page={page + 1}">Load more</a>""" : "");
        var exploreItems = explore.ToList();
        var sections = (twoColumn.Any() ? $$"""<div class="container"><div class="grid grid-2">{{string.Concat(twoColumn.Select(p => Card(settings, p, byId)))}}</div></div>""" : "")
            + (exploreItems.Count > 0 || page > 1
                ? $$"""<section class="container"><header><h2>{{(page > 1 ? $"Page {page}" : "Explore further")}}</h2>{{(page > 1 ? "" : "<p>Catch up on everything else we've written.</p>")}}</header><div class="grid grid-3">{{string.Concat(exploreItems.Select(p => Card(settings, p, byId)))}}</div>{{(pager.Length > 0 ? $"""<div class="pager">{pager}</div>""" : "")}}</section>"""
                : pager.Length > 0 ? $"""<div class="container"><div class="pager">{pager}</div></div>""" : "");
        var empty = featured is null ? """<div class="container"><div class="empty-state">Nothing has been posted here yet. Check back soon.</div></div>""" : "";
        var title = category is null ? $"{settings.Name} Blog" : $"{PlainText(settings, category.Name)} | {settings.Name} Blog";
        var description = category is { Description: var d2 } && d2.Trim().Length > 0 ? PlainText(settings, d2) : $"News and stories from {settings.Name}.";
        return Page(RenderPage(http, settings, "blog", page > 1 ? $"{title}, page {page}" : title, description, page > 1 ? $"{baseUrl}?page={page}" : baseUrl,
            hero, empty + sections, Dock(CategoryMenu(settings, categories, category)), null, null, true));
    }

    /// <summary>blogSearchPage: published posts whose title, excerpt or body matches, newest first, at most 48.</summary>
    private static async Task<string> Search(HttpContext http, SqlConnection db, InstanceSettings settings, string rawQuery)
    {
        var query = Clip(rawQuery.Trim(), SearchQueryMax);
        var (categories, byId) = await Categories(db, ct: http.RequestAborted);
        var results = new List<PostRow>();
        if (query.Length > 0)
        {
            // likePattern: escape LIKE wildcards in the user's text so it is matched literally.
            var pattern = "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            results = await Query(db, "(p.title COLLATE Latin1_General_100_CI_AS LIKE @pattern ESCAPE '\\' OR p.excerpt COLLATE Latin1_General_100_CI_AS LIKE @pattern ESCAPE '\\' OR p.body COLLATE Latin1_General_100_CI_AS LIKE @pattern ESCAPE '\\')",
                "p.published_at DESC", BlogSearchResults, http.RequestAborted, ("pattern", pattern));
        }
        var shown = AdminPublishing.EscapeMarkup(query);
        var summary = query.Length == 0 ? "Type a word or two to search every post."
            : results.Count > 0 ? $"{(results.Count == BlogSearchResults ? $"The first {BlogSearchResults}" : results.Count.ToString(CultureInfo.InvariantCulture))} {(results.Count == 1 ? "post" : "posts")} about \u201c{shown}\u201d"
            : $"No posts match \u201c{shown}\u201d. Try fewer or different words.";
        var content = results.Count > 0
            ? $$"""<section class="container" aria-label="Search results"><div class="grid grid-3">{{string.Concat(results.Select(p => Card(settings, p, byId)))}}</div></section>"""
            : "";
        return RenderPage(http, settings, "blog", $"{(query.Length > 0 ? query + " | " : "")}Search | {settings.Name} Blog", $"Search the {settings.Name} blog.", "/blog",
            $$"""<section class="hero"><div class="container"><header><h1 class="display">Search</h1><p role="status">{{summary}}</p></header></div></section>""",
            content, Dock(CategoryMenu(settings, categories, null), query), null, null, true);
    }

    // ---- GET /blog/{slug} ------------------------------------------------------------------
    private static async Task<IResult> Post(string slug, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        slug = slug.ToLowerInvariant();
        return await PostPage(http, db, settings, AdminPublishing.IsSlug(slug) ? slug : "-");
    }

    /// <summary>blogPostPage: the post's rendered Markdown plus up to three related posts.</summary>
    private static async Task<IResult> PostPage(HttpContext http, SqlConnection db, InstanceSettings settings, string slug)
    {
        var post = (await Query(db, "p.slug=@slug", "p.published_at DESC", 1, http.RequestAborted, ("slug", slug))).FirstOrDefault();
        if (post is null) return NotFoundPage(http, settings, "blog", "This post doesn't exist or hasn't been published yet.");
        var (_, byId) = await Categories(db, http.RequestAborted);
        var category = post.CategoryId is { } id ? byId.GetValueOrDefault(id) : null;
        // Same category first, then the newest others, up to three in total.
        var same = category is null ? [] : await Query(db, "p.category_id=@category AND p.id<>@except", "p.published_at DESC", 3, http.RequestAborted, ("category", category.Id), ("except", post.Id));
        var others = same.Count < 3
            ? await Query(db, "p.id NOT IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids))", "p.published_at DESC", 3 - same.Count, http.RequestAborted,
                ("ids", JsonSerializer.Serialize(new[] { post.Id }.Concat(same.Select(p => p.Id)).ToArray())))
            : [];
        var related = same.Concat(others).Take(3).ToList();
        var author = post.AuthorName.Trim().Length > 0 ? Text(settings, post.AuthorName) : AdminPublishing.EscapeMarkup(settings.Name);
        var body = AdminPublishing.RenderSiteMarkdown(post.Body, settings.Name, AdminPublishing.SiteImageOrigins(settings));
        var title = Text(settings, post.Title);
        var publishedIso = post.PublishedAt is { } at ? AdminPublishing.UtcIso(at) : "";
        var hero = $$"""<section class="post-head"><div class="post-container">{{Cover(settings, post, true)}}<div class="post-title">{{(category is null ? "" : $"""<a class="post-kicker" href="/blog/category/{AdminPublishing.EscapeMarkup(category.Slug)}">{Text(settings, category.Name)}</a>""")}}<h1 id="post-title">{{title}}</h1></div><div class="byline"><span class="byline-author">{{BrandIcon(settings)}}<span>{{author}}</span></span><time datetime="{{publishedIso}}">{{AdminPublishing.FormatDate(post.PublishedAt)}}</time></div></div></section>""";
        var relatedHtml = related.Count > 0
            ? $$"""<section class="related"><div class="container"><h2>Related articles</h2><div class="grid grid-3">{{string.Concat(related.Select(p => Card(settings, p, byId)))}}</div></div></section>"""
            : """<div class="related" aria-hidden="true"></div>""";
        var content = $$"""<article class="post-body" aria-labelledby="post-title"><div class="post-container"><div class="prose">{{body}}</div></div></article><div class="post-container"><div class="post-end"><hr><div class="author-card">{{BrandIcon(settings)}}<div><strong>{{author}}</strong><span>{{Text(settings, "Writing for {instance}")}}</span></div></div></div></div>{{relatedHtml}}""";
        // "On this page" outline: every <h2 id="..."> in the rendered body, stripped of tags.
        var outline = new StringBuilder();
        foreach (Match match in Regex.Matches(body, """<h2 id="([^"]+)">([\s\S]*?)</h2>"""))
            outline.Append($$"""<a href="#{{match.Groups[1].Value}}"><span>{{Regex.Replace(match.Groups[2].Value, "<[^>]*>", "")}}</span></a>""");
        var dock = Dock(DockMenu(title, "On this page", $$"""<a href="#post-title" aria-current="location"><span>{{title}}</span></a>{{outline}}"""));
        return Page(RenderPage(http, settings, "blog", $"{PlainText(settings, post.Title)} | {settings.Name} Blog", PlainText(settings, Excerpt(post)), $"/blog/{post.Slug}",
            hero, content, dock, "post", post.CoverImage is { } cover ? AdminPublishing.SiteImageUrl(cover, settings.Cdn) : null, true));
    }

    // ---- GET /blog/feed.atom ---------------------------------------------------------------
    /// <summary>blogAtomFeed: 30 newest published posts with their rendered bodies as Atom content.</summary>
    private static async Task<IResult> Feed(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var origin = RequestOrigin(http, settings);
        var posts = await Query(db, "1=1", "p.published_at DESC", 30, ct);
        // SQL datetime2 reads back with Kind=Unspecified; treat it as UTC (ToUniversalTime would shift it by
        // the host's local offset on a machine that is not set to UTC).
        DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
        var updated = posts.Select(p => p.PublishedAt is { } at && Utc(at) > Utc(p.UpdatedAt) ? Utc(at) : Utc(p.UpdatedAt)).DefaultIfEmpty(DateTime.UtcNow).Max();
        var entries = new StringBuilder();
        foreach (var post in posts)
        {
            var url = new Uri(new Uri(origin), "/blog/" + post.Slug).AbsoluteUri;
            var author = PlainText(settings, post.AuthorName.Trim().Length > 0 ? post.AuthorName : settings.Name);
            var html = AdminPublishing.RenderSiteMarkdown(post.Body, settings.Name, AdminPublishing.SiteImageOrigins(settings));
            entries.Append($$"""<entry><id>{{Xml(url)}}</id><title>{{Xml(PlainText(settings, post.Title))}}</title><updated>{{AdminPublishing.UtcIso(post.UpdatedAt)}}</updated><published>{{(post.PublishedAt is { } at ? AdminPublishing.UtcIso(at) : "")}}</published><link href="{{Xml(url)}}"/><author><name>{{Xml(author)}}</name></author><summary>{{Xml(PlainText(settings, Excerpt(post)))}}</summary><content type="html">{{Xml(html)}}</content></entry>""");
        }
        var feed = $$"""<?xml version="1.0" encoding="UTF-8"?><feed xmlns="http://www.w3.org/2005/Atom"><id>{{Xml(origin + "/blog")}}</id><title>{{Xml(settings.Name + " Blog")}}</title><updated>{{AdminPublishing.UtcIso(updated)}}</updated><link href="{{Xml(origin + "/blog")}}"/><link rel="self" href="{{Xml(origin + "/blog/feed.atom")}}"/>{{entries}}</feed>""";
        http.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Text(feed, "application/atom+xml; charset=utf-8");
    }

    /// <summary>sitePages.ts xml(): numeric character references for XML-significant characters.</summary>
    internal static string Xml(string text) => Regex.Replace(text, @"[<>&""']", m => "&#" + ((int)m.Value[0]).ToString(CultureInfo.InvariantCulture) + ";");
}
