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
        // discord-oss routes_toplevel/admin.ts serves public/admin/index.html and its own scripts, so the
        // dashboard works outside the client bundle. Those assets are vendored in Resources/Assets/admin.
        // Spacebar:AdminUiUrl still redirects to an external admin page when an operator sets one.
        app.MapGet("/admin", (HttpContext http, InstanceSettings settings, IConfiguration configuration) =>
        {
            if (http.Request.Query.ContainsKey("shell")) return Shell(http, settings, "Admin");
            var target = configuration["Spacebar:AdminUiUrl"];
            if (!string.IsNullOrWhiteSpace(target)) return Results.Redirect(target);
            http.Response.Headers.CacheControl = "no-cache";
            var html = AssetText("admin.index.html")
                .Replace("__INSTANCE_NAME__", AdminPublishing.EscapeMarkup(settings.Name), StringComparison.Ordinal)
                .Replace("__INSTANCE_ICON__", "<img class=\"brand-icon\" src=\"/static/logo.png\" alt=\"\" />", StringComparison.Ordinal);
            return Results.Content(html, "text/html; charset=utf-8");
        });
        app.MapGet("/admin/admin.css", (HttpContext http) => AdminAsset(http, "admin.css", "text/css; charset=utf-8"));
        app.MapGet("/admin/admin.js", (HttpContext http) => AdminAsset(http, "admin.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/automod.js", (HttpContext http) => AdminAsset(http, "automod.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/guild-admin.js", (HttpContext http) => AdminAsset(http, "guild-admin.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/overview.js", (HttpContext http) => AdminAsset(http, "overview.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/site-content.js", (HttpContext http) => AdminAsset(http, "site-content.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/staff.js", (HttpContext http) => AdminAsset(http, "staff.js", "text/javascript; charset=utf-8"));
        app.MapGet("/admin/user-customization.js", (HttpContext http) => AdminAsset(http, "user-customization.js", "text/javascript; charset=utf-8"));
        // The dashboard links /favicon.svg; the instance logo is a PNG, so answer with a brand tile.
        app.MapGet("/favicon.ico", () => Results.Redirect("/favicon.svg", permanent: false));
        app.MapGet("/favicon.svg", () => Results.Content(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 64\"><circle cx=\"32\" cy=\"32\" r=\"32\" fill=\"#3BA3E8\"/><text x=\"32\" y=\"44\" font-family=\"sans-serif\" font-size=\"36\" font-weight=\"700\" fill=\"#fff\" text-anchor=\"middle\">Z</text></svg>",
            "image/svg+xml"));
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
        app.MapGet("/static/email/{file}", (HttpContext http, string file, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
            EmailImage(http, file, database, configuration, ct));
        app.MapGet("/static/wordmark", (HttpContext http, InstanceSettings settings, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
            Wordmark(http, settings, database, configuration, ct));
        app.MapGet("/.well-known/discord-oss", (HttpContext http, InstanceSettings settings, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct) =>
            Discovery(http, settings, database, configuration, ct));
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
        // developers.ts: activityHost is client.activityApplicationHost without its scheme and path.
        var activityHost = (http.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:Client:ActivityApplicationHost"] ?? "")
            .Trim().Replace("https://", "", StringComparison.OrdinalIgnoreCase).Replace("http://", "", StringComparison.OrdinalIgnoreCase);
        var slash = activityHost.IndexOf('/');
        if (slash >= 0) activityHost = activityHost[..slash];
        var config = JsonSerializer.Serialize(new
        {
            instanceName = name,
            icon = "/static/logo.png",
            cdn = settings.Cdn.TrimEnd('/'),
            activityHost,
        }).Replace("<", "\u003c", StringComparison.Ordinal);
        var title = name.Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal)
            .Replace("&", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal) + " Developer Portal";
        var html = AssetText("developers.index.html").Replace("{{CONFIG}}", config, StringComparison.Ordinal).Replace("{{TITLE}}", title, StringComparison.Ordinal);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static IResult AdminAsset(HttpContext http, string file, string type)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.admin." + file)
            ?? throw new InvalidDataException("Missing embedded asset admin." + file);
        return Results.Stream(stream, type);
    }

    private static IResult DeveloperAsset(HttpContext http, string file, string type)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.developers." + file)
            ?? throw new InvalidDataException("Missing embedded asset " + file);
        return Results.Stream(stream, type);
    }

    // static/email/#file.ts: icon.png is the instance icon (the embedded logo when none is
    // configured); wordmark.png needs a configured logo, otherwise 404. Anything else is 404.
    private static async Task<IResult> EmailImage(HttpContext http, string file, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        if (file is not ("icon.png" or "wordmark.png")) return Results.StatusCode(404);
        var (icon, logo) = await Brand(database, configuration, http, ct);
        var source = file == "icon.png" ? icon : logo;
        // Branding.ts sendBrandImage redirects a http(s) brand image and answers 404 when there is none.
        if (Web(source) is { } url)
        {
            http.Response.Headers.CacheControl = "public, max-age=21600";
            return Results.Redirect(url, permanent: false);
        }
        if (BrandFile(source, configuration, http) is { } brandFile)
        {
            http.Response.Headers.CacheControl = "public, max-age=21600";
            return Results.File(brandFile, BrandContentType(brandFile));
        }
        if (file == "wordmark.png") return Results.StatusCode(404);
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

    // static/wordmark.ts + Branding.ts wordmarkSvg: a configured logo is sent as-is; otherwise the
    // instance name drawn next to the icon.
    private static async Task<IResult> Wordmark(HttpContext http, InstanceSettings settings, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        var (icon, logo) = await Brand(database, configuration, http, ct);
        if (Web(logo) is { } logoUrl)
        {
            http.Response.Headers.CacheControl = "public, max-age=21600";
            return Results.Redirect(logoUrl, permanent: false);
        }
        if (BrandFile(logo, configuration, http) is { } logoFile)
        {
            http.Response.Headers.CacheControl = "public, max-age=21600";
            return Results.File(logoFile, BrandContentType(logoFile));
        }
        http.Response.Headers.CacheControl = "public, max-age=21600";
        var name = System.Net.WebUtility.HtmlEncode(settings.Name);
        var width = 34 + settings.Name.Length * 12.5;
        var iconUri = Web(icon) ?? (BrandFile(icon, configuration, http) is { } iconFile ? BrandDataUri(iconFile) : null) ?? EmbeddedIconDataUri();
        var iconMarkup = IconMarkup(0, 0, 24, iconUri);
        var widthText = width.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"" + widthText + "\" height=\"24\" viewBox=\"0 0 " + widthText + " 24\" fill=\"none\">" + iconMarkup +
            "<text x=\"32\" y=\"19.5\" fill=\"#fff\" font-family=\"'gg sans','Noto Sans','Helvetica Neue',Helvetica,Arial,sans-serif\" font-size=\"20\" font-weight=\"800\">" + name + "</text></svg>";
        return Results.Content(svg, "image/svg+xml; charset=utf-8");
    }

    // BrandMarkup.ts iconMarkup: the icon image, or nothing when there is no icon URI.
    private static string IconMarkup(int x, int y, int size, string? iconUri) =>
        iconUri is null
            ? ""
            : "<image href=\"" + System.Net.WebUtility.HtmlEncode(iconUri) + "\" x=\"" + x + "\" y=\"" + y + "\" width=\"" + size + "\" height=\"" + size + "\" preserveAspectRatio=\"xMidYMid meet\"/>";

    private static string? EmbeddedIconDataUri()
    {
        using var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.logo.png");
        if (stream is null) return null;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>
    /// Branding.ts instanceIcon()/instanceLogo(): client.icon (general_image here) and client.logo.
    /// The host configuration wins over the dbo.config row. An http(s) URL is redirected; a bare
    /// path is a file under the configured branding directory (Spacebar:Branding:Directory,
    /// defaulting to the content root) and is served only when it stays inside that directory.
    /// </summary>
    private static async Task<(string? Icon, string? Logo)> Brand(SpacebarDatabase database, IConfiguration configuration, HttpContext http, CancellationToken ct)
    {
        var rows = await Config(database, ct, ["general_image", "client_logo"]);
        string? Pick(string key) => configuration["Spacebar:" + key.Replace('_', ':')] ?? rows.GetValueOrDefault(key);
        return (Pick("general_image")?.Trim(), Pick("client_logo")?.Trim());
    }

    private static string? BrandFile(string? value, IConfiguration configuration, HttpContext http)
    {
        if (string.IsNullOrWhiteSpace(value) || Web(value) != null) return null;
        var environment = http.RequestServices.GetRequiredService<IHostEnvironment>();
        var root = Path.GetFullPath(configuration["Spacebar:Branding:Directory"] ?? environment.ContentRootPath, environment.ContentRootPath);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, value.Trim()));
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(full) ? full : null;
    }

    private static string BrandContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".svg" => "image/svg+xml",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "image/png",
    };

    private static string? BrandDataUri(string file)
    {
        try { return $"data:{BrandContentType(file)};base64,{Convert.ToBase64String(File.ReadAllBytes(file))}"; }
        catch (IOException) { return null; }
    }

    // instanceDiscovery.ts buildInstanceDiscovery, the fields this port can fill without a captcha vendor.
    private static async Task<IResult> Discovery(HttpContext http, InstanceSettings settings, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "public, max-age=300";
        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        var config = settings.PublicSettings;
        bool Flag(string key, bool fallback) => config.GetValue("Spacebar:" + key, fallback);
        int Number(string key, int fallback) => config.GetValue<int?>("Spacebar:" + key) ?? fallback;
        var open = Flag("Register:AllowNewRegistration", true) && !Flag("Register:Disabled", false);
        var (brandIcon, brandLogo) = await Brand(database, configuration, http, ct);
        var rows = await Config(database, ct, ["general_correspondenceEmail"]);
        var contact = (configuration["Spacebar:General:CorrespondenceEmail"] ?? rows.GetValueOrDefault("general_correspondenceEmail"))?.Trim();
        // instanceDiscovery.ts appIconUrl(512): an absolute icon URL for the instance. This port
        // serves the icon at /static/logo.png (the PWA /assets/pwa route is not mounted), with the
        // same version query appIconUrl adds.
        var icon = Web(brandIcon) ?? origin + "/static/logo.png?v=" + IconVersion();
        bool joinReasonRequired = Flag("Register:JoinReason:Required", false);
        // regions.available/default come from dbo.config rows plus host configuration, the same
        // source the voice endpoints read. Deprecated regions are omitted and the configured
        // default is marked, exactly as instanceDiscovery.ts maps Config.regions.
        var defaultRegion = config["Spacebar:regions:default"] ?? "spacebar";
        var regions = config.GetSection("Spacebar:regions:available").GetChildren()
            .Select(section => new
            {
                Id = section["id"] ?? section.Key, Name = section["name"] ?? section.Key,
                Endpoint = section["endpoint"], Deprecated = bool.TryParse(section["deprecated"], out var deprecated) && deprecated,
                IsDefault = (section["id"] ?? section.Key) == defaultRegion
            })
            .Where(region => !region.Deprecated)
            .Select(region => new Dictionary<string, object?>
            {
                ["id"] = region.Id, ["name"] = region.Name, ["endpoint"] = region.Endpoint, ["default"] = region.IsDefault
            })
            .ToList();
        // captcha.ts capEndpoint()/capSitekey(): the core endpoint unless Cap runs standalone,
        // which needs a server URL, site key and secret; standalone without them has no endpoint.
        const string coreCaptcha = "/api/v9/auth/cap/";
        string? capEndpoint, capSitekey;
        if (!string.Equals(config["Spacebar:Security:Captcha:CapMode"] ?? "core", "standalone", StringComparison.OrdinalIgnoreCase))
        {
            capEndpoint = coreCaptcha; capSitekey = "fosscord";
        }
        else
        {
            var capInstance = config["Spacebar:Security:Captcha:Instance"];
            capSitekey = config["Spacebar:Security:Captcha:Sitekey"];
            capEndpoint = string.IsNullOrEmpty(capInstance) || string.IsNullOrEmpty(capSitekey) || string.IsNullOrEmpty(config["Spacebar:Security:Captcha:Secret"])
                ? null : capInstance.TrimEnd('/') + "/" + Uri.EscapeDataString(capSitekey) + "/";
        }
        string Absolute(string value) => new Uri(new Uri(origin + "/"), value).AbsoluteUri;
        return Results.Json(new
        {
            // Version.ts packageVersion(): the assembly's informational/package version.
            software = new { name = "discord-oss", version = PackageVersion() },
            protocol = 1,
            instance = new
            {
                id = settings.Id, name = settings.Name, description = settings.Description, url = origin,
                icon, logo = Web(brandLogo), theme_color = "#3BA3E8",
                contact_email = string.IsNullOrEmpty(contact) ? null : contact,
            },
            api = new { url = settings.Api.Split("/api/", 2)[0] + "/api", default_version = settings.DefaultVersion, versions = settings.ActiveVersions },
            gateway = new { url = settings.Gateway, encodings = new[] { "json", "etf" }, compression = new[] { "zlib-stream", "zstd-stream" } },
            cdn = new { url = settings.Cdn },
            voice = new { dave = true, regions },
            registration = new
            {
                open, invite_required = Flag("Register:RequireInvite", false),
                approval_required = Flag("Register:RequireApproval", false),
                email_required = Flag("Register:Email:Required", false),
                minimum_age = Number("Register:DateOfBirth:Minimum", 13),
                join_reason = joinReasonRequired
                    ? new { required = true, min_length = Number("Register:JoinReason:MinLength", 20), max_length = Number("Register:JoinReason:MaxLength", 1000) }
                    : null,
                captcha = Flag("Register:RequireCaptcha", true) && capEndpoint is not null
                    ? new { service = "cap", sitekey = capSitekey, endpoint = Absolute(capEndpoint) }
                    : (object?)null,
            },
            e2ee = new { protocol = 1, direct_messages = true },
            links = new
            {
                status = origin + "/status", support = origin + "/support", blog = origin + "/blog",
                terms = origin + "/terms", privacy = origin + "/privacy", guidelines = origin + "/guidelines", developers = origin + "/developers",
            },
        });
    }

    /// <summary>Version.ts packageVersion(): informational version without build metadata, else the assembly version.</summary>
    private static string PackageVersion()
    {
        var assembly = typeof(PublicSitePages).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational)) return informational.Split('+')[0];
        return assembly.GetName().Version?.ToString() ?? "0.0.0";
    }

    // Stable version query for the icon, the shape appIconUrl(size) uses.
    private static string IconVersion()
    {
        using var stream = typeof(PublicSitePages).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.logo.png");
        if (stream is null) return "default";
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(stream))[..8];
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

    private static readonly string[] PageConfigKeys =
        ["general_guidelinesPage", "general_tosPage", "general_privacyPage", "general_correspondenceEmail", "general_frontPage"];

    private static async Task<Dictionary<string, string?>> Config(SpacebarDatabase database, CancellationToken ct, string[]? keys = null)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM dbo.config WHERE [key] IN (SELECT [value] FROM OPENJSON(@keys));",
            null, ("keys", JsonSerializer.Serialize(keys ?? PageConfigKeys)));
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
