// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using Spacebar.Server.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapInvites(RouteGroupBuilder api)
    {
        const string code = "/invites/{code}", channel = "/channels/{channel_id:long}/invites", guild = "/guilds/{guild_id:long}";
        Route(api,"GET",code,GetInvite,anonymous:true);
        MapGames(api);
        Route(api,"POST",code,JoinInvite);
        Route(api,"DELETE",code,DeleteInvite);
        Route(api,"GET",channel,r => ListInvites(r,true));
        Route(api,"POST",channel,CreateInvite);
        Route(api,"GET",guild + "/invites",r => ListInvites(r,false));
        Route(api,"GET",guild + "/vanity-url",r => Vanity(r,false));
        Route(api,"PATCH",guild + "/vanity-url",r => Vanity(r,true));
        MapInviteTargetUsers(api);
    }

    // discord-oss Permissions.assertMfa through the central guild helper.
    private static Task RequireGuildMfa(Request r, long guild, ulong permission) =>
        GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), guild, r.User, permission, r.Ct);

    private const string PartialUserJson = """
        SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
               JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
        """;
    private const string InviteFields = """
        SELECT i.code,0 type,i.guild_id,i.flags,i.expires_at,g.member_count approximate_member_count,g.presence_count approximate_presence_count,
          CAST(1 AS bit) is_nickname_changeable,CAST(1 AS bit) new_member,CAST(0 AS bit) show_verification_form,
          JSON_QUERY((SELECT CONVERT(varchar(20),r.id) id,r.name,r.position,r.color,JSON_QUERY(r.colors) colors,r.icon,r.unicode_emoji
           FROM dbo.roles r WHERE r.guild_id=i.guild_id AND r.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(i.role_ids))
           ORDER BY r.position DESC FOR JSON PATH,INCLUDE_NULL_VALUES)) roles,
          (SELECT CONVERT(varchar(20),c.id) id,CONVERT(varchar(20),c.guild_id) guild_id,c.type,c.name,c.topic,c.nsfw,CONVERT(varchar(20),c.parent_id) parent_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) channel,
          (SELECT CONVERT(varchar(20),g.id) id,g.name,g.icon,g.description,g.banner,g.splash,COALESCE(g.verification_level,0) verification_level,
           JSON_QUERY(g.features) features,g.vanity_url_code,g.premium_subscription_count,COALESCE(g.premium_tier,0) premium_tier,g.nsfw,COALESCE(g.nsfw_level,0) nsfw_level
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) guild,
          (SELECT CONVERT(varchar(20),g.id) id,g.name,g.icon icon_hash,g.member_count,g.presence_count online_count,COALESCE(g.description,'') description,
           JSON_QUERY(COALESCE((SELECT p.game_application_ids FROM dbo.guild_misc_profiles p WHERE p.guild_id=g.id),'[]')) game_application_ids,
           JSON_QUERY('{}') game_activity,NULL tag,NULL badge,'' badge_color_primary,'' badge_color_secondary,'' badge_hash,
           JSON_QUERY('[]') traits,JSON_QUERY(g.features) features,1 visibility,g.discovery_splash custom_banner_hash,g.premium_subscription_count,g.premium_tier,NULL banner_hash
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) profile,
        """ + "(" + PartialUserJson + " FROM dbo.users u WHERE u.id=i.inviter_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) inviter " +
        "FROM dbo.invites i JOIN dbo.guilds g ON g.id=i.guild_id JOIN dbo.channels c ON c.id=i.channel_id AND c.guild_id=g.id ";
    private const string ActiveInvite = "(i.max_age=0 OR i.expires_at IS NULL OR i.expires_at>SYSUTCDATETIME()) AND (i.max_uses=0 OR i.uses<i.max_uses)";
    // Same predicate without the table alias, for callers probing dbo.invites directly (GuildExtras member-verification).
    internal const string ActiveInviteSql = "(max_age=0 OR expires_at IS NULL OR expires_at>SYSUTCDATETIME()) AND (max_uses=0 OR uses<max_uses)";
    private static async Task<Dictionary<string,object?>> PublicInvite(Request r,string code) =>
        (await r.Rows(InviteFields + " WHERE i.code=@code AND " + ActiveInvite,("code",code))).SingleOrDefault() ?? throw Missing(10006,"Invite");

    // GET /invites/{code}: guild, group DM (type 1) and friend (type 2) invites. Shapes and
    // gating follow pages/resources/invite.mdx: with_counts/with_permissions gate the count and
    // nickname fields, new_member/show_verification_form are Accept-Invite-only, and the guild
    // scheduled event / activity / games are attached when requested.
    private static async Task<IResult> GetInvite(Request r)
    {
        string code = r.Param("code");
        var raw = await InviteRow(r, code);
        if (raw != null)
        {
            // InviteRow resolves an uppercase vanity code to its lowercase row.
            code = raw["code"] as string ?? code;
            if (raw["guild_id"] is string guildText)
            {
                long guild = ParseId(guildText, "guild_id");
                var invite = await PublicInvite(r, code);
                bool withCounts = r.Query("with_counts") == "true", withPermissions = r.Query("with_permissions") == "true";
                // ^1: counts only with with_counts; ^3: is_nickname_changeable only with with_permissions;
                // ^2 new_member/show_verification_form only on Accept Invite.
                if (!withCounts) { invite.Remove("approximate_member_count"); invite.Remove("approximate_presence_count"); }
                invite.Remove("new_member");
                invite.Remove("show_verification_form");
                if (withPermissions) invite["is_nickname_changeable"] = await NicknameChangeable(r, guild);
                else invite.Remove("is_nickname_changeable");
                if (raw["target_user_type"] is int targetType) invite["target_type"] = targetType;
                if (raw["target_user_id"] is string targetUser) invite["target_user"] = await InvitePartialUser(r, ParseId(targetUser, "target_user_id"));
                if (r.Query("guild_scheduled_event_id") is string eventText
                    && long.TryParse(eventText, NumberStyles.None, CultureInfo.InvariantCulture, out long eventId) && eventId > 0)
                    await AttachScheduledEvent(r, invite, guild, eventId);
                // Same activity contract as before: only for "true" on a guild invite.
                if (r.Query("with_activity") == "true") invite["activity"] = await InviteActivity(r, guild, code);
                // with_games: the guild profile carries the resolved games only when asked for.
                if (r.Query("with_games") == "true") await AttachGames(r, invite);
                return Results.Json(invite);
            }
            var group = await GroupInviteDocument(r, code, raw, withRecipients: r.Query("with_counts") == "true");
            if (r.Query("with_counts") == "true"
                && group["channel"] is Dictionary<string, object?> groupChannel
                && groupChannel["recipients"] is List<Dictionary<string, object?>> groupRecipients)
                group["approximate_member_count"] = groupRecipients.Count;
            return Results.Json(group);
        }
        var friend = await ActiveFriendInvite(r, code);
        if (friend != null)
        {
            return Results.Json(new Dictionary<string, object?>
            {
                ["code"] = code, ["type"] = 2, ["channel"] = null,
                ["inviter"] = await InvitePartialUser(r, ParseId(friend["user_id"] as string, "user_id")),
                ["flags"] = 0, ["expires_at"] = friend["expires_at"]
            });
        }
        throw Missing(10006, "Invite");
    }

    // discovery.mdx Guild Profile games: resolved from game_application_ids through the detectable
    // catalog. The partial game only carries id, name, icon_hash and media (no activity fields).
    private static async Task AttachGames(Request r, Dictionary<string, object?> invite)
    {
        if (invite.GetValueOrDefault("profile") is not JsonElement element || element.ValueKind != JsonValueKind.Object) return;
        var profile = JsonSerializer.Deserialize<Dictionary<string, object?>>(element.GetRawText()) ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        string[] ids = profile.GetValueOrDefault("game_application_ids") is JsonElement list && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];
        var index = await GameCatalog.LoadAsync(r);
        string cdn = r.Http.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/');
        profile["games"] = ids.Where(index.ById.ContainsKey).Select(id => PartialGame(index.ById[id], cdn)).ToArray();
        invite["profile"] = profile;
    }

    private static Dictionary<string, object?> PartialGame(GameCatalog.DetectableGame game, string cdn)
    {
        var full = GameCatalog.ToGame(game, cdn);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = full["id"], ["name"] = full["name"], ["icon_hash"] = full["icon"], ["media"] = full["media"]
        };
    }

    // discord-oss e9d908f3 src/api/util/utility/inviteActivity.ts. Counts DEFAULT (0) and REPLY (19)
    // messages, flag bit 64 excluded, in public non-NSFW guild text channels over the last 7 days.
    // hours is UTC hour-of-day (24), days is UTC day-of-week (7, Sunday = 0). Null when nothing matches.
    private const long SnowflakeEpoch = 1420070400000;
    private const int FriendInviteMaxAgeSeconds = 7 * 24 * 60 * 60;
    private static async Task<object?> InviteActivity(Request r, long guild, string code)
    {
        // EF twins of the @everyone role probe and the guild-text channel scan. Both are single-table
        // reads; Bound shares the request connection (GetInvite holds no transaction). The channel rows
        // keep AccountSql.Row's shape: id as an invariant string, permission_overwrites as a JsonElement.
        await using var activity = EfCommunityReads.Bound(r.Db, r.Tx);
        string? permissions = await activity.Roles.AsNoTracking()
            .Where(role => role.GuildId == guild && role.Id == guild).Select(role => role.Permissions).FirstOrDefaultAsync(r.Ct);
        if (permissions is not string || !ulong.TryParse(permissions, NumberStyles.Integer, CultureInfo.InvariantCulture, out var everyone)) return null;
        var channelRows = await activity.Channels.AsNoTracking()
            .Where(c => c.GuildId == guild && c.Type == 0)
            .Select(c => new { c.Id, c.Nsfw, c.PermissionOverwrites }).ToListAsync(r.Ct);
        var channels = channelRows.Select(c => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = c.Id.ToString(CultureInfo.InvariantCulture),
            ["nsfw"] = c.Nsfw,
            ["permission_overwrites"] = c.PermissionOverwrites is string json ? JsonSerializer.Deserialize<JsonElement>(json) : null
        }).ToList();
        var visible = channels.Where(channel => !Equals(channel["nsfw"], true) && EveryoneCanRead(channel["permission_overwrites"], guild, everyone))
            .Select(channel => Convert.ToInt64(channel["id"], CultureInfo.InvariantCulture)).ToArray();
        if (visible.Length == 0) return null;
        long floor = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 7L * 24 * 3_600_000 - SnowflakeEpoch) << 22;
        var rows = await r.Rows("""
            SELECT ((id / 4194304) + @epoch) / 3600000 AS hour, COUNT(*) AS n
            FROM dbo.messages
            WHERE guild_id=@g AND id>=@floor AND channel_id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@channels))
              AND type IN (0,19) AND (flags & 64)=0
            GROUP BY ((id / 4194304) + @epoch) / 3600000
            """, ("g", guild), ("floor", floor), ("channels", JsonSerializer.Serialize(visible.Select(id => id.ToString(CultureInfo.InvariantCulture)))), ("epoch", SnowflakeEpoch));
        if (rows.Count == 0) return null;
        var hours = new int[24];
        var days = new int[7];
        foreach (var row in rows)
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(row["hour"], CultureInfo.InvariantCulture) * 3_600_000);
            int count = Convert.ToInt32(row["n"], CultureInfo.InvariantCulture);
            hours[date.UtcDateTime.Hour] += count;
            days[(int)date.UtcDateTime.DayOfWeek] += count;
        }
        var created = DateTimeOffset.FromUnixTimeMilliseconds((guild >> 22) + SnowflakeEpoch).UtcDateTime;
        return new Dictionary<string, object?>
        {
            ["hours"] = hours, ["days"] = days,
            ["created_at"] = created.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["default_view"] = SHA256.HashData(Encoding.UTF8.GetBytes(code))[0] < 128 ? "chart" : "summary",
        };
    }

    // discord-oss Permissions.channelPermission for the @everyone role only: (base & ~deny) | allow.
    private static bool EveryoneCanRead(object? overwrites, long guild, ulong everyone)
    {
        const ulong needed = GuildPerm.View | GuildPerm.History;
        if (overwrites is JsonElement list && list.ValueKind == JsonValueKind.Array)
            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var id) || id.GetString() != guild.ToString(CultureInfo.InvariantCulture)) continue;
                if (entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() != 0) continue;
                ulong allow = Bits(entry, "allow"), deny = Bits(entry, "deny");
                everyone = (everyone & ~deny) | allow;
            }
        return (everyone & needed) == needed;
    }

    private static ulong Bits(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && ulong.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bits) ? bits : 0;

    private static async Task<IResult> ListInvites(Request r,bool byChannel)
    {
        if (byChannel)
        {
            long channel = r.Key("channel_id");
            await r.ChannelPermission(channel,ManageChannels);
            // discord-oss: a group DM lists its own live invites (recipients hydrated), no guild join.
            // EF twin of SELECT 1 FROM dbo.channels WHERE id=@c AND type=3 AND guild_id IS NULL (existence only).
            if (await EfCommunityReads.Bound(r.Db, r.Tx).Channels.AsNoTracking().AnyAsync(c => c.Id == channel && c.Type == 3 && c.GuildId == null, r.Ct))
                return Results.Json(await r.Rows("""
                    SELECT i.code,0 type,i.channel_id,i.inviter_id,i.created_at,i.expires_at,i.temporary,i.uses,i.max_uses,i.max_age,i.flags,
                      (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot FROM dbo.users u WHERE u.id=i.inviter_id
                       FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) inviter,
                      (SELECT CONVERT(varchar(20),c.id) id,c.type,c.name,c.icon,
                         (SELECT u.id,u.username,u.discriminator,u.avatar FROM dbo.recipients r JOIN dbo.users u ON u.id=r.user_id WHERE r.channel_id=c.id AND r.closed=0 FOR JSON PATH) recipients
                       FROM dbo.channels c WHERE c.id=i.channel_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) channel
                                        FROM dbo.invites i WHERE i.channel_id=@c AND
                    """ + ActiveInvite,("c",channel)));
            return Results.Json(await r.Rows(InviteFields + " WHERE i.channel_id=@c AND " + ActiveInvite,("c",channel)));
        }
        await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        await RequireGuildMfa(r, r.Guild, GuildPerm.Guild);
        await r.Execute("DELETE i FROM dbo.invites i WHERE i.guild_id=@g AND NOT (" + ActiveInvite + ")",("g",r.Guild));
        var rows = await r.Rows(InviteFields + " WHERE i.guild_id=@g",("g",r.Guild));
        await r.Commit();
        return Results.Json(rows);
    }

    private static async Task<IResult> CreateInvite(Request r)
    {
        long channel = r.Key("channel_id");
        var body = await r.Body(true);
        // discord-oss channels/#channel_id/invites.ts: a group DM invite is an 8-character code, never
        // temporary, 1..604800 seconds (default 86400) and only for a channel the caller is in.
        var target = (await EfCommunityReads.Bound(r.Db, r.Tx).Channels.Where(c => c.Id == channel)
            .Select(c => new { c.Type, c.GuildId }).FirstOrDefaultAsync(r.Ct)) ?? throw Missing(10003, "Channel");
        if (target.Type == 3)
        {
            // EF twin of SELECT 1 FROM dbo.recipients WHERE channel_id=@c AND user_id=@u AND closed=0.
            if (!await EfCommunityReads.Bound(r.Db, r.Tx).Recipients.AsNoTracking().AnyAsync(x => x.ChannelId == channel && x.UserId == r.User && !x.Closed, r.Ct)) throw Missing(10003, "Channel");
            await r.Begin();
            await r.Right(15);
            int groupAge = Math.Clamp(Number(body, "max_age", 86400, 0, int.MaxValue), 1, 604800);
            string groupCode;
            do { groupCode = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 8); }
            while (await r.Scalar("SELECT 1 FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code", ("code", groupCode)) != null);
            await r.Execute("""
                INSERT dbo.invites (code,temporary,uses,max_uses,max_age,created_at,expires_at,channel_id,inviter_id,flags)
                VALUES (@code,0,0,0,@age,SYSUTCDATETIME(),DATEADD(second,@age,SYSUTCDATETIME()),@c,@u,0)
                """, ("code", groupCode), ("age", groupAge), ("c", channel), ("u", r.User));
            var groupInvite = (await r.Rows("""
                SELECT i.code,0 type,i.channel_id,i.inviter_id,i.created_at,i.expires_at,i.temporary,i.uses,i.max_uses,i.max_age,i.flags,
                  (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot FROM dbo.users u WHERE u.id=i.inviter_id
                   FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) inviter,
                  (SELECT CONVERT(varchar(20),c.id) id,CONVERT(varchar(20),c.guild_id) guild_id,c.type,c.name,c.icon,c.topic,c.nsfw,
                     (SELECT u.id,u.username,u.discriminator,u.avatar FROM dbo.recipients r JOIN dbo.users u ON u.id=r.user_id WHERE r.channel_id=c.id AND r.closed=0 FOR JSON PATH) recipients
                   FROM dbo.channels c WHERE c.id=i.channel_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) channel
                FROM dbo.invites i WHERE i.code=@code
                """, ("code", groupCode))).Single();
            await r.Commit();
            return Results.Json(groupInvite, statusCode: 201);
        }
        if (target.Type == 4 || target.Type is 10 or 11 or 12 || target.Type == 1) throw new Failure(400, 50013, "Cannot execute action on this channel type");
        if (target.GuildId == null) throw new Failure(404, 0, "This channel doesn't exist");
        // Upstream defaults: max_age 86400, temporary false; max_uses 0 when unset.
        int age = Number(body, "max_age", 86400, 0, int.MaxValue), max = Number(body, "max_uses", 0, 0, int.MaxValue), flags = Number(body, "flags", 0, 0, int.MaxValue);
        bool temporary = Bool(body, "temporary", false);
        string[] roleIds = body.TryGetProperty("role_ids", out _) ? IdArray(body, "role_ids", 250) : [];
        await r.Begin();
        await r.Right(15);
        await r.ChannelPermission(channel, 1);
        // (body.flags & 8) marks an "apply-bypass" invite and needs KICK_MEMBERS upstream.
        if ((flags & 8) != 0) { await r.ChannelPermission(channel, Kick); await RequireGuildMfa(r, target.GuildId!.Value, GuildPerm.Kick); }
        // EF twin of the guild probe (SELECT guild_id FROM dbo.channels WHERE id=@c);
        // the UPDLOCK code-uniqueness loop and the invite INSERT with SYSUTCDATETIME()/DATEADD
        // expiry stay raw (clock-time boundary + OUTPUT projection).
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        long guild = await ctx.Channels.Where(c => c.Id == channel).Select(c => c.GuildId).FirstOrDefaultAsync(r.Ct)
            ?? throw Missing(10003, "Channel");
        await ValidateInviteRoles(r,guild,roleIds);
        string code;
        do { code = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",6); }
        while (await r.Scalar("SELECT 1 FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code",("code",code)) != null);
        var raw = (await r.Rows("""
            INSERT dbo.invites (code,temporary,uses,max_uses,max_age,created_at,expires_at,guild_id,channel_id,inviter_id,flags,role_ids)
            OUTPUT inserted.code,inserted.guild_id,inserted.channel_id,inserted.created_at,inserted.expires_at,inserted.temporary,inserted.uses,inserted.max_uses,inserted.max_age
            VALUES (@code,@temp,0,@max,@age,SYSUTCDATETIME(),CASE WHEN @age=0 THEN NULL ELSE DATEADD(second,@age,SYSUTCDATETIME()) END,@g,@c,@u,@flags,@roles)
            """,("code",code),("temp",temporary),("max",max),("age",age),("g",guild),("c",channel),("u",r.User),("flags",flags),
            ("roles",JsonSerializer.Serialize(roleIds)))).Single();
        var invite = await PublicInvite(r,code);
        // Create returns the metadata invite plus the caller's own limits (toMetadataJSON).
        // PublicInvite omits them; the INSERT OUTPUT row has the stored values.
        invite["uses"] = raw["uses"];
        invite["max_uses"] = raw["max_uses"];
        invite["max_age"] = raw["max_age"];
        invite["temporary"] = raw["temporary"];
        invite["created_at"] = raw["created_at"];
        raw["type"]=0;
        raw["role_ids"]=roleIds;
        raw["inviter"]=invite["inviter"];
        await r.Audit(guild,null,40,changes:new[] { new { key="code",new_value=code } });
        await r.Commit();
        await r.Publish(guild,"INVITE_CREATE",raw,ManageChannels,channel);
        return Results.Json(invite,statusCode:201);
    }
    private const string RawInvite = "SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,target_user_id,target_user_type,vanity_url,flags,role_ids FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code";

    // Invite roles must sit in the guild, unmanaged, not @everyone and below the creator's highest role.
    private static async Task ValidateInviteRoles(Request r,long guild,string[] ids)
    {
        if (ids.Length == 0) return;
        // discord-oss authorizeInviteRoles calls getRoleAuthority, which requires MANAGE_ROLES.
        await r.GuildPermission(guild, (long)GuildPerm.Roles);
        // EF twins of the highest-role probe (members JOIN member_roles JOIN roles) and the
        // managed/position role scan; the OPENJSON id expansion collapses to an in-memory
        // Contains with identical semantics (unknown ids simply miss).
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        long highest = await ctx.Members.Where(m => m.GuildId == guild && m.Id == r.User)
            .Join(ctx.MemberRoles, m => m.Index, mr => mr.Index, (m, mr) => mr.RoleId)
            .Join(ctx.Roles, rid => rid, rr => rr.Id, (rid, rr) => (long?)rr.Position)
            .DefaultIfEmpty()
            .MaxAsync(r.Ct) ?? 0;
        // Parsed outside the query: an `out var` TryParse cannot appear inside an
        // expression tree that EF must translate to SQL.
        var wantedIds = ids.Select(v => long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
        var rows = await ctx.Roles
            .Where(rr => rr.GuildId == guild && wantedIds.Contains(rr.Id))
            .Select(rr => new { rr.Id, rr.Managed, rr.Position })
            .ToListAsync(r.Ct);
        if (rows.Count != ids.Length) throw Invalid("Unknown role in role_ids");
        foreach (var row in rows)
        {
            // Same typed comparisons as the raw scan (boxed bool/string/int cells before).
            if (row.Managed || row.Id == guild || row.Position >= highest) throw Invalid("Invalid role in role_ids");
        }
    }
    // DELETE /invites/{code}: returns the invite metadata object (not { invite }), and covers
    // group DM and friend invites as well as guild invites.
    private static async Task<IResult> DeleteInvite(Request r)
    {
        string code = r.Param("code");
        await r.Begin();
        var raw = (await r.Rows(RawInvite, ("code", code))).SingleOrDefault();
        if (raw == null) return await DeleteFriendInvite(r, code);
        if (raw["guild_id"] is not string guildText)
        {
            // Group DM invite: only a recipient may revoke it (discord-oss invites/index.ts).
            long group = ParseId(raw["channel_id"] as string, "channel_id");
            await using (var ctx = EfCommunityReads.Bound(r.Db, r.Tx))
                if (!await ctx.Recipients.AsNoTracking().AnyAsync(x => x.ChannelId == group && x.UserId == r.User, r.Ct))
                    throw Missing(10006, "Invite");
            var groupInvite = await GroupInviteDocument(r, code, raw, withRecipients: true);
            AddMetadata(groupInvite, raw);
            await r.Execute("DELETE FROM dbo.invites WHERE code=@code", ("code", code));
            await r.Commit();
            return Results.Json(groupInvite);
        }
        long guild = ParseId(guildText, "guild_id"), channel = ParseId(raw["channel_id"] as string, "channel_id");
        if (!await r.HasGuild(guild, r.User, ManageGuild)) await r.ChannelPermission(channel, ManageChannels);
        // discord-oss invites/index.ts DELETE: assertMfa("MANAGE_GUILD") after the OR check.
        await RequireGuildMfa(r, guild, GuildPerm.Guild);
        var invite = await PublicInvite(r, code);
        invite.Remove("new_member");
        invite.Remove("show_verification_form");
        invite.Remove("is_nickname_changeable");
        AddMetadata(invite, raw);
        await using (var del = EfCommunityReads.Bound(r.Db, r.Tx))
            await del.Invites.Where(i => i.Code == code).ExecuteDeleteAsync(r.Ct);
        await r.Audit(guild, null, 42, changes: new[] { new { key = "code", old_value = code } });
        await r.Commit();
        await r.Publish(guild, "INVITE_DELETE", new { guild_id = Id(guild), channel_id = Id(channel), code }, ManageChannels, channel);
        return Results.Json(invite);
    }

    private static async Task<IResult> JoinInvite(Request r)
    {
        string code = r.Param("code");
        await r.Begin();
        await r.Right(43);
        var raw = (await r.Rows(RawInvite,("code",code))).SingleOrDefault() ?? throw Missing(10006,"Invite");
        // Invite.joinGuild / joinGroupDm both delete an expired/exhausted invite first.
        if (InviteExpired(raw))
        {
            await EfCommunityReads.Bound(r.Db, r.Tx).Invites.Where(i => i.Code == code).ExecuteDeleteAsync(r.Ct);
            throw Missing(10006,"Invite");
        }
        // discord-oss invites/index.ts joinGroupDm: seat the caller as a recipient (cap enforced),
        // send the RECIPIENT_ADD system message authored by the inviter and answer the public
        // invite JSON. An existing closed recipient row is only reopened.
        if (raw["guild_id"] == null)
        {
            long group = ParseId(raw["channel_id"] as string,"channel_id");
            bool newMember = false, reopened = false;
            int recipientCount;
            await using (var groupCtx = EfCommunityReads.Bound(r.Db, r.Tx))
            {
                if (!await groupCtx.Channels.AsNoTracking().AnyAsync(c => c.Id == group && c.Type == 3, r.Ct)) throw Missing(10006,"Invite");
                var existing = await groupCtx.Recipients.FirstOrDefaultAsync(x => x.ChannelId == group && x.UserId == r.User, r.Ct);
                if (existing == null)
                {
                    int limit = await r.Setting("limits_channel_maxGroupDmRecipients", 25);
                    if (await groupCtx.Recipients.CountAsync(x => x.ChannelId == group, r.Ct) >= limit)
                        throw new Failure(400, 30004, $"Maximum number of recipients reached ({limit})");
                    groupCtx.Recipients.Add(new Data.Entities.Recipient { Id = r.Next(), ChannelId = group, UserId = r.User, Closed = false });
                    await groupCtx.SaveChangesAsync(r.Ct);
                    await groupCtx.Invites.Where(i => i.Code == code).ExecuteUpdateAsync(s => s.SetProperty(i => i.Uses, i => i.Uses + 1), r.Ct);
                    newMember = true;
                }
                else if (existing.Closed)
                {
                    existing.Closed = false;
                    await groupCtx.SaveChangesAsync(r.Ct);
                    reopened = true;
                }
                recipientCount = await groupCtx.Recipients.CountAsync(x => x.ChannelId == group, r.Ct);
            }
            await r.Commit();
            // Post-commit reads. CONVERT(varchar(20), id) and the long owner_id both become invariant strings.
            var joinedRow = await EfCommunityReads.Bound(r.Db).Channels.AsNoTracking().Where(c => c.Id == group)
                .Select(c => new { c.Id, c.Type, c.Name, c.Icon, c.OwnerId, c.Flags }).SingleAsync(r.Ct);
            var joined = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = joinedRow.Id.ToString(CultureInfo.InvariantCulture),
                ["type"] = joinedRow.Type,
                ["name"] = joinedRow.Name,
                ["icon"] = joinedRow.Icon,
                ["owner_id"] = joinedRow.OwnerId.HasValue ? joinedRow.OwnerId.Value.ToString(CultureInfo.InvariantCulture) : null,
                ["flags"] = joinedRow.Flags
            };
            var recipients = await r.Rows("SELECT u.id,u.username,u.discriminator,u.avatar FROM dbo.recipients r JOIN dbo.users u ON u.id=r.user_id WHERE r.channel_id=@c AND r.closed=0 ORDER BY r.id FOR JSON PATH",("c",group));
            var recipientIds = await EfCommunityReads.Bound(r.Db).Recipients.AsNoTracking()
                .Where(x => x.ChannelId == group && !x.Closed).OrderBy(x => x.Id).Select(x => x.UserId).ToListAsync(r.Ct);
            joined["recipients"]=recipients.Count==1 && recipients[0].Count==0 ? new List<Dictionary<string,object?>>() : recipients;
            if (newMember || reopened)
            {
                var joiner = (await EfCommunityReads.PublicUser(EfCommunityReads.Bound(r.Db), r.User, r.Ct))!;
                if (newMember) foreach (long recipient in recipientIds) r.Events.PublishToUser(recipient,"CHANNEL_RECIPIENT_ADD",new { channel_id=Id(group),user=joiner });
                r.Events.PublishToUser(r.User,"CHANNEL_CREATE",joined);
            }
            if (newMember)
            {
                long? inviter = raw["inviter_id"] is long inv ? inv : null;
                await GroupDmSystemMessage(r, group, 1, "", [r.User], inviter);
            }
            var groupInvite = (await r.Rows("""
                SELECT i.code,1 type,i.flags,i.expires_at,
                  (SELECT CONVERT(varchar(20),c.id) id,c.type,c.name,c.icon,
                     (SELECT CONVERT(varchar(20),u.id) id,u.username,JSON_VALUE(u.data,'$.global_name') global_name,u.avatar
                      FROM dbo.recipients r JOIN dbo.users u ON u.id=r.user_id WHERE r.channel_id=c.id ORDER BY r.id FOR JSON PATH) recipients
                   FROM dbo.channels c WHERE c.id=i.channel_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) channel,
                  (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot FROM dbo.users u WHERE u.id=i.inviter_id
                   FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) inviter
                FROM dbo.invites i WHERE i.code=@code
                """, ("code", code))).Single();
            groupInvite["approximate_member_count"] = recipientCount;
            groupInvite["new_member"] = newMember;
            return Results.Json(groupInvite);
        }
        long guild = ParseId(raw["guild_id"] as string,"guild_id");
        var invite = await PublicInvite(r,code);
        var features = ((JsonElement)invite["guild"]!).GetProperty("features").EnumerateArray().Select(f => f.GetString()).ToHashSet();
        if (features.Contains("INVITES_DISABLED")) throw new Failure(403,0,"Sorry, this guild has joins closed.");
        // EF twin of SELECT PublicUserFields FROM dbo.users WHERE id=@u, inside the join transaction.
        var user = (await EfCommunityReads.PublicUser(EfCommunityReads.Bound(r.Db, r.Tx), r.User, r.Ct))!;
        long flags = Convert.ToInt64(user["public_flags"]);
        if ((flags & (1L << 44)) != 0) throw Missing(10006,"Invite");
        if (features.Contains("INTERNAL_EMPLOYEE_ONLY") && (flags & 1)==0) throw new Failure(401,0,"Only intended for the staff of this instance.");
        if (Equals(user["bot"],true) && !await r.Setting("user_botsCanUseInvites",false)) throw new Failure(403,20001,"Bots cannot use this endpoint");
        // EF twin of SELECT 1 FROM dbo.bans WHERE guild_id=@g AND (user_id=@u OR ip=@ip). A null client
        // address must not match a stored NULL ip: raw equality is unknown under ANSI nulls, so the ip
        // comparison is only emitted when the address is present.
        string? ip = r.Http.Connection.RemoteIpAddress?.ToString();
        if (await EfCommunityReads.Bound(r.Db, r.Tx).Bans.AsNoTracking().AnyAsync(b => b.GuildId == guild && (b.UserId == r.User || (ip != null && b.Ip == ip)), r.Ct))
            throw new Failure(403,40007,"The user is banned from this guild");
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        // EF twins of the membership/count/limit probes below; the UPDLOCK/HOLDLOCK guards and
        // the member_count>=max_members pair stay raw (lock hints define the race semantics).
        bool alreadyMember = await r.Scalar("SELECT 1 FROM dbo.members WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND id=@u",("g",guild),("u",r.User)) != null;
        // discord-oss invites/index.ts: a raid pause (guild.incidents_data.invites_disabled_until)
        // refuses a non-member's invite accept. Native stores the pause in guild_raid_state
        // (RaidProtection) and the manual pause in guild_incident_actions.
        if (!alreadyMember && await InvitesPaused(r, guild)) throw new Failure(403,0,"Invites to this server are paused.");
        var join = new GuildRequest(r.Http,new GuildStore(r.Db,r.Tx,r.Ct),r.User,r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        // discord-oss 5ca66ac3 src/api/routes/invites/index.ts: a guild whose features mark it
        // "apply to join" (Membership Screening, manual approval) routes a first-time joiner
        // through a join request/verification form instead of admitting them outright, unless
        // this specific invite is marked to bypass that gate. Member.pending/the rest of the
        // approval flow lives entirely in Guilds/JoinRequests.cs.
        if (!alreadyMember && GuildEndpoints.IsApplyGuild(features) && (Convert.ToInt64(raw["flags"] ?? 0L) & GuildEndpoints.ApplicationBypassInviteFlag) == 0)
        {
            var joinRequest = await GuildEndpoints.StartJoinRequest(join, guild);
            await r.Commit();
            foreach (var (recipient,name,data) in join.Events) r.Events.PublishToUser(recipient,name,data);
            invite["new_member"] = true;
            invite["show_verification_form"] = true;
            invite["join_request"] = joinRequest;
            return Results.Json(invite);
        }
        // discord-oss Invite.joinGuild: an existing member is not an error -- the invite's roles are
        // still granted and the invite is returned with new_member=false (and uses is not bumped).
        if (!alreadyMember)
        {
            if (await ctx.Members.CountAsync(m => m.Id == r.User, r.Ct) >= await r.Setting("limits_user_maxGuilds",1048576)) throw new Failure(403,30001,"Maximum number of guilds reached");
            if (await r.Scalar("SELECT 1 FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g AND member_count>=max_members",("g",guild))!=null) throw new Failure(403,30019,"Maximum number of guild members reached");
            await GuildEndpoints.JoinByInvite(join, guild, code, raw["inviter_id"] is long inviterId ? inviterId : null);
            // Single-statement UPDATE over the shared connection inside the serializable transaction.
            await EfCommunityReads.Bound(r.Db, r.Tx).Invites.Where(i => i.Code == code)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Uses, i => i.Uses + 1), r.Ct);
            raw["uses"]=Convert.ToInt32(raw["uses"])+1;
        }
        // Grant the invite's still-existing unmanaged roles, then announce one GUILD_MEMBER_UPDATE with the final member row.
        Dictionary<string,object?>? memberRow = null;
        if (JsonSerializer.Deserialize<string[]>((string?)raw["role_ids"] ?? "[]") is { Length: > 0 } inviteRoles)
        {
            long idx = (long)(await r.Scalar("SELECT [index] FROM dbo.members WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND id=@u",("g",guild),("u",r.User)))!;
            // Single-statement INSERT..SELECT equivalent: one EF insert of the still-existing
            // unmanaged, non-@everyone, not-already-held roles, on the shared connection.
            var held = await ctx.MemberRoles.Where(mr => mr.Index == idx).Select(mr => mr.RoleId).ToListAsync(r.Ct);
            // Parsed outside the query: an `out var` TryParse cannot appear inside an
            // expression tree that EF must translate to SQL.
            var wantedRoleIds = inviteRoles.Select(v => long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
            var grant = await ctx.Roles
                .Where(rr => rr.GuildId == guild && !rr.Managed && rr.Id != guild
                    && wantedRoleIds.Contains(rr.Id)
                    && !held.Contains(rr.Id))
                .Select(rr => rr.Id).ToListAsync(r.Ct);
            foreach (long roleId in grant) ctx.MemberRoles.Add(new Data.Entities.MemberRole { Index = (int)idx, RoleId = roleId });
            await ctx.SaveChangesAsync(r.Ct);
            memberRow = (await GuildEndpoints.ThreadMemberRows(join,guild,[r.User])).Values.FirstOrDefault();
        }
        if (!alreadyMember) await WelcomeMessage(join,guild,user,await SystemChannel(ctx,r,guild));
        await r.Commit();
        foreach (var (recipient,name,data) in join.Events) r.Events.PublishToUser(recipient,name,data);
        if (memberRow != null) await r.Publish(guild,"GUILD_MEMBER_UPDATE",memberRow);
        if (alreadyMember) { invite["new_member"] = false; return Results.Json(invite); }
        // discord-oss invites/index.ts: the join response is the public invite JSON (re-read after
        // the join), never the raw row; new_member distinguishes a first join.
        invite["new_member"] = true;
        return Results.Json(invite);
    }

    // Channel.sendSystemMessage for a group DM from the invite surface: insert the system row,
    // advance last_message_id and publish MESSAGE_CREATE to every open recipient.
    private static async Task GroupDmSystemMessage(Request r, long channel, int type, string content, long[] mentions, long? author)
    {
        long id = r.Next(), authorId = author ?? r.User;
        var timestamp = DateTime.UtcNow;
        await r.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone,[timestamp])
            VALUES(@id,@c,NULL,@u,@type,@content,N'[]',N'[]',0,0,@ts);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
            """, ("id", id), ("c", channel), ("u", authorId), ("type", type), ("content", content), ("ts", timestamp));
        foreach (long mention in mentions) await r.Execute("INSERT dbo.message_user_mentions(message_id,user_id) VALUES(@m,@u)", ("m", id), ("u", mention));
        var authorRow = (await r.Rows(PartialUserJson + " FROM dbo.users u WHERE u.id=@u", ("u", authorId))).FirstOrDefault();
        var payload = new { id = Id(id), channel_id = Id(channel), guild_id = (string?)null, author = authorRow, content, timestamp,
            edited_timestamp = (string?)null, tts = false, mention_everyone = false, mentions = mentions.Select(Id).ToArray(),
            attachments = Array.Empty<object>(), embeds = Array.Empty<object>(), reactions = Array.Empty<object>(), pinned = false, type, flags = 0 };
        foreach (var row in await r.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c AND closed=0", ("c", channel)))
            r.Events.PublishToUser(Convert.ToInt64(row["user_id"], CultureInfo.InvariantCulture), "MESSAGE_CREATE", payload);
    }

    // RaidProtection.AreInvitesPaused only sees in-memory state, so the durable pause columns are
    // read first; the helper is consulted for a pause raised in this process but not yet flushed.
    private static async Task<bool> InvitesPaused(Request r, long guild)
    {
        if (await r.Scalar("SELECT 1 FROM dbo.guild_raid_state WHERE guild_id=@g AND invites_paused_until>SYSUTCDATETIME()",("g",guild)) != null) return true;
        if (await r.Scalar("SELECT 1 FROM dbo.guild_incident_actions WHERE guild_id=@g AND invites_disabled_until>SYSUTCDATETIME()",("g",guild)) != null) return true;
        return r.Http.RequestServices.GetService<RaidProtection>()?.AreInvitesPaused(guild) == true;
    }

    // EF twin of SELECT c.id FROM dbo.guilds g JOIN dbo.channels c ON c.id=g.system_channel_id AND c.guild_id=g.id.
    // A missing row stays null (not the default long 0). Bound shares the join transaction.
    private static async Task<long?> SystemChannel(SpacebarDbContext welcome, Request r, long guild)
    {
        return await welcome.Guilds.AsNoTracking()
            .Where(g => g.Id == guild && g.SystemChannelId != null)
            .Join(welcome.Channels.AsNoTracking(), g => g.SystemChannelId, c => (long?)c.Id, (g, c) => new { c.Id, c.GuildId })
            .Where(x => x.GuildId == guild)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(r.Ct);
    }

    private static async Task WelcomeMessage(GuildRequest r,long guild,Dictionary<string,object?> user,long? channelId)
    {
        if (channelId is not long channel) return;
        long id = r.Next();
        var timestamp = DateTime.UtcNow;
        await r.Db.Write("""
            INSERT dbo.messages (id,guild_id,channel_id,author_id,type,content,[timestamp],embeds,reactions,mention_everyone,tts)
            VALUES (@id,@g,@c,@u,7,N'',@ts,N'[]',N'[]',0,0);
            UPDATE dbo.channels SET last_message_id=@id WHERE id=@c AND (last_message_id IS NULL OR last_message_id<@id)
            """,("id",id),("g",guild),("c",channel),("u",r.User),("ts",timestamp));
        var empty = Array.Empty<object>();
        r.Emit(await r.Audience(guild,channel),"MESSAGE_CREATE",new { id=Id(id),guild_id=Id(guild),channel_id=Id(channel),author=user,type=7,content="",timestamp,edited_timestamp=(string?)null,
            tts=false,mention_everyone=false,pinned=false,flags=0,embeds=empty,reactions=empty,components=empty,mentions=empty,mention_roles=empty,attachments=empty,sticker_items=empty });
    }

    private static async Task<IResult> Vanity(Request r,bool edit)
    {
        if (edit) await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        await RequireGuildMfa(r, r.Guild, GuildPerm.Guild);
        // EF twin of the features probe (SELECT features FROM dbo.guilds WHERE id=@g);
        // the UPDLOCK vanity-code guard and the SYSUTCDATETIME() INSERT below stay raw.
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        string[] features = JsonSerializer.Deserialize<string[]>(await ctx.Guilds.Where(g => g.Id == r.Guild)
            .Select(g => g.Features).FirstAsync(r.Ct))!;
        bool aliases = features.Contains("ALIASABLE_NAMES");
        if (!edit)
        {
            // Raw column order: code,uses; created_at order preserved.
            var invites = await ctx.Invites
                .Where(i => i.GuildId == r.Guild && i.VanityUrl == true)
                .OrderBy(i => i.CreatedAt)
                .Select(i => new { i.Code, i.Uses })
                .ToListAsync(r.Ct);
            var rows = invites.Select(i => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = i.Code, ["uses"] = i.Uses
            }).ToList();
            return Results.Json<object>(rows.Count==0 ? new { code=(string?)null } : aliases ? rows : rows[0]);
        }
        if (!features.Contains("VANITY_URL")) throw Invalid("Your guild doesn't support vanity urls");
        var body = await r.Body();
        // discord-oss vanity-url.ts: body.code?.replace(/\W/g, "").toLowerCase() || null. A missing or
        // empty code clears the vanity URL; the raw schema caps it at 20, the stripped code is 2..32.
        string? raw = Text(body, "code", 20);
        string? code = raw == null ? null : Regex.Replace(raw, @"\W", "").ToLowerInvariant();
        if (code is { Length: 0 }) code = null; // "" || null in upstream clears the vanity URL
        if (code != null && (code.Length < 2 || code.Length > 32)) throw Invalid("Vanity URL must be between 2 and 32 characters");
        var holder = code == null ? null : await ctx.Invites.AsNoTracking().Where(i => i.Code == code)
            .Select(i => new { i.GuildId, i.VanityUrl }).FirstOrDefaultAsync(r.Ct);
        if (holder != null && !(holder.VanityUrl == true && holder.GuildId == r.Guild)) throw Invalid("Vanity URL is already taken");
        long? channel = null;
        if (code != null)
        {
            // vanity-url.ts: rules channel, then system channel, then any guild text channel.
            var pointers = await ctx.Guilds.Where(g => g.Id == r.Guild)
                .Select(g => new { g.RulesChannelId, g.SystemChannelId }).SingleAsync(r.Ct);
            channel = pointers.RulesChannelId ?? pointers.SystemChannelId
                ?? await ctx.Channels.Where(c => c.GuildId == r.Guild && c.Type == 0).OrderBy(c => c.Id)
                    .Select(c => (long?)c.Id).FirstOrDefaultAsync(r.Ct) ?? throw Missing(10003, "Channel");
        }
        // Two single statements over the shared connection inside the serializable transaction;
        // the INSERT keeps SYSUTCDATETIME() so created_at matches the raw path exactly.
        if (!aliases) await ctx.Invites.Where(i => i.GuildId == r.Guild && i.VanityUrl == true).ExecuteDeleteAsync(r.Ct);
        if (code != null && !await ctx.Invites.AnyAsync(i => i.Code == code, r.Ct))
            ctx.Invites.Add(new Data.Entities.Invite
            {
                // RoleIds has no SQL-default fallback configured in EF (and its CLR default is
                // string.Empty, not "[]"); set it explicitly so downstream JSON parsing of this
                // row never sees an empty string where every reader expects a JSON array.
                Code = code, VanityUrl = true, Temporary = false, Uses = 0, MaxUses = 0, MaxAge = 0,
                CreatedAt = DateTime.UtcNow, GuildId = r.Guild, ChannelId = channel!.Value, Flags = 0, RoleIds = "[]"
            });
        // vanity-url.ts also writes Guild.vanity_url_code and emits GUILD_UPDATE.
        await ctx.Guilds.Where(g => g.Id == r.Guild).ExecuteUpdateAsync(s => s.SetProperty(g => g.VanityUrlCode, code), r.Ct);
        await ctx.SaveChangesAsync(r.Ct);
        await r.Audit(r.Guild,null,1,changes:new[]{new { key="vanity_url_code",new_value=code }});
        await r.Commit();
        // vanity-url.ts: Guild.emitUpdate() after the transaction commits.
        await EmitGuildUpdate(r, r.Guild);
        return Results.Json(new {code});
    }

    // discord-oss Guild.emitUpdate: it reloads the guild with emojis/roles/stickers and spreads
    // every entity property into GUILD_UPDATE (Guild.ts:657-667). Reuse the related LoadGuild
    // projection instead of duplicating it here; joined_at is a member column, not a guild one.
    private static async Task EmitGuildUpdate(Request r, long guild)
    {
        var request = new GuildRequest(r.Http, new GuildStore(r.Db, r.Tx, r.Ct), r.User, r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        var row = await EfGuildReads.LoadGuild(request, guild, related: true);
        row.Remove("joined_at");
        await r.Publish(guild, "GUILD_UPDATE", row);
    }

    // audit-logs.ts THREAD_* target ids -> the same channel projection the channel routes use.
    private static async Task<List<Dictionary<string, object?>>> ThreadRows(Request r, long guild, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        return await r.Rows(GuildEndpoints.ChannelSelect + " WHERE c.guild_id=@g AND c.type IN (10,11,12) AND c.id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids)) ORDER BY c.id",
            ("g", guild), ("ids", JsonSerializer.Serialize(ids.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
    }
    // ---- documented invite reads/deletes (pages/resources/invite.mdx) ------------------------

    // Discord's Invite.resolveCode: an exact code wins, otherwise a lowercase vanity code.
    private static async Task<Dictionary<string, object?>?> InviteRow(Request r, string code)
    {
        var row = (await r.Rows("""
            SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,
                   target_user_id,target_user_type,vanity_url,flags,role_ids
            FROM dbo.invites i WHERE i.code=@code AND
            """ + ActiveInvite, ("code", code))).SingleOrDefault();
        if (row != null || code == code.ToLowerInvariant()) return row;
        string lower = code.ToLowerInvariant();
        if (await r.Scalar("SELECT 1 FROM dbo.invites WHERE code=@code AND vanity_url=1", ("code", lower)) == null) return null;
        return (await r.Rows("""
            SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,
                   target_user_id,target_user_type,vanity_url,flags,role_ids
            FROM dbo.invites i WHERE i.code=@code AND
            """ + ActiveInvite, ("code", lower))).SingleOrDefault();
    }

    private static async Task<Dictionary<string, object?>?> ActiveFriendInvite(Request r, string code) =>
        (await r.Rows("SELECT code,uses,max_uses,expires_at,created_at,user_id FROM dbo.friend_invites WHERE code=@code AND uses<max_uses AND expires_at>SYSUTCDATETIME()",
            ("code", code))).SingleOrDefault();

    // @everyone's CHANGE_NICKNAME bit (26) in the invite's guild.
    private static async Task<bool> NicknameChangeable(Request r, long guild)
    {
        var permissions = await r.Scalar("SELECT permissions FROM dbo.roles WHERE guild_id=@g AND id=@g", ("g", guild));
        return ulong.TryParse(permissions?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && (bits & (1UL << 26)) != 0;
    }

    private static async Task AttachScheduledEvent(Request r, Dictionary<string, object?> invite, long guild, long eventId)
    {
        await using var ctx = EfCommunityReads.Bound(r.Db, r.Tx);
        var item = await ctx.GuildScheduledEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventId && e.GuildId == guild, r.Ct);
        if (item == null) return;
        var store = new GuildStore(r.Db, r.Tx, r.Ct);
        if (await ScheduledEventsEndpoints.CanSee(ctx, store, r.User, item, r.Ct))
            invite["guild_scheduled_event"] = await ScheduledEventsEndpoints.Serialize(ctx, item, r.Ct);
    }

    private static async Task<object?> InvitePartialUser(Request r, long? id)
    {
        if (id is not long user) return null;
        return (await r.Rows(PartialUserJson + " FROM dbo.users u WHERE u.id=@u", ("u", user))).FirstOrDefault();
    }

    // Invite object for a group DM invite (type 1); recipients are only sent with with_counts.
    private static async Task<Dictionary<string, object?>> GroupInviteDocument(Request r, string code, Dictionary<string, object?> raw, bool withRecipients)
    {
        long channelId = ParseId(raw["channel_id"] as string, "channel_id");
        var channelRow = (await r.Rows("SELECT id,type,name,icon,owner_id,flags FROM dbo.channels WHERE id=@c", ("c", channelId)))
            .SingleOrDefault() ?? throw Missing(10006, "Invite");
        var recipients = await r.Rows("""
            SELECT u.id,u.username,u.discriminator,u.avatar,JSON_VALUE(u.data,'$.global_name') global_name
            FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id
            WHERE rc.channel_id=@c AND rc.closed=0 ORDER BY rc.id
            """, ("c", channelId));
        var channel = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = channelRow["id"], ["type"] = channelRow["type"], ["name"] = channelRow["name"],
            ["icon"] = channelRow["icon"], ["owner_id"] = channelRow["owner_id"], ["flags"] = channelRow["flags"]
        };
        if (withRecipients) channel["recipients"] = recipients;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = code, ["type"] = 1, ["channel"] = channel,
            ["inviter"] = await InvitePartialUser(r, raw["inviter_id"] is string inviter ? ParseId(inviter, "inviter_id") : null),
            ["flags"] = raw["flags"], ["expires_at"] = raw["expires_at"]
        };
    }

    private static async Task<IResult> DeleteFriendInvite(Request r, string code)
    {
        var friend = (await r.Rows("SELECT code,uses,max_uses,expires_at,created_at,user_id FROM dbo.friend_invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code",
            ("code", code))).SingleOrDefault();
        long? owner = friend?["user_id"] is string text ? ParseId(text, "user_id") : null;
        if (friend == null || owner != r.User) throw Missing(10006, "Invite");
        await r.Execute("DELETE FROM dbo.friend_invites WHERE code=@code", ("code", code));
        await r.Commit();
        return Results.Json(new Dictionary<string, object?>
        {
            ["code"] = code, ["type"] = 2, ["channel"] = null,
            ["inviter"] = await InvitePartialUser(r, r.User), ["flags"] = 0,
            ["expires_at"] = friend["expires_at"], ["uses"] = friend["uses"], ["max_uses"] = friend["max_uses"],
            ["max_age"] = FriendInviteMaxAgeSeconds, ["temporary"] = false, ["created_at"] = friend["created_at"]
        });
    }

    // Invite metadata object: the public invite extended by the stored row's limits.
    private static void AddMetadata(Dictionary<string, object?> invite, Dictionary<string, object?> raw)
    {
        invite["uses"] = raw["uses"];
        invite["max_uses"] = raw["max_uses"];
        invite["max_age"] = raw["max_age"];
        invite["temporary"] = raw["temporary"];
        invite["created_at"] = raw["created_at"];
    }

}

public static partial class GuildEndpoints
{
    // Invite use and membership are one transaction, with exactly the same roles, settings and
    // gateway projection as discovery joins. The caller publishes the queued events after commit.
    internal static async Task JoinByInvite(GuildRequest request, long guild, string? inviteCode = null, long? inviter = null, int joinSource = 5)
    {
        await AddMember(request, guild, inviteCode, joinSource, inviter);
        await JoinedGuild(request, guild);
    }
}
