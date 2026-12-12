// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild resource gaps for discord-userdoccers pages/resources/guild.mdx
// (https://docs.discord.food/resources/guild). All 126 RouteHeader endpoints of that page were
// compared against this tree's route table; only the endpoints with no registration are
// implemented here. Shapes, fields and error codes follow the documented Guild, Guild Member,
// Profile Metadata, Role Connection Rule, Game Server Region, Role Subscription Settings/Group
// Listing and Guild Product Listing objects. Handlers use GuildEndpoints' own Map wrapper
// (session auth + SERIALIZABLE write transaction + post-commit event publish).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static class GuildDocGapsEndpoints
{
    /// <summary>Host wiring: call once from Program.cs next to MapGuilds.</summary>
    public static void Map(WebApplication app) => GuildEndpoints.MapGuildDocGaps(app);
}

public static partial class GuildEndpoints
{
    // Bits the two permission-migration routes copy from the legacy flags. discord-oss
    // Permissions.ts numbers PIN_MESSAGES 51 and BYPASS_SLOWMODE 52.
    private const ulong PinMessages = 1UL << 51, BypassSlowmode = 1UL << 52;
    private static readonly ulong[] PinSources = [GuildPerm.ManageMessages];
    private static readonly ulong[] BypassSlowmodeSources = [GuildPerm.ManageMessages, GuildPerm.Channels, GuildPerm.Threads];

    internal static void MapGuildDocGaps(WebApplication app)
    {
        // https://docs.discord.food/resources/guild#get-guild-basic
        Map(app, "GET", GuildPath + "/basic", GuildBasic);
        // https://docs.discord.food/resources/guild#get-guild-ownership-transfer-code
        Map(app, "PUT", GuildPath + "/pincode", OwnershipTransferCode);
        // https://docs.discord.food/resources/guild#list-guild-members-with-unusual-dm-activity
        Map(app, "GET", GuildPath + "/members/unusual-dm-activity", UnusualDmActivity);
        // https://docs.discord.food/resources/guild#modify-guild-member-profile
        Map(app, "PATCH", GuildPath + "/profile/@me", EditOwnGuildProfile);
        // https://docs.discord.food/resources/guild#list-guild-role-connections-configurations
        Map(app, "GET", GuildPath + "/roles/connections-configurations", RoleConnectionsConfigurations);
        // https://docs.discord.food/resources/guild#list-guild-game-servers
        Map(app, "GET", GuildPath + "/game-servers", GameServers);
        // https://docs.discord.food/resources/guild#list-guild-game-server-regions
        Map(app, "GET", GuildPath + "/game-server-regions", GameServerRegions);
        // https://docs.discord.food/resources/guild#join-admin-community
        Map(app, "POST", GuildPath + "/join-admin-server", JoinAdminServer);
        // https://docs.discord.food/resources/guild#migrate-pin-permission
        Map(app, "POST", GuildPath + "/migrate-pin-permission", r => MigratePermission(r, PinSources, PinMessages));
        // https://docs.discord.food/resources/guild#migrate-bypass-slowmode-permission
        Map(app, "POST", GuildPath + "/migrate-bypass-slowmode-permission", r => MigratePermission(r, BypassSlowmodeSources, BypassSlowmode));
        // https://docs.discord.food/resources/guild#modify-guild-role-subscriptions-settings
        Map(app, "PATCH", GuildPath + "/role-subscriptions/settings", RoleSubscriptionSettings);
        // https://docs.discord.food/resources/guild#create-guild-role-subscription-group-listing
        Map(app, "POST", GuildPath + "/role-subscriptions/group-listings", CreateRoleSubscriptionGroupListing);
        // https://docs.discord.food/resources/guild#create-guild-product-listing
        Map(app, "POST", GuildPath + "/products", CreateGuildProduct);
        // https://docs.discord.food/resources/guild#list-guild-product-listings
        Map(app, "GET", GuildPath + "/products/listings", GuildProductListings);
    }

    // ---- GET /guilds/{guild.id}/basic ------------------------------------------------------------
    // Partial guild object. Same read gate as the discord-oss guild preview: the caller must be a
    // member, or the guild must carry the DISCOVERABLE feature.
    private static async Task<IResult> GuildBasic(GuildRequest r)
    {
        long gid = r.Guild;
        var guild = (await r.Db.Rows("""
            SELECT g.id,g.name,g.icon,g.banner,g.splash,g.discovery_splash,g.home_header,g.description,g.features,
                g.owner_id,g.region,g.afk_channel_id,g.afk_timeout,g.system_channel_id,g.system_channel_flags,
                g.widget_enabled,g.widget_channel_id,g.verification_level,g.default_message_notifications,g.mfa_level,
                g.explicit_content_filter,g.max_presences,g.max_members,g.max_video_channel_users,g.vanity_url_code,
                g.premium_tier,g.premium_subscription_count,g.premium_progress_bar_enabled,g.preferred_locale,
                g.rules_channel_id,g.public_updates_channel_id,g.safety_alerts_channel_id,g.nsfw,g.nsfw_level,
                g.member_count,g.presence_count,g.large
            FROM dbo.guilds g WHERE g.id=@g
            """, ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        bool member = await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) != null;
        bool discoverable = guild["features"] is JsonElement features && features.ValueKind == JsonValueKind.Array &&
            features.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "DISCOVERABLE");
        if (!member && !discoverable) throw GuildError.Guild();
        return Results.Json(guild);
    }

    // ---- PUT /guilds/{guild.id}/pincode -----------------------------------------------------------
    // "Sends a verification code to the guild owner's email address... User must be the owner.
    // Returns a 204 empty response on success." No code is required when the owner has no email or
    // has MFA. This port transfers ownership through PATCH /guilds/{id} owner_id (owner-only), so
    // there is no transfer-code store to mint into: the endpoint validates the owner and answers 204.
    private static async Task<IResult> OwnershipTransferCode(GuildRequest r)
    {
        long gid = r.Guild;
        var guild = (await r.Db.Rows("SELECT owner_id FROM dbo.guilds WHERE id=@g", ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        if (guild["owner_id"] == null || guild.Id("owner_id") != r.User) throw GuildError.Denied();
        return Results.NoContent();
    }

    // ---- GET /guilds/{guild.id}/members/unusual-dm-activity --------------------------------------
    // Guild member unusual DM activity structure: user_id, guild_id, unusual_dm_activity_until.
    // Caller must be a member of the guild.
    private static async Task<IResult> UnusualDmActivity(GuildRequest r)
    {
        long gid = r.Guild;
        await r.RequireMember(gid);
        var query = r.Http.Request.Query;
        int limit = 100;
        if (query.ContainsKey("limit"))
        {
            if (!int.TryParse(query["limit"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out limit)) throw GuildError.Invalid("limit");
            if (limit is < 1 or > 1000) throw GuildError.Invalid("limit");
        }
        long after = long.TryParse(query["after"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var afterId) && afterId > 0 ? afterId : 0;
        var rows = await r.Db.Rows("""
            SELECT TOP(@limit) id AS user_id,guild_id,unusual_dm_activity_until
            FROM dbo.members
            WHERE guild_id=@g AND id>@after AND unusual_dm_activity_until IS NOT NULL
            ORDER BY id
            """, ("g", gid), ("after", after), ("limit", limit));
        return Results.Json(rows);
    }

    // ---- PATCH /guilds/{guild.id}/profile/@me ----------------------------------------------------
    // The documented self-profile fields: pronouns/bio/banner/theme_colors persist on the member
    // row; accent_color is "not respected on guild profiles"; the deprecated popout/emoji fields
    // and profile_effect_id have no member storage in this schema and are validated then echoed as
    // null. Returns the profile metadata object and fires GUILD_MEMBER_UPDATE.
    private static async Task<IResult> EditOwnGuildProfile(GuildRequest r)
    {
        long gid = r.Guild, member = r.User;
        await r.Authority(gid);
        var body = await r.Body();
        Only(body, "pronouns", "bio", "banner", "accent_color", "theme_colors", "popout_animation_particle_type", "emoji_id", "profile_effect_id");
        var fields = new Dictionary<string, object?>();
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "pronouns":
                    fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, p.Name, 0, 40);
                    break;
                case "bio":
                    fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? "" : String(p.Value, p.Name, 0, 190);
                    break;
                case "banner":
                    fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : await SaveMemberImage(r, gid, member, "banner", p.Value);
                    break;
                case "theme_colors":
                    fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null
                        : p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() == 2
                            ? JsonSerializer.Serialize(p.Value.EnumerateArray().Select(x => Number(x, "theme_colors", 0, 0xffffff)))
                            : throw GuildError.Invalid(p.Name);
                    break;
                case "accent_color":
                    if (p.Value.ValueKind != JsonValueKind.Null) Number(p.Value, p.Name, 0, 0xffffff);
                    break;
                default: // popout_animation_particle_type, emoji_id, profile_effect_id
                    if (p.Value.ValueKind != JsonValueKind.Null) Id(p.Value, p.Name);
                    break;
            }
        }
        if (fields.Count > 0) await r.Db.Update("members", fields, "id=@m AND guild_id=@g", ("m", member), ("g", gid));
        var updated = await MemberRow(r, gid, member);
        updated["roles"] = MemberRoleIds(updated, gid);
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", updated);
        return Results.Json(new Dictionary<string, object?>
        {
            ["guild_id"] = Snow(gid),
            ["pronouns"] = updated["pronouns"] ?? "",
            ["bio"] = updated["bio"] ?? "",
            ["banner"] = updated["banner"],
            ["accent_color"] = null,
            ["theme_colors"] = updated["theme_colors"],
            ["popout_animation_particle_type"] = null,
            ["emoji"] = null,
            ["profile_effect"] = null
        });
    }

    // ---- GET /guilds/{guild.id}/roles/connections-configurations ---------------------------------
    // Role connection rule structure: role_id, rules (the role connection configuration object
    // stored on roles.tags), applications (map of the applications referenced in the rules).
    private static async Task<IResult> RoleConnectionsConfigurations(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        var roles = await r.Db.Rows("SELECT id,tags FROM dbo.roles WHERE guild_id=@g ORDER BY position,id", ("g", gid));
        var configured = new List<(long RoleId, JsonArray Rules, HashSet<long> Applications)>();
        var allApplications = new HashSet<long>();
        foreach (var role in roles)
        {
            if (role["tags"] is not JsonElement tags || tags.ValueKind != JsonValueKind.Object ||
                !tags.TryGetProperty("connection_configuration", out var configuration) ||
                configuration.ValueKind != JsonValueKind.Array || configuration.GetArrayLength() == 0) continue;
            var rules = JsonNode.Parse(configuration.GetRawText())!.AsArray();
            var applications = new HashSet<long>();
            DocGapsApplicationIds(rules, applications);
            allApplications.UnionWith(applications);
            configured.Add((role.Id(), rules, applications));
        }
        var applicationRows = new Dictionary<long, GuildRow>();
        if (allApplications.Count > 0)
            foreach (var row in await r.Db.Rows("""
                SELECT id,name,icon,description,summary,verify_key,terms_of_service_url,privacy_policy_url
                FROM dbo.applications WHERE id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids))
                """, ("ids", JsonSerializer.Serialize(allApplications))))
                applicationRows[row.Id()] = row;
        return Results.Json(configured.Select(entry => new
        {
            role_id = Snow(entry.RoleId),
            rules = entry.Rules,
            applications = entry.Applications.Where(applicationRows.ContainsKey).ToDictionary(id => Snow(id), id =>
            {
                var row = applicationRows[id];
                return (object)new Dictionary<string, object?>
                {
                    ["id"] = row["id"], ["name"] = row["name"], ["icon"] = row["icon"], ["description"] = row["description"],
                    ["summary"] = row["summary"], ["verify_key"] = row["verify_key"],
                    ["terms_of_service_url"] = row["terms_of_service_url"], ["privacy_policy_url"] = row["privacy_policy_url"]
                };
            })
        }));
    }

    private static void DocGapsApplicationIds(JsonNode? node, HashSet<long> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (key == "application_id" && value is JsonValue raw &&
                        long.TryParse(raw.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) ids.Add(id);
                    else DocGapsApplicationIds(value, ids);
                }
                break;
            case JsonArray array:
                foreach (var item in array) DocGapsApplicationIds(item, ids);
                break;
        }
    }

    // ---- GET /guilds/{guild.id}/game-servers ------------------------------------------------------
    private static async Task<IResult> GameServers(GuildRequest r)
    {
        await r.Authority(r.Guild);
        // Game servers are provisioned through a third-party hosting provider; this instance has
        // no provider integration, so a guild has no attached game servers.
        return Results.Json(Array.Empty<object>());
    }

    // ---- GET /guilds/{guild.id}/game-server-regions ----------------------------------------------
    // Game server region structure: id, name, country_code, ping_url. The voice region config
    // (regions_available_<index>_<field>) is the instance's only region catalogue.
    private static async Task<IResult> GameServerRegions(GuildRequest r)
    {
        long gid = r.Guild;
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", gid)) == null) throw GuildError.Guild();
        var entries = new SortedDictionary<int, Dictionary<string, string>>();
        foreach (var row in await r.Db.Rows("SELECT [key],[value] FROM dbo.config WHERE [key] LIKE 'regions[_]available[_]%'"))
        {
            if (row["key"] is not string key || row["value"] is not string raw) continue;
            string value;
            try { value = JsonSerializer.Deserialize<JsonElement>(raw).ToString(); } catch (JsonException) { value = raw; }
            var parts = key.Split('_');
            if (parts.Length != 4 || parts[1] != "available" || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int index)) continue;
            if (!entries.TryGetValue(index, out var region)) entries[index] = region = new Dictionary<string, string>(StringComparer.Ordinal);
            region[parts[3]] = value;
        }
        return Results.Json(entries.Values.Where(region => region.ContainsKey("id")).Select(region => new
        {
            id = region["id"],
            name = region.GetValueOrDefault("name", region["id"]),
            country_code = region.GetValueOrDefault("country_code", ""),
            ping_url = region.TryGetValue("endpoint", out var endpoint) && endpoint.Length > 0 ? "wss://" + endpoint : ""
        }));
    }

    // ---- POST /guilds/{guild.id}/join-admin-server ------------------------------------------------
    // "Joins the Discord Admin Community through the guild. Requires MANAGE_GUILD. Returns the
    // joined guild object. Fires Guild Create, Guild Member Add..." The admin community is a
    // separate guild this instance points at with the config key admin_server_guild_id.
    private static async Task<IResult> JoinAdminServer(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        await r.RequireMfa(gid, GuildPerm.Guild);
        long admin = await DocGapsAdminGuild(r) ?? throw GuildError.Guild();
        bool already, banned, full;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            already = await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == admin && m.Id == r.User, r.Http.RequestAborted);
            banned = await ctx.Bans.AsNoTracking().AnyAsync(x => x.GuildId == admin && x.UserId == r.User, r.Http.RequestAborted);
            full = await ctx.Guilds.AsNoTracking().AnyAsync(g => g.Id == admin && g.MemberCount >= g.MaxMembers, r.Http.RequestAborted);
        }
        if (already) return Results.Json(await LoadGuild(r, admin, true));
        if (banned) throw new GuildError(403, 40007, "The user is banned from this guild");
        if (full) throw new GuildError(403, 30019, "Maximum number of guild members reached");
        await CheckGuildLimit(r);
        await AddMember(r, admin, null, 1);
        return Results.Json(await JoinedGuild(r, admin));
    }

    private static async Task<long?> DocGapsAdminGuild(GuildRequest r)
    {
        if (await r.Db.Scalar("SELECT [value] FROM dbo.config WHERE [key]=N'admin_server_guild_id'") is not string raw) return null;
        string text = raw.Trim();
        if (text.StartsWith('"'))
        {
            try { text = JsonSerializer.Deserialize<string>(text) ?? ""; } catch (JsonException) { }
        }
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    // ---- POST /guilds/{guild.id}/migrate-{pin,bypass-slowmode}-permission -------------------------
    // Requires ADMINISTRATOR. Copies the legacy permission bits to the new flag on every role and
    // channel overwrite (allow and deny alike), then fires GUILD_UPDATE, one GUILD_ROLE_UPDATE per
    // changed role and one CHANNEL_UPDATE per changed channel.
    private static async Task<IResult> MigratePermission(GuildRequest r, ulong[] sources, ulong target)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Admin);
        await r.RequireMfa(gid, GuildPerm.Admin);
        ulong sourceMask = sources.Aggregate(0UL, (mask, bit) => mask | bit);
        var audience = await r.Audience(gid);
        var changedRoles = new List<GuildRow>();
        foreach (var role in await RoleRows(r, gid))
        {
            ulong bits = RoleBits(role);
            if ((bits & sourceMask) == 0) continue;
            ulong updated = bits | target;
            await r.Db.Update("roles", new Dictionary<string, object?> { ["permissions"] = updated.ToString(CultureInfo.InvariantCulture) },
                "id=@r AND guild_id=@g", ("r", role.Id()), ("g", gid));
            role["permissions"] = updated.ToString(CultureInfo.InvariantCulture);
            changedRoles.Add(role);
        }
        var changedChannels = new List<long>();
        foreach (var channel in await r.Db.Rows("SELECT id,permission_overwrites FROM dbo.channels WHERE guild_id=@g", ("g", gid)))
        {
            if (channel["permission_overwrites"] is not JsonElement overwrites || overwrites.ValueKind != JsonValueKind.Array) continue;
            var array = JsonNode.Parse(overwrites.GetRawText())!.AsArray();
            bool changed = false;
            foreach (var entry in array.OfType<JsonObject>())
                foreach (string key in new[] { "allow", "deny" })
                {
                    ulong bits = ulong.TryParse(entry[key]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                    if ((bits & sourceMask) == 0) continue;
                    entry[key] = (bits | target).ToString(CultureInfo.InvariantCulture);
                    changed = true;
                }
            if (!changed) continue;
            await r.Db.Update("channels", new Dictionary<string, object?> { ["permission_overwrites"] = array.ToJsonString() }, "id=@c", ("c", channel.Id()));
            changedChannels.Add(channel.Id());
        }
        var guild = await LoadGuild(r, gid, true);
        ApplyBoostPerks(guild);
        r.Emit(audience, "GUILD_UPDATE", guild);
        foreach (var role in changedRoles) r.Emit(audience, "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
        foreach (long channelId in changedChannels) r.Emit(audience, "CHANNEL_UPDATE", await ChannelRow(r, channelId));
        return Results.NoContent();
    }

    // ---- PATCH /guilds/{guild.id}/role-subscriptions/settings ------------------------------------
    // Requires MANAGE_GUILD. The role-subscription settings live in the same per-guild JSON bucket
    // the canary role-subscription routes use (dbo.config[missing_guilds:<guildId>:role-subscriptions]).
    private static async Task<IResult> RoleSubscriptionSettings(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        await r.RequireMfa(gid, GuildPerm.Guild);
        var body = await r.Body();
        Only(body, "full_server_gate", "description", "server_shop_tab_order", "store_page_enabled", "store_page_primary_color",
            "store_page_trailer_url", "store_page_show_subscriber_count", "store_page_guild_products_default_sort");
        var meta = await DocGapsMeta(r, "role-subscriptions");
        var settings = meta["settings"] as JsonObject ?? new JsonObject();
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "full_server_gate": case "store_page_enabled": case "store_page_show_subscriber_count":
                    settings[p.Name] = Bool(p.Value, p.Name);
                    break;
                case "description":
                    settings[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, p.Name, 0, 1500);
                    break;
                case "store_page_primary_color":
                    settings[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : Number(p.Value, p.Name, 0, 0xffffff);
                    break;
                case "store_page_trailer_url":
                    settings[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, p.Name, 0, 8192);
                    break;
                default: // server_shop_tab_order, store_page_guild_products_default_sort
                    settings[p.Name] = Number(p.Value, p.Name, 0, int.MaxValue);
                    break;
            }
        }
        meta["settings"] = settings;
        await DocGapsSaveMeta(r, "role-subscriptions", meta);
        return Results.Json(new Dictionary<string, object?>
        {
            ["guild_id"] = Snow(gid),
            ["full_server_gate"] = DocGapsFlag(settings, "full_server_gate"),
            ["description"] = DocGapsText(settings, "description"),
            ["server_shop_tab_order"] = DocGapsInt(settings, "server_shop_tab_order", 1),
            ["store_page_primary_color"] = settings["store_page_primary_color"] is JsonValue color && color.TryGetValue<int>(out var accent) ? accent : null,
            ["store_page_trailer_url"] = DocGapsText(settings, "store_page_trailer_url"),
            ["store_page_show_subscriber_count"] = DocGapsFlag(settings, "store_page_show_subscriber_count"),
            ["store_page_guild_products_default_sort"] = DocGapsInt(settings, "store_page_guild_products_default_sort", 1),
            ["cover_image_asset"] = null,
            ["store_page_slug"] = ""
        });
    }

    private static bool DocGapsFlag(JsonObject value, string key) =>
        value[key] is JsonValue node && node.TryGetValue<bool>(out var flag) && flag;
    private static int DocGapsInt(JsonObject value, string key, int fallback) =>
        value[key] is JsonValue node && node.TryGetValue<int>(out var number) ? number : fallback;
    private static string? DocGapsText(JsonObject value, string key) =>
        value[key] is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;

    // ---- POST /guilds/{guild.id}/role-subscriptions/group-listings -------------------------------
    // Requires ADMINISTRATOR; accepts an empty object. Role subscription group listing object.
    private static async Task<IResult> CreateRoleSubscriptionGroupListing(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Admin);
        await r.RequireMfa(gid, GuildPerm.Admin);
        var body = await DocGapsOptionalBody(r);
        string? description = null;
        if (body is JsonElement element)
        {
            Only(element, "description");
            if (element.TryGetProperty("description", out var value)) description = String(value, "description", 0, 1500);
        }
        long id = r.Next();
        var listing = new Dictionary<string, object?>
        {
            ["id"] = Snow(id), ["guild_id"] = Snow(gid), ["application_id"] = null, ["name"] = "", ["description"] = description ?? "",
            ["subscription_listings_ids"] = Array.Empty<string>(), ["subscription_listings"] = Array.Empty<object>(), ["benefit_channels"] = Array.Empty<object>()
        };
        await DocGapsSaveObject(r, "role-subscriptions", "group_listings", id, listing);
        return Results.Json(listing);
    }

    // ---- POST /guilds/{guild.id}/products --------------------------------------------------------
    // Requires ADMINISTRATOR. Guild product listing object; persisted in the same per-guild bucket
    // as the already-registered /guilds/{id}/products/listings/{id} canary handler. No payment
    // provider is configured, so price stays null and the listing is unpublished.
    private static async Task<IResult> CreateGuildProduct(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Admin);
        await r.RequireMfa(gid, GuildPerm.Admin);
        var body = await r.Body();
        Only(body, "name", "description", "price_tier", "create_new_role", "image", "image_name", "attachments");
        if (!body.TryGetProperty("name", out var nameValue)) throw GuildError.Invalid("name");
        string name = String(nameValue, "name", 1, 100);
        string description = body.TryGetProperty("description", out var descriptionValue) ? String(descriptionValue, "description", 0, 1500) : "";
        int? priceTier = body.TryGetProperty("price_tier", out var tierValue) && tierValue.ValueKind != JsonValueKind.Null ? Number(tierValue, "price_tier", 0, int.MaxValue) : null;
        bool createRole = body.TryGetProperty("create_new_role", out var createValue) && Bool(createValue, "create_new_role");
        // "image: image data" is required; only its presence/type is validated (store assets are not
        // served by any route in this tree).
        if (!body.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.String) throw GuildError.Invalid("image");
        string imageName = body.TryGetProperty("image_name", out var imageNameValue) ? String(imageNameValue, "image_name", 0, 100) : "";
        var attachments = body.TryGetProperty("attachments", out var attachmentValue) && attachmentValue.ValueKind == JsonValueKind.Array
            ? JsonNode.Parse(attachmentValue.GetRawText())!.AsArray() : new JsonArray();
        long id = r.Next();
        long? roleId = null;
        if (createRole)
        {
            roleId = r.Next();
            await DocGapsCreateProductRole(r, gid, roleId.Value, name);
            r.Emit(await r.Audience(gid), "GUILD_ROLE_CREATE", new { guild_id = Snow(gid), role = await RoleRow(r, gid, roleId.Value) });
        }
        var listing = new Dictionary<string, object?>
        {
            ["id"] = Snow(id), ["application_id"] = null, ["guild_id"] = Snow(gid), ["name"] = name, ["description"] = description,
            ["image_asset"] = new Dictionary<string, object?>
            {
                ["id"] = imageName.Length > 0 ? imageName : null, ["size"] = null, ["mime_type"] = null,
                ["width"] = null, ["height"] = null, ["application_id"] = null
            },
            ["role_id"] = roleId is long role ? Snow(role) : null,
            ["published"] = false, ["has_entitlement"] = false, ["attachments_count"] = attachments.Count,
            ["published_at"] = null, ["price_tier"] = priceTier ?? 1, ["attachments"] = attachments, ["price"] = null
        };
        await DocGapsSaveObject(r, "products", "listings", id, listing);
        return Results.Json(listing);
    }

    private static async Task DocGapsCreateProductRole(GuildRequest r, long gid, long roleId, string name)
    {
        string? everyone = await r.Db.Scalar("SELECT permissions FROM dbo.roles WHERE guild_id=@g AND id=@g", ("g", gid)) as string;
        await r.Db.Write("""
            UPDATE dbo.roles SET position=position+1 WHERE guild_id=@g AND id<>@g;
            INSERT dbo.roles(id,guild_id,name,color,colors,position,hoist,managed,mentionable,permissions,flags)
            VALUES(@r,@g,@name,0,N'{"primary_color":0}',1,0,1,0,@permissions,0)
            """, ("g", gid), ("r", roleId), ("name", name.Length > 100 ? name[..100] : name), ("permissions", everyone ?? "0"));
    }

    // ---- GET /guilds/{guild.id}/products/listings ------------------------------------------------
    private static async Task<IResult> GuildProductListings(GuildRequest r)
    {
        long gid = r.Guild;
        await r.RequireMember(gid);
        var meta = await DocGapsMeta(r, "products");
        var listings = meta["listings"] is JsonObject bucket ? bucket.Select(entry => entry.Value).ToArray() : [];
        return Results.Json(new { listings });
    }

    // ---- per-guild JSON metadata -----------------------------------------------------------------
    // Identical key format to Missing/GuildsMissing.cs (missing_guilds:<guildId>:<bucket>) so the
    // canary handlers and these routes read and write the same objects without a schema change.
    private static string DocGapsMetaKey(long guildId, string bucket) => "missing_guilds:" + Snow(guildId) + ":" + bucket;

    private static async Task<JsonObject> DocGapsMeta(GuildRequest r, string bucket)
    {
        string? raw = await r.Db.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", DocGapsMetaKey(r.Guild, bucket))) as string;
        return raw == null ? new JsonObject() : JsonNode.Parse(raw)!.AsObject();
    }

    private static Task DocGapsSaveMeta(GuildRequest r, string bucket, JsonObject value) =>
        r.Db.Write("UPDATE dbo.config SET [value]=@v WHERE [key]=@k; IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);",
            ("k", DocGapsMetaKey(r.Guild, bucket)), ("v", value.ToJsonString()));

    private static JsonObject DocGapsCollection(JsonObject meta, string collection)
    {
        if (meta[collection] is JsonObject existing) return existing;
        var created = new JsonObject();
        meta[collection] = created;
        return created;
    }

    private static async Task DocGapsSaveObject(GuildRequest r, string bucket, string collection, long id, Dictionary<string, object?> value)
    {
        var meta = await DocGapsMeta(r, bucket);
        DocGapsCollection(meta, collection)[Snow(id)] = JsonSerializer.SerializeToNode(value);
        await DocGapsSaveMeta(r, bucket, meta);
    }

    private static async Task<JsonElement?> DocGapsOptionalBody(GuildRequest r)
    {
        if (r.Http.Request.ContentLength is null or 0) return null;
        return await r.Body();
    }
}
