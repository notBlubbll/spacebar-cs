// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 application-directory-static and widget-config picker routes.
//   GET /api/application-directory-static/applications/{application_id}
//   GET /api/application-directory-static/applications/{application_id}/similar
//   GET /api/application-directory-static/collections
//   GET /api/application-directory-static/search
//   GET /api/widget-configs/developer
//   GET /api/widget-configs/featured
// Directory membership is the upstream predicate: a public bot with discoverability_state 3 or 4,
// or an embedded activity that is on the shelf. similar is fixture-backed (always an empty page).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static readonly JsonSerializerOptions DirectoryJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static void MapApplicationDirectory(RouteGroupBuilder api)
    {
        Route(api, "GET", "/application-directory-static/categories", ApplicationDirectoryCategoriesRoute, anonymous: true);
        Route(api, "GET", "/application-directory/applications/{application_id}/embed", ApplicationDirectoryEmbedRoute);
        Route(api, "GET", "/application-directory-static/applications/{application_id}", DirectoryApplication);
        Route(api, "GET", "/application-directory-static/applications/{application_id}/similar", DirectorySimilar);
        Route(api, "GET", "/application-directory-static/collections", DirectoryCollections);
        Route(api, "GET", "/application-directory-static/search", DirectorySearch);
        Route(api, "GET", "/widget-configs/developer", DeveloperWidgets);
        Route(api, "GET", "/widget-configs/featured", FeaturedWidgets);
    }

    // similar.ts: the handler ignores the id and always returns an empty page with a fresh load id.
    private static Task<IResult> DirectorySimilar(Request r)
    {
        _ = r.Param("application_id");
        return Task.FromResult(Results.Json(new { applications = Array.Empty<object>(), num_pages = 0, load_id = Guid.NewGuid().ToString("D") }));
    }

    // applications/#application_id/index.ts: unknown, or not a directory application, is UNKNOWN_APPLICATION.
    private static async Task<IResult> DirectoryApplication(Request r)
    {
        var id = DirectoryId(r.Param("application_id"));
        var app = await LoadDirectoryApp(r, id) ?? throw new Failure(404, 10002, "Unknown application");
        if (!await IsDirectoryApplication(r, app)) throw new Failure(404, 10002, "Unknown application");
        return Results.Json(await ToDirectoryApplication(r, app), DirectoryJson);
    }

    // collections.ts: one collection of the first 24 directory applications, or [] when there are none.
    private static async Task<IResult> DirectoryCollections(Request r)
    {
        var (applications, _) = await ListDirectoryApplications(r, "", 0, 24);
        if (applications.Count == 0) return Results.Json(Array.Empty<object>());
        var items = new List<object>();
        for (var i = 0; i < applications.Count; i++)
            items.Add(new Dictionary<string, object?>
            {
                ["id"] = applications[i]["id"], ["type"] = 1, ["position"] = i, ["flags"] = 0,
                ["image_hash"] = null, ["application"] = applications[i],
            });
        return Results.Json(new object[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = "1", ["type"] = 1, ["position"] = 0, ["platforms"] = 0, ["active_state"] = 1, ["flags"] = 0,
                ["title"] = "Apps on this instance", ["description"] = "",
                ["application_directory_collection_items"] = items,
            },
        }, DirectoryJson);
    }

    // search.ts: query is capped at 100. page_size defaults to 20 and is clamped to 1..50. page defaults to 1.
    private static async Task<IResult> DirectorySearch(Request r)
    {
        if (QueryTooLong(r, "query", 100) is { } error) return error;
        var pageSize = ClampPage(r.Query("page_size"), 20, 50);
        var page = ClampPage(r.Query("page"), 1, int.MaxValue);
        // page is unbounded upstream (a JS number); keep the offset 64-bit so a huge page is an
        // empty page instead of an int overflow that reaches SQL as a negative OFFSET.
        var (applications, total) = await ListDirectoryApplications(r, r.Query("query") ?? "", ((long)page - 1) * pageSize, pageSize);
        return Results.Json(new
        {
            results = applications.Select(data => new { type = 1, data }).ToArray(),
            counts_by_category = new { },
            result_count = total,
            num_pages = pageSize == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize),
            type = 1,
            load_id = Guid.NewGuid().ToString("D"),
        }, DirectoryJson);
    }

    // widget-configs/developer.ts: widgets of applications the caller owns.
    private static Task<IResult> DeveloperWidgets(Request r) => WidgetPicker(r, featured: false);

    // widget-configs/featured.ts: own widgets, public widgets, and widgets of apps that stored data for the caller.
    private static Task<IResult> FeaturedWidgets(Request r) => WidgetPicker(r, featured: true);

    private static async Task<IResult> WidgetPicker(Request r, bool featured)
    {
        // Native dbo.application_widget_configs.is_public is upstream's widget_public.
        // dbo.application_identities is the upstream ApplicationIdentity relation (a view over
        // dbo.application_widget_data, the native identity storage), so the picker reads the same
        // source as applications/#application_id/users/#user_id/application-identities.
        var rows = await r.Rows(featured ? """
            SELECT TOP 200 c.application_id, c.config_id, c.surfaces, c.assets, c.is_public, c.updated_at
            FROM dbo.application_widget_configs c
            JOIN dbo.applications a ON a.id=c.application_id
            WHERE a.owner_id=@u OR c.is_public=1
               OR c.application_id IN (SELECT d.application_id FROM dbo.application_identities d WHERE d.user_id=@u)
            ORDER BY c.application_id
            """ : """
            SELECT TOP 200 c.application_id, c.config_id, c.surfaces, c.assets, c.is_public, c.updated_at
            FROM dbo.application_widget_configs c
            JOIN dbo.applications a ON a.id=c.application_id
            WHERE a.owner_id=@u
            ORDER BY c.application_id
            """, ("u", r.User));
        foreach (var row in rows) ParseJson(row, "surfaces", "assets");
        var complete = rows.Where(WidgetComplete).Take(100).ToList();
        var applications = new List<Dictionary<string, object?>>();
        var configs = new Dictionary<string, object>();
        foreach (var row in complete)
        {
            var app = await LoadDirectoryApp(r, Snow(row, "application_id"));
            if (app == null) continue;
            var id = (string)app["id"]!;
            applications.Add(ToPublicApplication(app));
            configs[id] = new[] { ToClientWidgetConfig(row, app, r.User) };
        }
        return Results.Json(new { applications, configs }, DirectoryJson);
    }

    private static bool WidgetComplete(Dictionary<string, object?> row)
    {
        if (row["surfaces"] is not JsonElement surfaces || surfaces.ValueKind != JsonValueKind.Object) return false;
        return surfaces.TryGetProperty("widget_top", out var top) && top.ValueKind == JsonValueKind.Object
            && surfaces.TryGetProperty("widget_bottom", out var bottom) && bottom.ValueKind == JsonValueKind.Object
            && surfaces.TryGetProperty("add_widget_preview", out var preview) && preview.ValueKind == JsonValueKind.Object;
    }

    private static Dictionary<string, object?> ToClientWidgetConfig(Dictionary<string, object?> row, Dictionary<string, object?> app, long viewer)
    {
        var assets = row["assets"] is JsonElement list && list.ValueKind == JsonValueKind.Array ? list : default;
        var resolved = new List<Dictionary<string, object?>>();
        if (assets.ValueKind == JsonValueKind.Array)
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                resolved.Add(new Dictionary<string, object?>
                {
                    ["key"] = JsonText(asset, "key"),
                    ["asset_id"] = JsonText(asset, "asset_id"),
                    ["application_id"] = app["id"],
                    ["updated_at"] = asset.TryGetProperty("updated_at", out var updated) ? updated.ToString() : null,
                    ["metadata"] = new Dictionary<string, object?>
                    {
                        ["width"] = asset.TryGetProperty("width", out var width) && width.TryGetInt32(out var w) ? w : 0,
                        ["height"] = asset.TryGetProperty("height", out var height) && height.TryGetInt32(out var h) ? h : 0,
                        ["is_animated"] = asset.TryGetProperty("is_animated", out var animated) && animated.ValueKind == JsonValueKind.True,
                    },
                });
            }
        return new Dictionary<string, object?>
        {
            ["config_id"] = row["config_id"],
            ["application_id"] = app["id"],
            ["application"] = ToPublicApplication(app),
            ["surfaces"] = row["surfaces"],
            ["resolved_assets"] = resolved,
            ["updated_at"] = row["updated_at"],
            ["owned"] = app.TryGetValue("owner_id", out var owner) && Convert.ToString(owner, CultureInfo.InvariantCulture) == Id(viewer),
        };
    }

    private const string DirectoryPredicate = """
        (a.bot_public=1 AND a.bot_user_id IS NOT NULL AND a.discoverability_state IN (3,4))
        OR EXISTS (SELECT 1 FROM dbo.embedded_activities e WHERE e.application_id=a.id AND e.on_shelf=1)
        """;

    private static async Task<(List<Dictionary<string, object?>> Applications, int Total)> ListDirectoryApplications(Request r, string query, long skip, int take)
    {
        var like = string.IsNullOrEmpty(query) ? null : "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var total = Convert.ToInt32(await r.Scalar($"""
            SELECT COUNT(*) FROM dbo.applications a
            WHERE ({DirectoryPredicate}) AND (@like IS NULL OR a.name COLLATE Latin1_General_100_CI_AS LIKE @like ESCAPE '\')
            """,
            ("like", like)), CultureInfo.InvariantCulture);
        if (take <= 0 || skip >= total) return ([], total);
        var ids = await r.Rows($"""
            SELECT a.id FROM dbo.applications a
            WHERE ({DirectoryPredicate}) AND (@like IS NULL OR a.name COLLATE Latin1_General_100_CI_AS LIKE @like ESCAPE '\')
            ORDER BY a.name ASC, a.id ASC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
            """,
            ("like", like), ("skip", skip), ("take", take));
        var applications = new List<Dictionary<string, object?>>();
        foreach (var row in ids)
        {
            var app = await LoadDirectoryApp(r, Snow(row, "id"));
            if (app != null) applications.Add(await ToDirectoryApplication(r, app));
        }
        return (applications, total);
    }

    private static async Task<bool> IsDirectoryApplication(Request r, Dictionary<string, object?> app)
    {
        var state = app["discoverability_state"] is int or long ? Convert.ToInt32(app["discoverability_state"], CultureInfo.InvariantCulture) : -1;
        var discoverable = app["bot_public"] is true && app["bot_user_id"] != null && state is 3 or 4;
        if (discoverable) return true;
        return await r.Scalar("SELECT 1 FROM dbo.embedded_activities WHERE application_id=@id AND on_shelf=1", ("id", long.Parse((string)app["id"]!, CultureInfo.InvariantCulture))) != null;
    }

    private static async Task<Dictionary<string, object?>?> LoadDirectoryApp(Request r, long id)
    {
        var row = (await r.Rows($"""
            SELECT a.id,a.name,a.icon,a.description,a.summary,a.hook,a.bot_public,a.bot_require_code_grant,a.verify_key,a.flags,
                   a.tags,a.cover_image,a.install_params,a.terms_of_service_url,a.privacy_policy_url,a.guild_id,a.custom_install_url,
                   a.discoverability_state,a.owner_id,a.bot_user_id,
                   ({PartialUserJson}
                    FROM dbo.users u WHERE u.id=a.bot_user_id FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER) [user]
            FROM dbo.applications a WHERE a.id=@id
            """, ("id", id))).SingleOrDefault();
        if (row == null) return null;
        ParseJson(row, "install_params", "tags");
        return row;
    }

    private static Dictionary<string, object?> ToPublicApplication(Dictionary<string, object?> app)
    {
        var install = app["install_params"] is JsonElement el && el.ValueKind == JsonValueKind.Object
            ? el
            : JsonSerializer.SerializeToElement(new { scopes = new[] { "bot", "applications.commands" }, permissions = "0" });
        var state = app["discoverability_state"] is int or long ? Convert.ToInt32(app["discoverability_state"], CultureInfo.InvariantCulture) : -1;
        var result = new Dictionary<string, object?>
        {
            ["id"] = app["id"], ["name"] = app["name"], ["icon"] = app["icon"],
            ["description"] = app["description"] ?? "", ["summary"] = app["summary"] ?? "",
            ["type"] = null, ["flags"] = app["flags"] ?? 0, ["hook"] = app["hook"],
            ["bot_public"] = app["bot_public"] ?? true, ["bot_require_code_grant"] = app["bot_require_code_grant"] ?? false,
            ["verify_key"] = app["verify_key"], ["tags"] = app["tags"] is JsonElement ? app["tags"] : Array.Empty<string>(),
            ["install_params"] = install,
            ["integration_types_config"] = new Dictionary<string, object?>
            {
                ["0"] = new { oauth2_install_params = install },
                ["1"] = new { oauth2_install_params = new { scopes = new[] { "applications.commands" }, permissions = "0" } },
            },
            ["is_monetized"] = false, ["is_verified"] = false, ["is_discoverable"] = state is 3 or 4, ["storefront_available"] = false,
        };
        foreach (var field in new[] { "cover_image", "guild_id", "terms_of_service_url", "privacy_policy_url", "custom_install_url" })
            if (app[field] != null) result[field] = app[field];
        if (app["user"] != null) result["bot"] = app["user"];
        return result;
    }

    private static async Task<Dictionary<string, object?>> ToDirectoryApplication(Request r, Dictionary<string, object?> app)
    {
        var id = long.Parse((string)app["id"]!, CultureInfo.InvariantCulture);
        var guildCount = app["bot_user_id"] == null ? 0 : Convert.ToInt32(await r.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=@bot", ("bot", long.Parse((string)app["bot_user_id"]!, CultureInfo.InvariantCulture))), CultureInfo.InvariantCulture);
        var activity = (await r.Rows("SELECT config, shelf_rank FROM dbo.embedded_activities WHERE application_id=@id", ("id", id))).SingleOrDefault();
        var commands = await r.Rows("""
            SELECT TOP 5 id,application_id,version,default_member_permissions,type,name,name_localizations,description,description_localizations,
                   guild_id,dm_permission,options,contexts,integration_types,nsfw,handler
            FROM dbo.application_commands WHERE application_id=@id AND guild_id IS NULL AND type=1 ORDER BY id
            """, ("id", id));
        var projected = commands.Select(SerializeCommand).ToArray();
        var result = ToPublicApplication(app);
        if (activity != null) result["embedded_activity_config"] = ActivityConfig(activity, (string)app["id"]!);
        result["categories"] = Array.Empty<object>();
        result["directory_entry"] = new Dictionary<string, object?>
        {
            ["guild_count"] = guildCount,
            ["detailed_description"] = app["description"] ?? "",
            ["short_description"] = app["summary"] as string is { Length: > 0 } summary ? summary : app["description"] ?? "",
            ["supported_locales"] = new[] { "en-US" },
            ["carousel_items"] = Array.Empty<object>(),
            ["popular_application_command_ids"] = projected.Select(c => c["id"]).ToArray(),
            ["popular_application_commands"] = projected,
            ["external_urls"] = Array.Empty<object>(),
            ["type"] = 1,
        };
        result["external_assets"] = Array.Empty<object>();
        return result;
    }

    // activityConfig() in src/api/util/handlers/Application.ts. Stored config overlays the defaults.
    private static Dictionary<string, object?> ActivityConfig(Dictionary<string, object?> activity, string applicationId)
    {
        var platform = new { label_type = 0, label_from = (string?)null, label_until = (string?)null, release_phase = "global_launch", omit_badge_from_surfaces = Array.Empty<int>() };
        var config = new Dictionary<string, object?>
        {
            ["application_id"] = applicationId, ["activity_preview_video_asset_id"] = null,
            ["supported_platforms"] = new[] { "web" }, ["default_orientation_lock_state"] = 1,
            ["tablet_default_orientation_lock_state"] = 1, ["requires_age_gate"] = false,
            ["legacy_responsive_aspect_ratio"] = false, ["premium_tier_requirement"] = null,
            ["free_period_starts_at"] = null, ["free_period_ends_at"] = null,
            ["client_platform_config"] = new { web = platform, android = platform, ios = platform },
            ["shelf_rank"] = activity["shelf_rank"], ["has_csp_exception"] = false, ["displays_advertisements"] = false,
            ["blocked_locales"] = Array.Empty<string>(), ["supported_locales"] = Array.Empty<string>(),
        };
        if (activity["config"] is JsonElement extra && extra.ValueKind == JsonValueKind.Object)
            foreach (var property in extra.EnumerateObject()) config[property.Name] = property.Value;
        else if (activity["config"] is string json && json.Length > 0)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in doc.RootElement.EnumerateObject()) config[property.Name] = property.Value.Clone();
        }
        return config;
    }

    // serializeCommand() for the global chat-input commands the directory entry shows. Options is the only
    // JSON column Request.Rows already parses; the other JSON columns are parsed here.
    private static Dictionary<string, object?> SerializeCommand(Dictionary<string, object?> command)
    {
        JsonElement? Json(string name) => command[name] switch
        {
            JsonElement el => el,
            string text when text.Length > 0 => JsonSerializer.Deserialize<JsonElement>(text),
            _ => null,
        };
        var type = command["type"] is int or long ? Convert.ToInt32(command["type"], CultureInfo.InvariantCulture) : 1;
        var result = new Dictionary<string, object?>
        {
            ["id"] = command["id"], ["application_id"] = command["application_id"],
            ["version"] = Convert.ToString(command["version"], CultureInfo.InvariantCulture) ?? "0",
            ["default_member_permissions"] = command["default_member_permissions"], ["type"] = type,
            ["name"] = command["name"], ["name_localizations"] = Json("name_localizations"),
            ["description"] = command["description"], ["description_localizations"] = Json("description_localizations"),
            ["contexts"] = Json("contexts"), ["integration_types"] = Json("integration_types") ?? JsonSerializer.SerializeToElement(new[] { 0 }),
            ["nsfw"] = command["nsfw"] ?? false,
        };
        if (command["guild_id"] != null) result["guild_id"] = command["guild_id"];
        else result["dm_permission"] = command["dm_permission"] ?? true;
        if (type == 1) result["options"] = command["options"] ?? Array.Empty<object>();
        return result;
    }

    private static long Snow(Dictionary<string, object?> row, string key) =>
        long.Parse(Convert.ToString(row[key], CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);

    private static void ParseJson(Dictionary<string, object?> row, params string[] keys)
    {
        foreach (var key in keys)
            if (row[key] is string json && json.Length > 0)
                row[key] = JsonSerializer.Deserialize<JsonElement>(json);
    }

    private static string? JsonText(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null
            : null;

    private static long DirectoryId(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && Id(id) == text ? id : throw new Failure(404, 10002, "Unknown application");

    // assertMaxLength: one value, at most `max` characters. A repeated query parameter is also a length error.
    private static IResult? QueryTooLong(Request r, string field, int max)
    {
        if (!r.Http.Request.Query.TryGetValue(field, out var values)) return null;
        if (values.Count > 1)
            return IntegrationEndpoints.FieldError(r.Http.Request, field, "Must have 1 or fewer values.", "BASE_TYPE_BAD_LENGTH");
        return values.ToString().Length > max
            ? IntegrationEndpoints.FieldError(r.Http.Request, field, "Must be " + max + " or fewer in length.", "BASE_TYPE_BAD_LENGTH")
            : null;
    }

    // Number(text) || fallback, then clamped. Non-numeric and 0 fall back, matching the JS `||` in search.ts.
    private static int ClampPage(string? text, int fallback, int max)
    {
        var number = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed != 0 ? parsed : fallback;
        return (int)Math.Min(Math.Max(number, 1), max);
    }
    // ---- resources/application-directory: categories and application embed ---------------------
    // Discord-curated directory content: a local instance serves a deterministic built-in catalog.

    // Stable local catalog. IDs are local integers (the docs only promise "the numerical ID
    // associated with the category"). Only en-US names exist; every other locale falls back to
    // them, the same way the client falls back for a missing translation.
    private static readonly (int Id, Dictionary<string, string> Names)[] ApplicationDirectoryCategories =
    [
        (1, new() { ["en-US"] = "Social" }),
        (2, new() { ["en-US"] = "Gaming" }),
        (3, new() { ["en-US"] = "Music" }),
        (4, new() { ["en-US"] = "Entertainment" }),
        (5, new() { ["en-US"] = "Productivity" }),
        (6, new() { ["en-US"] = "Education" }),
        (7, new() { ["en-US"] = "Lifestyle" }),
        (8, new() { ["en-US"] = "Utility" }),
    ];

    // categories.ts: [{id, name}], localized when the catalog has the requested locale.
    // Query: locale? (default en-US).
    private static async Task<IResult> ApplicationDirectoryCategoriesRoute(Request r)
    {
        // Documented as authenticated, but mounted anonymous for the shared Route helper.
        if (r.User == 0 && await r.Http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(r.Http.Request.Headers.Authorization, r.Http.RequestAborted) is null)
            return SpacebarHttp.Unauthenticated(r.Http.Request);
        var locale = r.Query("locale") is { Length: > 0 } requested ? requested : "en-US";
        var categories = ApplicationDirectoryCategories
            .Select(category => new
            {
                id = category.Id,
                name = category.Names.TryGetValue(locale, out var localized) ? localized : category.Names["en-US"],
            })
            .ToArray();
        return Results.Json(categories);
    }

    // applications/#application_id/embed: the directory projection of one application with the
    // entry descriptions, plus their localization maps when with_localizations=true.
    // Query: with_localizations? (default false). Unknown or unlisted ids are UNKNOWN_APPLICATION.
    private static async Task<IResult> ApplicationDirectoryEmbedRoute(Request r)
    {
        var (withLocalizations, flagError) = ApplicationDirectoryQueryFlag(r, "with_localizations", false);
        if (flagError is not null) return flagError;
        var id = DirectoryId(r.Param("application_id"));
        var app = await LoadDirectoryApp(r, id) ?? throw new Failure(404, 10002, "Unknown application");
        if (!await IsDirectoryApplication(r, app)) throw new Failure(404, 10002, "Unknown application");
        var result = await ToDirectoryApplication(r, app);
        if (withLocalizations && result["directory_entry"] is Dictionary<string, object?> entry)
        {
            // Only en-US exists locally; the maps keep the documented ?map[string, string] shape.
            entry["short_description_localizations"] = new Dictionary<string, string> { ["en-US"] = entry["short_description"] as string ?? "" };
            entry["detailed_description_localizations"] = new Dictionary<string, string> { ["en-US"] = entry["detailed_description"] as string ?? "" };
        }
        return Results.Json(result, DirectoryJson);
    }

    // Boolean query validator: one value, true/false (or 1/0), like Discord's optional boolean.
    private static (bool Value, IResult? Error) ApplicationDirectoryQueryFlag(Request r, string field, bool fallback)
    {
        if (!r.Http.Request.Query.TryGetValue(field, out var values)) return (fallback, null);
        if (values.Count > 1)
            return (fallback, IntegrationEndpoints.FieldError(r.Http.Request, field, "Must have 1 or fewer values.", "BASE_TYPE_BAD_LENGTH"));
        var text = values.ToString();
        if (bool.TryParse(text, out var parsed)) return (parsed, null);
        return text switch
        {
            "1" => (true, null),
            "0" => (false, null),
            _ => (fallback, IntegrationEndpoints.FieldError(r.Http.Request, field, "Value must be a boolean", "BASE_TYPE_INVALID")),
        };
    }

}
