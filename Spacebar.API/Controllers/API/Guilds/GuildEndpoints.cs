// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const string GuildPath = "/api/guilds/{guildId:long}";
    private const string ChannelPath = "/api/channels/{channelId:long}";
    private const string RolePath = GuildPath + "/roles/{roleId:long}";
    private const string MemberPath = GuildPath + "/members/{memberId}";

    public static void MapGuilds(this WebApplication app)
    {
        Map(app, "POST", "/api/guilds", CreateGuild);
        Map(app, "GET", GuildPath, GetGuild);
        Map(app, "PATCH", GuildPath, EditGuild);
        Map(app, "POST", GuildPath + "/delete", DeleteGuild);
        Map(app, "DELETE", GuildPath, DeleteGuild);
        Map(app, "GET", "/api/users/@me/guilds", MyGuilds);
        Map(app, "DELETE", "/api/users/@me/guilds/{guildId:long}", r => RemoveMember(r, r.User));
        Map(app, "GET", "/api/users/@me/guilds/{guildId:long}/settings", MemberSettings);
        Map(app, "PATCH", "/api/users/@me/guilds/{guildId:long}/settings", MemberSettings);
        // users/@me/guilds/#guild_id/settings.ts: isPrivate(guild_id) for "@me" and "null".
        foreach (string privateId in new[] { "@me", "null" })
        {
            Map(app, "GET", $"/api/users/@me/guilds/{privateId}/settings", PrivateChannelSettings);
            Map(app, "PATCH", $"/api/users/@me/guilds/{privateId}/settings", PrivateChannelSettings);
        }
        MapChannels(app);
        MapRoles(app);
        MapRooms(app);
        MapMembers(app);
        MapTemplates(app);
        MapGuildExtras(app);
        MapTheme(app);
        MapInsights(app);
        MapSpecRoutes(app);
        MapGuildDocGaps(app);
    }

    private static void Map(WebApplication app, string method, string path, Func<GuildRequest, Task<IResult>> handle, bool anonymous = false, bool transactionalGet = false)
    {
        app.MapMethods(path, [method], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, SpacebarEvents events, CancellationToken ct) =>
        {
            long? user = anonymous ? 0L : await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
            if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
            try
            {
                await using var db = await database.OpenAsync(ct);
                await using var tx = method == "GET" && !transactionalGet ? null : (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var request = new GuildRequest(context, new GuildStore(db, tx, ct), user.Value, snowflakes);
                context.Items[GuildEfWrites.ConnectionItem] = db;
                context.Items[GuildEfWrites.TransactionItem] = tx;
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
        });
    }

    internal const string GuildFields = """
        g.id,g.name,g.owner_id,g.icon,g.banner,g.splash,g.discovery_splash,g.description,g.features,g.region,
        g.afk_channel_id,g.afk_timeout,g.verification_level,g.default_message_notifications,g.explicit_content_filter,
        g.system_channel_id,g.system_channel_flags,g.safety_alerts_channel_id,g.rules_channel_id,g.public_updates_channel_id,g.preferred_locale,
        g.max_members,g.max_presences,g.max_video_channel_users,g.member_count,g.large,g.mfa_level,g.premium_tier,
        g.premium_subscription_count,g.premium_progress_bar_enabled,g.nsfw_level,g.widget_channel_id,g.widget_enabled,g.welcome_screen,g.home_header,g.vanity_url_code
        """;

    // discord-oss Guild.applyBoostPerks (@AfterLoad): a loaded guild carries the boost feature set and a
    // premium_features summary. The tier/count defaults are persisted by Guild.createGuild, not invented here.
    private static readonly string[] GuildPowerupFeatures = ["ENHANCED_ROLE_COLORS", "GUILD_TAGS", "GUILD_TAGS_BADGE_PACK_PETS", "GUILD_TAGS_BADGE_PACK_FLEX", "GUILD_TAGS_BADGE_PACK_PLANT", "GUILD_TAGS_BADGE_PACK_CREEPY_CRAWLIES", "GUILD_THEME"];
    private static readonly string[] GuildBoostFeatures = ["ANIMATED_BANNER", "ANIMATED_ICON", "BANNER", "INVITE_SPLASH", "ROLE_ICONS", "VANITY_URL"];

    private static void ApplyBoostPerks(GuildRow guild)
    {
        // premium_tier/premium_subscription_count are persisted at create (Guild.createGuild seeds tier 3 /
        // GuildBoostCount), so they are read back from the row instead of being overwritten here.
        var features = guild.TryGetValue("features", out var raw) && raw is JsonElement element && element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
        foreach (var feature in GuildBoostFeatures) if (!features.Contains(feature)) features.Add(feature);
        guild["features"] = JsonSerializer.SerializeToElement(features);
        guild["premium_features"] = new { features = GuildPowerupFeatures, additional_emoji_slots = 200, additional_sticker_slots = 55, additional_sound_slots = 40 };
    }

    private static async Task<GuildRow> LoadGuild(GuildRequest r, long guildId, bool related = false)
    {
        // EF twin of GuildFields plus m.joined_at, bound so a membership write in this transaction is visible.
        GuildRow guild;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            var row = await ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId)
                .Join(ctx.Members.AsNoTracking().Where(m => m.Id == r.User), g => g.Id, m => m.GuildId, (g, m) => new { g, m })
                .Select(x => new
                {
                    x.g.Id, x.g.Name, x.g.OwnerId, x.g.Icon, x.g.Banner, x.g.Splash, x.g.DiscoverySplash,
                    x.g.Description, x.g.Features, x.g.Region, x.g.AfkChannelId, x.g.AfkTimeout,
                    x.g.VerificationLevel, x.g.DefaultMessageNotifications, x.g.ExplicitContentFilter,
                    x.g.SystemChannelId, x.g.SystemChannelFlags, x.g.SafetyAlertsChannelId, x.g.RulesChannelId, x.g.PublicUpdatesChannelId,
                    x.g.PreferredLocale, x.g.MaxMembers, x.g.MaxPresences, x.g.MaxVideoChannelUsers,
                    x.g.MemberCount, x.g.Large, x.g.MfaLevel, x.g.PremiumTier, x.g.PremiumSubscriptionCount,
                    x.g.PremiumProgressBarEnabled, x.g.NsfwLevel, x.g.WidgetChannelId, x.g.WidgetEnabled,
                    x.g.WelcomeScreen, x.g.HomeHeader, x.m.JoinedAt
                })
                .FirstOrDefaultAsync(r.Http.RequestAborted) ?? throw GuildError.Guild();
            guild = EfGuildReads.Row(
                ("id", (object?)row.Id), ("name", (object?)row.Name), ("owner_id", (object?)row.OwnerId),
                ("icon", (object?)row.Icon), ("banner", (object?)row.Banner), ("splash", (object?)row.Splash),
                ("discovery_splash", (object?)row.DiscoverySplash), ("description", (object?)row.Description),
                ("features", (object?)row.Features), ("region", (object?)row.Region),
                ("afk_channel_id", (object?)row.AfkChannelId), ("afk_timeout", (object?)row.AfkTimeout),
                ("verification_level", (object?)row.VerificationLevel),
                ("default_message_notifications", (object?)row.DefaultMessageNotifications),
                ("explicit_content_filter", (object?)row.ExplicitContentFilter),
                ("system_channel_id", (object?)row.SystemChannelId),
                ("system_channel_flags", (object?)row.SystemChannelFlags),
                ("safety_alerts_channel_id", (object?)row.SafetyAlertsChannelId),
                ("rules_channel_id", (object?)row.RulesChannelId),
                ("public_updates_channel_id", (object?)row.PublicUpdatesChannelId),
                ("preferred_locale", (object?)row.PreferredLocale), ("max_members", (object?)row.MaxMembers),
                ("max_presences", (object?)row.MaxPresences),
                ("max_video_channel_users", (object?)row.MaxVideoChannelUsers),
                ("member_count", (object?)row.MemberCount), ("large", (object?)row.Large),
                ("mfa_level", (object?)row.MfaLevel), ("premium_tier", (object?)row.PremiumTier),
                ("premium_subscription_count", (object?)row.PremiumSubscriptionCount),
                ("premium_progress_bar_enabled", (object?)row.PremiumProgressBarEnabled),
                ("nsfw_level", (object?)row.NsfwLevel), ("widget_channel_id", (object?)row.WidgetChannelId),
                ("widget_enabled", (object?)row.WidgetEnabled), ("welcome_screen", (object?)row.WelcomeScreen),
                ("home_header", (object?)row.HomeHeader), ("joined_at", (object?)row.JoinedAt));
        }
        // discord-oss GET guild / READY carry the caller's computed guild permissions; clients
        // (Gravecord) gate the composer on it, so an absent field reads as no SEND_MESSAGES.
        guild["permissions"] = ((await ChannelAccess.GuildAsync(r.Db, r.User, guildId))?.Bits ?? 0).ToString();
        if (related)
        {
            guild["roles"] = await RoleRows(r, guildId);
            await using (var emojiCtx = GuildEfWrites.Bound(r))
            {
                var found = await emojiCtx.Emojis.AsNoTracking().Where(e => e.GuildId == guildId)
                    .Select(e => new { e.Id, e.Name, e.Animated, e.Available, e.Managed, e.RequireColons, e.Roles })
                    .ToListAsync(r.Http.RequestAborted);
                guild["emojis"] = found.Select(e => (object)EfGuildReads.Row(
                    ("id", (object?)e.Id), ("name", (object?)e.Name), ("animated", (object?)e.Animated),
                    ("available", (object?)e.Available), ("managed", (object?)e.Managed),
                    ("require_colons", (object?)e.RequireColons), ("roles", (object?)e.Roles))).ToList();
            }
            // tags stays a string: the raw query aliased it sticker_tags (not a JSON field) and then renamed the cell.
            List<GuildRow> stickers;
            await using (var ctx = GuildEfWrites.Bound(r))
            {
                var found = await ctx.Stickers.AsNoTracking().Where(s => s.GuildId == guildId)
                    .Select(s => new { s.Id, s.Name, s.Description, s.Available, s.Tags, s.PackId, s.GuildId, s.Type, s.FormatType })
                    .ToListAsync(r.Http.RequestAborted);
                stickers = found.Select(s => EfGuildReads.Row(
                    ("id", (object?)s.Id), ("name", (object?)s.Name), ("description", (object?)s.Description),
                    ("available", (object?)s.Available), ("sticker_tags", (object?)s.Tags), ("pack_id", (object?)s.PackId),
                    ("guild_id", (object?)s.GuildId), ("type", (object?)s.Type), ("format_type", (object?)s.FormatType))).ToList();
            }
            foreach (var sticker in stickers) { sticker["tags"] = sticker["sticker_tags"]; sticker.Remove("sticker_tags"); }
            guild["stickers"] = stickers;
        }
        ApplyBoostPerks(guild);
        return guild;
    }

    private static async Task<IResult> GetGuild(GuildRequest r)
    {
        // discord-oss #guild_id/index.ts: findOneOrFail (404 when absent), then a member check (403).
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", r.Guild)) == null) throw GuildError.Guild();
        if (await ChannelAccess.GuildAsync(r.Db, r.User, r.Guild) == null) throw GuildError.NotMember();
        // Raw projection (GuildFields) so safety_alerts_channel_id and the shared cell conversions stay in step.
        var guild = await LoadGuild(r, r.Guild, true);
        return Results.Json(guild);
    }

    private static async Task<IResult> MyGuilds(GuildRequest r)
    {
        var query = r.Http.Request.Query;
        long after = query.ContainsKey("after") ? Id(query["after"].ToString(), "after") : 0;
        long before = query.ContainsKey("before") ? Id(query["before"].ToString(), "before") : long.MaxValue;
        int limit = query.ContainsKey("limit") ? QueryLimit(r, 200) : int.MaxValue;
        var ctx = EfGuildReads.Context(r);
        var rows = await ctx.Members
            .Where(m => m.Id == r.User)
            .Join(ctx.Guilds, m => m.GuildId, g => g.Id, (m, g) => new { m, g })
            .Where(x => x.g.Id > after && x.g.Id < before)
            .OrderBy(x => x.g.Id)
            .Take(limit)
            .Select(x => new
            {
                x.g.Id, x.g.Name, x.g.OwnerId, x.g.Icon, x.g.Banner, x.g.Splash, x.g.DiscoverySplash,
                x.g.Description, x.g.Features, x.g.Region, x.g.AfkChannelId, x.g.AfkTimeout,
                x.g.VerificationLevel, x.g.DefaultMessageNotifications, x.g.ExplicitContentFilter,
                x.g.SystemChannelId, x.g.SystemChannelFlags, x.g.SafetyAlertsChannelId, x.g.RulesChannelId, x.g.PublicUpdatesChannelId,
                x.g.PreferredLocale, x.g.MaxMembers, x.g.MaxPresences, x.g.MaxVideoChannelUsers,
                x.g.MemberCount, x.g.Large, x.g.MfaLevel, x.g.PremiumTier, x.g.PremiumSubscriptionCount,
                x.g.PremiumProgressBarEnabled, x.g.NsfwLevel, x.g.WidgetChannelId, x.g.WidgetEnabled,
                x.g.WelcomeScreen, x.m.JoinedAt
            })
            .ToListAsync(r.Http.RequestAborted);
        var guilds = rows.Select(x => EfGuildReads.Row(
            ("id", (object?)x.Id), ("name", (object?)x.Name), ("owner_id", (object?)x.OwnerId),
            ("icon", (object?)x.Icon), ("banner", (object?)x.Banner), ("splash", (object?)x.Splash),
            ("discovery_splash", (object?)x.DiscoverySplash), ("description", (object?)x.Description),
            ("features", (object?)x.Features), ("region", (object?)x.Region),
            ("afk_channel_id", (object?)x.AfkChannelId), ("afk_timeout", (object?)x.AfkTimeout),
            ("verification_level", (object?)x.VerificationLevel),
            ("default_message_notifications", (object?)x.DefaultMessageNotifications),
            ("explicit_content_filter", (object?)x.ExplicitContentFilter),
            ("system_channel_id", (object?)x.SystemChannelId), ("system_channel_flags", (object?)x.SystemChannelFlags), ("safety_alerts_channel_id", (object?)x.SafetyAlertsChannelId),
            ("rules_channel_id", (object?)x.RulesChannelId),
            ("public_updates_channel_id", (object?)x.PublicUpdatesChannelId),
            ("preferred_locale", (object?)x.PreferredLocale), ("max_members", (object?)x.MaxMembers),
            ("max_presences", (object?)x.MaxPresences), ("max_video_channel_users", (object?)x.MaxVideoChannelUsers),
            ("member_count", (object?)x.MemberCount), ("large", (object?)x.Large), ("mfa_level", (object?)x.MfaLevel),
            ("premium_tier", (object?)x.PremiumTier),
            ("premium_subscription_count", (object?)x.PremiumSubscriptionCount),
            ("premium_progress_bar_enabled", (object?)x.PremiumProgressBarEnabled),
            ("nsfw_level", (object?)x.NsfwLevel), ("widget_channel_id", (object?)x.WidgetChannelId),
            ("widget_enabled", (object?)x.WidgetEnabled), ("welcome_screen", (object?)x.WelcomeScreen),
            ("joined_at", (object?)x.JoinedAt))).ToList();
        foreach (var guild in guilds)
        {
            var auth = await r.Authority(guild.Id());
            guild["owner"] = auth.Owner;
            guild["permissions"] = auth.Bits.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ApplyBoostPerks(guild);
            if (string.Equals(query["with_counts"], "true", StringComparison.OrdinalIgnoreCase)) guild["approximate_member_count"] = guild["member_count"];
        }
        return Results.Json(guilds);
    }

    private static async Task<IResult> CreateGuild(GuildRequest r) => Results.Json(await CreateGuildFrom(r, await r.Body()), statusCode: 201);

    // EF twin of SELECT [value] FROM dbo.config WHERE [key] LIKE 'guild[_]defaultFeatures[_]%' ORDER BY [key].
    // [_] is a LIKE character class for a literal underscore, passed through EF.Functions.Like unchanged.
    private static async Task<string[]> DefaultFeatureValues(GuildRequest r)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        var values = await ctx.ConfigEntries.AsNoTracking()
            .Where(c => EF.Functions.Like(c.Key, "guild[_]defaultFeatures[_]%"))
            .OrderBy(c => c.Key)
            .Select(c => c.Value)
            .ToListAsync(r.Http.RequestAborted);
        return values.Select(x => JsonSerializer.Deserialize<string>(x!)!).ToArray();
    }

    private static async Task<GuildRow> CreateGuildFrom(GuildRequest r, JsonElement body)
    {
        if (!await r.HasRight(1UL << 14)) throw GuildError.Denied();
        Only(body, "name", "icon", "region", "channels", "roles", "system_channel_id", "rules_channel_id", "safety_alerts_channel_id");
        long gid = r.Next();
        // discord-oss Guild.createGuild: icon: await handleFile(`/icons/${guild_id}`, body.icon).
        string? iconHash = body.TryGetProperty("icon", out var icon) && icon.ValueKind != JsonValueKind.Null
            ? await AccountEndpoints.SaveGuildImage(r.Http, "icons", gid, icon, r.Http.RequestAborted) : null;
        string name = body.TryGetProperty("name", out var n) ? String(n, "name", 1, 100) : "Spacebar";
        string region = body.TryGetProperty("region", out var reg) ? String(reg, "region", 1, 100) : await Setting(r, "regions_default", "spacebar");
        var configuredFeatures = r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:guild:defaultFeatures");
        var defaultFeatures = configuredFeatures.Exists() ? configuredFeatures.Get<string[]>()! :
            await DefaultFeatureValues(r);
        await CheckGuildLimit(r);
        await r.Db.Write("""
            INSERT dbo.guilds (id,name,icon,owner_id,region,member_count,presence_count,mfa_level,preferred_locale,premium_subscription_count,premium_tier,
              system_channel_flags,nsfw_level,verification_level,welcome_screen,channel_ordering,afk_timeout,default_message_notifications,explicit_content_filter,
              features,max_members,max_presences,max_video_channel_users,large,unavailable,widget_enabled,nsfw,premium_progress_bar_enabled,discovery_weight,discovery_excluded)
            VALUES (@g,@n,@icon,@u,@region,0,0,0,'en-US',33,3,4,0,0,N'{"enabled":false,"description":"","welcome_channels":[]}',N'[]',@afk,@notifications,@filter,@features,@members,@presences,@video,0,0,0,0,0,0,0);
            INSERT dbo.roles(id,guild_id,name,color,colors,position,hoist,managed,mentionable,permissions,flags)
            VALUES(@g,@g,'@everyone',0,N'{"primary_color":0}',0,0,0,0,'2248473465835073',0);
            """, ("g", gid), ("n", name), ("icon", iconHash), ("u", r.User), ("region", region), ("features", JsonSerializer.Serialize(defaultFeatures.Concat(GuildBoostFeatures).Distinct(StringComparer.Ordinal))),
            ("afk", await Setting(r, "defaults_guild_afkTimeout", 300)), ("notifications", await Setting(r, "defaults_guild_defaultMessageNotifications", 1)),
            ("filter", await Setting(r, "defaults_guild_explicitContentFilter", 0)), ("members", await Setting(r, "limits_guild_maxMembers", 25000000)),
            ("presences", await Setting(r, "defaults_guild_maxPresences", 250000)), ("video", await Setting(r, "defaults_guild_maxVideoChannelUsers", 200)));
        await AddMember(r, gid);
        var roleAliases = new Dictionary<string, long> { ["0"] = gid };
        if (body.TryGetProperty("roles", out var roles)) await CreateInitialRoles(r, gid, roles, roleAliases);
        var channels = body.TryGetProperty("channels", out var list) ? list : JsonSerializer.SerializeToElement(Array.Empty<object>());
        if (channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() > 65535) throw GuildError.Invalid("channels");
        // discord-oss Guild.createGuild default channels when none are supplied.
        if (channels.GetArrayLength() == 0) channels = JsonSerializer.SerializeToElement(new object[] {
            new { id = "00", type = 4, name = "Text Channels", position = 0 },
            new { id = "01", type = 0, name = "general", nsfw = false, parent_id = "00", position = 1 },
            new { id = "10", type = 4, name = "Voice Channels", position = 2 },
            new { id = "11", type = 2, name = "General", parent_id = "10", position = 3 },
        });
        var aliases = new Dictionary<string, long>();
        var definitions = new List<(long id, JsonObject body)>();
        foreach (var item in channels.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("channels");
            long id = r.Next();
            if (item.TryGetProperty("id", out var alias) && !aliases.TryAdd(Alias(alias), id)) throw GuildError.Invalid("channels.id");
            var channel = JsonNode.Parse(item.GetRawText())!.AsObject();
            channel.Remove("id");
            definitions.Add((id, channel));
        }
        foreach (var (id, channel) in definitions.OrderBy(p => p.body["parent_id"] != null))
        {
            // discord-oss Guild.createGuild: parent_id is ids.get(alias), so an unknown alias becomes undefined (null).
            if (channel["parent_id"] is JsonValue parent)
                channel["parent_id"] = aliases.TryGetValue(parent.ToString(), out var mapped) ? Snow(mapped) : null;
            if (channel["permission_overwrites"] is JsonArray acl)
            {
                // ...and role overwrites are .filter(o => o.type !== 0 || roleIds.has(o.id)): unknown roles are dropped.
                foreach (var entry in acl.OfType<JsonObject>().ToList())
                {
                    if (entry["type"]?.ToString() != "0") continue;
                    if (entry["id"] is JsonValue role && roleAliases.TryGetValue(role.ToString(), out long mappedRole)) entry["id"] = Snow(mappedRole);
                    else acl.Remove(entry);
                }
            }
            await InsertChannel(r, gid, id, JsonSerializer.SerializeToElement(channel), GuildPerm.All);
        }
        var links = new Dictionary<string, object?>();
        foreach (var key in new[] { "system_channel_id", "rules_channel_id", "safety_alerts_channel_id" })
            if (body.TryGetProperty(key, out var source) && source.ValueKind != JsonValueKind.Null)
                links[key] = aliases.TryGetValue(Alias(source), out var target) ? target : throw GuildError.Invalid(key);
        // discord-oss Guild.createGuild: when no system channel was requested, the first text channel
        // becomes the system channel.
        if (!links.ContainsKey("system_channel_id"))
        {
            long firstText = definitions.Where(p => p.body["type"] is JsonValue type && type.TryGetValue<int>(out int t) && t == 0)
                .Select(p => p.id).DefaultIfEmpty(0).First();
            if (firstText != 0) links["system_channel_id"] = firstText;
        }
        await r.Db.Update("guilds", links, "id=@g", ("g", gid));
        if (await Setting(r, "guild_autoJoin_enabled", true) && !r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:guild:autoJoin:guilds").Exists())
            await r.Db.Write("IF NOT EXISTS(SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key] LIKE 'guild[_]autoJoin[_]guilds[_]%') INSERT dbo.config([key],[value]) VALUES ('guild_autoJoin_guilds_0',@v)", ("v", JsonSerializer.Serialize(Snow(gid))));
        var created = await JoinedGuild(r, gid);
        ApplyBoostPerks(created);
        return created;
    }

    private static string Alias(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Length is > 0 and < 32
        ? value.ToString() : throw GuildError.Invalid("id");

    private static async Task<IResult> EditGuild(GuildRequest r)
    {
        var gid = r.Guild;
        var body = await r.Body();
        var fields = new Dictionary<string, object?>();
        Only(body, "name", "region", "description", "features", "afk_timeout", "verification_level", "default_message_notifications", "explicit_content_filter", "system_channel_flags",
            "premium_progress_bar_enabled", "preferred_locale", "system_channel_id", "rules_channel_id", "public_updates_channel_id", "afk_channel_id", "icon", "banner", "splash", "discovery_splash",
            "owner_id", "home_header", "widget_enabled", "widget_channel_id", "nsfw_level", "mfa_level", "safety_alerts_channel_id");
        var auth = await r.Authority(gid, GuildPerm.Guild);
        await r.RequireMfa(gid, GuildPerm.Guild);
        // discord-oss guilds/#guild_id/index.ts: ownership transfer is owner-only and the new owner must be a
        // non-bot member. Checked up front so a later field error can't leave a half-applied transfer.
        if (body.TryGetProperty("owner_id", out var newOwner))
        {
            if (!auth.Owner) throw GuildError.Denied();
            if (newOwner.ValueKind != JsonValueKind.Null)
            {
                long target = Id(newOwner, "owner_id");
                bool? bot;
                await using (var ctx = GuildEfWrites.Bound(r))
                    bot = await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid && m.Id == target)
                        .Join(ctx.Users.AsNoTracking(), m => m.Id, u => u.Id, (m, u) => (bool?)u.Bot)
                        .FirstOrDefaultAsync(r.Http.RequestAborted);
                if (bot == null) throw GuildError.Member();
                if (bot is true) throw GuildError.Invalid("owner_id");
            }
        }
        foreach (var p in body.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "owner_id":
                    // Upstream: guild.owner_id = body.owner_id ?? current.owner_id, so null is a no-op.
                    if (v.ValueKind != JsonValueKind.Null) fields[p.Name] = Id(v, p.Name);
                    break;
                case "home_header":
                    // Upstream: handleFile(`/home-headers/${guild_id}`, ...) or null to clear.
                    fields[p.Name] = v.ValueKind == JsonValueKind.Null ? null : await SaveHomeHeader(r, v);
                    break;
                case "icon": case "banner": case "splash": case "discovery_splash":
                    // discord-oss #guild_id/index.ts: handleFile(`/icons|banners|splashes|discovery-splashes/${guild_id}`, body[key]),
                    // and a null clears the column.
                    fields[p.Name] = v.ValueKind == JsonValueKind.Null ? null : await SaveGuildAsset(r,
                        p.Name switch { "icon" => "icons", "banner" => "banners", "splash" => "splashes", _ => "discovery-splashes" }, v);
                    break;
                case "features":
                    if (v.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(p.Name);
                    var requested = v.EnumerateArray().Select(x => String(x, p.Name, 1, 100)).ToHashSet(StringComparer.Ordinal);
                    string? featuresJson;
                    await using (var ctx = GuildEfWrites.Bound(r))
                        featuresJson = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
                    var current = JsonSerializer.Deserialize<HashSet<string>>(featuresJson!)!;
                    // discord-oss guilds/#guild_id/index.ts MUTABLE_FEATURES: the client may set or clear
                    // these; every other stored feature is preserved as-is.
                    var mutable = new HashSet<string>(StringComparer.Ordinal) {
                        "COMMUNITY", "INVITES_DISABLED", "DISCOVERABLE", "RAID_ALERTS_DISABLED", "NON_COMMUNITY_RAID_ALERTS",
                        "MEMBER_VERIFICATION_GATE_ENABLED", "MEMBER_VERIFICATION_MANUAL_APPROVAL", "PREVIEW_ENABLED", "NEWS",
                        "WELCOME_SCREEN_ENABLED", "GUILD_ONBOARDING", "GUILD_ONBOARDING_EVER_ENABLED", "GUILD_ONBOARDING_HAS_PROMPTS",
                        "GUILD_SERVER_GUIDE", "ACTIVITY_FEED_DISABLED_BY_USER", "ACTIVITY_FEED_ENABLED_BY_USER", "SUMMARIES_ENABLED_BY_USER",
                        "SUMMARIES_DISABLED_BY_USER", "ENABLED_MODERATION_EXPERIENCE_FOR_NON_COMMUNITY", "PRUNE_REQUIRES_ADMIN", "GUILD_TAGS_DISABLED"
                    };
                    // The community onboarding sends the guild's stored features back, including
                    // immutable ones (BANNER, ANIMATED_ICON, ...): keep them instead of rejecting.
                    // Keep every non-mutable stored feature, then apply the requested mutable ones; COMMUNITY implies NEWS.
                    var merged = current.Where(f => !mutable.Contains(f)).Concat(requested).ToHashSet(StringComparer.Ordinal);
                    if (merged.Contains("COMMUNITY")) merged.Add("NEWS");
                    fields[p.Name] = JsonSerializer.Serialize(merged); break;
                case "system_channel_id": case "rules_channel_id": case "public_updates_channel_id": case "afk_channel_id": case "safety_alerts_channel_id":
                    long? channel = v.ValueKind == JsonValueKind.Null ? null : Id(v, p.Name);
                    if (channel == 1 && p.Name is "rules_channel_id" or "public_updates_channel_id")
                    {
                        channel = r.Next();
                        bool rules = p.Name == "rules_channel_id";
                        var definition = new { name = rules ? "rules" : "moderator-only", type = 0,
                            permission_overwrites = new[] { new GuildOverwrite(Snow(gid), 0, "0", rules ? "2048" : "1024") } };
                        await InsertChannel(r, gid, channel.Value, JsonSerializer.SerializeToElement(definition), GuildPerm.All);
                        await EmitChannel(r, gid, channel.Value, "CHANNEL_CREATE");
                    }
                    if (channel != null)
                    {
                        bool exists;
                        await using (var ctx = GuildEfWrites.Bound(r))
                            exists = await ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == channel && c.GuildId == gid, r.Http.RequestAborted);
                        if (!exists) throw GuildError.Invalid(p.Name);
                    }
                    fields[p.Name] = channel; break;
                case "description": fields[p.Name] = v.ValueKind == JsonValueKind.Null ? null : String(v, p.Name, 0, 300); break;
                case "name": case "region": case "preferred_locale": fields[p.Name] = String(v, p.Name, 1, 100); break;
                case "premium_progress_bar_enabled": case "widget_enabled": fields[p.Name] = Bool(v, p.Name); break;
                case "widget_channel_id":
                    fields[p.Name] = v.ValueKind == JsonValueKind.Null ? null : Id(v, p.Name); break;
                default:
                    int max = p.Name switch { "verification_level" => 4, "explicit_content_filter" => 2, "default_message_notifications" => 1, "nsfw_level" => 3, "mfa_level" => 1, _ => int.MaxValue };
                    fields[p.Name] = Number(v, p.Name, 0, max); break;
            }
        }
        var before = (await r.Db.Rows("SELECT * FROM dbo.guilds WHERE id=@g", ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        await r.Db.Update("guilds", fields, "id=@g", ("g", gid));
        // discord-oss #guild_id/index.ts writes a GUILD_UPDATE audit row for the changed audit keys.
        await AuditGuildUpdate(r, gid, before, fields);
        var guild = await LoadGuild(r, gid, true);
        guild.Remove("joined_at");
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", guild);
        return Results.Json(guild);
    }

    private static async Task AuditGuildUpdate(GuildRequest r, long gid, GuildRow before, Dictionary<string, object?> fields)
    {
        var changes = new List<object>();
        foreach (var (key, value) in fields)
        {
            object? oldValue = before.TryGetValue(key, out var existing) ? existing : null;
            // Rows store ids as strings and JSON columns as JsonElement; normalize the new value to match.
            object? newValue = value is long id ? Snow(id)
                : key == "features" && value is string json ? JsonSerializer.Deserialize<JsonElement>(json)
                : value;
            if (JsonSerializer.Serialize(oldValue) == JsonSerializer.Serialize(newValue)) continue;
            changes.Add(new { key, old_value = oldValue, new_value = newValue });
        }
        if (changes.Count == 0) return;
        // target_id carries a user FK, so the guild target lives in options._target (same as GuildMfa).
        await r.Db.Write("INSERT dbo.audit_logs(id,guild_id,user_id,action_type,changes,options,reason) VALUES(@id,@g,@u,1,@changes,@options,@reason)",
            ("id", r.Next()), ("g", gid), ("u", r.User), ("changes", JsonSerializer.Serialize(changes)),
            ("options", JsonSerializer.Serialize(new { _target = Snow(gid) })), ("reason", Reason(r)));
    }

    private static async Task<IResult> DeleteGuild(GuildRequest r)
    {
        long gid = r.Guild;
        // discord-oss delete.ts: findOneOrFail (404), then a non-owner is a 401 HTTPError.
        var owner = await r.Db.Scalar("SELECT owner_id FROM dbo.guilds WHERE id=@g", ("g", gid)) ?? throw GuildError.Guild();
        if (Convert.ToInt64(owner, System.Globalization.CultureInfo.InvariantCulture) != r.User)
            throw new GuildError(401, 0, "You are not the owner of this guild");
        var audience = await r.Audience(gid);
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.Guilds.Where(g => g.Id == gid).ExecuteDeleteAsync(r.Http.RequestAborted);
        r.Emit(audience, "GUILD_DELETE", new { id = Snow(gid) });
        return Results.NoContent();
    }

    // discord-oss handleFile(`/home-headers/${guild_id}`, dataUri): decode with the shared image
    // validator, persist under home-headers and keep the content hash on the guild row.
    private static async Task<string> SaveHomeHeader(GuildRequest r, JsonElement value) =>
        await SaveGuildAsset(r, "home-headers", value);

    private static async Task<string> SaveGuildAsset(GuildRequest r, string category, JsonElement value) =>
        await AccountEndpoints.SaveGuildImage(r.Http, category, r.Guild, value, r.Http.RequestAborted);
}
