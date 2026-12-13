using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class InstanceEndpoints
{
    public static void MapInstance(this WebApplication app)
    {
        foreach (var path in new[] { "/healthz", "/readyz", "/api/-/healthz", "/api/-/readyz" })
            app.MapGet(path, DatabaseHealth);

        foreach (var spa in new[] { "/", "/login", "/register", "/register/phone", "/verify-email-pending" })
            MapAsset(app, spa, "index.html", "text/html; charset=utf-8");
        MapAsset(app, "/widget", "widget.html", "text/html; charset=utf-8");
        MapAsset(app, "/verify-email", "verify.html", "text/html; charset=utf-8");
        MapAsset(app, "/static/logo.png", "logo.png", "image/png");
        MapAsset(app, "/_spacebar/api/openapi.json", "openapi.json", "application/json");
        MapAsset(app, "/_spacebar/api/schemas.json", "schemas.json", "application/json");

        app.MapGet("/_spacebar/api/version", () => new
        {
            implementation = "spacebar-server-cs",
            version = new { rev = ThisRevision, lastModified = BuildTime }
        });
        app.MapGet("/api/ping", (InstanceSettings s) => new
        {
            ping = "pong!", instance = new { id = s.Id, name = s.Name, description = s.Description, image = s.Get("Image"),
                correspondenceEmail = s.Get("CorrespondenceEmail"), correspondenceUserID = s.Get("CorrespondenceUserID"),
                frontPage = s.Get("FrontPage"), tosPage = s.Get("TosPage") }
        });
        // policies/instance/index.ts returns Config.get().general verbatim (GeneralConfiguration).
        app.MapGet("/api/policies/instance", (InstanceSettings s) => General(s));
        app.MapGet("/api/gateway", (InstanceSettings s) => new { url = s.Gateway });
        app.MapGet("/api/gateway/bot", GatewayBot);
        app.MapGet("/.well-known/spacebar", (InstanceSettings s) => new { api = s.Api + "/api/" });
        app.MapGet("/.well-known/spacebar/client", (InstanceSettings s) =>
        {
            var response = new Dictionary<string, object>
            {
                ["api"] = new { baseUrl = s.Api.Split("/api/", 2)[0], apiVersions = new { @default = s.DefaultVersion, active = s.ActiveVersions } },
                ["cdn"] = new { baseUrl = s.Cdn },
                ["gateway"] = new { baseUrl = s.Gateway, encoding = new[] { "etf", "json" }, compression = new string?[] { "zstd-stream", "zlib-stream", null } }
            };
            if (s.Admin is { } admin) response["admin"] = new { baseUrl = admin };
            return response;
        });
        // rigel src/routes/api/well_known_fluxer.rs: instance config used by Fluxer clients.
        Func<InstanceSettings, object> fluxer = s => new
        {
            codename = s.Get("ServerName") ?? s.Name,
            api_code_version = 1,
            endpoints = new
            {
                api = s.Api,
                gateway = s.Gateway,
                media = s.Cdn,
                static_cdn = s.Cdn,
                admin = s.Admin,
            },
            registration = new { mode = "open" },
            captcha = new { provider = "none" },
            limits = new
            {
                max_message_length = 2000,
                max_guilds_per_user = 100,
                max_channels_per_guild = 500,
                max_attachment_size_mib = 25,
            },
            premium = new { everyone = true },
        };
        app.MapGet("/.well-known/fluxer", fluxer);
        app.MapGet("/api/.well-known/fluxer", fluxer);
        app.MapGet("/api/policies/instance/domains", (InstanceSettings s) => new { admin = s.Admin, api = (s.Api + "/api/").Replace("//api/", "/api/"),
            apiEndpoint = s.Api, cdn = s.Cdn, defaultApiVersion = s.DefaultVersion, gateway = s.Gateway });
        app.MapGet("/api/updates", LatestRelease);
        app.MapGet("/api/download", LatestRelease);
        MapClientDistribution(app);
        app.MapGet("/api/policies/stats", InstanceStats);
        app.MapGet("/api/experiments", Experiments);
        // science.ts and track.ts are authentication:never and res.sendStatus(204) under an explicit TODO.
        app.MapPost("/api/science", () => Results.NoContent());
        app.MapPost("/api/track", () => Results.NoContent());
        foreach (var path in new[] { "/api/beaker", "/api/metrics", "/api/metrics/v2" })
            app.MapPost(path, () => Results.NoContent()).AddEndpointFilter(RequireSession);
    }

    // Doc coverage for pages/topics/experiments.mdx
    // (https://docs.discord.food/topics/experiments, discord-userdoccers master), consolidated
    // from Docs/ExperimentsDocGaps.cs. Every RouteHeader on that page except the PR #586 SEO
    // slug route is served elsewhere in this port; this note records the verification against
    // the runtime route table (dotnet Spacebar.Server.dll --list-routes):
    //   GET    /experiments
    //   POST   /auth/fingerprint
    //   GET    /apex/experiments
    //   GET    /apex/seo-experiments/seo_url_slug/{key}  (added by docs PR #586; not served here)
    //   GET    /apex/experiments/metadata
    //
    // Implementations:
    //   * GET /experiments: this file (Experiments). Optional auth: a signed-in caller gets
    //     getUserExperiments and no fingerprint; an anonymous caller echoes X-Fingerprint or
    //     gets a fresh {snowflake}.{base64url(20 bytes)}.
    //   * POST /auth/fingerprint: Controllers/API/Accounts/AccountEndpoints.cs (deprecated).
    //   * GET /apex/experiments: Controllers/API/Community/AdminUsersAndConfig.cs
    //     (GetApexExperiments; shared with the gateway Ready payload).
    //   * GET /apex/experiments/metadata: Extras/MissingClientRoutes.cs dispatch with
    //     Missing/ConjureMissing.cs (ApexExperimentsMetadata).
    //
    // Documented behavior that this port does not fully implement (reported as skipped):
    //   * GET /experiments ignores with_guild_experiments and platform; guild_experiments is
    //     always an empty array instead of being present only when requested.
    //   * Fingerprint generation is not rate limited (docs: 3 valid fingerprints per 2
    //     minutes per IP).
    //   * GET /apex/experiments validates surface against the client-facing surfaces (APP,
    //     DEVELOPER_PORTAL, SEO, MARKETING) but returns the same catalog for every surface, and
    //     never returns the installation field for a missing or invalid X-Installation-ID.
    //   * GET /apex/seo-experiments/seo_url_slug/{key} has no local SEO experiment catalog to
    //     assign, so it stays unmapped.
    //   * GET /apex/experiments/metadata answers the apex assignment shape instead of the
    //     documented { experiments: [metadata] } catalog.
    // experiments.ts: authentication optional. A signed-in caller gets the user experiment
    // assignments (getUserExperiments) and no fingerprint; an anonymous caller echoes
    // X-Fingerprint or gets a fresh {snowflake}.{base64url(20 bytes)}.
    private static async Task<IResult> Experiments(HttpRequest request, SpacebarSessions sessions, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var user = await sessions.FindUserAsync(request.Headers.Authorization.ToString(), ct);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (user.HasValue) payload["assignments"] = AdminUsersAndConfig.UserExperiments(user.Value);
        else
        {
            string? header = request.Headers["X-Fingerprint"];
            payload["fingerprint"] = !string.IsNullOrEmpty(header)
                ? header
                : snowflakes.Next().ToString(System.Globalization.CultureInfo.InvariantCulture) + "." + Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
            payload["assignments"] = Array.Empty<object>();
        }
        payload["guild_experiments"] = Array.Empty<object>();
        return Results.Json(payload);
    }

    // discord-api-spec marks GET /gateway/bot BotToken (GET /gateway stays public). Measured
    // spacebar answered it publicly, but the official spec wins here: no usable credential gets
    // the native 40001 shape, an authenticated non-bot gets the native bot-only 403/50001 shape
    // (see LobbyEndpoints.Access), and only a bot session sees the limits payload.
    private static async Task<IResult> GatewayBot(HttpRequest request, InstanceSettings settings, SpacebarSessions sessions, CancellationToken ct)
    {
        var identity = await sessions.InspectForRateLimitAsync(request.Headers.Authorization.ToString(),
            request.HttpContext.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(request.HttpContext), ct);
        if (identity is null) return SpacebarHttp.Unauthenticated(request);
        if (!identity.Value.Bot)
            return Results.Json(new { code = 50001, message = "Missing Access", request = SpacebarHttp.RequestLine(request) }, statusCode: 403);
        return Results.Json(new { url = settings.Gateway, shards = 1,
            session_start_limit = new { total = 1000, remaining = 999, reset_after = 14400000, max_concurrency = 1 } });
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // src/util/config/types/GeneralConfiguration.ts, in declaration order.
    internal static object General(InstanceSettings s) => new
    {
        instanceName = s.Name, serverName = s.Get("ServerName"), instanceDescription = s.Description,
        frontPage = s.Get("FrontPage"), tosPage = s.Get("TosPage"), privacyPage = s.Get("PrivacyPage"),
        guidelinesPage = s.Get("GuidelinesPage"), correspondenceEmail = s.Get("CorrespondenceEmail"),
        correspondenceUserID = s.Get("CorrespondenceUserID"), image = s.Get("Image"), instanceId = s.Id
    };

    internal static async ValueTask<object?> RequireSession(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var user = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);
        if (!user.HasValue) return SpacebarHttp.Unauthenticated(http.Request);
        http.Items[ClientCompatibility.AuthenticatedUser] = user.Value;
        return await next(context);
    }

    private static async Task<IResult> DatabaseHealth(SpacebarDatabase database, CancellationToken ct)
    {
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT TOP (0) [id] FROM dbo.users;";
            await cmd.ExecuteNonQueryAsync(ct);
            return Results.Text("OK");
        }
        catch (SqlException) { return Results.Text("Service Unavailable", statusCode: 503); }
    }

    private static async Task<IResult> LatestRelease(HttpRequest request, SpacebarDatabase database, CancellationToken ct)
    {
        // src/api/routes/updates.ts: assertMaxLength("platform", platform, 32) runs before the
        // required check, and a repeated query parameter is an array capped at one value.
        var values = request.Query["platform"];
        if (values.Count > 1) return FieldError(request, "platform", "BASE_TYPE_BAD_LENGTH", "Must have 1 or fewer values.");
        var platform = values.Count == 1 ? values[0] : null;
        if (platform is { Length: > 32 }) return FieldError(request, "platform", "BASE_TYPE_BAD_LENGTH", "Must be 32 or fewer in length.");
        if (string.IsNullOrEmpty(platform)) return FieldError(request, "platform", "BASE_TYPE_REQUIRED", "This field is required");
        await using var db = await database.OpenAsync(ct);
        // EF twin of SELECT TOP (1) name, pub_date, url, notes WHERE enabled=1 AND platform=@platform ORDER BY pub_date DESC, id DESC.
        await using var releases = EfProtocolReads.Bound(db);
        var row = await releases.ClientReleases.AsNoTracking().Where(r => r.Enabled && r.Platform == platform)
            .OrderByDescending(r => r.PubDate).ThenByDescending(r => r.Id)
            .Select(r => new { r.Name, r.PubDate, r.Url, r.Notes }).FirstOrDefaultAsync(ct);
        // EntityNotFoundError -> ErrorHandler: UNKNOWN_ENTITY_ERRORS has no ClientRelease entry.
        if (row is null) return Results.Json(new { code = 404, message = "ClientRelease could not be found", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);
        // download.ts redirects to the stored URL verbatim; it does not validate the scheme.
        if (request.Path.StartsWithSegments("/api/download")) return Results.Redirect(row.Url);
        return Results.Ok(new { name = row.Name, pub_date = DateTime.SpecifyKind(row.PubDate, DateTimeKind.Utc), url = row.Url, notes = row.Notes });
    }

    // FieldErrors(...) -> ErrorHandler: code 50035, "Invalid Form Body", the field map, then the request line.
    private static IResult FieldError(HttpRequest request, string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035, message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } },
            request = SpacebarHttp.RequestLine(request)
        }, statusCode: 400);

    private static async Task<IResult> InstanceStats(HttpRequest request, SpacebarSessions sessions, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        var user = await sessions.FindUserAsync(request.Headers.Authorization.ToString(), ct);
        if (!user.HasValue) return SpacebarHttp.Unauthenticated(request);
        var ctx = EfProtocolReads.Context(request.HttpContext);
        if (!settings.PublicSettings.GetValue("Spacebar:Security:StatsWorldReadable", true))
        {
            var rights = await EfProtocolReads.Rights(ctx, user.Value, ct);
            // stats.ts rights.hasThrow("VIEW_SERVER_STATS") throws a plain HTTPError(403).
            if ((rights & ((1L << 48) | 1L)) == 0)
                return Results.Json(new { code = 403, message = "You are missing the following rights VIEW_SERVER_STATS", request = SpacebarHttp.RequestLine(request) }, statusCode: 403);
        }
        var counts = await EfProtocolReads.Counts(ctx, ct);
        return Results.Ok(new { counts = new { user = counts.Users, guild = counts.Guilds, message = counts.Messages, members = counts.Members } });
    }

    private static void MapAsset(WebApplication app, string path, string file, string mime)
    {
        var assembly = typeof(InstanceEndpoints).Assembly;
        var resource = $"Spacebar.Server.API.Resources.Assets.{file}";
        app.MapGet(path, (HttpResponse response) =>
        {
            var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException($"Missing embedded asset {file}.");
            response.Headers.CacheControl = "public, max-age=21600";
            return Results.Stream(stream, mime);
        });
    }

    private static readonly Assembly Assembly = typeof(InstanceEndpoints).Assembly;
    private static readonly string? ThisRevision = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').ElementAtOrDefault(1);
    private static readonly long BuildTime = string.IsNullOrEmpty(Assembly.Location) ? 0 : new DateTimeOffset(File.GetLastWriteTimeUtc(Assembly.Location)).ToUnixTimeSeconds();
    // client-distribution.mdx: Desktop Release Channel values.
    private static readonly string[] DesktopChannels = ["stable", "ptb", "canary", "development"];
    // client-distribution.mdx: Desktop Platform Type values.
    private static readonly string[] Platforms = ["win", "osx", "linux"];
    // client-distribution.mdx: Desktop Architecture Type values.
    private static readonly string[] Architectures = ["x86", "x64", "arm64"];
    // client-distribution.mdx: Desktop Executable Format values (Linux only, default deb).
    private static readonly string[] LinuxFormats = ["deb", "tar.gz", "rpm", "pkg.tar.zst"];

    // "A special release channel of mobile may be used to redirect to the download page of the
    // mobile clients." The page lists Android/iOS stores, so send the caller to Discord's
    // download page rather than inventing an installer path.
    private const string MobileDownloadPage = "https://discord.com/download";

    private static void MapClientDistribution(WebApplication app)
    {
        // Deprecated host-update stack: GET /download/{release_channel}.
        app.MapGet("/api/download/{release_channel}", Download);
        // Deprecated host-update stack: GET /updates/{release_channel}.
        app.MapGet("/api/updates/{release_channel}", Updates);
        // Deprecated native module stack: GET /modules/{release_channel}/versions.json.
        app.MapGet("/api/modules/{release_channel}/versions.json", ModuleVersions);
        // Deprecated native module stack: GET /modules/{release_channel}/{module_name}/{module_version}.
        app.MapGet("/api/modules/{release_channel}/{module_name}/{module_version}", Module);
        // Distributed application stack: GET /downloads/distributions/app/installers/latest.
        app.MapGet("/api/downloads/distributions/app/installers/latest", Installer);
        // Distributed application stack: GET /updates/distributions/app/manifests/latest.
        app.MapGet("/api/updates/distributions/app/manifests/latest", Manifest);
    }

    // ---------------------------------------------------------------- deprecated installer

    // client-distribution.mdx: redirects to the latest application installer for the provided
    // release channel and selected platform. Query params: platform (required), format?
    // (Linux only, default deb). A format cannot select a file here (the stored release URL is a
    // single opaque link), so it is validated against the documented enum and otherwise unused.
    private static async Task<IResult> Download(HttpContext http, SpacebarDatabase database, string release_channel, CancellationToken ct)
    {
        var request = http.Request;
        if (release_channel == "mobile") return Results.Redirect(MobileDownloadPage);
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;

        if (QueryParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (string.IsNullOrEmpty(platform)) return FieldError(request, "platform", "BASE_TYPE_REQUIRED", "This field is required");
        if (QueryParam(request, "format", out var format) is { } formatError) return formatError;
        if (platform == "linux" && !string.IsNullOrEmpty(format) && !LinuxFormats.Contains(format, StringComparer.Ordinal))
            return FieldError(request, "format", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", LinuxFormats));

        var release = await LatestClientRelease(database, platform, ct);
        return release is null ? ClientReleaseNotFound(request) : Results.Redirect(release.Url);
    }

    // ---------------------------------------------------------------- deprecated updates

    // client-distribution.mdx: returns information about the latest application host update.
    // Response: name, pub_date, url? and notes? (the latter two only when auto updates are
    // available for the platform). platform? defaults to osx.
    private static async Task<IResult> Updates(HttpContext http, SpacebarDatabase database, string release_channel, CancellationToken ct)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (string.IsNullOrEmpty(platform)) platform = "osx";

        var release = await LatestClientRelease(database, platform, ct);
        if (release is null) return ClientReleaseNotFound(request);
        var response = new Dictionary<string, object?>
        {
            ["name"] = release.Name,
            ["pub_date"] = DateTime.SpecifyKind(release.PubDate, DateTimeKind.Utc),
        };
        if (release.Url.Length > 0) response["url"] = release.Url;
        if (release.Notes is not null) response["notes"] = release.Notes;
        return Results.Json(response);
    }

    // ---------------------------------------------------------------- deprecated modules

    // client-distribution.mdx: a mapping of module names to integer versions. "This endpoint
    // may return an empty object if no native modules are available for the provided
    // parameters" - no native modules are hosted here, so that documented empty answer is the
    // implementation. platform? defaults to osx, host_version? defaults to 0.
    private static IResult ModuleVersions(HttpContext http, string release_channel)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out _) is { } platformError) return platformError;
        if (QueryParam(request, "host_version", out _) is { } hostError) return hostError;
        return Results.Json(new Dictionary<string, int>());
    }

    // client-distribution.mdx: redirects to a ZIP archive of the native module if found.
    // Nothing is stored for any module name/version, so every request is the not-found case.
    private static IResult Module(HttpContext http, string release_channel, string module_name, string module_version)
    {
        var request = http.Request;
        if (UnknownChannel(request, release_channel) is { } channelError) return channelError;
        if (QueryParam(request, "platform", out _) is { } platformError) return platformError;
        if (QueryParam(request, "host_version", out _) is { } hostError) return hostError;
        _ = module_name;
        _ = module_version;
        return Results.Json(new { code = 404, message = "Unknown Module", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);
    }

    // ---------------------------------------------------------------- distributed installer

    // client-distribution.mdx: redirects to the latest application installer. channel,
    // platform and arch are all required (no ? in the parameter table). The page marks the
    // endpoint Windows-only; the stored release row decides what actually exists here.
    private static async Task<IResult> Installer(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var request = http.Request;
        if (RequiredChannel(request, out _) is { } channelError) return channelError;
        if (RequiredParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (RequiredParam(request, "arch", out var arch) is { } archError) return archError;
        if (!Architectures.Contains(arch, StringComparer.Ordinal))
            return FieldError(request, "arch", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", Architectures));

        var release = await LatestClientRelease(database, platform!, ct);
        return release is null ? ClientReleaseNotFound(request) : Results.Redirect(release.Url);
    }

    // ---------------------------------------------------------------- distributed manifest

    // client-distribution.mdx: the manifest for the latest application updates. channel,
    // platform and arch are required; install_id, platform_version and client_version are
    // accepted but unused (the rehosted updates endpoint is what varies by install_id, and its
    // metadata_version/required_update fields are explicitly not part of the main API version).
    // The response carries the documented full/deltas/modules/required_modules shape.
    private static async Task<IResult> Manifest(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var request = http.Request;
        if (RequiredChannel(request, out _) is { } channelError) return channelError;
        if (RequiredParam(request, "platform", out var platform) is { } platformError) return platformError;
        if (RequiredParam(request, "arch", out var arch) is { } archError) return archError;
        if (!Architectures.Contains(arch, StringComparer.Ordinal))
            return FieldError(request, "arch", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", Architectures));
        foreach (var optional in new[] { "install_id", "platform_version", "client_version" })
            if (QueryParam(request, optional, out _) is { } optionalError) return optionalError;

        var release = await LatestClientRelease(database, platform!, ct);
        if (release is null) return ClientReleaseNotFound(request);
        var response = new Dictionary<string, object?>
        {
            ["full"] = new Dictionary<string, object?>
            {
                ["host_version"] = HostVersion(release.Name),
                ["package_sha256"] = Sha256Hex(release.Url),
                ["url"] = release.Url,
            },
            ["deltas"] = Array.Empty<object>(),
            ["modules"] = new Dictionary<string, object>(),
            ["required_modules"] = Array.Empty<string>(),
        };
        return Results.Json(response);
    }

    // ---------------------------------------------------------------- shared helpers

    // Newest enabled release for a platform, exactly like InstanceEndpoints.LatestRelease.
    private static async Task<ClientRelease?> LatestClientRelease(SpacebarDatabase database, string platform, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var releases = EfProtocolReads.Bound(db);
        return await releases.ClientReleases.AsNoTracking()
            .Where(r => r.Enabled && r.Platform == platform)
            .OrderByDescending(r => r.PubDate).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
    }

    // "host_version array[integer, integer, integer]": parse the stored release name
    // ("0.0.75", "1.0.9015"); a name without three numeric parts degrades to [0, 0, 0].
    private static int[] HostVersion(string name)
    {
        var parts = name.Split('.');
        var version = new int[3];
        for (var i = 0; i < version.Length && i < parts.Length; i++)
            _ = int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out version[i]);
        return version;
    }

    // Package files are not hosted, so the manifest digest is taken over the URL the release
    // points at: stable for a given release row and shaped like the documented 64-char hex hash.
    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    // One query value: a repeated parameter is an array capped at one value, like the existing
    // /api/updates validation (BASE_TYPE_BAD_LENGTH).
    private static IResult? QueryParam(HttpRequest request, string name, out string? value)
    {
        var values = request.Query[name];
        value = values.Count > 0 ? values[0] : null;
        return values.Count > 1
            ? FieldError(request, name, "BASE_TYPE_BAD_LENGTH", "Must have 1 or fewer values.")
            : null;
    }

    private static IResult? RequiredParam(HttpRequest request, string name, out string? value)
    {
        if (QueryParam(request, name, out value) is { } error) return error;
        if (string.IsNullOrEmpty(value)) return FieldError(request, name, "BASE_TYPE_REQUIRED", "This field is required");
        return null;
    }

    private static IResult? RequiredChannel(HttpRequest request, out string? channel)
    {
        if (RequiredParam(request, "channel", out channel) is { } error) return error;
        return DesktopChannels.Contains(channel, StringComparer.Ordinal)
            ? null
            : FieldError(request, "channel", "BASE_TYPE_CHOICES", "Value must be one of " + string.Join(", ", DesktopChannels));
    }

    private static IResult? UnknownChannel(HttpRequest request, string channel) =>
        DesktopChannels.Contains(channel, StringComparer.Ordinal)
            ? null
            : Results.Json(new { code = 404, message = "Unknown Release Channel", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);

    // Same body as InstanceEndpoints.LatestRelease for a platform with no enabled release.
    private static IResult ClientReleaseNotFound(HttpRequest request) =>
        Results.Json(new { code = 404, message = "ClientRelease could not be found", request = SpacebarHttp.RequestLine(request) }, statusCode: 404);

}
