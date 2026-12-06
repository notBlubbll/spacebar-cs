// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/routes/applications/#application_id/{public,rpc,external-assets,
// proxy-tickets,embedded-activity-config,activity-instances/#instance_id,widget-config,widget-configs,
// widget/refresh,users/#user_id/widget-data,application-command-index}.ts +
// src/api/routes/guilds/#guild_id/application-commands/#application_id.ts +
// src/api/routes/channels/#channel_id/application-command-index.ts +
// src/api/routes/users/@me/application-command-index.ts.
//
// POST /applications/{id}/reset (bot token/secret reset behind a TOTP throttle) already exists in
// OAuth2Management.cs (ResetClientSecret, mapped from ApplicationEndpoints.MapApplications) -- not
// duplicated here; see .opencode-findings/accounts-apps-extra-implementation.md.
//
// Activity launch records and instance serialization are shared with Community/EmbeddedActivities.cs.
//
// Partial file of ApplicationEndpoints to reuse its Request/Run/AuthorizedApp/FindApp/CheckMfa plumbing
// instead of duplicating it; owns its own MapApplicationsExtra(app) entry point because MapApplications
// is a parent-owned file this slice does not edit (same convention EmailPhoneVerification.cs/
// NotificationPrefs.cs/DataHarvest.cs use for AccountEndpoints).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    public static void MapApplicationsExtra(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));

        Map("GET", App + "/public", PublicAppDetail);
        Map("GET", App + "/rpc", RpcAppDetail);
        Map("POST", App + "/external-assets", ExternalAssets);
        Map("POST", App + "/proxy-tickets", ProxyTickets);
        Map("GET", App + "/embedded-activity-config", GetEmbeddedActivityConfig);
        Map("PATCH", App + "/embedded-activity-config", PatchEmbeddedActivityConfig);
        Map("GET", App + "/activity-instances/{instanceId}", LookupLiveActivity);
        Map("GET", App + "/widget-config", GetWidgetConfig);
        Map("PUT", App + "/widget-config", PutWidgetConfig);
        Map("DELETE", App + "/widget-config", DeleteWidgetConfig);
        Map("POST", App + "/widget-config/assets", PostWidgetAsset);
        Map("GET", App + "/widget-configs", GetWidgetConfigs);
        Map("POST", App + "/widget/refresh", RefreshWidget);
        foreach (string method in new[] { "GET", "PUT", "PATCH", "DELETE" })
            Map(method, App + "/users/{userId}/widget-data", WidgetData);
        Map("GET", "/api/users/@me/application-command-index", UserCommandIndex);
        Map("GET", "/api/channels/{channelId:long}/application-command-index", ChannelCommandIndex);
        Map("GET", "/api/guilds/{guildId:long}/application-commands/{appId:long}", GuildApplicationCommandsSingle);
    }

    // ---- public app detail / rpc --------------------------------------------------------------

    private static readonly string[] PublicAppFields =
        ["id", "name", "icon", "description", "summary", "type", "hook", "verify_key", "flags", "tags", "cover_image", "terms_of_service_url", "privacy_policy_url", "bot_public", "install_params"];

    private static GuildRow PublicProjection(GuildRow app)
    {
        var result = new GuildRow();
        foreach (var field in PublicAppFields) result[field] = app.TryGetValue(field, out var v) ? v : null;
        return result;
    }

    private static async Task<IResult> PublicAppDetail(Request r) => Results.Json(PublicProjection(await FindApp(r, r.Id("appId"))));

    private static async Task<IResult> RpcAppDetail(Request r)
    {
        var projected = PublicProjection(await FindApp(r, r.Id("appId")));
        projected["rpc_origins"] = Array.Empty<string>();
        return Results.Json(projected);
    }

    // ---- external-assets: stateless proxy-path derivation -------------------------------------

    private static bool AcceptableExternalUrl(string url, out Uri parsed)
    {
        parsed = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null!;
        return parsed != null && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp) && parsed.UserInfo.Length == 0;
    }

    private static string ExternalAssetPath(Uri uri, byte[] key)
    {
        var query = uri.Query.Length == 0 ? "" : Uri.EscapeDataString(uri.Query) + "/";
        var path = $"{query}{uri.Scheme}/{uri.Authority}{uri.AbsolutePath}";
        var digest = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(HMACSHA1.HashData(key, Encoding.UTF8.GetBytes(path)));
        return $"external/{digest}/{path}";
    }

    private static async Task<IResult> ExternalAssets(Request r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "urls");
        if (!body.TryGetProperty("urls", out var urls) || urls.ValueKind != JsonValueKind.Array || urls.GetArrayLength() is 0 or > 25) throw GuildError.Invalid("urls");
        var assets = new List<object>();
        var signature = await r.Setting<string?>("security_requestSignature", null);
        var key = string.IsNullOrEmpty(signature) ? await SignedTicket.Secret(r.Connection, r.Transaction, "security_externalAssetKey", r.Ct) : Encoding.UTF8.GetBytes(signature);
        foreach (var item in urls.EnumerateArray())
        {
            var url = GuildInput.String(item, "urls", 1, 2048);
            if (!AcceptableExternalUrl(url, out var uri)) throw GuildError.Invalid("urls");
            assets.Add(new { url, external_asset_path = ExternalAssetPath(uri, key) });
        }
        return Results.Json(assets);
    }

    // ---- proxy-tickets: embedded-activity proxy signing ----------------------------------------

    private static async Task<IResult> ProxyTickets(Request r)
    {
        var appId = r.Id("appId");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.embedded_activities WHERE application_id=@id", ("id", appId)) is null) throw UnknownApp();
        var body = await r.OptionalBody();
        long? channelId = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("channel_id", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            channelId = GuildInput.Id(c, "channel_id");
            if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@id", ("id", channelId)) is null) throw GuildError.Channel();
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, channelId.Value) & GuildPerm.View) == 0) throw GuildError.Channel();
        }
        var secret = await SignedTicket.Secret(r.Connection, r.Transaction, "security_accountTicketKey", r.Ct);
        var claims = new Dictionary<string, string> { ["uid"] = Snow(r.User), ["app"] = Snow(appId) };
        if (channelId is long cid) claims["cid"] = Snow(cid);
        var ticket = SignedTicket.Issue(secret, "proxy_ticket", claims, TimeSpan.FromMinutes(5));
        return Results.Json(new { ticket });
    }

    // ---- embedded-activity-config: scoped per application (see file header) -------------------

    private static readonly string[] ActivityPlatforms = ["web", "android", "ios"];

    private static async Task<GuildRow?> ActivityConfigRow(Request r, long appId) =>
        (await r.Db.Rows("SELECT application_id, supported_platforms, default_orientation_lock_state, tablet_default_orientation_lock_state, requires_age_gate, activity_preview_video_asset_id FROM dbo.application_activity_configs WHERE application_id=@id", ("id", appId))).SingleOrDefault();

    private static object ActivityConfigShape(GuildRow? row) => row is null
        ? new { supported_platforms = new[] { "web" }, default_orientation_lock_state = 1, tablet_default_orientation_lock_state = 1, requires_age_gate = false, activity_preview_video_asset_id = (string?)null }
        : new
        {
            supported_platforms = JsonSerializer.Deserialize<JsonElement>((string)row["supported_platforms"]!),
            default_orientation_lock_state = row.Int("default_orientation_lock_state"),
            tablet_default_orientation_lock_state = row.Int("tablet_default_orientation_lock_state"),
            requires_age_gate = (bool)row["requires_age_gate"]!,
            activity_preview_video_asset_id = row["activity_preview_video_asset_id"] as string,
        };

    private static async Task<IResult> GetEmbeddedActivityConfig(Request r)
    {
        var app = await AuthorizedApp(r, true);
        return Results.Json(await ShelfActivityConfig(r, await RequireEmbeddedActivity(r, app.Id()), app.Id()));
    }

    private static async Task<GuildRow> RequireEmbeddedActivity(Request r, long id) =>
        (await r.Db.Rows("SELECT config,shelf_rank FROM dbo.embedded_activities WHERE application_id=@id", ("id", id))).SingleOrDefault() ?? throw UnknownApp();

    private static async Task<IResult> PatchEmbeddedActivityConfig(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var activity = await RequireEmbeddedActivity(r, app.Id());
        var body = await r.Body();
        GuildInput.Only(body, "supported_platforms", "default_orientation_lock_state", "tablet_default_orientation_lock_state", "requires_age_gate", "activity_preview_video_asset_id");
        var existing = await ActivityConfigRow(r, app.Id());

        var platforms = existing != null ? JsonSerializer.Deserialize<string[]>((string)existing["supported_platforms"]!)!.ToList() : ["web"];
        var orientation = existing?.Int("default_orientation_lock_state") ?? 1;
        var tabletOrientation = existing?.Int("tablet_default_orientation_lock_state") ?? 1;
        var ageGate = existing != null && (bool)existing["requires_age_gate"]!;
        var preview = existing?["activity_preview_video_asset_id"] as string;

        if (body.TryGetProperty("supported_platforms", out var sp) && sp.ValueKind != JsonValueKind.Null)
        {
            if (sp.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("supported_platforms");
            var distinct = sp.EnumerateArray().Select(x => GuildInput.String(x, "supported_platforms", 1, 16)).Distinct().ToList();
            if (distinct.Count == 0 || distinct.Any(p => !ActivityPlatforms.Contains(p))) throw GuildError.Invalid("supported_platforms");
            platforms = distinct;
        }
        if (body.TryGetProperty("default_orientation_lock_state", out var o1) && o1.ValueKind != JsonValueKind.Null) orientation = GuildInput.Number(o1, "default_orientation_lock_state", 1, 3);
        if (body.TryGetProperty("tablet_default_orientation_lock_state", out var o2) && o2.ValueKind != JsonValueKind.Null) tabletOrientation = GuildInput.Number(o2, "tablet_default_orientation_lock_state", 1, 3);
        if (body.TryGetProperty("requires_age_gate", out var gate) && gate.ValueKind != JsonValueKind.Null) ageGate = GuildInput.Bool(gate, "requires_age_gate");
        if (body.TryGetProperty("activity_preview_video_asset_id", out var pv))
            preview = pv.ValueKind == JsonValueKind.Null ? null : GuildInput.String(pv, "activity_preview_video_asset_id", 1, 300);

        await r.Db.Write("""
            MERGE dbo.application_activity_configs AS target USING (SELECT @id AS application_id) AS source ON target.application_id=source.application_id
            WHEN MATCHED THEN UPDATE SET supported_platforms=@platforms, default_orientation_lock_state=@orient, tablet_default_orientation_lock_state=@tabletOrient, requires_age_gate=@gate, activity_preview_video_asset_id=@preview, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (application_id, supported_platforms, default_orientation_lock_state, tablet_default_orientation_lock_state, requires_age_gate, activity_preview_video_asset_id)
                VALUES (@id, @platforms, @orient, @tabletOrient, @gate, @preview);
            """, ("id", app.Id()), ("platforms", JsonSerializer.Serialize(platforms)), ("orient", orientation), ("tabletOrient", tabletOrientation), ("gate", ageGate), ("preview", preview));

        return Results.Json(await ShelfActivityConfig(r, activity, app.Id()));
    }

    // ---- widget-config family --------------------------------------------------------------------

    private static async Task<GuildRow?> WidgetConfigRow(Request r, long appId) =>
        (await r.Db.Rows("SELECT application_id, config_id, surfaces, assets, is_public, updated_at FROM dbo.application_widget_configs WHERE application_id=@id", ("id", appId))).SingleOrDefault();

    private static object? WidgetConfigShape(GuildRow? row) => row is null ? null : new
    {
        config_id = Snow(row.Id("config_id")),
        surfaces = JsonSerializer.Deserialize<JsonElement>((string)row["surfaces"]!),
        assets = JsonSerializer.Deserialize<JsonElement>((string)row["assets"]!),
        updated_at = row["updated_at"],
    };

    private static MediaStore OpenMediaStore(Request r) => new(r.Http.RequestServices.GetRequiredService<IConfiguration>(), r.Http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);

    private static async Task<IResult> GetWidgetConfig(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var row = await WidgetConfigRow(r, app.Id());
        return Results.Json(new { config = WidgetConfigShape(row), @public = row != null && (bool)row["is_public"]! });
    }

    private static async Task<IResult> PutWidgetConfig(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var body = await r.Body();
        GuildInput.Only(body, "surfaces", "public", "asset_keys", "retained_asset_keys");
        if (body.TryGetProperty("surfaces", out var surfacesEl) && surfacesEl.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("surfaces");
        var surfacesJson = body.TryGetProperty("surfaces", out var s2) ? s2.GetRawText() : "{}";
        if (surfacesJson.Length > 131072) throw GuildError.Invalid("surfaces");
        bool? isPublic = body.TryGetProperty("public", out var pub) && pub.ValueKind is JsonValueKind.True or JsonValueKind.False ? pub.GetBoolean() : null;

        HashSet<string>? known = null;
        if (body.TryGetProperty("asset_keys", out var ak) && ak.ValueKind != JsonValueKind.Null)
        {
            if (ak.ValueKind != JsonValueKind.Array || ak.GetArrayLength() > 20 || ak.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) throw GuildError.Invalid("asset_keys");
            known = ak.EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        }
        var retained = new HashSet<string>();
        if (body.TryGetProperty("retained_asset_keys", out var rk) && rk.ValueKind != JsonValueKind.Null)
        {
            if (rk.ValueKind != JsonValueKind.Array || rk.GetArrayLength() > 20 || rk.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) throw GuildError.Invalid("retained_asset_keys");
            retained = rk.EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        }

        var existing = await WidgetConfigRow(r, app.Id());
        var assets = existing != null ? JsonSerializer.Deserialize<List<JsonElement>>((string)existing["assets"]!)! : [];
        string Key(JsonElement a) => a.GetProperty("key").GetString()!;
        var kept = assets.Where(a => retained.Contains(Key(a)) || (known != null && !known.Contains(Key(a)))).ToList();
        var dropped = assets.Where(a => !kept.Any(k => Key(k) == Key(a))).ToList();
        var configId = existing?.Id("config_id") ?? r.Next();

        await r.Db.Write("""
            MERGE dbo.application_widget_configs AS target USING (SELECT @id AS application_id) AS source ON target.application_id=source.application_id
            WHEN MATCHED THEN UPDATE SET surfaces=@surfaces, assets=@assets, is_public=COALESCE(@isPublic,is_public), updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (application_id, config_id, surfaces, assets, is_public) VALUES (@id, @configId, @surfaces, @assets, COALESCE(@isPublic,CAST(0 AS bit)));
            """, ("id", app.Id()), ("surfaces", surfacesJson), ("assets", JsonSerializer.Serialize(kept)), ("isPublic", isPublic), ("configId", configId));

        if (dropped.Count > 0)
        {
            var media = OpenMediaStore(r);
            foreach (var asset in dropped)
                try { media.Delete($"app-assets/{app.Id()}/{asset.GetProperty("asset_id").GetString()}"); } catch (IOException) { }
        }

        var updated = await WidgetConfigRow(r, app.Id());
        return Results.Json(new { config = WidgetConfigShape(updated), @public = updated != null && (bool)updated["is_public"]! });
    }

    private static async Task<IResult> DeleteWidgetConfig(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var existing = await WidgetConfigRow(r, app.Id());
        if (existing != null)
        {
            await r.Db.Write("DELETE FROM dbo.application_widget_configs WHERE application_id=@id", ("id", app.Id()));
            var assets = JsonSerializer.Deserialize<List<JsonElement>>((string)existing["assets"]!)!;
            if (assets.Count > 0)
            {
                var media = OpenMediaStore(r);
                foreach (var asset in assets)
                    try { media.Delete($"app-assets/{app.Id()}/{asset.GetProperty("asset_id").GetString()}"); } catch (IOException) { }
            }
        }
        return Results.NoContent();
    }

    private static readonly string[] WidgetImagePrefixes = ["data:image/png;base64,", "data:image/jpeg;base64,", "data:image/gif;base64,", "data:image/webp;base64,"];

    private static async Task<IResult> PostWidgetAsset(Request r)
    {
        var app = await AuthorizedApp(r, true);
        var body = await r.Body();
        GuildInput.Only(body, "image");
        var image = RequiredText(body, "image", 1, 11_000_000);
        if (!WidgetImagePrefixes.Any(p => image.StartsWith(p, StringComparison.Ordinal))) throw GuildError.Invalid("image");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(image[(image.IndexOf(',') + 1)..]); } catch (FormatException) { throw GuildError.Invalid("image"); }
        if (bytes.Length > 8 * 1024 * 1024) throw GuildError.Invalid("image");
        var type = MediaContent.Detect(bytes);
        if (type.Width is null or 0 || type.Height is null or 0) throw GuildError.Invalid("image");

        var existing = await WidgetConfigRow(r, app.Id());
        var assets = existing != null ? JsonSerializer.Deserialize<List<JsonElement>>((string)existing["assets"]!)! : [];
        if (assets.Count >= 20) throw GuildError.Invalid("A widget can have up to 20 images.");
        var assetId = Snow(r.Next());
        var key = $"app-assets/{app.Id()}/{assetId}";
        await OpenMediaStore(r).Write(key, type.StripMetadata(bytes), r.Ct);
        var asset = new { key = assetId, asset_id = assetId, width = type.Width, height = type.Height, is_animated = type.Animated, updated_at = DateTime.UtcNow };
        assets.Add(JsonSerializer.SerializeToElement(asset));
        var configId = existing?.Id("config_id") ?? r.Next();
        await r.Db.Write("""
            MERGE dbo.application_widget_configs AS target USING (SELECT @id AS application_id) AS source ON target.application_id=source.application_id
            WHEN MATCHED THEN UPDATE SET assets=@assets, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (application_id, config_id, assets) VALUES (@id, @configId, @assets);
            """, ("id", app.Id()), ("assets", JsonSerializer.Serialize(assets)), ("configId", configId));
        return Results.Json(asset, statusCode: 201);
    }

    private static async Task<IResult> GetWidgetConfigs(Request r)
    {
        var appId = r.Id("appId");
        var row = await WidgetConfigRow(r, appId);
        if (row is null || !(bool)row["is_public"]!) return Results.Json(Array.Empty<object>());
        return Results.Json(new[] { new { application_id = Snow(appId), config = WidgetConfigShape(row) } });
    }

    private static async Task<IResult> RefreshWidget(Request r)
    {
        var row = await WidgetConfigRow(r, r.Id("appId"));
        if (row is null || !(bool)row["is_public"]!) throw UnknownApp();
        return Results.NoContent();
    }

    // ---- per-user widget-data -------------------------------------------------------------------

    private static async Task<(GuildRow App, long UserId)> ResolveWidgetDataTarget(Request r)
    {
        var app = await FindApp(r, r.Id("appId"));
        if (app.Id("owner_id") != r.User && (app["bot_user_id"] == null || app.Id("bot_user_id") != r.User)) throw AppDenied();
        var route = (string)r.Http.Request.RouteValues["userId"]!;
        var userId = route == "@me" ? r.User : GuildInput.Id(route, "userId");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@id", ("id", userId)) is null) throw new GuildError(404, 10013, "Unknown User");
        return (app, userId);
    }

    private static object WidgetDataShape(long appId, long userId, GuildRow? row) => new
    {
        application_id = Snow(appId),
        user_id = Snow(userId),
        username = row?["username"],
        data = row != null ? JsonSerializer.Deserialize<JsonElement>((string)row["data"]!) : JsonSerializer.SerializeToElement(new { }),
        updated_at = row?["updated_at"],
    };

    private static async Task<IResult> WidgetData(Request r)
    {
        var (app, userId) = await ResolveWidgetDataTarget(r);
        var existing = (await r.Db.Rows("SELECT username, data, updated_at FROM dbo.application_widget_data WHERE application_id=@a AND user_id=@u", ("a", app.Id()), ("u", userId))).SingleOrDefault();
        if (r.Method == "GET") return Results.Json(WidgetDataShape(app.Id(), userId, existing));
        if (r.Method == "DELETE")
        {
            await r.Db.Write("DELETE FROM dbo.application_widget_data WHERE application_id=@a AND user_id=@u", ("a", app.Id()), ("u", userId));
            return Results.NoContent();
        }

        var body = await r.Body();
        GuildInput.Only(body, "username", "data");
        var merge = r.Method == "PATCH";
        Dictionary<string, JsonElement> data = merge && existing != null ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>((string)existing["data"]!)! : [];
        if (body.TryGetProperty("data", out var incoming) && incoming.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in incoming.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null) { if (merge) data.Remove(prop.Name); continue; }
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString()!.Length <= 1024) data[prop.Name] = prop.Value;
                else if (prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False) data[prop.Name] = prop.Value;
                else throw GuildError.Invalid("data");
            }
        }
        else if (!merge) data = [];
        string? username = existing?["username"] as string;
        if (body.TryGetProperty("username", out var u2)) username = u2.ValueKind == JsonValueKind.Null ? null : GuildInput.String(u2, "username", 0, 256);
        else if (!merge) username = null;

        await r.Db.Write("""
            MERGE dbo.application_widget_data AS target USING (SELECT @a AS application_id, @u AS user_id) AS source
                ON target.application_id=source.application_id AND target.user_id=source.user_id
            WHEN MATCHED THEN UPDATE SET username=@username, data=@data, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (application_id, user_id, username, data) VALUES (@a, @u, @username, @data);
            """, ("a", app.Id()), ("u", userId), ("username", username), ("data", JsonSerializer.Serialize(data)));

        var updated = (await r.Db.Rows("SELECT username, data, updated_at FROM dbo.application_widget_data WHERE application_id=@a AND user_id=@u", ("a", app.Id()), ("u", userId))).Single();
        return Results.Json(WidgetDataShape(app.Id(), userId, updated));
    }

    // ---- application-command-index: self / channel / single-app-in-guild ----------------------

    private static async Task<IResult> UserCommandIndex(Request r)
    {
        var apps = await r.Db.Rows("SELECT DISTINCT application_id FROM dbo.application_authorizations WHERE user_id=@u AND integration_type=1", ("u", r.User));
        var ids = apps.Select(a => a.Id("application_id")).Where(id => id > 0).ToArray();
        var appRows = ids.Length == 0 ? [] : await r.Db.Rows($"SELECT id,name,icon,description,CONVERT(varchar(20),flags) AS flags,bot_user_id AS bot_id FROM dbo.applications WHERE id IN ({string.Join(',', ids)}) ORDER BY id");
        var commands = ids.Length == 0 ? [] : await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE c.guild_id IS NULL AND c.application_id IN ({string.Join(',', ids)}) AND EXISTS (SELECT 1 FROM OPENJSON(c.integration_types) WHERE value='1') ORDER BY c.id");
        var locale = await Locale(r);
        return Results.Json(new { applications = appRows, application_commands = commands.Select(c => ProjectCommand(c, locale)).ToArray(), version = Snow(commands.Select(c => c.Id("version")).DefaultIfEmpty().Max()) });
    }

    private static async Task<IResult> ChannelCommandIndex(Request r)
    {
        var channelId = r.Id("channelId");
        var type = await r.Db.Scalar("SELECT type FROM dbo.channels WHERE id=@c", ("c", channelId));
        var recipients = await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c", channelId));
        if (!recipients.Any(x => x.Id("user_id") == r.User)) throw GuildError.Channel();
        var others = Convert.ToInt32(type) == 1 ? recipients.Select(x => x.Id("user_id")).Where(id => id != r.User).ToArray() : [];
        var apps = others.Length == 0 ? [] : await r.Db.Rows($"SELECT id,name,description,icon,flags,bot_user_id AS bot_id FROM dbo.applications WHERE bot_user_id IN ({string.Join(',', others)}) ORDER BY id");
        var commands = others.Length == 0 ? [] : await r.Db.Rows($"""
            SELECT {CommandFields} FROM dbo.application_commands c JOIN dbo.applications a ON a.id=c.application_id
            WHERE a.bot_user_id IN ({string.Join(',', others)}) AND c.guild_id IS NULL
            AND (NOT EXISTS (SELECT 1 FROM OPENJSON(c.integration_types)) OR EXISTS (SELECT 1 FROM OPENJSON(c.integration_types) WHERE value='0'))
            AND ((NOT EXISTS (SELECT 1 FROM OPENJSON(c.contexts)) AND COALESCE(c.dm_permission,1)=1) OR EXISTS (SELECT 1 FROM OPENJSON(c.contexts) WHERE value='1')) ORDER BY c.id
            """);
        var locale = await Locale(r);
        return Results.Json(new { applications = apps, application_commands = commands.Select(c => ProjectCommand(c, locale)).ToArray(), version = Snow(commands.Select(c => c.Id("version")).DefaultIfEmpty().Max()) });
    }

    private static async Task<IResult> GuildApplicationCommandsSingle(Request r)
    {
        var guild = r.Id("guildId");
        var appId = r.Id("appId");
        await r.Guild.Authority(guild, GuildPerm.Guild);
        var app = await FindApp(r, appId);
        if (app["bot_user_id"] == null || await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@m", ("g", guild), ("m", app["bot_user_id"])) is null)
            throw UnknownApp();
        var commands = await r.Db.Rows($"SELECT {CommandFields} FROM dbo.application_commands c WHERE c.application_id=@a AND (c.guild_id IS NULL OR c.guild_id=@g) ORDER BY c.id", ("a", appId), ("g", guild));
        var locale = await Locale(r);
        return Results.Json(new { application_commands = commands.Select(c => ProjectCommand(c, locale)).ToArray(), permissions = Array.Empty<object>() });
    }
}
