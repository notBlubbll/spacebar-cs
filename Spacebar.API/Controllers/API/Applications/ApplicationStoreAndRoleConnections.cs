// SPDX-License-Identifier: AGPL-3.0-or-later
// Official application management routes that are not part of the original Spacebar catalog:
// activity attachment upload, application entitlements, role-connection metadata, OAuth2 JWKS,
// SKU subscriptions and the per-user role connection. Entitlements/SKUs use the native
// dbo.store_skus / dbo.entitlements tables (0073); role connections and subscriptions live in
// 0078_app_role_connections.sql.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private const int EntitlementApplicationSubscription = 8;

    public static void MapApplicationsStoreAndRoleConnections(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));
        void MapOAuth(string method, string path, string[] scopes, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler, scopes)));

        // These paths accept BotToken or a user OAuth2 bearer token carrying the documented scope.
        MapOAuth("POST", App + "/attachment", ["applications.entitlements"], ApplicationAttachment);
        Map("POST", App + "/entitlements", CreateApplicationEntitlement);
        // Unconstrained ids so a malformed value reaches the handler and keeps its normal 404
        // instead of becoming an ASP.NET route miss.
        MapOAuth("GET", App + "/entitlements/{entitlementId}", ["applications.entitlements"], GetApplicationEntitlement);
        MapOAuth("DELETE", App + "/entitlements/{entitlementId}", ["applications.entitlements"], DeleteApplicationEntitlement);
        MapOAuth("POST", App + "/entitlements/{entitlementId}/consume", ["applications.entitlements"], ConsumeApplicationEntitlement);
        Map("GET", App + "/role-connections/metadata", RoleConnectionMetadata);
        Map("PUT", App + "/role-connections/metadata", RoleConnectionMetadata);
        // SKU ids are opaque catalog keys (nvarchar in dbo.store_skus), not route-constrained snowflakes.
        MapOAuth("GET", "/api/skus/{skuId}/subscriptions", ["applications.store.update"], SkuSubscriptions);
        MapOAuth("GET", "/api/skus/{skuId}/subscriptions/{subscriptionId}", ["applications.store.update"], SkuSubscriptions);

        // Public JWKS. No session: anyone may fetch the current signing public keys.
        app.MapGet(OAuth + "/keys", (SpacebarSessions sessions, IConfiguration configuration, IHostEnvironment environment) =>
            OAuthPublicKeys(sessions, configuration, environment));
        // The role-connection routes are OAuth2-only (role_connections.write); they cannot go
        // through Run, which authenticates session/bot credentials.
        foreach (string method in new[] { "GET", "PUT", "DELETE" })
            app.MapMethods("/api/users/@me/applications/{appId:long}/role-connection", [method],
                (Func<HttpContext, long, SpacebarDatabase, SpacebarSnowflake, CancellationToken, Task<IResult>>)UserRoleConnection);
    }

    internal sealed record OAuthGrant(long UserId, long ApplicationId, string[] Scopes);

    private static bool IsOpaqueBearer(HttpRequest request)
    {
        string value = request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && value.Length > 7 && !value[7..].Contains('.');
    }

    private static IResult OAuthUnauthorized() =>
        Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);

    private static IResult OAuthMissingAccess() =>
        Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

    private static async Task<(OAuthGrant? Grant, IResult? Error)> AuthenticateOAuth(
        HttpContext http, SqlConnection db, IReadOnlyCollection<string> allowedScopes, CancellationToken ct)
    {
        string header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.Length <= 7)
            return (null, SpacebarHttp.Unauthenticated(http.Request));
        await using var cmd = AccountSql.Command(db,
            "SELECT user_id, application_id, scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()",
            null, ("hash", OAuth2Routes.Hash(header[7..])));
        long user, application; string scopesJson;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return (null, OAuthUnauthorized());
            user = reader.GetInt64(0); application = reader.GetInt64(1); scopesJson = reader.GetString(2);
        }
        if (http.Request.RouteValues.TryGetValue("appId", out var routeValue) &&
            long.TryParse(routeValue?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long routeApplication) &&
            routeApplication != application)
            return (null, OAuthMissingAccess());
        var scopes = JsonSerializer.Deserialize<string[]>(scopesJson) ?? [];
        if (!scopes.Any(scope => allowedScopes.Contains(scope, StringComparer.Ordinal)))
            return (null, OAuthMissingAccess());
        return (new OAuthGrant(user, application, scopes), null);
    }

    private static async Task<GuildRow> AuthorizedAppById(Request r, long appId, bool ownerOnly = false)
    {
        var app = await FindApp(r, appId);
        if (r.OAuth is { } oauth)
        {
            if (oauth.ApplicationId != app.Id()) throw new GuildError(403, 50001, "Missing Access");
            return app;
        }
        if (app.Id("owner_id") != r.User && (ownerOnly || app["bot_user_id"] is null || app.Id("bot_user_id") != r.User))
            throw AppDenied();
        return app;
    }

    private static string RequiredSku(JsonElement body) =>
        body.TryGetProperty("sku_id", out var value) ? GuildInput.String(value, "sku_id", 1, 255) : throw GuildError.Invalid("sku_id");

    private static long RequiredId(JsonElement body, string field) =>
        body.TryGetProperty(field, out var value) ? GuildInput.Id(value, field) : throw GuildError.Invalid(field);

    private static string RequiredString(JsonElement body, string field, int min, int max) =>
        body.TryGetProperty(field, out var value) ? GuildInput.String(value, field, min, max) : throw GuildError.Invalid(field);

    private static async Task<bool> RowExists(Request r, string sql, long id) =>
        await AccountSql.Command(r.Connection, sql, r.Transaction, ("id", id)).ExecuteScalarAsync(r.Ct) is not null;

    // ---- POST /applications/{application_id}/attachment --------------------------------------

    private static async Task<IResult> ApplicationAttachment(Request r)
    {
        var app = await AuthorizedApp(r);
        int max = Math.Clamp(await r.Setting("cdn_maxAttachmentSize", 25 * 1024 * 1024), 1, 100 * 1024 * 1024);
        var (uploadedName, bytes) = await MediaStore.Multipart(r.Http.Request, max, r.Ct);
        var name = MediaStore.CleanName(uploadedName);
        if (!MediaStore.Safe(name)) throw GuildError.Invalid("file");
        var info = MediaContent.Detect(bytes);
        long id = r.Next();
        var path = $"attachments/{app.Id()}/{id}/{name}";
        r.Files.Add((path, info.StripMetadata(bytes)));
        string url = $"{r.Settings.Cdn}/attachments/{app.Id()}/{id}/{Uri.EscapeDataString(name)}";
        return Results.Json(new
        {
            attachment = new
            {
                id = Snow(id),
                filename = name,
                size = bytes.Length,
                url,
                proxy_url = url,
                content_type = info.Mime,
                width = info.Width,
                height = info.Height,
            }
        });
    }

    // ---- application entitlements -------------------------------------------------------------

    private const string EntitlementColumns =
        "id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at";

    private static async Task<Dictionary<string, object?>> ReadEntitlement(Request r, long appId, long entitlementId)
    {
        await using var cmd = AccountSql.Command(r.Connection,
            $"SELECT {EntitlementColumns} FROM dbo.entitlements WHERE id=@id AND application_id=@app AND deleted=0",
            r.Transaction, ("id", entitlementId), ("app", appId));
        await using var reader = await cmd.ExecuteReaderAsync(r.Ct);
        if (!await reader.ReadAsync(r.Ct)) throw new GuildError(404, 10004, "Unknown Entitlement");
        return AccountEndpoints.ReadEntitlement(reader);
    }

    private static async Task<IResult> CreateApplicationEntitlement(Request r)
    {
        var app = await AuthorizedApp(r);
        var body = await r.Body();
        GuildInput.Only(body, "sku_id", "owner_id", "owner_type");
        string skuId = RequiredSku(body);
        long ownerId = RequiredId(body, "owner_id");
        if (!body.TryGetProperty("owner_type", out var ownerTypeValue)) throw GuildError.Invalid("owner_type");
        int ownerType = GuildInput.Number(ownerTypeValue, "owner_type", 1, 2);

        await using (var sku = AccountSql.Command(r.Connection, "SELECT application_id FROM dbo.store_skus WHERE id=@sku", r.Transaction, ("sku", skuId)))
            if (await sku.ExecuteScalarAsync(r.Ct) is not long skuApp || skuApp != app.Id())
                throw new GuildError(404, 10027, "Unknown SKU");

        long? userId = null, guildId = null;
        if (ownerType == 2)
        {
            if (!await RowExists(r, "SELECT 1 FROM dbo.users WHERE id=@id AND deleted=0", ownerId)) throw new GuildError(404, 10013, "Unknown User");
            userId = ownerId;
        }
        else
        {
            if (!await RowExists(r, "SELECT 1 FROM dbo.guilds WHERE id=@id", ownerId)) throw GuildError.Guild();
            guildId = ownerId;
        }

        long id = r.Next();
        await using var insert = AccountSql.Command(r.Connection,
            """
            INSERT INTO dbo.entitlements (id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at)
            VALUES (@id, @sku, @app, @user, @guild, @type, 0, 0, 0, NULL, NULL);
            """, r.Transaction, ("id", id), ("sku", skuId), ("app", app.Id()), ("user", userId), ("guild", guildId),
            ("type", EntitlementApplicationSubscription));
        await insert.ExecuteNonQueryAsync(r.Ct);
        return Results.Json(AccountEndpoints.EntitlementJson(id, skuId, app.Id(), userId, guildId,
            EntitlementApplicationSubscription, false, false, 0, null, null));
    }

    private static long EntitlementRouteId(Request r) =>
        long.TryParse(r.Http.Request.RouteValues["entitlementId"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new GuildError(404, 10004, "Unknown Entitlement");

    private static async Task<IResult> GetApplicationEntitlement(Request r)
    {
        var app = await AuthorizedApp(r);
        return Results.Json(await ReadEntitlement(r, app.Id(), EntitlementRouteId(r)));
    }

    private static async Task<IResult> DeleteApplicationEntitlement(Request r)
    {
        var app = await AuthorizedApp(r);
        await using var cmd = AccountSql.Command(r.Connection,
            "UPDATE dbo.entitlements SET deleted=1 WHERE id=@id AND application_id=@app AND deleted=0",
            r.Transaction, ("id", EntitlementRouteId(r)), ("app", app.Id()));
        return await cmd.ExecuteNonQueryAsync(r.Ct) == 0
            ? throw new GuildError(404, 10004, "Unknown Entitlement")
            : Results.NoContent();
    }

    private static async Task<IResult> ConsumeApplicationEntitlement(Request r)
    {
        var app = await AuthorizedApp(r);
        await using var cmd = AccountSql.Command(r.Connection,
            "UPDATE dbo.entitlements SET consumed=1 WHERE id=@id AND application_id=@app AND deleted=0",
            r.Transaction, ("id", EntitlementRouteId(r)), ("app", app.Id()));
        return await cmd.ExecuteNonQueryAsync(r.Ct) == 0
            ? throw new GuildError(404, 10004, "Unknown Entitlement")
            : Results.NoContent();
    }

    // ---- application role-connection metadata -------------------------------------------------

    private static Dictionary<string, string?> Localizations(JsonElement value, string field, int max)
    {
        if (value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(field);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (result.Count >= 1521) throw GuildError.Invalid(field);
            result[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String when property.Value.GetString() is { } text && text.Length >= 1 && text.Length <= max => text,
                _ => throw GuildError.Invalid(field),
            };
        }
        return result;
    }

    private static List<Dictionary<string, object?>> ValidateRoleMetadata(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() > 5) throw GuildError.Invalid("metadata");
        var result = new List<Dictionary<string, object?>>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in body.EnumerateArray())
        {
            GuildInput.Only(item, "type", "key", "name", "name_localizations", "description", "description_localizations");
            if (!item.TryGetProperty("type", out var typeValue)) throw GuildError.Invalid("type");
            int type = GuildInput.Number(typeValue, "type", 1, 8);
            string key = RequiredString(item, "key", 1, 50);
            if (!keys.Add(key)) throw GuildError.Invalid("key");
            string name = RequiredString(item, "name", 1, 100);
            string description = RequiredString(item, "description", 1, 200);
            result.Add(new Dictionary<string, object?>
            {
                ["type"] = type,
                ["key"] = key,
                ["name"] = name,
                ["name_localizations"] = item.TryGetProperty("name_localizations", out var names) && names.ValueKind != JsonValueKind.Null
                    ? Localizations(names, "name_localizations", 100) : null,
                ["description"] = description,
                ["description_localizations"] = item.TryGetProperty("description_localizations", out var descriptions) && descriptions.ValueKind != JsonValueKind.Null
                    ? Localizations(descriptions, "description_localizations", 200) : null,
            });
        }
        return result;
    }

    private static async Task<IResult> RoleConnectionMetadata(Request r)
    {
        var app = await AuthorizedApp(r);
        if (r.Method == "GET")
        {
            await using var read = AccountSql.Command(r.Connection,
                "SELECT metadata FROM dbo.application_role_connections_metadata WHERE application_id=@app", r.Transaction, ("app", app.Id()));
            return await read.ExecuteScalarAsync(r.Ct) is string stored
                ? Results.Json(JsonSerializer.Deserialize<JsonElement>(stored))
                : Results.Json((object?)null);
        }
        JsonElement body;
        using (var document = await JsonDocument.ParseAsync(r.Http.Request.Body, cancellationToken: r.Ct))
            body = document.RootElement.Clone();
        if (body.ValueKind == JsonValueKind.Null)
        {
            await using var clear = AccountSql.Command(r.Connection,
                "UPDATE dbo.application_role_connections_metadata SET metadata=N'[]', updated_at=SYSUTCDATETIME() WHERE application_id=@app",
                r.Transaction, ("app", app.Id()));
            await clear.ExecuteNonQueryAsync(r.Ct);
            return Results.Json((object?)null);
        }
        var metadata = ValidateRoleMetadata(body);
        string json = JsonSerializer.Serialize(metadata);
        await using var write = AccountSql.Command(r.Connection,
            """
            UPDATE dbo.application_role_connections_metadata SET metadata=@json, updated_at=SYSUTCDATETIME() WHERE application_id=@app;
            IF @@ROWCOUNT=0
                INSERT INTO dbo.application_role_connections_metadata (application_id, metadata) VALUES (@app, @json);
            """, r.Transaction, ("app", app.Id()), ("json", json));
        await write.ExecuteNonQueryAsync(r.Ct);
        return Results.Json(metadata);
    }

    // ---- OAuth2 public keys --------------------------------------------------------------------

    private static IResult OAuthPublicKeys(SpacebarSessions sessions, IConfiguration configuration, IHostEnvironment environment)
    {
        var keys = new List<object?>();
        if (sessions.SigningPublicJwk() is { } key)
            keys.Add(new Dictionary<string, object?>
            {
                ["kty"] = "EC", ["use"] = "sig", ["kid"] = key.Kid, ["crv"] = "P-521",
                ["x"] = key.X, ["y"] = key.Y, ["alg"] = "ES512",
            });
        // The official OAuth2Key shape also documents an RSA signing key (RS256, use=sig).
        // Publish the instance RSA public key alongside the ES512 session key; it is persisted
        // like the EC signing key (Spacebar:Auth:RsaPrivateKeyPath, else the per-instance
        // LocalAppData/Spacebar/auth/<instance>/rsa.key) so the kid/modulus survive restarts.
        if (RsaPublicJwk(configuration, environment) is { } rsa)
            keys.Add(new Dictionary<string, object?>
            {
                ["kty"] = "RSA", ["use"] = "sig", ["kid"] = rsa.Kid, ["alg"] = "RS256",
                ["n"] = rsa.N, ["e"] = rsa.E,
            });
        return Results.Json(new { keys });
    }

    private static readonly Lock RsaKeyLock = new();
    private static (string Kid, string N, string E)? cachedRsaJwk;

    private static (string Kid, string N, string E) RsaPublicJwk(IConfiguration configuration, IHostEnvironment environment)
    {
        lock (RsaKeyLock)
        {
            if (cachedRsaJwk is { } cached) return cached;
            using var rsa = LoadOrCreateRsaKey(configuration, environment);
            var parameters = rsa.ExportParameters(false);
            var publicPem = rsa.ExportSubjectPublicKeyInfoPem().ReplaceLineEndings("\n").TrimEnd() + "\n";
            string kid = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(publicPem)));
            var jwk = (kid, WebEncoders.Base64UrlEncode(parameters.Modulus!), WebEncoders.Base64UrlEncode(parameters.Exponent!));
            cachedRsaJwk = jwk;
            return jwk;
        }
    }

    // Mirrors SpacebarSessions.LoadKey for the ES512 key: an operator-configured path wins,
    // otherwise a per-instance file under LocalAppData; a missing key is generated once and
    // installed atomically so concurrent instances never publish a torn PEM.
    private static RSA LoadOrCreateRsaKey(IConfiguration configuration, IHostEnvironment environment)
    {
        string path;
        var configured = configuration["Spacebar:Auth:RsaPrivateKeyPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            path = Path.GetFullPath(configured, environment.ContentRootPath);
        else
        {
            var instance = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(environment.ContentRootPath)))[..16];
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(home)) throw new InvalidOperationException("Configure Spacebar:Auth:RsaPrivateKeyPath for this service account.");
            path = Path.Combine(home, "Spacebar", "auth", instance, "rsa.key");
        }
        if (File.Exists(path)) return ReadRsaKey(path);
        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var generated = RSA.Create(2048);
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(new FileStream(temporary, options))) writer.Write(generated.ExportPkcs8PrivateKeyPem());
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { /* Another instance installed its complete key first. */ }
        }
        finally { File.Delete(temporary); }
        return ReadRsaKey(path);
    }

    private static RSA ReadRsaKey(string path)
    {
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    // ---- SKU subscriptions --------------------------------------------------------------------

    private const string SubscriptionColumns =
        "id, user_id, sku_ids, renewal_sku_ids, entitlement_ids, current_period_start, current_period_end, status, canceled_at, country";

    private static Dictionary<string, object?> ReadSubscription(SqlDataReader reader)
    {
        static string[] Ids(SqlDataReader reader, int ordinal) =>
            reader.IsDBNull(ordinal) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(ordinal)) ?? [];
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(reader.GetInt64(0)),
            ["user_id"] = AccountSql.Id(reader.GetInt64(1)),
            ["sku_ids"] = Ids(reader, 2),
            ["renewal_sku_ids"] = reader.IsDBNull(3) ? null : Ids(reader, 3),
            ["entitlement_ids"] = Ids(reader, 4),
            ["current_period_start"] = AccountEndpoints.IsoEntitlement(reader.GetDateTime(5)),
            ["current_period_end"] = AccountEndpoints.IsoEntitlement(reader.GetDateTime(6)),
            ["status"] = reader.GetInt32(7),
            ["canceled_at"] = reader.IsDBNull(8) ? null : AccountEndpoints.IsoEntitlement(reader.GetDateTime(8)),
            ["country"] = reader.IsDBNull(9) ? null : reader.GetString(9),
        };
    }

    private static async Task<IResult> SkuSubscriptions(Request r)
    {
        string skuId = r.Http.Request.RouteValues["skuId"]?.ToString() ?? "";
        if (skuId.Length is 0 or > 255) throw new GuildError(404, 10027, "Unknown SKU");
        await using (var sku = AccountSql.Command(r.Connection, "SELECT application_id FROM dbo.store_skus WHERE id=@sku", r.Transaction, ("sku", skuId)))
            if (await sku.ExecuteScalarAsync(r.Ct) is not long appId) throw new GuildError(404, 10027, "Unknown SKU");
            else await AuthorizedAppById(r, appId);

        long? userId = null;
        if (r.Http.Request.Query["user_id"].ToString() is { Length: > 0 } userText) userId = GuildInput.Id(userText, "user_id");
        // An OAuth2 subscription query is always the token user's own view.
        if (r.OAuth is { } oauth)
        {
            if (userId is long requested && requested != oauth.UserId) throw new GuildError(403, 50001, "Missing Access");
            userId = oauth.UserId;
        }
        var parameters = new List<(string Name, object? Value)> { ("sku", skuId) };
        if (userId is long user) parameters.Add(("user", user));

        long? subscription = null;
        if (r.Http.Request.RouteValues["subscriptionId"]?.ToString() is { Length: > 0 } subscriptionText)
        {
            if (!long.TryParse(subscriptionText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                throw new GuildError(404, 10004, "Unknown Subscription");
            subscription = parsed;
        }
        if (subscription is long subscriptionId)
        {
            parameters.Add(("id", subscriptionId));
            await using var single = AccountSql.Command(r.Connection,
                $"""
                SELECT {SubscriptionColumns} FROM dbo.store_subscriptions
                WHERE id=@id AND EXISTS (SELECT 1 FROM OPENJSON(sku_ids) WHERE [value]=@sku)
                {(userId is null ? "" : "AND user_id=@user")};
                """, r.Transaction, parameters.ToArray());
            await using var reader = await single.ExecuteReaderAsync(r.Ct);
            return await reader.ReadAsync(r.Ct)
                ? Results.Json(ReadSubscription(reader))
                : throw new GuildError(404, 10004, "Unknown Subscription");
        }

        string before = r.Http.Request.Query["before"].ToString();
        string after = r.Http.Request.Query["after"].ToString();
        if (before.Length > 0) { parameters.Add(("before", GuildInput.Id(before, "before"))); }
        if (after.Length > 0) { parameters.Add(("after", GuildInput.Id(after, "after"))); }
        int limit = 50;
        if (r.Http.Request.Query["limit"].ToString() is { Length: > 0 } limitText)
        {
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit)) throw GuildError.Invalid("limit");
            limit = Math.Clamp(limit, 1, 100);
        }
        parameters.Add(("limit", limit));
        await using var list = AccountSql.Command(r.Connection,
            $"""
            SELECT {SubscriptionColumns} FROM dbo.store_subscriptions
            WHERE EXISTS (SELECT 1 FROM OPENJSON(sku_ids) WHERE [value]=@sku)
            {(userId is null ? "" : "AND user_id=@user")}
            {(before.Length == 0 ? "" : "AND id<@before")}
            {(after.Length == 0 ? "" : "AND id>@after")}
            ORDER BY id DESC OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY;
            """, r.Transaction, parameters.ToArray());
        await using var listReader = await list.ExecuteReaderAsync(r.Ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await listReader.ReadAsync(r.Ct)) rows.Add(ReadSubscription(listReader));
        return Results.Json(rows);
    }

    // ---- OAuth2 user role connection ----------------------------------------------------------

    private static async Task<long> RequireOAuthScope(SqlConnection db, SqlTransaction tx, HttpContext http, long appId, string scope, CancellationToken ct)
    {
        string header = http.Request.Headers.Authorization.ToString();
        string? raw = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length > 7 ? header[7..] : null;
        if (raw is null) throw new GuildError(400, 40001, "Unauthorized. Provide a valid token and try again");
        await using var cmd = AccountSql.Command(db,
            "SELECT user_id, application_id, scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()",
            tx, ("hash", OAuth2Routes.Hash(raw)));
        long user, app; string scopesJson;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new GuildError(400, 40001, "Unauthorized. Provide a valid token and try again");
            user = reader.GetInt64(0); app = reader.GetInt64(1); scopesJson = reader.GetString(2);
        }
        if (app != appId) throw new GuildError(403, 50001, "Missing Access");
        var scopes = JsonSerializer.Deserialize<string[]>(scopesJson) ?? [];
        if (!scopes.Contains(scope, StringComparer.Ordinal)) throw new GuildError(403, 50001, "Missing Access");
        return user;
    }

    private static async Task<IResult> ReadRoleConnection(SqlConnection db, SqlTransaction tx, long appId, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT platform_name, platform_username, metadata FROM dbo.application_user_role_connections WHERE application_id=@app AND user_id=@user",
            tx, ("app", appId), ("user", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, object?>();
        if (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0)) result["platform_name"] = reader.GetString(0);
            result["platform_username"] = reader.IsDBNull(1) ? null : reader.GetString(1);
            result["metadata"] = reader.IsDBNull(2) ? new Dictionary<string, string>() :
                JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2)) ?? new Dictionary<string, string>();
        }
        else result["metadata"] = new Dictionary<string, string>();
        return Results.Json(result);
    }

    private static async Task<IResult> UpsertRoleConnection(SqlConnection db, SqlTransaction tx, HttpContext http, long appId, long userId, CancellationToken ct)
    {
        JsonElement body;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            body = document.RootElement.Clone();
        }
        catch (JsonException) { throw GuildError.Invalid("body"); }
        GuildInput.Only(body, "platform_name", "platform_username", "metadata");
        string? platformName = null, platformUsername = null;
        if (body.TryGetProperty("platform_name", out var nameValue) && nameValue.ValueKind != JsonValueKind.Null)
            platformName = GuildInput.String(nameValue, "platform_name", 0, 50);
        if (body.TryGetProperty("platform_username", out var usernameValue) && usernameValue.ValueKind != JsonValueKind.Null)
            platformUsername = GuildInput.String(usernameValue, "platform_username", 0, 100);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.TryGetProperty("metadata", out var metadataValue) && metadataValue.ValueKind != JsonValueKind.Null)
        {
            if (metadataValue.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("metadata");
            foreach (var property in metadataValue.EnumerateObject())
            {
                if (metadata.Count >= 5) throw GuildError.Invalid("metadata");
                metadata[property.Name] = GuildInput.String(property.Value, "metadata", 1, 100);
            }
        }
        string metadataJson = JsonSerializer.Serialize(metadata);
        await using var write = AccountSql.Command(db,
            """
            UPDATE dbo.application_user_role_connections
            SET platform_name=@name, platform_username=@username, metadata=@metadata, updated_at=SYSUTCDATETIME()
            WHERE application_id=@app AND user_id=@user;
            IF @@ROWCOUNT=0
                INSERT INTO dbo.application_user_role_connections (application_id, user_id, platform_name, platform_username, metadata)
                VALUES (@app, @user, @name, @username, @metadata);
            """, tx, ("app", appId), ("user", userId), ("name", platformName), ("username", platformUsername), ("metadata", metadataJson));
        await write.ExecuteNonQueryAsync(ct);
        return Results.Json(new Dictionary<string, object?>
        {
            ["platform_name"] = platformName,
            ["platform_username"] = platformUsername,
            ["metadata"] = metadata,
        });
    }

    private static async Task<IResult> UserRoleConnection(HttpContext http, long appId, SpacebarDatabase database, SpacebarSnowflake ids, CancellationToken ct)
    {
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            long user = await RequireOAuthScope(db, tx, http, appId, "role_connections.write", ct);
            IResult result = http.Request.Method switch
            {
                "GET" => await ReadRoleConnection(db, tx, appId, user, ct),
                "PUT" => await UpsertRoleConnection(db, tx, http, appId, user, ct),
                _ => await DeleteRoleConnection(db, tx, appId, user, ct),
            };
            await tx.CommitAsync(ct);
            return result;
        }
        catch (GuildError error) { return error.Result; }
    }

    private static async Task<IResult> DeleteRoleConnection(SqlConnection db, SqlTransaction tx, long appId, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "DELETE dbo.application_user_role_connections WHERE application_id=@app AND user_id=@user",
            tx, ("app", appId), ("user", userId));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }
}
