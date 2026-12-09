// SPDX-License-Identifier: AGPL-3.0-or-later
// Remaining discord-oss 5ca66ac3 guild-side routes that had no native counterpart. Each handler names
// its upstream source. All routes use GuildEndpoints' own Map wrapper (session + SERIALIZABLE
// transaction + post-commit event publish); they are exposed through MapGuildClientRemainder.
//
// Upstream sources (src/api/routes/...):
//   discoverable-guilds/search.ts, emojis/#emoji_id/guild.ts, guilds/#guild_id/{top-emojis,top-read-channels,
//   top-soundboard-sounds,members-search,mfa,ack,migrate-command-scope}.ts, roles/#role_id/connections/
//   configuration.ts, users/@me/guilds/{settings,#guild_id/member,integration-application-ids}.ts,
//   users/@me/join-request-guilds.ts, users/@me/clan.ts.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const ulong MuteMembers = 1UL << 22, DeafenMembers = 1UL << 23, MoveMembers = 1UL << 25;

    /// <summary>Host wiring: call once from Program.cs next to MapGuilds.</summary>
    public static void MapGuildClientRemainder(this WebApplication app)
    {
        Map(app, "GET", "/api/discoverable-guilds/search", SearchDiscoverable);
        Map(app, "GET", "/api/emojis/{emojiId:long}/guild", EmojiGuild, anonymous: true);
        Map(app, "GET", GuildPath + "/top-emojis", TopEmojis);
        Map(app, "GET", GuildPath + "/top-read-channels", TopReadChannels);
        Map(app, "GET", GuildPath + "/top-soundboard-sounds", TopSoundboardSounds);
        Map(app, "GET", "/api/users/@me/guilds/{guildId:long}/member", OwnMember);
        Map(app, "GET", "/api/users/@me/join-request-guilds", JoinRequestGuilds);
        Map(app, "GET", "/api/users/@me/guilds/integration-application-ids", IntegrationApplicationIds);
        Map(app, "POST", GuildPath + "/members-search", MembersSearch);
        Map(app, "POST", GuildPath + "/mfa", GuildMfa);
        Map(app, "PATCH", "/api/users/@me/guilds/settings", BulkMemberSettings);
        Map(app, "PUT", "/api/users/@me/clan", Clan);
        Map(app, "POST", GuildPath + "/ack/{type}/{entity}", Ack);
        Map(app, "POST", GuildPath + "/migrate-command-scope", MigrateCommandScope);
        Map(app, "GET", RolePath + "/connections/configuration", RoleConnectionConfiguration);
        Map(app, "PUT", RolePath + "/connections/configuration", RoleConnectionConfiguration);
    }

    // ---- discovery search (handlers/Discovery.ts searchLocalDiscovery + toDiscoveryList) -------------------

    private const string DiscoverableSearch = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,NULL vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE') THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category FROM dbo.guilds g
        """;

    private static async Task<IResult> SearchDiscoverable(GuildRequest r)
    {
        var q = r.Http.Request.Query;
        string query = (q["query"].ToString() + "").Trim();
        if (query.Length > 100) throw GuildError.Invalid("query");
        // discoveryPage(): Math.min(Math.max(Math.floor(Number(v)) || fallback, min), max) -- never an error.
        static int Page(string? raw, int fallback, int min, int max) =>
            Math.Clamp((int.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (int)Math.Floor((double)n) : 0) is var value && value != 0 ? value : fallback, min, max);
        int limit = Page(q["limit"], 24, 1, 48);
        int offset = Page(q["offset"], 0, 0, 10000);
        // category_id accepts a single id or a comma list; negative / unparsable ids are dropped (discoveryCategories).
        var categories = new List<int>();
        foreach (var part in (q["category_id"].ToString() + "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var category) && category >= 0 && !categories.Contains(category)) categories.Add(category);
        bool showAll = await Setting(r, "guild_discovery_showAllGuilds", false);
        bool hideJoined = await Setting(r, "guild_discovery_hideJoinedGuilds", true);
        // Prefix search over name and description (upstream: discovery_terms prefix ranges; this port scans the two
        // source columns directly so no separate index table is needed).
        string needle = query.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        var rows = await r.Db.Rows(DiscoverableSearch + " " + $"""
            WHERE g.discovery_excluded=0 AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
              AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
              AND (@needle=N'' OR g.name COLLATE Latin1_General_100_CI_AS LIKE @needle+N'%' OR g.description COLLATE Latin1_General_100_CI_AS LIKE N'%'+@needle+N'%')
              AND (@categories=0 OR g.primary_category_id IN (SELECT value FROM OPENJSON(@ids)) OR g.id IN
                (SELECT TRY_CONVERT(bigint,j.value) FROM dbo.guild_misc_profiles p CROSS APPLY OPENJSON(p.discovery_category_ids) j WHERE TRY_CONVERT(int,j.value) IN (SELECT value FROM OPENJSON(@ids))))
            ORDER BY CASE WHEN g.name COLLATE Latin1_General_100_CI_AS=@needle THEN 0 ELSE 1 END,g.discovery_weight DESC,g.member_count DESC,g.id
            OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY
            """, ("all", showAll), ("hide", hideJoined), ("u", r.User), ("needle", needle), ("categories", categories.Count), ("ids", JsonSerializer.Serialize(categories)),
            ("offset", offset), ("limit", limit));
        foreach (var guild in rows) CommunityEndpoints.CompleteDiscovery(guild);
        object? categoryCounts = null;
        if (string.Equals(q["with_counts"].ToString(), "true", StringComparison.OrdinalIgnoreCase))
            categoryCounts = await r.Db.Rows("""
                SELECT g.primary_category_id id,COUNT(*) count FROM dbo.guilds g WHERE g.discovery_excluded=0 AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
                  AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u)) AND g.primary_category_id IS NOT NULL
                GROUP BY g.primary_category_id ORDER BY COUNT(*) DESC,g.primary_category_id
                """, ("all", showAll), ("hide", hideJoined), ("u", r.User));
        // total_count is the full match count before OFFSET/FETCH (upstream: a separate COUNT over the same WHERE).
        long total = Convert.ToInt64(await r.Db.Scalar("""
            SELECT COUNT_BIG(*) FROM dbo.guilds g WHERE g.discovery_excluded=0 AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
              AND (@hide=0 OR NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=g.id AND m.id=@u))
              AND (@needle=N'' OR g.name COLLATE Latin1_General_100_CI_AS LIKE @needle+N'%' OR g.description COLLATE Latin1_General_100_CI_AS LIKE N'%'+@needle+N'%')
              AND (@categories=0 OR g.primary_category_id IN (SELECT value FROM OPENJSON(@ids)) OR g.id IN
                (SELECT TRY_CONVERT(bigint,j.value) FROM dbo.guild_misc_profiles p CROSS APPLY OPENJSON(p.discovery_category_ids) j WHERE TRY_CONVERT(int,j.value) IN (SELECT value FROM OPENJSON(@ids))))
            """, ("all", showAll), ("hide", hideJoined), ("u", r.User), ("needle", needle), ("categories", categories.Count), ("ids", JsonSerializer.Serialize(categories))));
        // discord-oss search.ts sends categories only for with_counts=true (JSON.stringify drops undefined).
        var response = new Dictionary<string, object?> { ["guilds"] = rows, ["total_count"] = total, ["offset"] = offset, ["limit"] = limit };
        if (categoryCounts != null) response["categories"] = categoryCounts;
        return Results.Json(response);
    }

    // ---- emoji Ã¢â€ â€™ guild (emojis/#emoji_id/guild.ts: emoji.guild.toDiscoverableGuild()) -------------------

    private static async Task<IResult> EmojiGuild(GuildRequest r)
    {
        long id = r.Id("emojiId");
        long? guild = (await r.Db.Scalar("SELECT guild_id FROM dbo.emojis WHERE id=@id", ("id", id))) as long? ?? throw new GuildError(404, 10014, "Unknown Emoji");
        var row = (await r.Db.Rows(DiscoverableSearch + " JOIN dbo.emojis e ON e.guild_id=g.id WHERE e.id=@id AND g.discovery_excluded=0 AND " +
            "(@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))", ("id", id), ("all", await Setting(r, "guild_discovery_showAllGuilds", false)))).SingleOrDefault();
        if (row == null) throw GuildError.Guild();
        CommunityEndpoints.CompleteDiscovery(row);
        return Results.Json(row);
    }

    // ---- top emojis (guilds/#guild_id/top-emojis.ts: last 5000 messages, reactions + custom emoji mentions) ----

    private static async Task<IResult> TopEmojis(GuildRequest r)
    {
        long gid = r.Guild;
        await r.RequireMember(gid);
        // Reactions are counted in SQL; custom-emoji mentions in message content are parsed here with the
        // same pattern upstream uses (/<a?:\w+:(\d+)>/g) over the same 5000 most recent messages.
        var uses = await r.Db.Rows("""
            WITH recent AS (SELECT TOP (5000) reactions FROM dbo.messages WHERE guild_id=@g ORDER BY id DESC),
            used AS (
              SELECT COALESCE(JSON_VALUE(r.value,'$.emoji.id'),JSON_VALUE(r.value,'$.id')) emoji_id,COALESCE(TRY_CONVERT(int,JSON_VALUE(r.value,'$.count')),1) uses
              FROM recent CROSS APPLY OPENJSON(COALESCE(recent.reactions,N'[]')) r
            )
            SELECT u.emoji_id,SUM(u.uses) uses FROM used u JOIN dbo.emojis e ON e.id=TRY_CONVERT(bigint,u.emoji_id) AND e.guild_id=@g
            WHERE u.emoji_id IS NOT NULL GROUP BY u.emoji_id
            """, ("g", gid));
        var totals = uses.ToDictionary(x => x.Id("emoji_id"), x => (double)Convert.ToInt64(x["uses"]!, CultureInfo.InvariantCulture));
        var known = (await r.Db.Rows("SELECT id FROM dbo.emojis WHERE guild_id=@g", ("g", gid))).Select(x => x.Id()).ToHashSet();
        foreach (var row in await r.Db.Rows("SELECT TOP (5000) content FROM dbo.messages WHERE guild_id=@g AND content LIKE '%<%>%' ORDER BY id DESC", ("g", gid)))
        {
            if (row["content"] is not string content) continue;
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(content, "<a?:\\w+:(\\d+)>"))
                if (long.TryParse(match.Groups[1].Value, out var emoji) && known.Contains(emoji))
                    totals[emoji] = totals.GetValueOrDefault(emoji) + 1;
        }
        var ranked = totals.OrderByDescending(x => x.Value).Take(20);
        var items = new JsonArray();
        int rank = 1;
        foreach (var (emoji, _) in ranked) items.Add(new JsonObject { ["emoji_id"] = Snow(emoji), ["emoji_rank"] = rank++ });
        return Results.Json(new { items });
    }

    // ---- top read channels (guilds/#guild_id/top-read-channels.ts) -----------------------------------------

    private static async Task<IResult> TopReadChannels(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid);
        var channels = await r.Db.Rows("SELECT c.id,c.last_message_id,c.permission_overwrites FROM dbo.channels c WHERE c.guild_id=@g AND c.type=0 AND c.last_message_id IS NOT NULL", ("g", gid));
        var visible = new List<GuildRow>();
        foreach (var channel in channels)
        {
            // Upstream: permission.has("ADMINISTRATOR") || permission.overwriteChannel(...).has("VIEW_CHANNEL"),
            // i.e. the caller's effective channel permission (everyone + every held role + user overwrite,
            // with denies), not just an explicit user allow.
            if ((auth.Bits & GuildPerm.Admin) != 0 || (await ChannelAccess.BitsAsync(r.Db, r.User, channel.Id()) & GuildPerm.View) != 0)
                visible.Add(channel);
        }
        return Results.Json(visible.OrderByDescending(c => c.Id("last_message_id")).Take(10).Select(c => c["id"]).ToList());
    }

    // ---- top soundboard sounds (guilds/#guild_id/top-soundboard-sounds.ts + utility/Soundboard.ts) ------------

    private static readonly Dictionary<long, Dictionary<long, int>> SoundboardPlays = new();

    // Called by the soundboard play route so top-soundboard-sounds can rank real plays (upstream trackSoundboardPlay).
    internal static void TrackSoundboardPlay(long guild, long sound)
    {
        lock (SoundboardPlays)
        {
            if (!SoundboardPlays.TryGetValue(guild, out var plays)) SoundboardPlays[guild] = plays = [];
            plays[sound] = plays.GetValueOrDefault(sound) + 1;
        }
    }

    private static async Task<IResult> TopSoundboardSounds(GuildRequest r)
    {
        long gid = r.Guild;
        await r.RequireMember(gid);
        List<(long Sound, int Rank)> top;
        lock (SoundboardPlays)
            top = SoundboardPlays.TryGetValue(gid, out var plays)
                ? plays.OrderByDescending(p => p.Value).Take(20).Select((p, i) => (p.Key, i + 1)).ToList() : [];
        return Results.Json(new { items = top.Select(t => new { sound_id = Snow(t.Sound), sound_rank = t.Rank }) });
    }

    // ---- own member (users/@me/guilds/#guild_id/member.ts) --------------------------------------------------

    private static async Task<IResult> OwnMember(GuildRequest r)
    {
        long gid = r.Guild;
        if (await ChannelAccess.GuildAsync(r.Db, r.User, gid) == null) throw GuildError.Guild();
        var member = await MemberRow(r, gid, r.User);
        // Upstream filters @everyone out of the roles array (roles.filter(id => id !== guild_id)).
        var roles = new JsonArray();
        if (member["roles"] is JsonElement held && held.ValueKind == JsonValueKind.Array)
            foreach (var role in held.EnumerateArray())
                if (role.ToString() != Snow(gid)) roles.Add(JsonNode.Parse(role.GetRawText()));
        member["roles"] = roles;
        return Results.Json(member);
    }

    // ---- join-request guilds (users/@me/join-request-guilds.ts: joinRequestGuildsForUser) --------------------

    private static async Task<IResult> JoinRequestGuilds(GuildRequest r)
    {
        var rows = await r.Db.Rows("""
            SELECT g.id,g.name,g.icon,g.splash,g.discovery_splash,g.banner,g.description,g.features,COALESCE(g.member_count,0) approximate_member_count
            FROM dbo.guilds g WHERE g.id IN (
              SELECT jr.guild_id FROM dbo.join_requests jr WHERE jr.user_id=@u AND jr.application_status<>N'APPROVED'
                AND NOT EXISTS(SELECT 1 FROM dbo.members m WHERE m.guild_id=jr.guild_id AND m.id=jr.user_id))
            ORDER BY g.id
            """, ("u", r.User));
        return Results.Json(rows);
    }

    // ---- integration application ids (users/@me/guilds/integration-application-ids.ts) ---------------------

    private static async Task<IResult> IntegrationApplicationIds(GuildRequest r)
    {
        // discord-oss integration-application-ids.ts selects bot.guild_id and bot.id (the bot user id),
        // with no join to applications; the field is named application_id but carries the bot's user id.
        var rows = await r.Db.Rows("""
            SELECT CONVERT(varchar(20),m.guild_id) guild_id,CONVERT(varchar(20),m.id) application_id
            FROM dbo.members m JOIN dbo.users u ON u.id=m.id AND u.bot=1
            WHERE EXISTS(SELECT 1 FROM dbo.members me WHERE me.guild_id=m.guild_id AND me.id=@u) ORDER BY m.guild_id,m.id
            """, ("u", r.User));
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            string guild = (string)row["guild_id"]!;
            if (!result.TryGetValue(guild, out var list)) result[guild] = list = [];
            list.Add((string)row["application_id"]!);
        }
        return Results.Json(result);
    }

    // ---- members search (guilds/#guild_id/members-search.ts) ----------------------------------------------

    private sealed record MemberSource(string? Invite, int JoinSource, double? DmUntil, long? InviterId, int? IntegrationType);

    private static bool InRange(double value, JsonElement? range)
    {
        if (range is not { ValueKind: JsonValueKind.Object } r) return true;
        if (r.TryGetProperty("gte", out var gte) && (!gte.TryGetDouble(out var low) || value < low)) return false;
        if (r.TryGetProperty("lte", out var lte) && (!lte.TryGetDouble(out var high) || value > high)) return false;
        return true;
    }

    private static List<string> NamePrefixes(JsonElement query) =>
        query.TryGetProperty("usernames", out var names) && names.TryGetProperty("or_query", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => (x.GetString() ?? "").ToLowerInvariant()).ToList() : [];

    // discord-oss members-search.ts:59 names() = [nick, user.username, user.global_name]. The shared
    // MemberSelect projection carries no global_name, so the caller supplies it per member id.
    private static List<string> NamesOf(GuildRow m, IReadOnlyDictionary<long, string?> globalNames) => new[]
        {
            m["nick"] as string,
            m["user"] is JsonElement user && user.TryGetProperty("username", out var un) ? un.GetString() : null,
            globalNames.GetValueOrDefault(m.Id())
        }
        .Where(v => v != null).Select(v => v!.ToLowerInvariant()).ToList();

    private static async Task<IResult> MembersSearch(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        Only(body, "limit", "sort", "or_query", "and_query", "before", "after");
        int limit = body.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n) ? Math.Clamp(n, 1, 1000) : 25;
        int sort = body.TryGetProperty("sort", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var sortNumber) && sortNumber is >= 1 and <= 4 ? sortNumber : 1;
        var orQuery = body.TryGetProperty("or_query", out var oq) && oq.ValueKind == JsonValueKind.Object ? oq : JsonSerializer.SerializeToElement(new { });
        var andQuery = body.TryGetProperty("and_query", out var aq) && aq.ValueKind == JsonValueKind.Object ? aq : JsonSerializer.SerializeToElement(new { });
        var members = await r.Db.Rows(MemberSelect + " ORDER BY m.id", ("g", gid), ("limit", int.MaxValue));
        var globalNames = (await r.Db.Rows("SELECT id,JSON_VALUE(data,'$.global_name') AS global_name FROM dbo.users WHERE id IN (SELECT id FROM dbo.members WHERE guild_id=@g)", ("g", gid)))
            .ToDictionary(x => x.Id("id"), x => x["global_name"] as string);
        // Source/incident filters (0063 columns). Upstream reads these off the Member relation.
        var memberSources = (await r.Db.Rows("SELECT id,source_invite_code,join_source_type,unusual_dm_activity_until,inviter_id,integration_type FROM dbo.members WHERE guild_id=@g", ("g", gid)))
            .ToDictionary(x => x.Id("id"), x => new MemberSource(
                x["source_invite_code"] as string,
                x["join_source_type"] is null ? 0 : Convert.ToInt32(x["join_source_type"], CultureInfo.InvariantCulture),
                x["unusual_dm_activity_until"] is DateTime until ? new DateTimeOffset(until).ToUnixTimeMilliseconds() : null,
                x["inviter_id"] is null ? null : Convert.ToInt64(x["inviter_id"], CultureInfo.InvariantCulture),
                x["integration_type"] is null ? null : Convert.ToInt32(x["integration_type"], CultureInfo.InvariantCulture)));
        // dbo.members is keyed by [index]; resolve each member's roles through that key.
        var held = new Dictionary<long, HashSet<long>>();
        foreach (var row in await r.Db.Rows("SELECT mr.[index],r.id FROM dbo.member_roles mr JOIN dbo.roles r ON r.id=mr.role_id WHERE r.guild_id=@g", ("g", gid)))
        {
            long index = Convert.ToInt64(row["index"]!, CultureInfo.InvariantCulture);
            if (!held.TryGetValue(index, out var set)) held[index] = set = [];
            set.Add(row.Id("id"));
        }
        var indexes = (await r.Db.Rows("SELECT [index],id FROM dbo.members WHERE guild_id=@g", ("g", gid)))
            .ToDictionary(x => x.Id("id"), x => Convert.ToInt64(x["index"]!, CultureInfo.InvariantCulture));
        HashSet<long> RolesOf(GuildRow m) => held.GetValueOrDefault(indexes[m.Id()]) ?? [];

        bool OrMatch(GuildRow m)
        {
            var checks = new List<bool>();
            var prefixes = NamePrefixes(orQuery);
            if (prefixes.Count > 0) { var names = NamesOf(m, globalNames); checks.Add(prefixes.Any(p => names.Any(n => n.StartsWith(p, StringComparison.Ordinal)))); }
            if (orQuery.TryGetProperty("user_id", out var userIds) && userIds.TryGetProperty("or_query", out var idQueries))
                checks.Add(idQueries.EnumerateArray().Select(x => x.ToString()).Contains(Snow(m.Id())));
            if (orQuery.TryGetProperty("role_ids", out var roleIds) && roleIds.TryGetProperty("or_query", out var anyRole))
                checks.Add(RolesOf(m).Overlaps(anyRole.EnumerateArray().Select(x => Id(x, "role_ids")).ToHashSet()));
            if (orQuery.TryGetProperty("safety_signals", out var signals))
            {
                // discord-oss members-search.ts signals(): unusual_account_activity is hardcoded false.
                if (signals.TryGetProperty("unusual_dm_activity_until", out var dmUntil))
                    checks.Add(memberSources.TryGetValue(m.Id(), out var src) && src.DmUntil is double at &&
                        InRange(at, dmUntil.TryGetProperty("range", out var dmRange) ? dmRange : null));
                if (signals.TryGetProperty("communication_disabled_until", out var timeout))
                    checks.Add(DisabledUntil(m) is double until && InRange(until, timeout.TryGetProperty("range", out var range) ? range : null));
                if (signals.TryGetProperty("automod_quarantined_username", out _)) checks.Add((Convert.ToInt32(m["flags"]) & 128) != 0);
                if (signals.TryGetProperty("unusual_account_activity", out _)) checks.Add(false);
            }
            return checks.Count == 0 || checks.Any(x => x);
        }

        bool AndMatch(GuildRow m)
        {
            var prefixes = NamePrefixes(andQuery);
            if (prefixes.Count > 0 && !prefixes.Any(p => NamesOf(m, globalNames).Any(n => n.StartsWith(p, StringComparison.Ordinal)))) return false;
            if (andQuery.TryGetProperty("user_id", out var userIds))
            {
                if (userIds.TryGetProperty("or_query", out var idQueries) && !idQueries.EnumerateArray().Select(x => x.ToString()).Contains(Snow(m.Id()))) return false;
                if (userIds.TryGetProperty("range", out var idRange) && !InRange(m.Id(), idRange)) return false;
            }
            if (andQuery.TryGetProperty("role_ids", out var roleIds))
            {
                var roles = RolesOf(m);
                if (roleIds.TryGetProperty("and_query", out var allRoles) && !allRoles.EnumerateArray().Select(x => Id(x, "role_ids")).ToHashSet().IsSubsetOf(roles)) return false;
                if (roleIds.TryGetProperty("or_query", out var anyRole) && !anyRole.EnumerateArray().Select(x => Id(x, "role_ids")).ToHashSet().Overlaps(roles)) return false;
            }
            double joined = new DateTimeOffset((DateTime)m["joined_at"]!).ToUnixTimeMilliseconds();
            if (andQuery.TryGetProperty("guild_joined_at", out var joinedAt) && joinedAt.TryGetProperty("range", out var joinedRange) && !InRange(joined, joinedRange)) return false;
            if (andQuery.TryGetProperty("is_pending", out var pending) && pending.ValueKind is JsonValueKind.True or JsonValueKind.False && Convert.ToBoolean(m["pending"]) != pending.GetBoolean()) return false;
            if (andQuery.TryGetProperty("source_invite_code", out var source) && source.TryGetProperty("or_query", out var codes) &&
                !codes.EnumerateArray().Any(x => x.ToString() == (memberSources.GetValueOrDefault(m.Id())?.Invite ?? ""))) return false;
            if (andQuery.TryGetProperty("join_source_type", out var joinSource) && joinSource.TryGetProperty("or_query", out var joinTypes) &&
                !joinTypes.EnumerateArray().Any(x => double.TryParse(x.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                    value == (memberSources.GetValueOrDefault(m.Id())?.JoinSource ?? 0))) return false;
            if (andQuery.TryGetProperty("safety_signals", out var signals))
            {
                if (signals.TryGetProperty("unusual_dm_activity_until", out var dmUntil))
                    if (memberSources.GetValueOrDefault(m.Id())?.DmUntil is not double at || !InRange(at, dmUntil.TryGetProperty("range", out var dmRange) ? dmRange : null)) return false;
                if (signals.TryGetProperty("communication_disabled_until", out var timeout))
                    if (DisabledUntil(m) is not double until || !InRange(until, timeout.TryGetProperty("range", out var range) ? range : null)) return false;
                if (signals.TryGetProperty("automod_quarantined_username", out var quarantined) && quarantined.ValueKind == JsonValueKind.True && (Convert.ToInt32(m["flags"]) & 128) == 0) return false;
                if (signals.TryGetProperty("unusual_account_activity", out var unusual) && unusual.ValueKind == JsonValueKind.True) return false; // upstream hardcodes false
            }
            return true;
        }

        double? DisabledUntil(GuildRow m) => m["communication_disabled_until"] is DateTime until ? new DateTimeOffset(until).ToUnixTimeMilliseconds() : null;

        long Joined(GuildRow m) => new DateTimeOffset((DateTime)m["joined_at"]!).ToUnixTimeMilliseconds();
        long Created(GuildRow m) => (m.Id() >> 22) + 1420070400000L;
        // Upstream sorts first, then filters; the cursor positions are indexes into that sorted list.
        List<GuildRow> sorted = sort switch
        {
            2 => [.. members.OrderBy(Joined)],
            3 => [.. members.OrderByDescending(Created)],
            4 => [.. members.OrderBy(Created)],
            _ => [.. members.OrderByDescending(Joined)],
        };
        sorted = sorted.Where(m => AndMatch(m) && OrMatch(m)).ToList();
        string? after = body.TryGetProperty("after", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("user_id", out var afterId) ? afterId.ToString() : null;
        string? before = body.TryGetProperty("before", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("user_id", out var beforeId) ? beforeId.ToString() : null;
        // Upstream cursorIndex is findIndex (=> -1 when absent): after slices from index+1, before from 0..index.
        IEnumerable<GuildRow> page = sorted;
        if (after != null) page = sorted.Skip(sorted.FindIndex(m => Snow(m.Id()) == after) + 1);
        else if (before != null) page = sorted.Take(Math.Max(0, sorted.FindIndex(m => Snow(m.Id()) == before)));
        page = before != null && after == null ? page.TakeLast(Math.Min(1000, limit)) : page.Take(Math.Min(1000, limit));
        var items = new JsonArray();
        foreach (var m in page)
        {
            var memberNode = JsonNode.Parse(JsonSerializer.Serialize(m))!;
            // Upstream's member projection drops the implicit @everyone (guild id) role.
            memberNode["roles"] = new JsonArray([.. RolesOf(m).Where(role => role != gid).Select(role => JsonValue.Create(Snow(role)))]);
            items.Add(new JsonObject {
                ["member"] = memberNode,
                ["source_invite_code"] = memberSources.GetValueOrDefault(m.Id())?.Invite,
                ["join_source_type"] = memberSources.GetValueOrDefault(m.Id())?.JoinSource ?? 0,
                ["inviter_id"] = memberSources.GetValueOrDefault(m.Id())?.InviterId is long inviter ? Snow(inviter) : null,
                ["integration_type"] = memberSources.GetValueOrDefault(m.Id())?.IntegrationType,
            });
        }
        return Results.Json(new { guild_id = Snow(gid), members = items, page_result_count = items.Count, total_result_count = sorted.Count });
    }

    // ---- guild MFA level (guilds/#guild_id/mfa.ts) -------------------------------------------------------------

    private static async Task<IResult> GuildMfa(GuildRequest r)
    {
        long gid = r.Guild;
        var body = await r.Body();
        Only(body, "level");
        if (!body.TryGetProperty("level", out var level) || level.ValueKind != JsonValueKind.Number || !level.TryGetInt32(out var requested) || requested is not (0 or 1))
            throw GuildError.Invalid("level");
        var guild = (await r.Db.Rows("SELECT owner_id FROM dbo.guilds WHERE id=@g", ("g", gid))).FirstOrDefault() ?? throw GuildError.Guild();
        var auth = await r.Authority(gid, GuildPerm.Guild);
        long owner = guild.Id("owner_id");
        bool ownerMfa = await r.Db.Scalar("SELECT mfa_enabled FROM dbo.users WHERE id=@u", ("u", owner)) is true;
        if (requested == 1 && !ownerMfa) throw new GuildError(400, 60008, "Two factor is required for this operation");
        // requireMfa (api/util/utility/mfa.ts): a caller with MFA on must present a recent mfa_verified
        // ticket via X-Discord-MFA-Authorization or the __Secure-recent_mfa cookie. An unrelated header
        // is not a ticket, and a missing one is 401/60003, not a body error.
        if (await r.Db.Scalar("SELECT mfa_enabled FROM dbo.users WHERE id=@u", ("u", r.User)) is true && !await HasRecentMfa(r))
            throw new GuildError(401, 60003, "Two factor is required for this operation");
        if (await r.Db.Scalar("SELECT mfa_level FROM dbo.guilds WHERE id=@g", ("g", gid)) is int current && current != requested)
            // target_id is a bigint user FK, so a guild update stores the guild snowflake in options._target
            // (same shape as GuildMiscExtra's GUILD_UPDATE audit), never in target_id.
            await r.Db.Write("INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason) VALUES(@id,@g,@u,NULL,1,@c,@opts,@reason)",
                ("id", r.Next()), ("g", Snow(gid)), ("u", r.User), ("c", JsonSerializer.Serialize(new[] { new { key = "mfa_level", old_value = current, new_value = requested } })),
                ("opts", JsonSerializer.Serialize(new { _target = Snow(gid) })), ("reason", Reason(r)));
        await r.Db.Write("UPDATE dbo.guilds SET mfa_level=@level WHERE id=@g", ("g", gid), ("level", requested));
        var update = await LoadGuild(r, gid, true);
        update.Remove("joined_at");
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", update);
        return Results.Json(new { level = requested });
    }

    // hasRecentMfa: X-Discord-MFA-Authorization, else the __Secure-recent_mfa cookie, must be a live
    // mfa_verified ticket whose uid is the caller (api/util/utility/mfa.ts recentMfaToken + readTicket).
    private static async Task<bool> HasRecentMfa(GuildRequest r)
    {
        string header = r.Http.Request.Headers["X-Discord-MFA-Authorization"].ToString();
        string token = header;
        if (token.Length == 0 && r.Http.Request.Headers.Cookie.ToString() is string cookie && cookie.Length > 0)
        {
            foreach (var part in cookie.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (part.StartsWith("__Secure-recent_mfa=", StringComparison.Ordinal))
                    token = part["__Secure-recent_mfa=".Length..];
        }
        if (token.Length == 0) return false;
        var secret = await SignedTicket.Secret(r.Db.Connection, r.Db.Transaction, "security_accountTicketKey", r.Http.RequestAborted);
        var claims = SignedTicket.Read(secret, "mfa_verified", token);
        return claims != null && claims.TryGetValue("uid", out var uid) && uid == Snow(r.User);
    }

    private static string? Reason(GuildRequest r)
    {
        string reason = Uri.UnescapeDataString(r.Http.Request.Headers["X-Audit-Log-Reason"].ToString());
        if (reason.Length > 512) throw GuildError.Invalid("X-Audit-Log-Reason");
        return reason.Length == 0 ? null : reason;
    }

    // ---- bulk guild settings (users/@me/guilds/settings.ts + Member.updateGuildSettings) ---------------------

    private static async Task<IResult> BulkMemberSettings(GuildRequest r)
    {
        var body = await r.Body();
        Only(body, "guilds");
        if (!body.TryGetProperty("guilds", out var guilds) || guilds.ValueKind != JsonValueKind.Object || guilds.EnumerateObject().Count() > 10)
            throw GuildError.Invalid("guilds");
        var entries = new List<JsonNode>();
        foreach (var entry in guilds.EnumerateObject())
        {
            if (entry.Name.Length > 64 || entry.Value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("guilds." + entry.Name[..Math.Min(64, entry.Name.Length)]);
            // Validate the override shape before touching anything (UserGuildSettingsSchema).
            Only(entry.Value, "channel_overrides", "message_notifications", "mobile_push", "mute_config", "muted", "suppress_everyone", "suppress_roles", "version", "flags", "mute_scheduled_events", "hide_muted_channels", "notify_highlights");
            if (entry.Value.TryGetProperty("channel_overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object &&
                entry.Name is not ("null" or "@me"))
                foreach (var channel in overrides.EnumerateObject())
                {
                    long id = Id(channel.Name, "channel_id");
                    if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", id), ("g", Id(entry.Name, "guilds"))) == null) throw GuildError.Channel();
                }
            if (entry.Name is "null" or "@me")
            {
                // users/@me/guilds/#guild_id/settings.ts:58 routes a private guild id to
                // Member.updateGuildSettings(user, null, body), which stores users.private_channel_settings
                // (Member.ts:609-640).
                entries.Add(await ApplyPrivateChannelSettings(r, entry.Value));
                continue;
            }
            var saved = await ApplyMemberSettings(r, Id(entry.Name, "guilds"), entry.Value);
            entries.Add(saved);
        }
        return Results.Json(entries);
    }

    // users/@me/guilds/#guild_id/settings.ts:12-62 with guild_id "@me"/"null".
    private static async Task<IResult> PrivateChannelSettings(GuildRequest r)
    {
        if (HttpMethods.IsGet(r.Http.Request.Method))
        {
            var stored = await r.Db.Scalar("SELECT private_channel_settings FROM dbo.users WHERE id=@u", ("u", r.User)) as string;
            var current = stored is null ? new JsonObject() : JsonNode.Parse(stored)?.AsObject() ?? new JsonObject();
            return Results.Json(GatewayGuildSettings.Entry(current, null));
        }
        return Results.Json(await ApplyPrivateChannelSettings(r, await r.Body()));
    }

    // Member.ts:609-640 for the private-channel branch: current users.private_channel_settings
    // merged over DefaultUserGuildSettings, channel overrides merged per channel, version bumped.
    private static async Task<JsonNode> ApplyPrivateChannelSettings(GuildRequest r, JsonElement patch)
    {
        var raw = await r.Db.Scalar("SELECT private_channel_settings FROM dbo.users WHERE id=@u", ("u", r.User)) as string;
        var settings = raw is null ? new JsonObject() : JsonNode.Parse(raw)?.AsObject() ?? new JsonObject();
        foreach (var p in patch.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "channel_overrides":
                    if (v.ValueKind == JsonValueKind.Null) { settings[p.Name] = null; break; }
                    if (v.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(p.Name);
                    var overrides = settings[p.Name] as JsonObject ?? new JsonObject();
                    foreach (var c in v.EnumerateObject())
                    {
                        long id = Id(c.Name, "channel_id");
                        // assertChannelOverridesInScope with a null guild: the channel must be a DM or
                        // group DM the user is a recipient of.
                        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels c JOIN dbo.recipients rc ON rc.channel_id=c.id AND rc.user_id=@u WHERE c.id=@c AND c.guild_id IS NULL", ("u", r.User), ("c", id)) == null)
                            throw GuildError.Channel();
                        Only(c.Value, "message_notifications", "muted", "channel_id", "mute_config", "collapsed", "flags");
                        var item = overrides[c.Name] as JsonObject ?? new JsonObject { ["message_notifications"] = 3, ["mute_config"] = null, ["muted"] = false, ["collapsed"] = false, ["flags"] = 0 };
                        foreach (var field in c.Value.EnumerateObject())
                        {
                            switch (field.Name)
                            {
                                case "channel_id": if (field.Value.ValueKind != JsonValueKind.Null && Id(field.Value, "channel_id") != id) throw GuildError.Invalid("channel_id"); break;
                                case "mute_config": ValidateMuteConfig(field.Value); break;
                                case "muted": case "collapsed": Bool(field.Value, field.Name); break;
                                default: Number(field.Value, field.Name, 0, int.MaxValue); break;
                            }
                            item[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                        }
                        item["channel_id"] = Snow(id);
                        overrides[c.Name] = item;
                    }
                    settings[p.Name] = overrides;
                    continue;
                case "guild_id": if (v.ValueKind != JsonValueKind.Null) throw GuildError.Invalid(p.Name); break;
                case "mute_config": ValidateMuteConfig(v); break;
                case "message_notifications": case "notify_highlights": case "flags": case "version": Number(v, p.Name, 0, int.MaxValue); break;
                default: if (p.Name is "mobile_push" or "muted" or "suppress_everyone" or "suppress_roles" or "mute_scheduled_events" or "hide_muted_channels") Bool(v, p.Name); break;
            }
            settings[p.Name] = JsonNode.Parse(v.GetRawText());
        }
        settings["version"] = (settings["version"] is JsonValue version && version.TryGetValue<int>(out var current) ? current : 0) + 1;
        settings["guild_id"] = null;
        await r.Db.Write("UPDATE dbo.users SET private_channel_settings=@s WHERE id=@u", ("s", settings.ToJsonString()), ("u", r.User));
        var entry = GatewayGuildSettings.Entry(settings, null);
        r.Emit([r.User], "USER_GUILD_SETTINGS_UPDATE", entry);
        return entry;
    }

    // Extracted from GuildMemberSettings.MemberSettings so the bulk route can reuse the exact same merge.
    internal static async Task<JsonNode> ApplyMemberSettings(GuildRequest r, long gid, JsonElement patch)
    {
        var raw = await r.Db.Scalar("SELECT settings FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) as string ?? throw GuildError.Member();
        var settings = JsonNode.Parse(raw)?.AsObject() ?? new JsonObject();
        foreach (var p in patch.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "channel_overrides":
                    if (v.ValueKind == JsonValueKind.Null) { settings[p.Name] = null; break; }
                    if (v.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(p.Name);
                    var overrides = settings[p.Name] as JsonObject ?? new JsonObject();
                    foreach (var c in v.EnumerateObject())
                    {
                        long id = Id(c.Name, "channel_id");
                        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE guild_id=@g AND id=@c", ("g", gid), ("c", id)) == null) throw GuildError.Channel();
                        if ((await ChannelAccess.BitsAsync(r.Db, r.User, id) & GuildPerm.View) == 0) throw GuildError.NotMember();
                        Only(c.Value, "message_notifications", "muted", "channel_id", "mute_config", "collapsed", "flags");
                        var item = overrides[c.Name] as JsonObject ?? new JsonObject { ["message_notifications"] = 3, ["mute_config"] = null, ["muted"] = false, ["collapsed"] = false, ["flags"] = 0 };
                        foreach (var field in c.Value.EnumerateObject())
                        {
                            switch (field.Name)
                            {
                                case "channel_id": if (field.Value.ValueKind != JsonValueKind.Null && Id(field.Value, "channel_id") != id) throw GuildError.Invalid("channel_id"); break;
                                case "mute_config": ValidateMuteConfig(field.Value); break;
                                case "muted": case "collapsed": Bool(field.Value, field.Name); break;
                                default: Number(field.Value, field.Name, 0, int.MaxValue); break;
                            }
                            item[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                        }
                        item["channel_id"] = Snow(id);
                        overrides[c.Name] = item;
                    }
                    settings[p.Name] = overrides;
                    continue;
                case "mute_config": ValidateMuteConfig(v); break;
                case "message_notifications": case "notify_highlights": case "flags": case "version": Number(v, p.Name, 0, int.MaxValue); break;
                default: if (p.Name is "mobile_push" or "muted" or "suppress_everyone" or "suppress_roles" or "mute_scheduled_events" or "hide_muted_channels") Bool(v, p.Name); break;
            }
            settings[p.Name] = JsonNode.Parse(v.GetRawText());
        }
        // Upstream bumps version on every settings write and emits USER_GUILD_SETTINGS_UPDATE.
        settings["version"] = (settings["version"] is JsonValue version && version.TryGetValue<int>(out var current) ? current : 0) + 1;
        settings["guild_id"] = Snow(gid);
        await r.Db.Write("UPDATE dbo.members SET settings=@s WHERE guild_id=@g AND id=@u", ("s", settings.ToJsonString()), ("g", gid), ("u", r.User));
        r.Emit([r.User], "USER_GUILD_SETTINGS_UPDATE", settings);
        // userGuildSettingsEntry: channel_overrides as a list, each carrying its channel_id.
        var entry = JsonNode.Parse(settings.ToJsonString())!.AsObject();
        var list = new JsonArray();
        if (settings["channel_overrides"] is JsonObject channelOverrides)
            foreach (var channel in channelOverrides) list.Add(JsonNode.Parse(channel.Value!.ToJsonString()));
        entry["channel_overrides"] = list;
        return entry;
    }

    // ---- clan tag (users/@me/clan.ts) ----------------------------------------------------------------------

    private static async Task<IResult> Clan(GuildRequest r)
    {
        var body = await r.Body();
        Only(body, "identity_guild_id", "identity_enabled");
        string? guildId = body.TryGetProperty("identity_guild_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        bool enabled = body.TryGetProperty("identity_enabled", out var e) && e.ValueKind == JsonValueKind.True;
        JsonObject primary;
        if (guildId == null || !enabled)
            primary = new JsonObject { ["identity_guild_id"] = guildId, ["identity_enabled"] = false, ["tag"] = null, ["badge"] = null };
        else
        {
            long gid = Id(id, "identity_guild_id");
            if (await ChannelAccess.GuildAsync(r.Db, r.User, gid) == null) throw GuildError.NotMember();
            var profile = (await r.Db.Rows("SELECT tag,badge_hash FROM (SELECT tag,JSON_VALUE(discovery_metadata,'$._badge_hash') badge_hash FROM dbo.guild_misc_profiles WHERE guild_id=@g) p", ("g", gid))).FirstOrDefault();
            if (profile?["tag"] is not string tag || tag.Length == 0) throw new GuildError(400, 0, "This server does not have a server tag");
            primary = new JsonObject { ["identity_guild_id"] = Snow(gid), ["identity_enabled"] = true, ["tag"] = tag, ["badge"] = profile["badge_hash"] is string hash && hash.Length > 0 ? hash : null };
        }
        // discord-oss clan.ts answers user.toPrivateUser(); read that projection before the write and
        // patch in the primary_guild value this request just computed.
        var user = await EfAccountReads.User(r.Http, r.User, true, r.Http.RequestAborted) ?? throw GuildError.Member();
        user["primary_guild"] = primary;
        await r.Db.Write("UPDATE dbo.users SET primary_guild=@p WHERE id=@u", ("p", primary.ToJsonString()), ("u", r.User));
        r.Emit([r.User], "USER_UPDATE", user);
        return Results.Json(user);
    }

    // ---- read-state ack (guilds/#guild_id/ack.ts) ----------------------------------------------------------

    private static async Task<IResult> Ack(GuildRequest r)
    {
        // Upstream: Member.IsInGuildOrFail(user, guild) then 204; the type/entity path values are opaque.
        await r.Authority(r.Guild);
        return Results.NoContent();
    }

    private static async Task<IResult> MigrateCommandScope(GuildRequest r)
    {
        // Upstream route({ permission: "MANAGE_GUILD" }) then a fixed empty list: there is no command scope to migrate.
        await r.Authority(r.Guild, GuildPerm.Guild);
        return Results.Json(new { integration_ids_with_app_commands = Array.Empty<string>() });
    }

    // ---- role connection configuration (roles/#role_id/connections/configuration.ts) -------------------------

    // Upstream keeps no storage: GET answers [] and PUT echoes the body. This port stores the array on the
    // role (tags.connection_configuration, 0021's JSON side-field convention) so GET can return it.
    private static async Task<IResult> RoleConnectionConfiguration(GuildRequest r)
    {
        long gid = r.Guild, id = r.Id("roleId");
        await r.Authority(gid, HttpMethods.IsPut(r.Http.Request.Method) ? GuildPerm.Roles : 0);
        await RoleRow(r, gid, id);
        if (HttpMethods.IsPut(r.Http.Request.Method))
        {
            var body = await r.Body(JsonValueKind.Array);
            await r.Db.Write("UPDATE dbo.roles SET tags=JSON_MODIFY(COALESCE(tags,N'{}'),'$.connection_configuration',JSON_QUERY(@json)) WHERE guild_id=@g AND id=@id",
                ("g", gid), ("id", id), ("json", body.GetRawText()));
        }
        string? tags = await r.Db.Scalar("SELECT tags FROM dbo.roles WHERE guild_id=@g AND id=@id", ("g", gid), ("id", id)) as string;
        var configuration = tags != null && JsonNode.Parse(tags) is JsonObject obj && obj["connection_configuration"] is JsonArray stored ? stored.DeepClone() : new JsonArray();
        return Results.Json(configuration);
    }
}

public static partial class AccountEndpoints
{
    // Shared image pipeline for guild-owned CDN categories (upstream handleFile): validate with the
    // profile-image rules, persist through MediaStore and return the content hash the row stores.
    internal static async Task<string> SaveGuildImage(HttpContext http, string category, long id, JsonElement value, CancellationToken ct)
    {
        // AccountError is private to this partial: translate it to the guild module's error shape here.
        try
        {
            var image = await DecodeProfileImage(http, "avatar", value);
            var services = http.RequestServices;
            var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>().ContentRootPath);
            await store.Write($"{category}/{id}/{image.Hash}", image.Bytes, ct);
            return image.Hash;
        }
        catch (AccountError) { throw GuildError.Invalid("image"); }
    }
}