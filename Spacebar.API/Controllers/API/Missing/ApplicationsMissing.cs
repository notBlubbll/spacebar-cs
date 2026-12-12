// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client applications/activities/games/clips/streams batch. Registered through
// MissingClientRoutes.Handle so the hub keeps the shared auth gate and the default empty shape
// for the provider-dependent routes this file leaves unverified.
//
// Most of these are client-internal metadata endpoints with no upstream SQL table in this tree:
// they answer with the resource projection the client tolerates (an id and the stored columns
// when one exists, otherwise nulls/empty lists). Real storage is used where the schema exists:
// dbo.applications (assets/icon), dbo.embedded_activities, dbo.activity_instances,
// dbo.activity_instance_participants, dbo.streams and dbo.custom_games.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static void ApplicationsHandle(string pattern, Func<GuildRequest, Task<IResult>> handler) =>
        Handle(pattern, http => ApplicationsRun(http, handler));

    static partial void RegisterApplicationsMissing()
    {
        ApplicationsHandle("/api/activities", ApplicationsActivitiesIndex);
        ApplicationsHandle("/api/activities/statistics/applications/{id}", ApplicationsActivityStatistics);
        ApplicationsHandle("/api/activities/trace-grant", ApplicationsActivityTraceGrant);
        ApplicationsHandle("/api/application-directory/applications/{id}/embed", ApplicationsDirectoryEmbed);
        ApplicationsHandle("/api/application-directory/collection-items/{id}/{id2}.{ext}", ApplicationsDirectoryCollectionItem);
        ApplicationsHandle("/api/applications-with-assets", ApplicationsWithAssets);
        ApplicationsHandle("/api/applications/{id}/app-assets/{id2}.{ext}", ApplicationsApplicationAsset);
        ApplicationsHandle("/api/applications/{id}/app-icons/{id2}.png", ApplicationsApplicationIcon);
        ApplicationsHandle("/api/applications/{id}/branches", ApplicationsApplicationBranches);
        ApplicationsHandle("/api/applications/{id}/branches/{id2}/builds/{id3}/size", ApplicationsApplicationBuildSize);
        ApplicationsHandle("/api/applications/{id}/branches/{id2}/builds/live", ApplicationsApplicationLiveBuild);
        ApplicationsHandle("/api/applications/{id}/branches/{id2}/storage", ApplicationsApplicationBranchStorage);
        ApplicationsHandle("/api/applications/{id}/managed-links/{id2}", ApplicationsApplicationManagedLink);
        ApplicationsHandle("/api/applications/{id}/payment-payout-groups", ApplicationsApplicationPaymentPayoutGroups);
        ApplicationsHandle("/api/applications/{id}/quick-links/{id2}", ApplicationsApplicationQuickLink);
        ApplicationsHandle("/api/applications/{id}/store-layout", ApplicationsApplicationStoreLayout);
        ApplicationsHandle("/api/applications/{id}/subscription-group-listings/{id2}", ApplicationsApplicationSubscriptionGroupListing);
        ApplicationsHandle("/api/applications/{id}/transfer", ApplicationsApplicationTransfer);
        ApplicationsHandle("/api/applications/{id}/trusted-links/check", ApplicationsApplicationTrustedLinksCheck);
        ApplicationsHandle("/api/applications/non-games/detectable", ApplicationsNonGameDetectable);
        ApplicationsHandle("/api/applications/storefront/interactions/premium-button/{id}", ApplicationsPremiumButtonInteraction);
        ApplicationsHandle("/api/applications/trending/global", ApplicationsTrending);
        ApplicationsHandle("/api/branches", ApplicationsBranchesIndex);
        ApplicationsHandle("/api/clips/autoclips/game-capabilities/{id}", ApplicationsAutoclipGameCapabilities);
        ApplicationsHandle("/api/clips/module-assets", ApplicationsClipsModuleAssets);
        ApplicationsHandle("/api/content-inventory/users/@me/applications/{id}", ApplicationsContentInventoryApplication);
        ApplicationsHandle("/api/content-inventory/users/@me/outbox/entries/id/{id}/history", ApplicationsContentInventoryOutboxHistory);
        ApplicationsHandle("/api/content-inventory/users/@me/spotify", ApplicationsContentInventorySpotify);
        ApplicationsHandle("/api/game-invite/@me", ApplicationsGameInvites);
        ApplicationsHandle("/api/game-invite/@me/{id}", ApplicationsGameInvite);
        ApplicationsHandle("/api/game-organizations", ApplicationsGameOrganizations);
        ApplicationsHandle("/api/game-organizations/{id}", ApplicationsGameOrganization);
        ApplicationsHandle("/api/game-organizations/{id}/{id2}/invites", ApplicationsGameOrganizationInvites);
        ApplicationsHandle("/api/game-organizations/invitable/@me", ApplicationsGameOrganizationInvitable);
        ApplicationsHandle("/api/game-organizations/linkable/@me/{id}", ApplicationsGameOrganizationLinkable);
        ApplicationsHandle("/api/games/announcements/latest", ApplicationsGamesAnnouncementLatest);
        ApplicationsHandle("/api/games/search", ApplicationsGamesSearch);
        ApplicationsHandle("/api/games/trending", ApplicationsGamesTrending);
        ApplicationsHandle("/api/generated-pools/{id}", ApplicationsGeneratedPool);
        ApplicationsHandle("/api/generated-pools/@me", ApplicationsGeneratedPoolsMine);
        ApplicationsHandle("/api/platform-application", ApplicationsPlatformApplication);
        ApplicationsHandle("/api/roblox-applications-supplemental-data", ApplicationsRobloxSupplementalData);
        ApplicationsHandle("/api/streams/{id}/stream", ApplicationsStreamMetadata);
    }

    // The hub already authenticated the request; this wrapper adds the serializable request
    // transaction and the GuildStore/GuildRequest plumbing the native controllers use.
    private static async Task<IResult> ApplicationsRun(HttpContext http, Func<GuildRequest, Task<IResult>> handler)
    {
        var user = await User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        try
        {
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var request = new GuildRequest(http, new GuildStore(db, tx, ct), user.Value, services.GetRequiredService<SpacebarSnowflake>());
            var result = await handler(request);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (GuildError e) { return e.Result; }
        catch (JsonException) { return GuildError.Invalid("Invalid JSON").Result; }
        catch (BadHttpRequestException e) { return Results.Json(new { code = 50035, message = e.Message }, statusCode: e.StatusCode); }
        catch (SqlException e) when (e.Number is 1205 or 2601 or 2627)
        {
            return Results.Json(new { code = 0, message = "Conflicting change; retry" }, statusCode: 409);
        }
    }

    private static bool ApplicationsNumericRoute(GuildRequest r, string key, out long id) =>
        long.TryParse(r.Route(key), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static string ApplicationsRouteId(GuildRequest r, string key) => r.Route(key);

    // assets is a JSON list on dbo.applications (0034_application_assets.sql), one object per
    // uploaded asset: {id,name,type,...}. A malformed or NULL column is an empty list.
    private static JsonElement ApplicationsAssetArray(object? raw)
    {
        if (raw is not string json || json.Length == 0) return JsonSerializer.SerializeToElement(Array.Empty<object>());
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.Clone() : JsonSerializer.SerializeToElement(Array.Empty<object>());
        }
        catch (JsonException) { return JsonSerializer.SerializeToElement(Array.Empty<object>()); }
    }

    private static IEnumerable<JsonElement> ApplicationsAssetItems(object? raw) =>
        ApplicationsAssetArray(raw) is var array && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];

    private static async Task<GuildRow?> ApplicationsApplicationRow(GuildRequest r, long id) =>
        (await r.Db.Rows("SELECT id,name,icon,description,summary,flags,bot_public,bot_user_id,owner_id,assets FROM dbo.applications WHERE id=@id", ("id", id))).SingleOrDefault();

    private static Dictionary<string, object?> ApplicationsApplicationBrief(GuildRow app) => new()
    {
        ["id"] = GuildInput.Snow(app.Id()),
        ["name"] = app["name"],
        ["icon"] = app["icon"],
        ["description"] = app["description"] ?? "",
        ["summary"] = app["summary"] ?? "",
        ["flags"] = app["flags"] ?? 0,
        ["bot_public"] = app["bot_public"] ?? false,
        ["bot_user_id"] = app["bot_user_id"] == null ? null : GuildInput.Snow(app.Id("bot_user_id")),
        ["owner_id"] = app["owner_id"] == null ? null : GuildInput.Snow(app.Id("owner_id")),
    };

    private static async Task<JsonElement> ApplicationsOptionalBody(GuildRequest r) =>
        r.Http.Request.ContentLength is null or 0 && !r.Http.Request.Headers.ContainsKey("Transfer-Encoding")
            ? JsonSerializer.SerializeToElement(new { })
            : await r.Body();

    private static long ApplicationsCount(object? value) => value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static string? ApplicationsBodyString(JsonElement body, string key)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is { Length: <= 256 } ? text : text?[..256];
    }

    // ---- activities -------------------------------------------------------------------------

    private static async Task<IResult> ApplicationsActivitiesIndex(GuildRequest r)
    {
        var rows = await r.Db.Rows("""
            SELECT e.application_id,e.shelf_rank,a.name,a.icon,a.description,a.summary,a.flags,a.bot_public,a.assets
            FROM dbo.embedded_activities e JOIN dbo.applications a ON a.id=e.application_id
            WHERE e.on_shelf=1 ORDER BY e.shelf_rank,e.application_id
            """);
        var activities = new List<object>();
        var applications = new List<object>();
        var assets = new Dictionary<string, object>();
        foreach (var row in rows)
        {
            var id = row.Id("application_id");
            activities.Add(new
            {
                application_id = GuildInput.Snow(id), shelf_rank = row["shelf_rank"],
                supported_platforms = new[] { "web" }, has_csp_exception = false, displays_advertisements = false,
            });
            applications.Add(new
            {
                id = GuildInput.Snow(id), name = row["name"], icon = row["icon"],
                description = row["description"] ?? "", summary = row["summary"] ?? "",
                flags = row["flags"] ?? 0, bot_public = row["bot_public"] ?? false,
                embedded_surfaces = new[] { 0 }, is_monetized = false, is_verified = false, storefront_available = false,
            });
            assets[GuildInput.Snow(id)] = ApplicationsAssetItems(row["assets"]).Select(item => (object)item.Clone()).ToArray();
        }
        return Results.Json(new { activities, applications, assets });
    }

    private static async Task<IResult> ApplicationsActivityStatistics(GuildRequest r)
    {
        var hasId = ApplicationsNumericRoute(r, "id", out var appId);
        long guilds = 0, instances = 0, participants = 0;
        if (hasId)
        {
            guilds = ApplicationsCount(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=(SELECT bot_user_id FROM dbo.applications WHERE id=@id)", ("id", appId)));
            instances = ApplicationsCount(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.activity_instances WHERE application_id=@id", ("id", appId)));
            participants = ApplicationsCount(await r.Db.Scalar("""
                SELECT COUNT(*) FROM dbo.activity_instance_participants p
                JOIN dbo.activity_instances i ON i.id=p.instance_id WHERE i.application_id=@id
                """, ("id", appId)));
        }
        return Results.Json(new
        {
            application_id = hasId ? GuildInput.Snow(appId) : ApplicationsRouteId(r, "id"),
            guild_count = guilds, instance_count = instances, participant_count = participants,
        });
    }

    // unverified: the trace grant is issued by Discord's activity observability backend; this
    // instance has no trace collector, so it answers with the empty grant the client tolerates.
    private static async Task<IResult> ApplicationsActivityTraceGrant(GuildRequest r)
    {
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            application_id = ApplicationsBodyString(body, "application_id"),
            trace_grant = (object?)null, expires_at = (object?)null,
        });
    }

    // ---- application directory --------------------------------------------------------------

    private static Task<IResult> ApplicationsDirectoryEmbed(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new { application_id = ApplicationsRouteId(r, "id"), embed = (object?)null, enabled = false }));

    private static Task<IResult> ApplicationsDirectoryCollectionItem(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            collection_id = ApplicationsRouteId(r, "id"), item_id = ApplicationsRouteId(r, "id2"), extension = ApplicationsRouteId(r, "ext"), type = 1,
        }));

    // ---- application assets -----------------------------------------------------------------

    private static async Task<IResult> ApplicationsWithAssets(GuildRequest r)
    {
        var rows = await r.Db.Rows("""
            SELECT id,name,icon,description,summary,flags,bot_public,bot_user_id,owner_id,assets
            FROM dbo.applications WHERE assets IS NOT NULL AND assets<>N'[]' ORDER BY id
            """);
        var listed = new List<Dictionary<string, object?>>();
        foreach (var row in rows)
        {
            var item = ApplicationsApplicationBrief(row);
            item["assets"] = ApplicationsAssetItems(row["assets"]).Select(asset => (object)asset.Clone()).ToArray();
            listed.Add(item);
        }
        return Results.Json(listed);
    }

    private static async Task<IResult> ApplicationsApplicationAsset(GuildRequest r)
    {
        if (!ApplicationsNumericRoute(r, "id", out var appId)) throw new GuildError(404, 10002, "Unknown Application");
        var app = await ApplicationsApplicationRow(r, appId) ?? throw new GuildError(404, 10002, "Unknown Application");
        var wanted = ApplicationsRouteId(r, "id2");
        var extension = ApplicationsRouteId(r, "ext");
        foreach (var asset in ApplicationsAssetItems(app["assets"]))
        {
            if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("id", out var id) || id.ToString() != wanted) continue;
            var shaped = new Dictionary<string, object?>();
            foreach (var property in asset.EnumerateObject()) shaped[property.Name] = property.Value.Clone();
            shaped["application_id"] = GuildInput.Snow(appId);
            shaped["extension"] = extension;
            return Results.Json(shaped);
        }
        throw new GuildError(404, 10002, "Unknown Application");
    }

    private static async Task<IResult> ApplicationsApplicationIcon(GuildRequest r)
    {
        if (!ApplicationsNumericRoute(r, "id", out var appId)) throw new GuildError(404, 10002, "Unknown Application");
        var app = await ApplicationsApplicationRow(r, appId) ?? throw new GuildError(404, 10002, "Unknown Application");
        return Results.Json(new
        {
            application_id = GuildInput.Snow(appId), icon = app["icon"],
            requested_hash = ApplicationsRouteId(r, "id2"), format = "png",
        });
    }

    // ---- application branches / builds / links ---------------------------------------------

    // No branch/build table exists in this tree: GET is the empty list the client tolerates and
    // POST answers the created-branch projection keyed by the fields it sent.
    private static async Task<IResult> ApplicationsBranchesIndex(GuildRequest r)
    {
        if (r.Http.Request.Method != "POST") return Results.Json(Array.Empty<object>());
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            id = GuildInput.Snow(r.Next()), application_id = ApplicationsBodyString(body, "application_id"),
            name = ApplicationsBodyString(body, "name") ?? "main", created_at = DateTime.UtcNow,
        }, statusCode: 201);
    }

    private static async Task<IResult> ApplicationsApplicationBranches(GuildRequest r)
    {
        if (r.Http.Request.Method != "POST") return Results.Json(Array.Empty<object>());
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            id = GuildInput.Snow(r.Next()), application_id = ApplicationsRouteId(r, "id"),
            name = ApplicationsBodyString(body, "name") ?? "main", created_at = DateTime.UtcNow,
        }, statusCode: 201);
    }

    private static Task<IResult> ApplicationsApplicationLiveBuild(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), branch_id = ApplicationsRouteId(r, "id2"),
            build_id = (string?)null, live = false, created_at = (object?)null,
        }));

    private static Task<IResult> ApplicationsApplicationBuildSize(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), branch_id = ApplicationsRouteId(r, "id2"), build_id = ApplicationsRouteId(r, "id3"),
            size = 0L, asset_count = 0,
        }));

    private static Task<IResult> ApplicationsApplicationBranchStorage(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), branch_id = ApplicationsRouteId(r, "id2"),
            storage_bytes = 0L, assets = Array.Empty<object>(),
        }));

    private static async Task<IResult> ApplicationsApplicationManagedLink(GuildRequest r)
    {
        if (r.Http.Request.Method == "DELETE") return Results.NoContent();
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            id = ApplicationsRouteId(r, "id2"), application_id = ApplicationsRouteId(r, "id"),
            name = ApplicationsBodyString(body, "name"), url = ApplicationsBodyString(body, "url"),
            type = ApplicationsBodyString(body, "type"), created_at = (object?)null,
        });
    }

    private static Task<IResult> ApplicationsApplicationQuickLink(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            id = ApplicationsRouteId(r, "id2"), application_id = ApplicationsRouteId(r, "id"),
            name = (string?)null, url = (string?)null, sku_id = (string?)null,
        }));

    private static async Task<IResult> ApplicationsApplicationStoreLayout(GuildRequest r)
    {
        var body = r.Http.Request.Method == "POST" ? await ApplicationsOptionalBody(r) : JsonSerializer.SerializeToElement(new { });
        object? layout = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("layout", out var stored) ? stored.Clone() : null;
        return Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), layout, sections = Array.Empty<object>(),
        });
    }

    private static Task<IResult> ApplicationsApplicationSubscriptionGroupListing(GuildRequest r) =>
        r.Http.Request.Method == "DELETE"
            ? Task.FromResult<IResult>(Results.NoContent())
            : Task.FromResult<IResult>(Results.Json(new
            {
                id = ApplicationsRouteId(r, "id2"), application_id = ApplicationsRouteId(r, "id"),
                subscription_listings = Array.Empty<object>(), group_listings = Array.Empty<object>(),
            }));

    // Metadata only: the payout provider (Stripe Connect) is not configured on this instance.
    private static Task<IResult> ApplicationsApplicationPaymentPayoutGroups(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), payout_groups = Array.Empty<object>(), provider = (string?)null,
        }));

    private static async Task<IResult> ApplicationsApplicationTransfer(GuildRequest r)
    {
        if (r.Http.Request.Method == "DELETE") return Results.NoContent();
        var body = await ApplicationsOptionalBody(r);
        var target = ApplicationsBodyString(body, "target_user_id") ?? ApplicationsBodyString(body, "user_id");
        return Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"),
            status = r.Http.Request.Method == "POST" ? "pending" : "none",
            target_user_id = target, requires_verification = false,
        });
    }

    private static Task<IResult> ApplicationsApplicationTrustedLinksCheck(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new { trusted = false, links = Array.Empty<object>() }));

    // ---- application discovery ---------------------------------------------------------------

    private static Task<IResult> ApplicationsNonGameDetectable(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    private static Task<IResult> ApplicationsPremiumButtonInteraction(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new { id = ApplicationsRouteId(r, "id"), type = (int?)null, response = (object?)null }));

    private static Task<IResult> ApplicationsTrending(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    // ---- clips ---------------------------------------------------------------------------------

    private static Task<IResult> ApplicationsAutoclipGameCapabilities(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            game_id = ApplicationsRouteId(r, "id"),
            capabilities = new { clip = false, screenshot = false, replay = false, max_clip_duration_seconds = 0 },
        }));

    private static Task<IResult> ApplicationsClipsModuleAssets(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    // ---- content inventory ---------------------------------------------------------------------

    private static Task<IResult> ApplicationsContentInventoryApplication(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            application_id = ApplicationsRouteId(r, "id"), entries = Array.Empty<object>(),
            unranked_game_entries = Array.Empty<object>(), expired_at = (object?)null,
        }));

    private static Task<IResult> ApplicationsContentInventoryOutboxHistory(GuildRequest r) =>
        r.Http.Request.Method == "DELETE"
            ? Task.FromResult<IResult>(Results.NoContent())
            : Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    private static Task<IResult> ApplicationsContentInventorySpotify(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new { connected = false, track = (object?)null, device = (object?)null }));

    private static Task<IResult> ApplicationsContentInventoryMe(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            request_id = (object?)null, entries = Array.Empty<object>(), unranked_game_entries = Array.Empty<object>(),
            expired_at = (object?)null, refresh_stale_inbox_after_ms = 0,
        }));

    // ---- game invites ---------------------------------------------------------------------------

    private static async Task<IResult> ApplicationsGameInvites(GuildRequest r)
    {
        if (r.Http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ApplicationsOptionalBody(r);
            return Results.Json(new
            {
                id = GuildInput.Snow(r.Next()), game_id = ApplicationsBodyString(body, "game_id"),
                inviter_id = GuildInput.Snow(r.User), status = "pending", created_at = DateTime.UtcNow,
            }, statusCode: 201);
        }
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> ApplicationsGameInvite(GuildRequest r)
    {
        if (r.Http.Request.Method == "DELETE") return Results.NoContent();
        var body = await ApplicationsOptionalBody(r);
        var inviteId = ApplicationsRouteId(r, "id");
        return Results.Json(new
        {
            id = inviteId, game_id = ApplicationsBodyString(body, "game_id"), inviter_id = (string?)null,
            status = "pending", created_at = (object?)null,
        });
    }

    // ---- game organizations ---------------------------------------------------------------------

    private static async Task<IResult> ApplicationsGameOrganizations(GuildRequest r)
    {
        if (r.Http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ApplicationsOptionalBody(r);
            return Results.Json(new
            {
                id = GuildInput.Snow(r.Next()), name = ApplicationsBodyString(body, "name"), icon = (string?)null,
                owner_id = GuildInput.Snow(r.User), member_count = 1, created_at = DateTime.UtcNow,
            }, statusCode: 201);
        }
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> ApplicationsGameOrganization(GuildRequest r)
    {
        if (r.Http.Request.Method == "DELETE") return Results.NoContent();
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            id = ApplicationsRouteId(r, "id"), name = ApplicationsBodyString(body, "name"), icon = (string?)null,
            owner_id = (string?)null, member_count = 0, created_at = (object?)null,
        });
    }

    private static async Task<IResult> ApplicationsGameOrganizationInvites(GuildRequest r)
    {
        if (r.Http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ApplicationsOptionalBody(r);
            return Results.Json(new
            {
                id = GuildInput.Snow(r.Next()), organization_id = ApplicationsRouteId(r, "id"),
                user_id = ApplicationsBodyString(body, "user_id"), status = "pending", created_at = DateTime.UtcNow,
            }, statusCode: 201);
        }
        return Results.Json(Array.Empty<object>());
    }

    private static Task<IResult> ApplicationsGameOrganizationInvitable(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    private static Task<IResult> ApplicationsGameOrganizationLinkable(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            id = ApplicationsRouteId(r, "id"), linkable = false, linked_organization_id = (string?)null,
        }));

    // ---- games ------------------------------------------------------------------------------------

    private static Task<IResult> ApplicationsGamesAnnouncementLatest(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            id = (string?)null, title = (string?)null, body = (string?)null, published_at = (object?)null,
        }));

    private static async Task<IResult> ApplicationsGamesSearch(GuildRequest r)
    {
        var query = r.Http.Request.Query["q"].ToString();
        if (query.Length > 100) query = query[..100];
        var rows = await r.Db.Rows("""
            SELECT id,name,icon_hash,cover_image_hash FROM dbo.custom_games
            WHERE @q='' OR name LIKE N'%'+@q+N'%'
            ORDER BY name,id OFFSET 0 ROWS FETCH NEXT 25 ROWS ONLY
            """, ("q", query));
        return Results.Json(rows.Select(row => new
        {
            id = GuildInput.Snow(row.Id()), name = row["name"],
            icon_hash = row["icon_hash"], cover_image_hash = row["cover_image_hash"],
            platform_availability = Array.Empty<string>(),
        }).ToArray());
    }

    private static Task<IResult> ApplicationsGamesTrending(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    // ---- generated pools --------------------------------------------------------------------------

    private static async Task<IResult> ApplicationsGeneratedPool(GuildRequest r)
    {
        if (r.Http.Request.Method == "DELETE") return Results.NoContent();
        var body = await ApplicationsOptionalBody(r);
        return Results.Json(new
        {
            id = ApplicationsRouteId(r, "id"), name = ApplicationsBodyString(body, "name"), games = Array.Empty<object>(),
            owner_id = (string?)null, created_at = (object?)null,
        });
    }

    private static async Task<IResult> ApplicationsGeneratedPoolsMine(GuildRequest r)
    {
        if (r.Http.Request.Method is "POST" or "PUT" or "PATCH")
        {
            var body = await ApplicationsOptionalBody(r);
            return Results.Json(new
            {
                id = GuildInput.Snow(r.Next()), name = ApplicationsBodyString(body, "name"), games = Array.Empty<object>(),
                owner_id = GuildInput.Snow(r.User), created_at = DateTime.UtcNow,
            }, statusCode: 201);
        }
        return Results.Json(Array.Empty<object>());
    }

    // ---- platform / supplemental data ---------------------------------------------------------------

    private static Task<IResult> ApplicationsPlatformApplication(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            id = (string?)null, name = (string?)null, icon = (string?)null, description = (string?)null,
            bot_public = false, verify_key = (string?)null, flags = 0, owner_id = (string?)null,
        }));

    // unverified: Roblox is a third-party provider; no Roblox credential or catalog is configured.
    private static Task<IResult> ApplicationsRobloxSupplementalData(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new { applications = Array.Empty<object>(), supplemental_data = Array.Empty<object>() }));

    // ---- streams ------------------------------------------------------------------------------------

    private static async Task<IResult> ApplicationsStreamMetadata(GuildRequest r)
    {
        // voice.mdx PATCH /streams/{stream_key}/stream modifies a stream the caller owns.
        if (HttpMethods.IsPatch(r.Http.Request.Method)) return await VoiceDocHandlers.ModifyStream(r.Http);
        GuildRow? row = null;
        if (ApplicationsNumericRoute(r, "id", out var streamId))
            row = (await r.Db.Rows("SELECT id,channel_id,owner_id FROM dbo.streams WHERE id=@id", ("id", streamId))).SingleOrDefault();
        return Results.Json(new
        {
            id = row == null ? ApplicationsRouteId(r, "id") : GuildInput.Snow(row.Id()),
            channel_id = row?["channel_id"] == null ? null : GuildInput.Snow(Convert.ToInt64(row["channel_id"], CultureInfo.InvariantCulture)),
            owner_id = row?["owner_id"] == null ? null : GuildInput.Snow(Convert.ToInt64(row["owner_id"], CultureInfo.InvariantCulture)),
            guild_id = (string?)null, viewer_count = 0, paused = false,
        });
    }
}
