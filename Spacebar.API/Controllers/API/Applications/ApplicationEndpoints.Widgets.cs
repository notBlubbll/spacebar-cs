// SPDX-License-Identifier: AGPL-3.0-or-later
// Widget resource gaps for discord-userdoccers pages/resources/widgets.mdx
// (https://docs.discord.food/resources/widgets, master), consolidated from
// Docs/WidgetsDocGaps.cs next to ApplicationEndpoints and registered from MapApplications.
// Every RouteHeader of that page was compared against this tree's route table:
//   PUT    /users/@me/widgets                                   already in Accounts/AccountEndpoints.cs
//   GET    /users/@me/widgets/suggested-games                   already in Accounts/AccountEndpoints.cs
//   GET    /users/{user.id}/application-identities              already in Applications/ApplicationsExtra.cs
//   GET    /widget-configs/featured                             already in Community/ApplicationDirectory.cs
//   GET    /widget-configs/developer                            already in Community/ApplicationDirectory.cs
//   GET    /applications/{application.id}/widget-configs        already in Applications/ApplicationsExtra.cs
//   PATCH  /users/@me/application-identities/{application.id}/{external_user_id}/config
//                                                              was stubbed by Missing/UsersMissing.cs;
//                                                              that stub and the MissingClientRoutes
//                                                              pattern were removed and this file owns it
// and the remaining endpoints are registered by this file:
//   POST   /application-identities                             (OAuth2)
//   GET    /applications/{application.id}/users/{user.id}/identities/{external_user_id}/profile (bot)
//   PATCH  /applications/{application.id}/users/{user.id}/identities/{external_user_id}/profile (bot)
//   GET    /widget-configs/layout-definitions                  (bot)
//   POST   /applications/{application.id}/widget-configs       (bot)
//   PATCH  /applications/{application.id}/widget-configs/{widget_config.id} (bot)
//   DELETE /applications/{application.id}/widget-configs/{widget_config.id} (bot)
//   POST   /applications/{application.id}/widget-configs/{widget_config.id}/publish   (bot)
//   POST   /applications/{application.id}/widget-configs/{widget_config.id}/unpublish (bot)
//
// Shapes follow the page's Game Widget, User Application Identity, User Application Profile and
// Widget Config objects. Storage is the existing schema: dbo.application_widget_configs (surfaces,
// assets, is_public, updated_at), dbo.application_widget_data (the ApplicationIdentity relation,
// exposed as dbo.application_identities) and dbo.applications.widget_config (JSON metadata:
// display_name/published_at; the column existed but had no HTTP writer). There is no external
// identity-provider id column in this port, so external_user_id is accepted opaquely and echoed
// back; identities are addressed by (application_id, user_id). Per-identity profile metadata and
// connection_visible are kept as $metadata/$connection_visible/$primary keys inside the identity
// data document, which the profile serializer strips from the dynamic field list.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    private static readonly HashSet<string> WidgetDocSurfaceTypes = new(StringComparer.Ordinal)
    {
        "widget_top", "widget_bottom", "add_widget_preview", "mini_profile", "activity_accessory",
    };

    // Surface Type / Layout Definition Key tables of pages/resources/widgets.mdx.
    private static readonly (string Key, string Surface, string Name)[] WidgetDocLayouts =
    [
        ("activity_accessory_stat", "activity_accessory", "Activity Accessory Stat"),
        ("add_widget_preview_contained", "add_widget_preview", "Add Widget Preview Contained"),
        ("add_widget_preview_hero", "add_widget_preview", "Add Widget Preview Hero"),
        ("mini_profile_contained_stat", "mini_profile", "Mini Profile Contained Stat"),
        ("mini_profile_hero_stat", "mini_profile", "Mini Profile Hero Stat"),
        ("widget_bottom_collection", "widget_bottom", "Widget Bottom Collection"),
        ("widget_bottom_progress", "widget_bottom", "Widget Bottom Progress"),
        ("widget_bottom_stats", "widget_bottom", "Widget Bottom Stats"),
        ("widget_top_contained", "widget_top", "Widget Top Contained"),
        ("widget_top_hero", "widget_top", "Widget Top Hero"),
    ];

    internal static void MapWidgetDocGaps(WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler)));
        void MapOAuth(string method, string path, string[] scopes, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(context => Run(context, handler, scopes)));

        // https://docs.discord.food/resources/widgets#list-bulk-application-identities
        // OAuth2 only: the bearer token names the application whose identities are listed.
        MapOAuth("POST", "/api/application-identities", ["identify"], WidgetDocBulkIdentities);
        // https://docs.discord.food/resources/widgets#get-user-application-profile
        // https://docs.discord.food/resources/widgets#modify-user-application-profile
        Map("GET", App + "/users/{userId:long}/identities/{externalUserId}/profile", WidgetDocIdentityProfile);
        Map("PATCH", App + "/users/{userId:long}/identities/{externalUserId}/profile", WidgetDocIdentityProfile);
        // https://docs.discord.food/resources/widgets#modify-user-application-profile-config
        // Missing/UsersMissing.cs answers the pattern with {}; Order -1 takes it over.
        app.MapMethods("/api/users/@me/application-identities/{appId:long}/{externalUserId}/config", ["PATCH"],
                (Func<HttpContext, Task<IResult>>)(context => Run(context, WidgetDocIdentityConfig)))
            ;
        app.MapGet("/api/users/@me/application-identities/{appId:long}/{externalUserId}/config", () => Results.Json(new { }))
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        // https://docs.discord.food/resources/widgets#get-layout-definitions
        Map("GET", "/api/widget-configs/layout-definitions", WidgetDocLayoutDefinitions);
        // https://docs.discord.food/resources/widgets#create-application-widget-config
        Map("POST", App + "/widget-configs", WidgetDocConfigCreate);
        // https://docs.discord.food/resources/widgets#modify-application-widget-config
        Map("PATCH", App + "/widget-configs/{configId:long}", WidgetDocConfigModify);
        // https://docs.discord.food/resources/widgets#delete-application-widget-config
        Map("DELETE", App + "/widget-configs/{configId:long}", WidgetDocConfigDelete);
        // https://docs.discord.food/resources/widgets#publish-application-widget-config
        Map("POST", App + "/widget-configs/{configId:long}/publish", WidgetDocConfigPublish);
        // https://docs.discord.food/resources/widgets#unpublish-application-widget-config
        Map("POST", App + "/widget-configs/{configId:long}/unpublish", WidgetDocConfigUnpublish);
    }

    // ---- application identities ---------------------------------------------------------------

    // Partial Application Identity Structure: user_id + external_user_id. No provider-issued id
    // column exists here, so the stored external username is the closest identity value and the
    // snowflake is the fallback. Invalid or unknown ids are ignored, as documented.
    private static async Task<IResult> WidgetDocBulkIdentities(Request r)
    {
        if (r.OAuth is not { } oauth) return SpacebarHttp.Unauthenticated(r.Http.Request);
        var body = await r.Body();
        GuildInput.Only(body, "user_ids");
        if (!body.TryGetProperty("user_ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() is 0 or > 100)
            throw GuildError.Invalid("user_ids");
        var wanted = new HashSet<long>();
        foreach (var item in ids.EnumerateArray())
            if (TryWidgetDocSnowflake(item, out long id)) wanted.Add(id);
        var rows = await r.Db.Rows(
            "SELECT user_id, username FROM dbo.application_identities WHERE application_id=@a ORDER BY user_id",
            ("a", oauth.ApplicationId));
        return Results.Json(rows.Where(row => wanted.Contains(row.Id("user_id"))).Select(row => new
        {
            user_id = Snow(row.Id("user_id")),
            external_user_id = row["username"] as string ?? Snow(row.Id("user_id")),
        }).ToArray());
    }

    // GET/PATCH User Application Profile. The route's external_user_id is opaque here (no column);
    // the identity is the (application, user) row of dbo.application_widget_data.
    private static async Task<IResult> WidgetDocIdentityProfile(Request r)
    {
        var app = await AuthorizedApp(r);
        long userId = r.Id("userId");
        string externalUserId = (string)r.Http.Request.RouteValues["externalUserId"]!;
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var identity = await ef.ApplicationWidgetDataRows.AsNoTracking()
            .FirstOrDefaultAsync(d => d.ApplicationId == app.Id() && d.UserId == userId, r.Ct);
        if (r.Method == "GET")
        {
            if (identity is null) throw new GuildError(404, 10013, "Unknown User");
            return Results.Json(WidgetDocProfileObject(identity.Username, identity.Data, externalUserId));
        }

        var body = await r.Body();
        GuildInput.Only(body, "username", "metadata", "data");
        if (identity is null && !await ef.Users.AsNoTracking().AnyAsync(u => u.Id == userId, r.Ct))
            throw new GuildError(404, 10013, "Unknown User");
        string? username = identity?.Username;
        if (body.TryGetProperty("username", out var usernameElement))
            username = usernameElement.ValueKind == JsonValueKind.Null ? null : GuildInput.String(usernameElement, "username", 0, 1024);
        var data = identity is null ? new JsonObject() : JsonNode.Parse(identity.Data) as JsonObject ?? new JsonObject();

        // metadata is documented as an object (max 25 keys, 1024 characters per key and value) on
        // this route and as ?string on the profile object: keep the JSON text so both are served.
        if (body.TryGetProperty("metadata", out var metadata))
        {
            if (metadata.ValueKind == JsonValueKind.Null) data.Remove("$metadata");
            else if (metadata.ValueKind == JsonValueKind.Object)
            {
                if (metadata.EnumerateObject().Count() > 25) throw GuildError.Invalid("metadata");
                foreach (var prop in metadata.EnumerateObject())
                    if (prop.Name.Length > 1024 || (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString()!.Length > 1024))
                        throw GuildError.Invalid("metadata");
                data["$metadata"] = metadata.GetRawText();
            }
            else throw GuildError.Invalid("metadata");
        }

        if (body.TryGetProperty("data", out var profileData) && profileData.ValueKind != JsonValueKind.Null)
        {
            if (profileData.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("data");
            if (profileData.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.Object)
                data["$primary"] = primary.GetRawText();
            if (profileData.TryGetProperty("dynamic", out var dynamicFields) && dynamicFields.ValueKind == JsonValueKind.Array)
                foreach (var field in dynamicFields.EnumerateArray())
                {
                    if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
                        throw GuildError.Invalid("data");
                    string name = nameElement.GetString()!;
                    if (name.Length is 0 or > 1024) throw GuildError.Invalid("data");
                    if (!field.TryGetProperty("value", out var value) || value.ValueKind == JsonValueKind.Null) { data.Remove(name); continue; }
                    if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) throw GuildError.Invalid("data");
                    data[name] = JsonNode.Parse(value.GetRawText());
                }
        }

        await r.Db.Write("""
            MERGE dbo.application_widget_data AS target
            USING (SELECT @a AS application_id, @u AS user_id) AS source
                ON target.application_id=source.application_id AND target.user_id=source.user_id
            WHEN MATCHED THEN UPDATE SET username=@username, data=@data, updated_at=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (application_id, user_id, username, data) VALUES (@a, @u, @username, @data);
            """, ("a", app.Id()), ("u", userId), ("username", username), ("data", data.ToJsonString()));

        await using var reread = EfApplicationReads.Bound(r.Connection, r.Transaction);
        var fresh = await reread.ApplicationWidgetDataRows.AsNoTracking()
            .SingleAsync(d => d.ApplicationId == app.Id() && d.UserId == userId, r.Ct);
        return Results.Json(WidgetDocProfileObject(fresh.Username, fresh.Data, externalUserId));
    }

    // PATCH /users/@me/application-identities/{application.id}/{external_user_id}/config answers
    // 204. connection_visible is documented as a string but is a boolean on the identity object;
    // accept either spelling and keep it in the identity document.
    private static async Task<IResult> WidgetDocIdentityConfig(Request r)
    {
        long appId = r.Id("appId");
        _ = (string)r.Http.Request.RouteValues["externalUserId"]!;
        await using var ef = EfApplicationReads.Bound(r.Connection, r.Transaction);
        if (!await ef.Applications.AsNoTracking().AnyAsync(a => a.Id == appId, r.Ct)) throw UnknownApp();
        var identity = await ef.ApplicationWidgetDataRows.AsNoTracking()
            .FirstOrDefaultAsync(d => d.ApplicationId == appId && d.UserId == r.User, r.Ct)
            ?? throw new GuildError(404, 10013, "Unknown User");
        var body = await r.Body();
        GuildInput.Only(body, "connection_visible");
        if (body.TryGetProperty("connection_visible", out var visibleElement) && visibleElement.ValueKind != JsonValueKind.Null)
        {
            bool? visible = visibleElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(visibleElement.GetString(), out bool parsed) => parsed,
                _ => throw GuildError.Invalid("connection_visible"),
            };
            var data = JsonNode.Parse(identity.Data) as JsonObject ?? new JsonObject();
            data["$connection_visible"] = visible;
            await r.Db.Write("UPDATE dbo.application_widget_data SET data=@d, updated_at=SYSUTCDATETIME() WHERE application_id=@a AND user_id=@u",
                ("d", data.ToJsonString()), ("a", appId), ("u", r.User));
        }
        return Results.NoContent();
    }

    // User Application Profile Structure (gateway-events.mdx): username, metadata, data
    // (primary/dynamic), data_trusted, external_id {provider_type, provider_issued_user_id,
    // provider_id, preferred_global_name}, avatar_hash.
    private static Dictionary<string, object?> WidgetDocProfileObject(string? username, string dataJson, string externalUserId)
    {
        var data = JsonNode.Parse(dataJson) as JsonObject ?? new JsonObject();
        var dynamicFields = new List<Dictionary<string, object?>>();
        object? primary = null;
        foreach (var (name, node) in data.ToList())
        {
            if (node is null) continue;
            if (name.StartsWith('$'))
            {
                if (name == "$primary" && node is JsonValue raw && raw.TryGetValue<string>(out var primaryJson))
                {
                    try { primary = JsonSerializer.Deserialize<JsonElement>(primaryJson); } catch (JsonException) { }
                }
                continue;
            }
            dynamicFields.Add(new Dictionary<string, object?>
            {
                ["name"] = name,
                ["type"] = node.GetValueKind() switch { JsonValueKind.Number => 2, JsonValueKind.Object => 3, _ => 1 },
                ["value"] = JsonNode.Parse(node.ToJsonString()),
            });
        }
        var profileData = new Dictionary<string, object?> { ["dynamic"] = dynamicFields };
        if (primary is not null) profileData["primary"] = primary;
        return new Dictionary<string, object?>
        {
            ["username"] = username,
            ["metadata"] = data["$metadata"] is JsonValue metadata && metadata.TryGetValue<string>(out var metadataText) ? metadataText : null,
            ["data"] = profileData,
            ["data_trusted"] = false,
            ["external_id"] = new Dictionary<string, object?>
            {
                ["provider_type"] = "DISCORD_BOT",
                ["provider_issued_user_id"] = externalUserId,
                ["provider_id"] = null,
                ["preferred_global_name"] = null,
            },
            ["avatar_hash"] = null,
        };
    }

    // ---- widget configs -----------------------------------------------------------------------

    // Widget Layout Definition Structure: surface, components, key, display_name. This port has no
    // layout catalog, so the documented keys/surfaces are served with an empty component map.
    private static Task<IResult> WidgetDocLayoutDefinitions(Request r)
    {
        var definitions = new Dictionary<string, object?>();
        foreach (var (key, surface, name) in WidgetDocLayouts)
            definitions[key] = new Dictionary<string, object?>
            {
                ["surface"] = surface,
                ["components"] = new Dictionary<string, object?>(),
                ["key"] = key,
                ["display_name"] = name,
            };
        return Task.FromResult(Results.Json(definitions));
    }

    // Widget Config Structure. display_name/published_at live in applications.widget_config
    // (JSON), everything else in application_widget_configs; status is the published flag.
    private static object WidgetDocConfigObject(GuildRow row, GuildRow app, JsonObject metadata)
    {
        var assets = JsonSerializer.Deserialize<JsonElement>((string)row["assets"]!);
        var resolved = new List<object>();
        if (assets.ValueKind == JsonValueKind.Array)
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                resolved.Add(new
                {
                    asset_id = asset.TryGetProperty("asset_id", out var id) ? id.GetString() : null,
                    asset_type = "image",
                    key = asset.TryGetProperty("key", out var key) ? key.GetString() : null,
                    metadata = new
                    {
                        content_type = "image/png",
                        height = asset.TryGetProperty("height", out var height) && height.TryGetInt32(out int h) ? h : 0,
                        width = asset.TryGetProperty("width", out var width) && width.TryGetInt32(out int w) ? w : 0,
                        is_animated = asset.TryGetProperty("is_animated", out var animated) && animated.ValueKind == JsonValueKind.True,
                    },
                    updated_at = asset.TryGetProperty("updated_at", out var updated) ? updated.ToString() : null,
                    visibility = "public",
                });
            }
        return new
        {
            application_id = Snow(app.Id()),
            config_id = Snow(row.Id("config_id")),
            display_name = WidgetDocMetaText(metadata, "display_name") ?? (app.TryGetValue("name", out var name) ? name as string : null) ?? "",
            surfaces = JsonSerializer.Deserialize<JsonElement>((string)row["surfaces"]!),
            status = (bool)row["is_public"]! ? "published" : "draft",
            resolved_assets = resolved,
            published_at = WidgetDocMetaText(metadata, "published_at"),
            updated_at = row["updated_at"],
        };
    }

    private static string? WidgetDocMetaText(JsonObject metadata, string key) =>
        metadata[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static async Task<JsonObject> WidgetDocMetadata(Request r, long appId)
    {
        var raw = (string?)await r.Db.Scalar("SELECT widget_config FROM dbo.applications WHERE id=@id", ("id", appId));
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); } catch (JsonException) { return new JsonObject(); }
    }

    private static Task WidgetDocMetadataWrite(Request r, long appId, JsonObject metadata) =>
        r.Db.Write("UPDATE dbo.applications SET widget_config=@json WHERE id=@id", ("json", metadata.ToJsonString()), ("id", appId));

    private static GuildError WidgetDocConfigUnknown() => new(404, 0, "Unknown Widget Config");

    private static string WidgetDocSurfaces(JsonElement body)
    {
        if (!body.TryGetProperty("surfaces", out var surfaces) || surfaces.ValueKind != JsonValueKind.Object)
            throw GuildError.Invalid("surfaces");
        foreach (var surface in surfaces.EnumerateObject())
        {
            if (!WidgetDocSurfaceTypes.Contains(surface.Name) || surface.Value.ValueKind != JsonValueKind.Object)
                throw GuildError.Invalid("surfaces");
        }
        string json = surfaces.GetRawText();
        if (json.Length > 131072) throw GuildError.Invalid("surfaces");
        return json;
    }

    private static async Task<GuildRow> WidgetDocConfigFor(Request r, long appId, long configId)
    {
        var row = await WidgetConfigRow(r, appId);
        if (row is null || row.Id("config_id") != configId) throw WidgetDocConfigUnknown();
        return row;
    }

    private static async Task WidgetDocDeleteAssets(Request r, long appId, GuildRow row)
    {
        var assets = JsonSerializer.Deserialize<JsonElement>((string)row["assets"]!);
        if (assets.ValueKind != JsonValueKind.Array || assets.GetArrayLength() == 0) return;
        var media = OpenMediaStore(r);
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("asset_id", out var id) || id.GetString() is not { } assetId) continue;
            try { media.Delete($"app-assets/{appId}/{assetId}"); } catch (IOException) { }
        }
    }

    private static async Task<IResult> WidgetDocConfigCreate(Request r)
    {
        var app = await AuthorizedApp(r);
        var body = await r.Body();
        GuildInput.Only(body, "display_name", "surfaces");
        string displayName = RequiredText(body, "display_name", 1, 100);
        string surfaces = WidgetDocSurfaces(body);
        if (await WidgetConfigRow(r, app.Id()) is not null)
            throw new GuildError(400, 0, "A widget config already exists for this application.");
        long configId = r.Next();
        await r.Db.Write("""
            INSERT INTO dbo.application_widget_configs (application_id, config_id, surfaces, assets, is_public)
            VALUES (@a, @c, @surfaces, N'[]', CAST(0 AS bit));
            """, ("a", app.Id()), ("c", configId), ("surfaces", surfaces));
        var metadata = new JsonObject { ["display_name"] = displayName };
        await WidgetDocMetadataWrite(r, app.Id(), metadata);
        var created = await WidgetConfigRow(r, app.Id()) ?? throw WidgetDocConfigUnknown();
        return Results.Json(WidgetDocConfigObject(created, app, metadata));
    }

    private static async Task<IResult> WidgetDocConfigModify(Request r)
    {
        var app = await AuthorizedApp(r);
        long configId = r.Id("configId");
        await WidgetDocConfigFor(r, app.Id(), configId);
        var body = await r.Body();
        GuildInput.Only(body, "display_name", "surfaces");
        string? displayName = body.TryGetProperty("display_name", out var name) && name.ValueKind != JsonValueKind.Null
            ? GuildInput.String(name, "display_name", 1, 100) : null;
        if (body.TryGetProperty("surfaces", out _))
            await r.Db.Write("UPDATE dbo.application_widget_configs SET surfaces=@surfaces, updated_at=SYSUTCDATETIME() WHERE application_id=@a AND config_id=@c",
                ("surfaces", WidgetDocSurfaces(body)), ("a", app.Id()), ("c", configId));
        var metadata = await WidgetDocMetadata(r, app.Id());
        if (displayName is not null)
        {
            metadata["display_name"] = displayName;
            await WidgetDocMetadataWrite(r, app.Id(), metadata);
        }
        var updated = await WidgetDocConfigFor(r, app.Id(), configId);
        return Results.Json(WidgetDocConfigObject(updated, app, metadata));
    }

    private static async Task<IResult> WidgetDocConfigDelete(Request r)
    {
        var app = await AuthorizedApp(r);
        long configId = r.Id("configId");
        var row = await WidgetDocConfigFor(r, app.Id(), configId);
        await r.Db.Write("DELETE FROM dbo.application_widget_configs WHERE application_id=@a AND config_id=@c", ("a", app.Id()), ("c", configId));
        await WidgetDocDeleteAssets(r, app.Id(), row);
        var metadata = await WidgetDocMetadata(r, app.Id());
        metadata.Remove("display_name");
        metadata.Remove("published_at");
        await WidgetDocMetadataWrite(r, app.Id(), metadata);
        return Results.NoContent();
    }

    private static async Task<IResult> WidgetDocConfigPublish(Request r) => await WidgetDocConfigSetPublished(r, true);

    private static async Task<IResult> WidgetDocConfigUnpublish(Request r) => await WidgetDocConfigSetPublished(r, false);

    private static async Task<IResult> WidgetDocConfigSetPublished(Request r, bool published)
    {
        var app = await AuthorizedApp(r);
        long configId = r.Id("configId");
        await WidgetDocConfigFor(r, app.Id(), configId);
        await r.Db.Write("UPDATE dbo.application_widget_configs SET is_public=@public, updated_at=SYSUTCDATETIME() WHERE application_id=@a AND config_id=@c",
            ("public", published), ("a", app.Id()), ("c", configId));
        var metadata = await WidgetDocMetadata(r, app.Id());
        if (published) metadata["published_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        else metadata.Remove("published_at");
        await WidgetDocMetadataWrite(r, app.Id(), metadata);
        var updated = await WidgetDocConfigFor(r, app.Id(), configId);
        return Results.Json(WidgetDocConfigObject(updated, app, metadata));
    }

    private static bool TryWidgetDocSnowflake(JsonElement value, out long id)
    {
        id = 0;
        return value.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0,
            JsonValueKind.Number => value.TryGetInt64(out id) && id > 0,
            _ => false,
        };
    }
}
