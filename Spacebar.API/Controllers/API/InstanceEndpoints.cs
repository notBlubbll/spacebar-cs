using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal static class InstanceEndpoints
{
    public static void MapInstance(this WebApplication app)
    {
        foreach (var path in new[] { "/healthz", "/readyz", "/api/-/healthz", "/api/-/readyz" })
            app.MapGet(path, DatabaseHealth);

        MapAsset(app, "/", "index.html", "text/html; charset=utf-8");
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
        app.MapGet("/api/policies/instance/domains", (InstanceSettings s) => new { admin = s.Admin, api = (s.Api + "/api/").Replace("//api/", "/api/"),
            apiEndpoint = s.Api, cdn = s.Cdn, defaultApiVersion = s.DefaultVersion, gateway = s.Gateway });
        app.MapGet("/api/updates", LatestRelease);
        app.MapGet("/api/download", LatestRelease);
        app.MapGet("/api/policies/stats", InstanceStats);
        app.MapGet("/api/experiments", Experiments);
        // science.ts and track.ts are authentication:never and res.sendStatus(204) under an explicit TODO.
        app.MapPost("/api/science", () => Results.NoContent());
        app.MapPost("/api/track", () => Results.NoContent());
        foreach (var path in new[] { "/api/beaker", "/api/metrics", "/api/metrics/v2" })
            app.MapPost(path, () => Results.NoContent()).AddEndpointFilter(RequireSession);
    }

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
}
