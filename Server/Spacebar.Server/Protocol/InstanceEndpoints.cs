using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;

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
        app.MapGet("/api/policies/instance", (InstanceSettings s) => new
        {
            instanceName = s.Name, serverName = s.Get("ServerName") ?? new Uri(s.PublicOrigin).Authority,
            instanceDescription = s.Description, frontPage = s.Get("FrontPage"), tosPage = s.Get("TosPage"),
            correspondenceEmail = s.Get("CorrespondenceEmail"), correspondenceUserID = s.Get("CorrespondenceUserID"),
            image = s.Get("Image"), instanceId = s.Id, autoCreateBotUsers = s.PublicSettings.GetValue("Spacebar:General:AutoCreateBotUsers", false)
        });
        app.MapGet("/api/gateway", (InstanceSettings s) => new { url = s.Gateway });
        app.MapGet("/api/gateway/bot", (InstanceSettings s) => new { url = s.Gateway, shards = 1,
            session_start_limit = new { total = 1000, remaining = 999, reset_after = 14400000, max_concurrency = 1 } });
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
        app.MapGet("/api/policies/instance/domains", (InstanceSettings s) => new { admin = s.Admin, api = s.Api + "/api/",
            apiEndpoint = s.Api, cdn = s.Cdn, defaultApiVersion = s.DefaultVersion, gateway = s.Gateway });
        app.MapGet("/api/updates", LatestRelease);
        app.MapGet("/api/download", LatestRelease);
        app.MapGet("/api/policies/stats", InstanceStats);
        app.MapGet("/api/experiments", () => new { fingerprint = "", assignments = Array.Empty<object>(), guild_experiments = Array.Empty<object>() });
        app.MapGet("/api/scheduled-maintenances/upcoming.json", () => new { page = new { }, scheduled_maintenances = new { } });
        app.MapPost("/api/science", () => Results.NoContent());
        app.MapPost("/api/track", () => Results.NoContent());
        foreach (var path in new[] { "/api/beaker", "/api/metrics", "/api/metrics/v2" })
            app.MapPost(path, () => Results.NoContent()).AddEndpointFilter(RequireSession);
        app.MapGet("/api/collectibles-categories", () => Array.Empty<object>()).AddEndpointFilter(RequireSession);
        app.MapGet("/api/collectibles-shop", () => new { shop_blocks = Array.Empty<object>(), categories = Array.Empty<object>() }).AddEndpointFilter(RequireSession);
    }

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

    private static async Task<IResult> LatestRelease(HttpRequest request, string? platform, SpacebarDatabase database, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(platform)) return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(request), errors = new {
            platform = new { _errors = new[] { new { code = "BASE_TYPE_REQUIRED", message = "This field is required" } } } } });
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT TOP (1) name, pub_date, url, notes FROM dbo.client_release WHERE enabled = 1 AND platform = @platform ORDER BY pub_date DESC, id DESC";
        cmd.Parameters.Add("@platform", SqlDbType.NVarChar, -1).Value = platform;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound(new { message = "Not found", code = 404 });
        if (request.Path.StartsWithSegments("/api/download"))
        {
            if (!Uri.TryCreate(reader.GetString(2), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                return Results.Problem("The configured client release URL is invalid.");
            return Results.Redirect(url.AbsoluteUri);
        }
        return Results.Ok(new { name = reader.GetString(0), pub_date = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
            url = reader.GetString(2), notes = reader.IsDBNull(3) ? null : reader.GetString(3) });
    }

    private static async Task<IResult> InstanceStats(HttpRequest request, SpacebarSessions sessions, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        var user = await sessions.FindUserAsync(request.Headers.Authorization.ToString(), ct);
        if (!user.HasValue) return SpacebarHttp.Unauthenticated(request);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        if (!settings.PublicSettings.GetValue("Spacebar:Security:StatsWorldReadable", true))
        {
            cmd.CommandText = "SELECT rights FROM dbo.users WHERE id = @id";
            cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = user.Value;
            var rights = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            if ((rights & ((1L << 48) | 1L)) == 0) return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        }
        cmd.CommandText = "SELECT (SELECT COUNT_BIG(*) FROM dbo.users), (SELECT COUNT_BIG(*) FROM dbo.guilds), (SELECT COUNT_BIG(*) FROM dbo.messages), (SELECT COUNT_BIG(*) FROM dbo.members)";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return Results.Ok(new { counts = new { user = reader.GetInt64(0), guild = reader.GetInt64(1), message = reader.GetInt64(2), members = reader.GetInt64(3) } });
    }

    private static void MapAsset(WebApplication app, string path, string file, string mime)
    {
        var assembly = typeof(InstanceEndpoints).Assembly;
        var resource = $"Spacebar.Server.Protocol.Assets.{file}";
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
