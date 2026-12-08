// SPDX-License-Identifier: AGPL-3.0-or-later
// Public legal pages. discord-oss e9d908f3 src/api/routes_toplevel/{guidelines,terms,privacy,tos}.ts
// are all legalPageRouter() (src/api/util/utility/legalPages.ts):
//   GET /guidelines  title "Community Guidelines", url = guidelinesPage || tosPage
//   GET /terms       title "Terms of Service",     url = tosPage
//   GET /tos         same document as /terms
//   GET /privacy     title "Privacy Policy",       url = privacyPage || tosPage
// A http(s) URL is a 302. Otherwise the instance name, title, home link and correspondence
// email are filled into the page. Upstream's visual shell is public/legal.html, which this
// repo does not vendor; the document below carries the same fields and no client assets.
//
// Values are read from the host configuration first (so an operator env override wins) and
// then from dbo.config, which admin settings writes after the process has started.
using System.Reflection;
using System.Text.Json;

namespace Spacebar.Server;

public static class PublicSitePages
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/guidelines", (HttpContext http, IConfiguration configuration, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
            Page(http, configuration, database, settings, "guidelines", ct));
        app.MapGet("/terms", (HttpContext http, IConfiguration configuration, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
            Page(http, configuration, database, settings, "terms", ct));
        app.MapGet("/tos", (HttpContext http, IConfiguration configuration, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
            Page(http, configuration, database, settings, "terms", ct));
        app.MapGet("/privacy", (HttpContext http, IConfiguration configuration, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
            Page(http, configuration, database, settings, "privacy", ct));

        // Static shells. Upstream fills these from public/*.html (admin.ts, appeal.ts, developers.ts,
        // status.ts). Those assets are not in this repo, so the documents below are the route plus
        // the headers the route sets. unverified: page body.
        app.MapGet("/admin", (HttpContext http, InstanceSettings settings) => Shell(http, settings, "Admin"));
        app.MapGet("/appeal", (HttpContext http, InstanceSettings settings) =>
        {
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Shell(http, settings, "Appeal");
        });
        // developers.ts: /docs redirects; every other path is the portal document. portal.css and portal.js are the
        // page's own assets (express.static, Cache-Control: no-cache). /status/history and /status/uptime are the
        // status document, mapped by StatusEndpoints.
        app.MapGet("/developers", (HttpContext http, InstanceSettings settings) => DeveloperPortal(http, settings));
        app.MapGet("/developers/docs", () => Results.Redirect("https://docs.discord.food/", permanent: false));
        app.MapGet("/developers/docs/{**path}", () => Results.Redirect("https://docs.discord.food/", permanent: false));
        app.MapGet("/developers/portal.css", (HttpContext http) => DeveloperAsset(http, "portal.css", "text/css; charset=utf-8"));
        app.MapGet("/developers/portal.js", (HttpContext http) => DeveloperAsset(http, "portal.js", "text/javascript; charset=utf-8"));
        app.MapGet("/developers/{**path}", (HttpContext http, InstanceSettings settings, string path) =>
            path is "portal.css" or "portal.js" ? Results.StatusCode(404) : DeveloperPortal(http, settings));
        app.MapGet("/static/email/{file}", EmailImage);
        app.MapGet("/static/wordmark", (HttpContext http, InstanceSettings settings) => Wordmark(http, settings));
        app.MapGet("/.well-known/discord-oss", (HttpContext http, InstanceSettings settings) => Discovery(http, settings));
        app.MapGet("/__development/build_overrides", () => Results.Json(new { }));
    }

    private static IResult Shell(HttpContext http, InstanceSettings settings, string title)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var name = AdminPublishing.EscapeMarkup(settings.Name);
        var html = $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{AdminPublishing.EscapeMarkup(title)} | {name}</title></head><body><h1>{name}</h1><p>{AdminPublishing.EscapeMarkup(title)}</p></body></html>";
        return Results.Content(html, "text/html; charset=utf-8");
    }

    // developers.ts fills {{CONFIG}} and {{TITLE}} into public/developers/index.html.
    private static IResult DeveloperPortal(HttpContext http, InstanceSettings settings)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var name = settings.Name;
        var config = JsonSerializer.Serialize(new
        {
            instanceName = name,
            icon = "/static/logo.png",
            cdn = settings.Cdn.TrimEnd('/'),
            activityHost = "",
        }).Replace("<", "\u003c", StringComparison.Ordinal);
        var title = name.Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal)
            .Replace("&", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal) + " Developer Portal";
        var html = AssetText("developers.index.html").Replace("{{CONFIG}}", config, StringComparison.Ordinal).Replace("{{TITLE}}", title, StringComparison.Ordinal);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static IResult DeveloperAsset(HttpContext http, string file, string type)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.developers." + file)
            ?? throw new InvalidDataException("Missing embedded asset " + file);
        return Results.Stream(stream, type);
    }

    // static/email/#file.ts: icon.png is the instance icon (the embedded logo when none is configured).
    // wordmark.png needs a configured logo; without one the route is 404. Anything else is 404.
    private static IResult EmailImage(HttpContext http, string file)
    {
        if (file != "icon.png") return Results.StatusCode(404);
        http.Response.Headers.CacheControl = "public, max-age=21600";
        var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.logo.png")
            ?? throw new InvalidDataException("Missing embedded asset logo.png");
        return Results.Stream(stream, "image/png");
    }

    private static string AssetText(string name)
    {
        using var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets." + name)
            ?? throw new InvalidDataException("Missing embedded asset " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static IResult Wordmark(HttpContext http, InstanceSettings settings)
    {
        http.Response.Headers.CacheControl = "public, max-age=21600";
        var name = System.Net.WebUtility.HtmlEncode(settings.Name);
        var svg = $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 48" role="img"><title>{name}</title><text x="0" y="32" font-size="24" font-family="sans-serif">{name}</text></svg>""";
        return Results.Content(svg, "image/svg+xml; charset=utf-8");
    }

    // instanceDiscovery.ts buildInstanceDiscovery, the fields this port can fill without a captcha vendor.
    private static IResult Discovery(HttpContext http, InstanceSettings settings)
    {
        http.Response.Headers.CacheControl = "public, max-age=300";
        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        var config = settings.PublicSettings;
        bool Flag(string key, bool fallback) => config.GetValue("Spacebar:" + key, fallback);
        var open = Flag("Register:AllowNewRegistration", true) && !Flag("Register:Disabled", false);
        return Results.Json(new
        {
            software = new { name = "discord-oss", version = "native" },
            protocol = 1,
            instance = new
            {
                id = settings.Id, name = settings.Name, description = settings.Description, url = origin,
                icon = origin + "/static/logo.png", logo = (string?)null, theme_color = "#3BA3E8",
                contact_email = settings.Get("CorrespondenceEmail"),
            },
            api = new { url = settings.Api.Split("/api/", 2)[0] + "/api", default_version = settings.DefaultVersion, versions = settings.ActiveVersions },
            gateway = new { url = settings.Gateway, encodings = new[] { "json", "etf" }, compression = new[] { "zlib-stream", "zstd-stream" } },
            cdn = new { url = settings.Cdn },
            voice = new { dave = true, regions = Array.Empty<object>() },
            registration = new
            {
                open, invite_required = Flag("Register:RequireInvite", false), approval_required = false,
                email_required = Flag("Register:Email:Required", false), minimum_age = 13, join_reason = (object?)null, captcha = (object?)null,
            },
            e2ee = new { protocol = 1, direct_messages = true },
            links = new
            {
                status = origin + "/status", support = origin + "/support", blog = origin + "/blog",
                terms = origin + "/terms", privacy = origin + "/privacy", guidelines = origin + "/guidelines", developers = origin + "/developers",
            },
        });
    }

    private static async Task<IResult> Page(HttpContext http, IConfiguration configuration, SpacebarDatabase database, InstanceSettings settings, string kind, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var rows = await Config(database, ct);
        string? Value(string configKey, string column) => configuration["Spacebar:General:" + configKey] ?? rows.GetValueOrDefault(column);
        var tos = Value("TosPage", "general_tosPage");
        var title = kind switch
        {
            "privacy" => "Privacy Policy",
            "guidelines" => "Community Guidelines",
            _ => "Terms of Service",
        };
        var target = kind switch
        {
            "privacy" => FirstWeb(Value("PrivacyPage", "general_privacyPage"), tos),
            "guidelines" => FirstWeb(Value("GuidelinesPage", "general_guidelinesPage"), tos),
            _ => Web(tos),
        };
        if (target is not null) return Results.Redirect(target, permanent: false);
        var email = Value("CorrespondenceEmail", "general_correspondenceEmail")?.Trim();
        var contact = string.IsNullOrEmpty(email) ? "" :
            $"<p>Questions about how this instance is run can be sent to <a href=\"mailto:{AdminPublishing.EscapeMarkup(email)}\">{AdminPublishing.EscapeMarkup(email)}</a>.</p>";
        var home = Web(Value("FrontPage", "general_frontPage")) ?? "/";
        var name = AdminPublishing.EscapeMarkup(settings.Name);
        // legal.html (legalPages.ts): the published document, or this page when the operator has not set one.
        var html = AssetText("legal.html")
            .Replace("__INSTANCE_NAME__", name, StringComparison.Ordinal)
            .Replace("__TITLE__", AdminPublishing.EscapeMarkup(title), StringComparison.Ordinal)
            .Replace("__HOME__", AdminPublishing.EscapeMarkup(home), StringComparison.Ordinal)
            .Replace("__CONTACT__", contact, StringComparison.Ordinal);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static async Task<Dictionary<string, string?>> Config(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT [key],[value] FROM dbo.config WHERE [key] IN
            (N'general_guidelinesPage',N'general_tosPage',N'general_privacyPage',N'general_correspondenceEmail',N'general_frontPage');
            """, null);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(1)) continue;
            using var json = JsonDocument.Parse(reader.GetString(1));
            if (json.RootElement.ValueKind == JsonValueKind.String) result[reader.GetString(0)] = json.RootElement.GetString();
        }
        return result;
    }

    private static string? FirstWeb(string? preferred, string? fallback) => Web(preferred) ?? Web(fallback);

    private static string? Web(string? url) =>
        url is { Length: > 0 } text && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? text.Trim() : null;
}
