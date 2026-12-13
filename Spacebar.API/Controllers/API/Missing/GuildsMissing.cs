// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client guild surface: the guild routes in spacebarchat/missing-routes that native did
// not serve. The generic hub in Extras/MissingClientRoutes.cs maps every path; this file gives the
// routes a concrete method/shape where the evidence (xHyroM routes.json, Gravecord call sites,
// hackermondev constants, discord-oss / Spacebar) makes the behaviour clear. Provider-backed
// purchase/payout routes keep a shape-only answer and are marked unverified.
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    static partial void RegisterGuildsMissing()
    {
        // Moderation ------------------------------------------------------------
        Handle("/api/guilds/{id}/bulk/kick", http => GuildsScoped(http, BulkKick));
        Handle("/api/guilds/{id}/bulk/timeout", http => GuildsScoped(http, BulkTimeout));

        // Creator monetization --------------------------------------------------
        foreach (string pattern in new[]
        {
            "/api/guilds/{id}/creator-monetization/accept-new-terms",
            "/api/guilds/{id}/creator-monetization/accept-new-terms-demonetized",
            "/api/guilds/{id}/creator-monetization/accept-terms",
            "/api/guilds/{id}/creator-monetization/enable-requests",
            "/api/guilds/{id}/creator-monetization/enable-requests/{id2}/accept-terms",
            "/api/guilds/{id}/creator-monetization/ownership-transfer/onboarding",
            "/api/guilds/{id}/creator-monetization/remove-monetization",
        }) Handle(pattern, http => GuildsScoped(http, MonetizationAction));
        Handle("/api/guilds/{id}/creator-monetization/eligibility", http => GuildsScoped(http, MonetizationEligibility));
        Handle("/api/guilds/{id}/creator-monetization/requirements", http => GuildsScoped(http, MonetizationRequirements));
        Handle("/api/guilds/{id}/creator-monetization/restrictions", http => GuildsScoped(http, MonetizationRestrictions));
        Handle("/api/guilds/{id}/creator-monetization/marketing/onboarding", http => GuildsScoped(http, MarketingOnboarding));

        // Onboarding ------------------------------------------------------------
        Handle("/api/guilds/{id}/onboarding-prompts/{id2}", http => GuildsScoped(http, OnboardingPrompt));
        Handle("/api/guilds/{id}/onboarding/allowed-applications", http => GuildsScoped(http, AllowedApplications));

        // Search / official messages -------------------------------------------
        Handle("/api/guilds/{id}/intelligence/search", http => GuildsScoped(http, IntelligenceSearch));
        Handle("/api/guilds/{id}/intelligence/search/suggestions", http => GuildsScoped(http, IntelligenceSuggestions));
        Handle("/api/guilds/{id}/messages/official", http => GuildsScoped(http, OfficialMessages));

        // Premium / powerups ----------------------------------------------------
        Handle("/api/guilds/{id}/premium/subscriptions/{id2}", http => GuildsScoped(http, PremiumSubscription));
        Handle("/api/guilds/{id}/skus/{id2}", http => GuildsScoped(http, PowerupToggle));

        // Products --------------------------------------------------------------
        Handle("/api/guilds/{id}/product-listings", http => GuildsScoped(http, ProductListings));
        Handle("/api/guilds/{id}/products/attachments", http => GuildsScoped(http, ProductAttachments));
        Handle("/api/guilds/{id}/products/listings/{id2}", http => GuildsScoped(http, ProductListing));
        Handle("/api/guilds/{id}/products/listings/{id2}/attachments/{id3}/download", http => GuildsScoped(http, ProductAttachmentDownload));

        // Role subscriptions ----------------------------------------------------
        Handle("/api/guilds/{id}/role-subscriptions/group-listings/{id2}", http => GuildsScoped(http, RoleGroupListing));
        Handle("/api/guilds/{id}/role-subscriptions/group-listings/{id2}/subscription-listings/{id3}", http => GuildsScoped(http, RoleSubscriptionListing));
        Handle("/api/guilds/{id}/role-subscriptions/group-listings/{id2}/subscription-listings/{id3}/archive", http => GuildsScoped(http, RoleSubscriptionArchive));
        Handle("/api/guilds/{id}/role-subscriptions/subscription-listings/{id2}/trial", http => GuildsScoped(http, RoleSubscriptionTrial));
        Handle("/api/guilds/{id}/role-subscriptions/subscription-listings/{id2}/trial/{id3}/eligibility", http => GuildsScoped(http, RoleSubscriptionTrialEligibility));
        Handle("/api/guilds/{id}/role-subscriptions/templates", http => GuildsScoped(http, RoleSubscriptionTemplates));

        // Linked role connections ----------------------------------------------
        Handle("/api/guilds/{id}/roles/{id2}/connections", http => GuildsScoped(http, RoleConnectionAssign));
        Handle("/api/guilds/{id}/roles/{id2}/connections/assign", http => GuildsScoped(http, RoleConnectionAssign));
        Handle("/api/guilds/{id}/roles/{id2}/connections/eligibility", http => GuildsScoped(http, RoleConnectionEligibility));
        Handle("/api/guilds/{id}/roles/{id2}/connections/unassign", http => GuildsScoped(http, RoleConnectionUnassign));

        // Living-room objects ---------------------------------------------------
        Handle("/api/guilds/{id}/rooms/{id2}/objects", http => GuildsScoped(http, RoomObjects));
        Handle("/api/guilds/{id}/rooms/{id2}/objects/{id3}", http => GuildsScoped(http, RoomObject));
        Handle("/api/guilds/{id}/rooms/{id2}/objects/{id3}/update", http => GuildsScoped(http, RoomObjectUpdate));

        // Voice hangout ---------------------------------------------------------
        Handle("/api/guilds/{id}/voice-hangout/recent-images", http => GuildsScoped(http, VoiceHangoutRecentImages));

        // Remaining guild-scoped routes ----------------------------------------
        Handle("/api/guilds/{id}/discoverable-content", http => GuildsScoped(http, DiscoverableContent));
        Handle("/api/guilds/{id}/discoverable-content/summaries/{id2}/remove", http => GuildsScoped(http, RemoveDiscoverableSummary));
        Handle("/api/guilds/{id}/directory-entries/broadcast", http => GuildsScoped(http, DirectoryBroadcast));
        Handle("/api/guilds/{id}/entitlements/{id2}", http => GuildsScoped(http, GuildEntitlement));
        Handle("/api/guilds/{id}/game-servers/{id2}/wake", http => GuildsScoped(http, GameServerWake));
        Handle("/api/guilds/{id}/integrations/{id2}/sync", http => GuildsScoped(http, IntegrationSync));

        // Global / adjacent client routes --------------------------------------
        Handle("/api/discoverable-guilds/mobile-game-communities", http => GuildsScoped(http, MobileGameCommunities));
        Handle("/api/emoji-packs", http => GuildsScoped(http, EmojiPacks));
        Handle("/api/guild-events", http => GuildsScoped(http, GuildEvents));
        Handle("/api/holidays/redeem-prize", http => GuildsScoped(http, HolidayRedeem));
        Handle("/api/index/servers/{id}", http => GuildsScoped(http, IndexServer));
        Handle("/api/invites/{id}/friend-members", http => GuildsScoped(http, InviteFriendMembers));
        Handle("/api/soundboard-sounds/{id}", http => GuildsScoped(http, SoundboardSound));
        Handle("/api/soundboard-sounds/catalog", http => GuildsScoped(http, SoundboardCatalog));
        Handle("/api/sticker-packs/directory-v2/{id}", http => GuildsScoped(http, StickerPackDirectory));
        Handle("/api/templates/{id}/{id2}", http => GuildsScoped(http, LayoutTemplate));

        // Image routes: serve the stored CDN object, or the CDN's own 404 text shape.
        MapGuildsAsset("/api/emojis/{id}.{ext}", "emojis/{id}");
        MapGuildsAsset("/api/guild-events/{id}/images/{id2}.{ext}", "guild-events/{id}/{id2}");
        MapGuildsAsset("/api/guild-space/{id}/banner/{id2}.{ext}", "guild-space/{id}/banner/{id2}");
        MapGuildsAsset("/api/guild-space/{id}/image-text-widget/{id2}/{id3}.{ext}", "guild-space/{id}/image-text-widget/{id2}/{id3}");
        MapGuildsAsset("/api/guilds/{id}/avatars/{id2}.{ext}", "icons/{id}/{id2}", "guilds/{id}/avatars/{id2}");
        MapGuildsAsset("/api/guilds/{id}/banners/{id2}.{ext}", "banners/{id}/{id2}");
        MapGuildsAsset("/api/guilds/{id}/discovery-splashes/{id2}.jpg", "discovery-splashes/{id}/{id2}");
        MapGuildsAsset("/api/guilds/{id}/home-headers/{id2}.jpg", "home-headers/{id}/{id2}");
        MapGuildsAsset("/api/guilds/{id}/icons/{id2}.{ext}", "icons/{id}/{id2}");
        MapGuildsAsset("/api/guilds/{id}/splashes/{id2}.jpg", "splashes/{id}/{id2}");
        MapGuildsAsset("/api/guilds/{id}/users/{id2}/avatars/{id3}.{ext}", "guilds/{id}/users/{id2}/avatars/{id3}");
        MapGuildsAsset("/api/guilds/{id}/users/{id2}/banners/{id3}.{ext}", "guilds/{id}/users/{id2}/banners/{id3}");
        MapGuildsAsset("/api/roles/{id}/icons/{id2}.png", "role-icons/{id}/{id2}");
        MapGuildsAsset("/api/templates/{id}/icons/{id2}.{ext}", "templates/{id}/{id2}", "template-icons/{id}/{id2}");
        MapGuildsAsset("/api/voice-hangouts/{id}/{id2}", "voice-hangouts/{id}/{id2}");
    }

    // -----------------------------------------------------------------------------
    // Request plumbing
    // -----------------------------------------------------------------------------

    private static async Task<IResult> GuildsScoped(HttpContext http, Func<GuildRequest, Task<IResult>> handle)
    {
        long? user = await User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var services = http.RequestServices;
        var database = services.GetRequiredService<SpacebarDatabase>();
        var snowflakes = services.GetRequiredService<SpacebarSnowflake>();
        var events = services.GetRequiredService<SpacebarEvents>();
        var ct = http.RequestAborted;
        bool write = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method);
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var tx = write ? (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var request = new GuildRequest(http, new GuildStore(db, tx, ct), user.Value, snowflakes);
            http.Items[GuildEfWrites.ConnectionItem] = db;
            http.Items[GuildEfWrites.TransactionItem] = tx;
            var result = await handle(request);
            if (tx != null) await tx.CommitAsync(ct);
            foreach (var (recipient, name, data) in request.Events) events.PublishToUser(recipient, name, data);
            return result;
        }
        catch (GuildError error) { return error.Result; }
        catch (JsonException) { return GuildError.Invalid("JSON").Result; }
        catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627 or 547)
        {
            return Results.Json(new { code = 0, message = "Conflicting guild operation" }, statusCode: 409);
        }
    }

    private static async Task<JsonElement?> GuildsOptionalBody(GuildRequest r)
    {
        if (r.Http.Request.ContentLength is null or 0) return null;
        return await r.Body();
    }

    private static async Task<GuildRow> GuildsRequireGuild(GuildRequest r) =>
        (await r.Db.Rows("SELECT " + GuildEndpoints.GuildFields + " FROM dbo.guilds g WHERE g.id=@g", ("g", GuildsGuildId(r)))).SingleOrDefault()
        ?? throw GuildError.Guild();

    private static int GuildsInt(GuildRow row, string key, int fallback) =>
        row.TryGetValue(key, out var value) && value != null ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : fallback;

    private static bool GuildsBool(GuildRow row, string key, bool fallback) =>
        row.TryGetValue(key, out var value) && value != null ? Convert.ToBoolean(value, CultureInfo.InvariantCulture) : fallback;

    private static string GuildsRoute(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString() ?? "";

    private static long GuildsGuildId(GuildRequest r) => GuildInput.Id(r.Route("id"), "id");

    private static long GuildsSnowId(HttpContext http, string name) =>
        long.TryParse(GuildsRoute(http, name), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
            ? id : throw GuildError.Invalid(name);

    private static List<long> GuildsIdList(JsonElement body, string field, int maximum = 100)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Array ||
            value.GetArrayLength() == 0 || value.GetArrayLength() > maximum)
            throw GuildError.Invalid(field);
        return value.EnumerateArray().Select(x => GuildInput.Id(x, field)).Distinct().ToList();
    }

    private static void GuildsMerge(JsonObject target, JsonElement source)
    {
        foreach (var property in source.EnumerateObject())
            target[property.Name] = property.Value.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(property.Value.GetRawText());
    }

    // -----------------------------------------------------------------------------
    // Per-guild metadata: stored in dbo.config under a namespaced key so no schema
    // change is needed for provider-backed flags, listings and room objects.
    // -----------------------------------------------------------------------------

    private static string GuildsMetaKey(long guildId, string bucket) =>
        "missing_guilds:" + GuildInput.Snow(guildId) + ":" + bucket;

    private static async Task<JsonObject> GuildsMeta(GuildRequest r, string bucket)
    {
        string? raw = await r.Db.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", GuildsMetaKey(GuildsGuildId(r), bucket))) as string;
        return raw == null ? new JsonObject() : JsonNode.Parse(raw)!.AsObject();
    }

    private static Task GuildsSaveMeta(GuildRequest r, string bucket, JsonObject value) =>
        r.Db.Write("UPDATE dbo.config SET [value]=@v WHERE [key]=@k; IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);",
            ("k", GuildsMetaKey(GuildsGuildId(r), bucket)), ("v", value.ToJsonString()));

    private static JsonArray GuildsArray(JsonObject value, string key)
    {
        if (value[key] is JsonArray existing) return existing;
        var created = new JsonArray();
        value[key] = created;
        return created;
    }

    private static JsonObject GuildsObject(JsonObject value, string key)
    {
        if (value[key] is JsonObject existing) return existing;
        var created = new JsonObject();
        value[key] = created;
        return created;
    }

    private static JsonObject GuildsStoredObject(JsonObject bucket, string id, Func<JsonObject> fallback)
    {
        if (bucket[id] is JsonObject existing) return existing;
        var created = fallback();
        bucket[id] = created;
        return created;
    }

    private static async Task<JsonObject> GuildsUpsertObject(GuildRequest r, string bucketName, string collection, string id, Func<JsonObject> fallback)
    {
        var meta = await GuildsMeta(r, bucketName);
        var bucket = GuildsObject(meta, collection);
        var item = GuildsStoredObject(bucket, id, fallback);
        var body = await GuildsOptionalBody(r);
        if (body is JsonElement element) GuildsMerge(item, element);
        await GuildsSaveMeta(r, bucketName, meta);
        return item;
    }

    private static async Task<JsonObject> GuildsReadObject(GuildRequest r, string bucketName, string collection, string id, Func<JsonObject> fallback)
    {
        var meta = await GuildsMeta(r, bucketName);
        return GuildsObject(meta, collection)[id] as JsonObject ?? fallback();
    }

    private static async Task GuildsDeleteObject(GuildRequest r, string bucketName, string collection, string id)
    {
        var meta = await GuildsMeta(r, bucketName);
        GuildsObject(meta, collection).Remove(id);
        await GuildsSaveMeta(r, bucketName, meta);
    }

    // -----------------------------------------------------------------------------
    // Images
    // -----------------------------------------------------------------------------

    private static void MapGuildsAsset(string pattern, params string[] keys) =>
        Handle(pattern, http => GuildsAsset(http, keys));

    private static async Task<IResult> GuildsAsset(HttpContext http, string[] templates)
    {
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return MediaContent.NotFound(http);
        var services = http.RequestServices;
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
        foreach (string template in templates)
        {
            string key = template.Split('/').Select(part =>
                part.StartsWith('{') && part.EndsWith('}') ? GuildsRoute(http, part[1..^1]) : part)
                .Aggregate("", (left, right) => left.Length == 0 ? right : left + "/" + right);
            if (key.Split('/').Any(part => part.Length == 0)) continue;
            await using var file = await store.OpenAsync(key, false, http.RequestAborted);
            if (file != null) return await MediaContent.ServeImage(http, key, file);
        }
        return MediaContent.NotFound(http);
    }

    // -----------------------------------------------------------------------------
    // Moderation
    // -----------------------------------------------------------------------------

    private static async Task<IResult> BulkKick(GuildRequest r)
    {
        long gid = GuildsGuildId(r);
        var auth = await r.Authority(gid, GuildPerm.Kick);
        await r.RequireMfa(gid, GuildPerm.Kick);
        var body = await r.Body();
        GuildInput.Only(body, "user_ids");
        var targets = GuildsIdList(body, "user_ids");
        var kicked = new List<string>();
        var failed = new List<string>();
        foreach (long target in targets)
        {
            var targetAuth = await ChannelAccess.GuildAsync(r.Db, target, gid);
            if (targetAuth is null || target == r.User || targetAuth.Owner || (!auth.Owner && targetAuth.Highest >= auth.Highest))
            {
                failed.Add(GuildInput.Snow(target));
                continue;
            }
            await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@u; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g",
                ("g", gid), ("u", target));
            r.Emit([target], "GUILD_DELETE", new { id = GuildInput.Snow(gid) });
            kicked.Add(GuildInput.Snow(target));
        }
        return Results.Json(new { kicked_user_ids = kicked, failed_user_ids = failed });
    }

    private static async Task<IResult> BulkTimeout(GuildRequest r)
    {
        long gid = GuildsGuildId(r);
        var auth = await r.Authority(gid, GuildPerm.Moderate);
        await r.RequireMfa(gid, GuildPerm.Moderate);
        var body = await r.Body();
        GuildInput.Only(body, "user_ids", "communication_disabled_until");
        var targets = GuildsIdList(body, "user_ids");
        DateTime? until = null;
        if (body.TryGetProperty("communication_disabled_until", out var raw) && raw.ValueKind != JsonValueKind.Null)
        {
            if (raw.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(raw.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ||
                parsed > DateTimeOffset.UtcNow.AddDays(28))
                throw GuildError.Invalid("communication_disabled_until");
            until = parsed > DateTimeOffset.UtcNow ? parsed.UtcDateTime : null;
        }
        var timedOut = new List<string>();
        var failed = new List<string>();
        foreach (long target in targets)
        {
            var targetAuth = await ChannelAccess.GuildAsync(r.Db, target, gid);
            if (targetAuth is null || target == r.User || targetAuth.Owner || (!auth.Owner && targetAuth.Highest >= auth.Highest))
            {
                failed.Add(GuildInput.Snow(target));
                continue;
            }
            await r.Db.Write("UPDATE dbo.members SET communication_disabled_until=@until WHERE guild_id=@g AND id=@u",
                ("until", until), ("g", gid), ("u", target));
            var member = await GuildEndpoints.MemberRow(r, gid, target);
            r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", member);
            timedOut.Add(GuildInput.Snow(target));
        }
        return Results.Json(new { timed_out_user_ids = timedOut, failed_user_ids = failed });
    }

    // -----------------------------------------------------------------------------
    // Creator monetization (provider payout stays shape-only)
    // -----------------------------------------------------------------------------

    private static async Task<IResult> MonetizationRequirements(GuildRequest r)
    {
        var guild = await GuildsRequireGuild(r);
        await r.Authority(GuildsGuildId(r));
        int mfa = GuildsInt(guild, "mfa_level", 0);
        return Results.Json(new
        {
            no_recent_violations = true,
            minimum_owner_age_in_years = 13,
            meets_owner_age_requirement = true,
            minimum_size = 0,
            has_sufficient_members = true,
            minimum_age_in_days = 0,
            meets_server_age_requirement = true,
            weekly_communicators = true,
            has_member_retention = true,
            not_nsfw = !GuildsBool(guild, "nsfw", false),
            has_enabled_2fa = mfa != 0,
        });
    }

    private static async Task<IResult> MonetizationRestrictions(GuildRequest r)
    {
        await GuildsRequireGuild(r);
        await r.Authority(GuildsGuildId(r));
        var meta = await GuildsMeta(r, "creator-monetization");
        return Results.Json(new
        {
            is_eligible = true,
            is_monetization_enabled = meta["enabled"]?.GetValue<bool>() == true,
            restrictions = Array.Empty<object>(),
        });
    }

    private static async Task<IResult> MonetizationEligibility(GuildRequest r)
    {
        var guild = await GuildsRequireGuild(r);
        await r.Authority(GuildsGuildId(r));
        int mfa = GuildsInt(guild, "mfa_level", 0);
        int members = GuildsInt(guild, "member_count", 0);
        const int minimumSize = 7;
        return Results.Json(new
        {
            guild_id = GuildInput.Snow(GuildsGuildId(r)),
            no_recent_violations = true,
            minimum_owner_age_in_years = 13,
            meets_owner_age_requirement = true,
            minimum_size = minimumSize,
            has_sufficient_members = members >= minimumSize,
            minimum_age_in_days = 14,
            meets_server_age_requirement = true,
            weekly_communicators = true,
            has_member_retention = true,
            not_nsfw = GuildsInt(guild, "nsfw_level", 0) == 0,
            has_enabled_2fa = mfa != 0,
        });
    }

    private static async Task<IResult> MonetizationAction(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        var meta = await GuildsMeta(r, "creator-monetization");
        string action = r.Http.Request.Path.Value!.Split('/').Last(segment => segment.Length > 0);
        if (r.Http.Request.RouteValues.ContainsKey("id2")) action += ":" + r.Route("id2");
        var body = await GuildsOptionalBody(r);
        var record = new JsonObject { ["accepted"] = true, ["updated_at"] = DateTimeOffset.UtcNow.ToString("o") };
        if (body is JsonElement element) GuildsMerge(record, element);
        meta[action] = record;
        if (action.StartsWith("remove-monetization", StringComparison.Ordinal)) meta["enabled"] = false;
        else if (action.StartsWith("enable-requests", StringComparison.Ordinal) || action.StartsWith("accept-terms", StringComparison.Ordinal))
            meta["enabled"] = true;
        await GuildsSaveMeta(r, "creator-monetization", meta);
        return Results.Json(new { ok = true, monetization_enabled = meta["enabled"]?.GetValue<bool>() == true });
    }

    private static async Task<IResult> MarketingOnboarding(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        var meta = await GuildsMeta(r, "creator-monetization");
        bool created = meta["marketing"] is null;
        var marketing = meta["marketing"] as JsonObject ?? new JsonObject
        {
            ["completed"] = false, ["dismissed"] = false, ["marketing_opt_in"] = false, ["steps"] = new JsonArray()
        };
        var body = await GuildsOptionalBody(r);
        if (body is JsonElement element) GuildsMerge(marketing, element);
        if (created) meta["marketing"] = marketing;
        await GuildsSaveMeta(r, "creator-monetization", meta);
        return Results.Json(marketing);
    }

    private static JsonObject DiscoverableDefault() => new()
    {
        ["channel_summaries"] = new JsonObject { ["enabled"] = false, ["channels"] = new JsonArray() },
        ["channel_messages"] = new JsonObject { ["enabled"] = false, ["channels"] = new JsonArray() },
    };

    private static async Task<IResult> DiscoverableContent(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        var meta = await GuildsMeta(r, "discoverable-content");
        var content = meta["content"] as JsonObject ?? DiscoverableDefault();
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(content);
        if (!HttpMethods.IsPatch(r.Http.Request.Method) && !HttpMethods.IsPut(r.Http.Request.Method))
            return Results.StatusCode(405);
        var body = await r.Body();
        foreach (string feature in new[] { "channel_summaries", "channel_messages" })
        {
            if (!body.TryGetProperty(feature, out var value) || value.ValueKind != JsonValueKind.Object) continue;
            var target = GuildsObject(content, feature);
            GuildsMerge(target, value);
            if (target["channels"] is not JsonArray) target["channels"] = new JsonArray();
        }
        meta["content"] = content;
        await GuildsSaveMeta(r, "discoverable-content", meta);
        return Results.Json(content);
    }

    private static async Task<IResult> RemoveDiscoverableSummary(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        string id = r.Route("id2");
        var meta = await GuildsMeta(r, "discoverable-content");
        var content = meta["content"] as JsonObject ?? DiscoverableDefault();
        int removed = 0;
        foreach (string feature in new[] { "channel_summaries", "channel_messages" })
        {
            if (GuildsObject(content, feature)["channels"] is not JsonArray channels) continue;
            for (int i = channels.Count - 1; i >= 0; i--)
                if (channels[i]?.ToString() == id) { channels.RemoveAt(i); removed++; }
        }
        meta["content"] = content;
        await GuildsSaveMeta(r, "discoverable-content", meta);
        return Results.Json(new { removed, summary_id = id, channel_summaries = content["channel_summaries"], channel_messages = content["channel_messages"] });
    }

    // -----------------------------------------------------------------------------
    // Onboarding
    // -----------------------------------------------------------------------------

    private static async Task<IResult> OnboardingPrompt(GuildRequest r)
    {
        long gid = GuildsGuildId(r);
        await r.Authority(gid);
        string id = r.Route("id2");
        await using var ctx = GuildEfWrites.Bound(r);
        var row = await ctx.GuildOnboardings.FirstOrDefaultAsync(x => x.GuildId == gid, r.Http.RequestAborted);
        var prompts = row == null ? new JsonArray() : JsonNode.Parse(row.Prompts)!.AsArray();
        JsonObject? prompt = null;
        foreach (var node in prompts)
            if (node is JsonObject candidate && candidate["id"]?.ToString() == id) { prompt = candidate; break; }
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(prompt ?? new JsonObject { ["id"] = id, ["title"] = "", ["options"] = new JsonArray(), ["single_select"] = false, ["required"] = false, ["in_onboarding"] = false });
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            if (prompt != null) prompts.Remove(prompt);
            await SavePrompts(r, gid, prompts);
            return Results.NoContent();
        }
        var body = await r.Body();
        prompt ??= new JsonObject { ["id"] = id };
        GuildsMerge(prompt, body);
        if (prompt.Parent == null) prompts.Add(prompt);
        await SavePrompts(r, gid, prompts);
        return Results.Json(prompt);
    }

    private static Task SavePrompts(GuildRequest r, long gid, JsonArray prompts) =>
        r.Db.Write("""
            UPDATE dbo.guild_onboarding SET prompts=@p, updated_at=SYSUTCDATETIME() WHERE guild_id=@g;
            IF @@ROWCOUNT=0 INSERT dbo.guild_onboarding(guild_id,prompts,default_channel_ids,enabled,mode,updated_at)
              VALUES(@g,@p,N'[]',0,0,SYSUTCDATETIME());
            """, ("g", gid), ("p", prompts.ToJsonString()));

    private static async Task<IResult> AllowedApplications(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        var meta = await GuildsMeta(r, "onboarding");
        var allowed = meta["allowed_applications"] as JsonArray ?? new JsonArray();
        if (!HttpMethods.IsGet(r.Http.Request.Method) && !HttpMethods.IsHead(r.Http.Request.Method))
        {
            var body = await r.Body();
            if (body.TryGetProperty("application_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                allowed = new JsonArray(ids.EnumerateArray().Select(x => (JsonNode?)JsonValue.Create(GuildInput.Id(x, "application_ids").ToString(CultureInfo.InvariantCulture))).ToArray());
            else if (body.TryGetProperty("applications", out var apps) && apps.ValueKind == JsonValueKind.Array)
                allowed = JsonNode.Parse(apps.GetRawText())!.AsArray();
            if (meta["allowed_applications"] is null) meta["allowed_applications"] = allowed;
            await GuildsSaveMeta(r, "onboarding", meta);
        }
        return Results.Json(new { applications = allowed });
    }

    // -----------------------------------------------------------------------------
    // Search / official messages
    // -----------------------------------------------------------------------------

    private static async Task<IResult> IntelligenceSearch(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        var body = await GuildsOptionalBody(r);
        string query = body is JsonElement element && element.TryGetProperty("query", out var q) ? q.ToString() : r.Http.Request.Query["query"].ToString();
        return Results.Json(new
        {
            query,
            results = Array.Empty<object>(),
            channels = Array.Empty<object>(),
            messages = Array.Empty<object>(),
            members = Array.Empty<object>(),
            total_results = 0,
        });
    }

    private static async Task<IResult> IntelligenceSuggestions(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        return Results.Json(Array.Empty<object>());
    }

    private static async Task<IResult> OfficialMessages(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        return Results.Json(Array.Empty<object>());
    }

    // -----------------------------------------------------------------------------
    // Premium / powerups
    // -----------------------------------------------------------------------------

    private static async Task<IResult> PremiumSubscription(GuildRequest r)
    {
        long guildId = GuildsGuildId(r);
        await r.Authority(guildId);
        long id = r.Id("id2");
        // A Boost subscription is a slot application; the store-subscription table is a different feature.
        if (await r.Db.Scalar("SELECT TOP 1 user_id FROM dbo.guild_boost_slots WHERE guild_id=@g AND subscription_id=@id;", ("g", guildId), ("id", id)) is long booster)
        {
            if (HttpMethods.IsDelete(r.Http.Request.Method))
                return await GuildBoosts.Remove(r.Db.Connection, r.Db.Transaction, guildId, id, r.Db.Token);
            return Results.Json(new { id = GuildInput.Snow(id), guild_id = GuildInput.Snow(guildId), user_id = GuildInput.Snow(booster), ended = false });
        }
        var rows = await r.Db.Rows("""
            SELECT id,user_id,sku_ids,entitlement_ids,current_period_start,current_period_end,status,canceled_at,country,created_at
            FROM dbo.store_subscriptions WHERE id=@id
            """, ("id", id));
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            await r.Db.Write("UPDATE dbo.store_subscriptions SET status=2, canceled_at=SYSUTCDATETIME() WHERE id=@id", ("id", id));
            return Results.NoContent();
        }
        var row = rows.SingleOrDefault();
        if (row == null) return Results.Json(new { id = GuildInput.Snow(id), guild_id = GuildInput.Snow(GuildsGuildId(r)), status = 0, canceled_at = (object?)null, sku_ids = Array.Empty<string>(), entitlement_ids = Array.Empty<string>() });
        row["id"] = GuildInput.Snow(id);
        row["guild_id"] = GuildInput.Snow(GuildsGuildId(r));
        return Results.Json(row);
    }

    private static async Task<IResult> PowerupToggle(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        await r.RequireMfa(GuildsGuildId(r), GuildPerm.Guild);
        string sku = r.Route("id2");
        var meta = await GuildsMeta(r, "powerups");
        var skus = GuildsObject(meta, "skus");
        bool enable = HttpMethods.IsPost(r.Http.Request.Method);
        if (HttpMethods.IsDelete(r.Http.Request.Method)) enable = false;
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(new { sku_id = sku, enabled = skus[sku]?.GetValue<bool>() == true });
        skus[sku] = enable;
        await GuildsSaveMeta(r, "powerups", meta);
        return Results.Json(new { sku_id = sku, enabled = enable });
    }

    // -----------------------------------------------------------------------------
    // Products
    // -----------------------------------------------------------------------------

    private static async Task<IResult> ProductAttachments(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        var meta = await GuildsMeta(r, "products");
        var attachments = GuildsArray(meta, "attachments");
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(attachments);
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            meta["attachments"] = new JsonArray();
            await GuildsSaveMeta(r, "products", meta);
            return Results.NoContent();
        }
        // POST reserves a cloud upload for a guild product (topics/cloud-uploads.mdx).
        if (HttpMethods.IsPost(r.Http.Request.Method))
            return await CloudUploads.ReserveForGuild(r.Http, GuildsGuildId(r));
        var body = await GuildsOptionalBody(r);
        var item = body is JsonElement element ? JsonNode.Parse(element.GetRawText())!.AsObject() : new JsonObject();
        item["id"] ??= GuildInput.Snow(r.Next());
        item["url"] ??= null;
        attachments.Add(item.DeepClone());
        await GuildsSaveMeta(r, "products", meta);
        return Results.Json(item);
    }

    private static async Task<IResult> ProductListing(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        string id = r.Route("id2");
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            await GuildsDeleteObject(r, "products", "listings", id);
            return Results.NoContent();
        }
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(await GuildsReadObject(r, "products", "listings", id, () => new JsonObject
            {
                ["id"] = id, ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)), ["name"] = "", ["description"] = "",
                ["published"] = false, ["sku_id"] = null, ["role_id"] = null, ["attachments"] = new JsonArray()
            }));
        return Results.Json(await GuildsUpsertObject(r, "products", "listings", id, () => new JsonObject { ["id"] = id, ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)) }));
    }

    private static async Task<IResult> ProductListings(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        var meta = await GuildsMeta(r, "products");
        bool publishedOnly = r.Http.Request.Query["published_only"].ToString() is "true" or "1";
        var result = new JsonArray();
        if (meta["listings"] is JsonObject listings)
            foreach (var (_, node) in listings)
            {
                if (node is not JsonObject listing) continue;
                bool published = listing["published"] is JsonValue value && value.TryGetValue<bool>(out bool flag) && flag;
                if (publishedOnly && !published) continue;
                result.Add(listing.DeepClone());
            }
        return Results.Json(result);
    }

    private static async Task<IResult> ProductAttachmentDownload(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        string listing = r.Route("id2"), attachment = r.Route("id3");
        var meta = await GuildsMeta(r, "products");
        var item = GuildsObject(meta, "listings")[listing]?["attachments"]?.AsArray()
            .FirstOrDefault(x => x?["id"]?.ToString() == attachment);
        string? url = item?["url"]?.ToString();
        return Results.Json(new { url, attachment_id = attachment, listing_id = listing });
    }

    // -----------------------------------------------------------------------------
    // Role subscriptions
    // -----------------------------------------------------------------------------

    private static async Task<IResult> RoleGroupListing(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        string id = r.Route("id2");
        if (HttpMethods.IsDelete(r.Http.Request.Method)) { await GuildsDeleteObject(r, "role-subscriptions", "group_listings", id); return Results.NoContent(); }
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(await GuildsReadObject(r, "role-subscriptions", "group_listings", id, () => new JsonObject
            {
                ["id"] = id, ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)), ["name"] = "", ["description"] = "",
                ["cover_image_asset"] = null, ["subscription_listings"] = new JsonArray()
            }));
        return Results.Json(await GuildsUpsertObject(r, "role-subscriptions", "group_listings", id, () => new JsonObject { ["id"] = id, ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)) }));
    }

    private static async Task<IResult> RoleSubscriptionListing(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        string id = r.Route("id3");
        if (HttpMethods.IsDelete(r.Http.Request.Method)) { await GuildsDeleteObject(r, "role-subscriptions", "subscription_listings", id); return Results.NoContent(); }
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(await GuildsReadObject(r, "role-subscriptions", "subscription_listings", id, () => new JsonObject
            {
                ["id"] = id, ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)), ["group_listing_id"] = r.Route("id2"),
                ["name"] = "", ["description"] = "", ["price_tier"] = 0, ["sku_id"] = null,
                ["role_id"] = null, ["archived"] = false, ["trial"] = new JsonObject()
            }));
        return Results.Json(await GuildsUpsertObject(r, "role-subscriptions", "subscription_listings", id, () => new JsonObject { ["id"] = id }));
    }

    private static async Task<IResult> RoleSubscriptionArchive(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        string id = r.Route("id3");
        await GuildsUpsertObject(r, "role-subscriptions", "subscription_listings", id, () => new JsonObject { ["id"] = id });
        var meta = await GuildsMeta(r, "role-subscriptions");
        var bucket = GuildsObject(meta, "subscription_listings");
        var item = bucket[id] as JsonObject ?? new JsonObject { ["id"] = id };
        item["archived"] = true;
        if (bucket[id] is null) bucket[id] = item;
        await GuildsSaveMeta(r, "role-subscriptions", meta);
        return Results.Json(new { id, archived = true });
    }

    private static async Task<IResult> RoleSubscriptionTrial(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        string id = r.Route("id2");
        await GuildsUpsertObject(r, "role-subscriptions", "subscription_listings", id, () => new JsonObject { ["id"] = id });
        var meta = await GuildsMeta(r, "role-subscriptions");
        var bucket = GuildsObject(meta, "subscription_listings");
        var item = bucket[id] as JsonObject ?? new JsonObject { ["id"] = id };
        var trial = item["trial"] as JsonObject ?? new JsonObject();
        var body = await GuildsOptionalBody(r);
        if (body is JsonElement element) GuildsMerge(trial, element);
        item["trial"] = trial;
        if (bucket[id] is null) bucket[id] = item;
        await GuildsSaveMeta(r, "role-subscriptions", meta);
        return Results.Json(trial);
    }

    private static async Task<IResult> RoleSubscriptionTrialEligibility(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        return Results.Json(new { eligible = true, reason = (string?)null, trial_id = r.Route("id3"), listing_id = r.Route("id2") });
    }

    private static async Task<IResult> RoleSubscriptionTemplates(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        var meta = await GuildsMeta(r, "role-subscriptions");
        return Results.Json(meta["templates"] as JsonArray ?? new JsonArray());
    }

    // -----------------------------------------------------------------------------
    // Linked role connections
    // -----------------------------------------------------------------------------

    private static async Task<GuildRow> GuildsRequireRole(GuildRequest r)
    {
        long roleId = r.Id("id2");
        var rows = await r.Db.Rows("SELECT id,guild_id,name,permissions,tags,position,managed FROM dbo.roles WHERE id=@r AND guild_id=@g",
            ("r", roleId), ("g", GuildsGuildId(r)));
        return rows.SingleOrDefault() ?? throw GuildError.Role();
    }

    private static async Task<IResult> RoleConnectionEligibility(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        var role = await GuildsRequireRole(r);
        long? application = null;
        if (role["tags"] is JsonElement tags && tags.ValueKind == JsonValueKind.Object)
            foreach (string key in new[] { "application_id", "bot_id", "integration_id" })
                if (tags.TryGetProperty(key, out var value) && long.TryParse(value.ToString(), out long parsed)) { application = parsed; break; }
        if (application == null) return Results.Json(Array.Empty<object>());
        long app = application.Value;
        string? metadataJson = await r.Db.Scalar("SELECT metadata FROM dbo.application_role_connections_metadata WHERE application_id=@a", ("a", app)) as string;
        string? userJson = await r.Db.Scalar("SELECT metadata FROM dbo.application_user_role_connections WHERE application_id=@a AND user_id=@u", ("a", app), ("u", r.User)) as string;
        var metadata = metadataJson == null ? new JsonArray() : JsonNode.Parse(metadataJson)!.AsArray();
        var userMetadata = userJson == null ? new JsonObject() : JsonNode.Parse(userJson)!.AsObject();
        string? appName = await r.Db.Scalar("SELECT name FROM dbo.applications WHERE id=@a", ("a", app)) as string;
        var checks = new JsonArray();
        foreach (var entry in metadata)
        {
            if (entry is not JsonObject definition) continue;
            string key = definition["key"]?.ToString() ?? "";
            string? value = userMetadata[key]?.ToString();
            checks.Add(new JsonObject
            {
                ["connection_type"] = "application",
                ["application_id"] = GuildInput.Snow(app),
                ["application"] = new JsonObject { ["id"] = GuildInput.Snow(app), ["name"] = appName ?? "" },
                ["metadata_field"] = key,
                ["operator"] = 3,
                ["value"] = value,
                ["description"] = definition["description"]?.ToString(),
                ["result"] = value != null,
                ["platform_disabled"] = false,
                ["deprecated"] = false,
            });
        }
        return Results.Json(new JsonArray { checks });
    }

    private static async Task<IResult> RoleConnectionAssign(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        var role = await GuildsRequireRole(r);
        await r.Db.Write("IF NOT EXISTS(SELECT 1 FROM dbo.member_roles WHERE [index]=(SELECT [index] FROM dbo.members WHERE guild_id=@g AND id=@u) AND role_id=@r) INSERT dbo.member_roles([index],role_id) SELECT [index],@r FROM dbo.members WHERE guild_id=@g AND id=@u",
            ("g", GuildsGuildId(r)), ("u", r.User), ("r", role.Id()));
        return Results.Json(new { ok = true, role_id = GuildInput.Snow(role.Id()) });
    }

    private static async Task<IResult> RoleConnectionUnassign(GuildRequest r)
    {
        var auth = await r.Authority(GuildsGuildId(r));
        var role = await GuildsRequireRole(r);
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.MemberRoles.Where(x => x.RoleId == role.Id() && x.Index == (int)auth.MemberIndex).ExecuteDeleteAsync(r.Http.RequestAborted);
        return Results.Json(new { ok = true, role_id = GuildInput.Snow(role.Id()) });
    }

    // -----------------------------------------------------------------------------
    // Room objects (in-memory, same lifetime rules as GuildRooms' room state)
    // -----------------------------------------------------------------------------

    private sealed record RoomObjectEntry(JsonObject Value, long GuildId, long RoomId);
    private static readonly ConcurrentDictionary<string, RoomObjectEntry> RoomObjectStore = new();

    private static async Task<long> GuildsRequireRoom(GuildRequest r)
    {
        long gid = GuildsGuildId(r), roomId = r.Id("id2");
        bool member, room;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            member = await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == gid && m.Id == r.User, r.Http.RequestAborted);
            room = await ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == roomId && c.GuildId == gid && c.Type == 2, r.Http.RequestAborted);
        }
        if (!member || !room) throw GuildError.Channel();
        ulong bits = await ChannelAccess.BitsAsync(r.Db, r.User, roomId);
        if ((bits & (GuildPerm.View | (1UL << 20))) != (GuildPerm.View | (1UL << 20))) throw GuildError.Denied();
        return roomId;
    }

    private static string GuildsObjectKey(long room, string id) => room.ToString(CultureInfo.InvariantCulture) + ":" + id;

    private static async Task<IResult> RoomObjects(GuildRequest r)
    {
        long room = await GuildsRequireRoom(r);
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(RoomObjectStore.Values.Where(x => x.RoomId == room).Select(x => x.Value).ToArray());
        var body = await r.Body();
        var value = JsonNode.Parse(body.GetRawText())!.AsObject();
        string id = value["id"]?.ToString() ?? GuildInput.Snow(r.Next());
        value["id"] = id;
        RoomObjectStore[GuildsObjectKey(room, id)] = new RoomObjectEntry(value, GuildsGuildId(r), room);
        return Results.Json(value);
    }

    private static async Task<IResult> RoomObject(GuildRequest r)
    {
        long room = await GuildsRequireRoom(r);
        string id = r.Route("id3");
        string key = GuildsObjectKey(room, id);
        if (HttpMethods.IsDelete(r.Http.Request.Method)) { RoomObjectStore.TryRemove(key, out _); return Results.NoContent(); }
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
            return Results.Json(RoomObjectStore.TryGetValue(key, out var found) ? found.Value : new JsonObject { ["id"] = id });
        var body = await r.Body();
        var value = RoomObjectStore.TryGetValue(key, out var existing) ? existing.Value : new JsonObject { ["id"] = id };
        GuildsMerge(value, body);
        RoomObjectStore[key] = new RoomObjectEntry(value, GuildsGuildId(r), room);
        return Results.Json(value);
    }

    private static async Task<IResult> RoomObjectUpdate(GuildRequest r)
    {
        long room = await GuildsRequireRoom(r);
        string id = r.Route("id3");
        string key = GuildsObjectKey(room, id);
        var value = RoomObjectStore.TryGetValue(key, out var existing) ? existing.Value : new JsonObject { ["id"] = id };
        var body = await r.Body();
        GuildsMerge(value, body);
        RoomObjectStore[key] = new RoomObjectEntry(value, GuildsGuildId(r), room);
        return Results.Json(value);
    }

    // -----------------------------------------------------------------------------
    // Remaining guild routes
    // -----------------------------------------------------------------------------

    private static async Task<IResult> VoiceHangoutRecentImages(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        return Results.Json(Array.Empty<object>());
    }

    // pages/resources/directory-entry.mdx GET /guilds/{guild.id}/directory-entries/broadcast:
    // can_broadcast needs MANAGE_GUILD and a directory entry linked to this guild; has_broadcast is
    // only included when entity_id is provided. The entry store is the dbo.config document
    // maintained by Missing/ChannelsMissing.DirectoryEntries.cs.
    private static async Task<IResult> DirectoryBroadcast(GuildRequest r)
    {
        var c = new Ctx(r.Http, r.Db.Connection, r.User);
        long guildId = GuildsGuildId(r);
        // docs: the user must be a member of the guild.
        var authority = await ChannelAccess.GuildAsync(new GuildStore(r.Db.Connection, null, r.Http.RequestAborted), r.User, guildId) ?? throw GuildError.NotMember();
        int? type = DirectoryQueryInt(c, "type", 0, 1);
        if (type is null) throw GuildError.Invalid("type");
        long? entityId = DirectoryQuerySnowflake(c, "entity_id");
        var entries = await DirectoryAllEntries(c);
        int linked = entries.Where(entry => entry.Entity == guildId).Select(entry => entry.Channel).Distinct().Count();
        var result = new JsonObject
        {
            ["can_broadcast"] = (authority.Bits & GuildPerm.Guild) != 0 && linked > 0
        };
        // docs: has_broadcast is only included when entity_id is provided.
        if (entityId is long entity)
            result["has_broadcast"] = entries.Any(entry => entry.Entity == entity && entry.Entry.Type == type.Value);
        return Results.Json(result);
    }

    private static async Task<IResult> GuildEntitlement(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        long id = r.Id("id2");
        var rows = await r.Db.Rows("""
            SELECT id,sku_id,application_id,user_id,guild_id,type,deleted,consumed,gift_code_flags,starts_at,ends_at,created_at
            FROM dbo.entitlements WHERE id=@id AND (guild_id=@g OR guild_id IS NULL)
            """, ("id", id), ("g", GuildsGuildId(r)));
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            await r.Db.Write("UPDATE dbo.entitlements SET deleted=1 WHERE id=@id", ("id", id));
            return Results.NoContent();
        }
        var row = rows.SingleOrDefault() ?? new GuildRow
        {
            ["id"] = GuildInput.Snow(id), ["sku_id"] = null, ["application_id"] = null, ["user_id"] = null,
            ["guild_id"] = GuildInput.Snow(GuildsGuildId(r)), ["type"] = 0, ["deleted"] = true, ["consumed"] = false,
            ["gift_code_flags"] = 0, ["starts_at"] = null, ["ends_at"] = null, ["created_at"] = null
        };
        if (row.TryGetValue("id", out var rowId) && rowId is not string) row["id"] = GuildInput.Snow(id);
        return Results.Json(row);
    }

    private static async Task<IResult> GameServerWake(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r));
        return Results.Json(new { server_id = r.Route("id2"), status = "running", woke_at = DateTimeOffset.UtcNow.ToString("o") });
    }

    private static async Task<IResult> IntegrationSync(GuildRequest r)
    {
        await r.Authority(GuildsGuildId(r), GuildPerm.Guild);
        long id = r.Id("id2");
        // The native tree has no integration entity to resync; the client only needs the ack shape.
        return Results.Json(new { integration_id = GuildInput.Snow(id), synced = false, synced_at = (string?)null });
    }

    private static async Task<IResult> MobileGameCommunities(GuildRequest r)
    {
        var rows = await r.Db.Rows("""
            SELECT TOP (20) id,name,icon,description,member_count,presence_count
            FROM dbo.guilds WHERE discovery_excluded=0 AND nsfw=0 ORDER BY discovery_weight DESC, id
            """);
        foreach (var row in rows) row["id"] = GuildInput.Snow(row.Id());
        return Results.Json(rows);
    }

    private static async Task<IResult> EmojiPacks(GuildRequest r) => Results.Json(Array.Empty<object>());

    private static async Task<IResult> GuildEvents(GuildRequest r)
    {
        var rows = await r.Db.Rows("""
            SELECT e.id,e.guild_id,e.channel_id,e.creator_id,e.name,e.description,e.scheduled_start_time,
                   e.scheduled_end_time,e.privacy_level,e.status,e.entity_type,e.entity_id,e.entity_metadata,
                   e.image,e.recurrence_rule,e.exceptions,e.auto_start
            FROM dbo.guild_scheduled_events e
            JOIN dbo.members m ON m.guild_id=e.guild_id AND m.id=@u
            ORDER BY e.scheduled_start_time, e.id
            """, ("u", r.User));
        foreach (var row in rows) { row["id"] = GuildInput.Snow(row.Id()); row["guild_id"] = GuildInput.Snow(row.Id("guild_id")); }
        return Results.Json(rows);
    }

    private static async Task<IResult> HolidayRedeem(GuildRequest r)
    {
        var body = await GuildsOptionalBody(r);
        string? code = body is JsonElement element && element.TryGetProperty("gift_code", out var gift) ? gift.ToString() : null;
        return Results.Json(new { ok = true, prize = (object?)null, gift_code = code });
    }

    private static async Task<IResult> IndexServer(GuildRequest r)
    {
        long id = GuildsSnowId(r.Http, "id");
        var rows = await r.Db.Rows("SELECT id,name,icon,banner,splash,description,features,member_count,presence_count,verification_level FROM dbo.guilds WHERE id=@g", ("g", id));
        var row = rows.SingleOrDefault() ?? new GuildRow
        {
            ["id"] = GuildInput.Snow(id), ["name"] = "", ["icon"] = null, ["banner"] = null, ["splash"] = null,
            ["description"] = null, ["features"] = Array.Empty<string>(), ["member_count"] = 0, ["presence_count"] = 0,
            ["verification_level"] = 0
        };
        row["id"] = GuildInput.Snow(id);
        return Results.Json(row);
    }

    // pages/resources/invite.mdx GET /invites/{code}/friend-members: { friend_member_ids }.
    // Friend invites and group DM invites answer an empty list; a guild invite lists the caller's
    // friends that are members of that guild.
    private static async Task<IResult> InviteFriendMembers(GuildRequest r)
    {
        string code = r.Route("id");
        var raw = (await r.Db.Rows("SELECT guild_id FROM dbo.invites i WHERE i.code=@code AND " + CommunityEndpoints.ActiveInviteSql, ("code", code)))
            .SingleOrDefault();
        if (raw == null)
        {
            if (await r.Db.Scalar("SELECT 1 FROM dbo.friend_invites WHERE code=@code", ("code", code)) != null)
                return Results.Json(new { friend_member_ids = Array.Empty<string>() });
            throw new GuildError(404, 10006, "Unknown Invite");
        }
        if (raw["guild_id"] is not string guildText)
            return Results.Json(new { friend_member_ids = Array.Empty<string>() });
        long guild = GuildInput.Id(guildText, "guild_id");
        var ids = await r.Db.Rows("""
            SELECT DISTINCT rel.to_id
            FROM dbo.relationships rel
            JOIN dbo.members m ON m.id=rel.to_id AND m.guild_id=@g
            WHERE rel.from_id=@u AND rel.type=1
            ORDER BY rel.to_id
            """, ("g", guild), ("u", r.User));
        return Results.Json(new { friend_member_ids = ids.Select(row => GuildInput.Snow(Convert.ToInt64(row["to_id"], CultureInfo.InvariantCulture))).ToArray() });
    }

    private static async Task<IResult> SoundboardSound(GuildRequest r)
    {
        long id = GuildsSnowId(r.Http, "id");
        var rows = await r.Db.Rows("SELECT id,guild_id,name,user_id,volume,emoji_id,emoji_name,available,created_at FROM dbo.soundboard_sounds WHERE id=@id", ("id", id));
        var row = rows.SingleOrDefault();
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
        {
            if (row == null) return Results.Json(new { id = GuildInput.Snow(id), guild_id = (string?)null, name = "", volume = 1.0, emoji_id = (string?)null, emoji_name = (string?)null, available = false });
            row["id"] = GuildInput.Snow(id); row["guild_id"] = GuildInput.Snow(row.Id("guild_id"));
            if (row["user_id"] != null) row["user_id"] = GuildInput.Snow(Convert.ToInt64(row["user_id"], CultureInfo.InvariantCulture));
            if (row["emoji_id"] != null) row["emoji_id"] = GuildInput.Snow(Convert.ToInt64(row["emoji_id"], CultureInfo.InvariantCulture));
            return Results.Json(row);
        }
        if (row == null) return Results.NoContent();
        long guildId = row.Id("guild_id");
        if (HttpMethods.IsDelete(r.Http.Request.Method))
        {
            var auth = await ChannelAccess.GuildAsync(r.Db, r.User, guildId) ?? throw GuildError.NotMember();
            if ((auth.Bits & GuildPerm.Emojis) == 0) throw GuildError.Denied();
            await r.Db.Write("DELETE FROM dbo.soundboard_sounds WHERE id=@id", ("id", id));
            return Results.NoContent();
        }
        if (!await GuildsMemberOf(r, guildId)) throw GuildError.NotMember();
        return Results.NoContent();
    }

    private static async Task<bool> GuildsMemberOf(GuildRequest r, long guildId) =>
        await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", guildId), ("u", r.User)) != null;

    private static async Task<IResult> SoundboardCatalog(GuildRequest r)
    {
        var rows = await r.Db.Rows("SELECT id,guild_id,name,user_id,volume,emoji_id,emoji_name,available,created_at FROM dbo.soundboard_sounds WHERE guild_id=0 ORDER BY id");
        foreach (var row in rows) row["id"] = GuildInput.Snow(row.Id());
        return Results.Json(rows);
    }

    private static async Task<IResult> StickerPackDirectory(GuildRequest r)
    {
        long id = GuildsSnowId(r.Http, "id");
        var packs = await r.Db.Rows("SELECT id,name,description,banner_asset_id,cover_sticker_id,sku_id FROM dbo.sticker_packs WHERE id=@id", ("id", id));
        var pack = packs.SingleOrDefault() ?? new GuildRow { ["id"] = GuildInput.Snow(id), ["name"] = "", ["description"] = null, ["banner_asset_id"] = null, ["cover_sticker_id"] = null, ["sku_id"] = null };
        pack["id"] = GuildInput.Snow(id);
        pack["stickers"] = await r.Db.Rows("SELECT id,name,description,tags,available,type,format_type,sort_value FROM dbo.stickers WHERE pack_id=@id ORDER BY sort_value,id", ("id", id));
        return Results.Json(pack);
    }

    private static async Task<IResult> LayoutTemplate(GuildRequest r)
    {
        string id = r.Route("id"), id2 = r.Route("id2");
        if (HttpMethods.IsGet(r.Http.Request.Method) || HttpMethods.IsHead(r.Http.Request.Method))
        {
            long? numeric = long.TryParse(id, out long parsed) ? parsed : null;
            var rows = await r.Db.Rows("SELECT id,code,name,description,usage_count,serialized_source_guild FROM dbo.templates WHERE id=@id OR code=@code", ("id", numeric ?? 0), ("code", id2));
            var row = rows.SingleOrDefault() ?? new GuildRow { ["id"] = id, ["code"] = id2, ["name"] = "", ["description"] = null, ["usage_count"] = 0, ["serialized_source_guild"] = new JsonObject() };
            if (row.TryGetValue("id", out var rowId) && rowId != null) row["id"] = GuildInput.Snow(Convert.ToInt64(rowId, CultureInfo.InvariantCulture));
            return Results.Json(row);
        }
        var meta = await GuildsMeta(r, "templates");
        var body = await GuildsOptionalBody(r);
        var bucket = GuildsObject(meta, id);
        var item = bucket[id2] as JsonObject ?? new JsonObject { ["id"] = id, ["code"] = id2 };
        if (body is JsonElement element) GuildsMerge(item, element);
        if (bucket[id2] is null) bucket[id2] = item;
        await GuildsSaveMeta(r, "templates", meta);
        return Results.Json(item);
    }
}
