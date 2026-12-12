// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapMembers(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/members", ListMembers);
        Map(app, "GET", GuildPath + "/members/search", ListMembers);
        Map(app, "GET", MemberPath, async r =>
        {
            await r.Authority(r.Guild);
            var row = await MemberRow(r, r.Guild, r.Member);
            // discord-oss member GET filters the implicit @everyone role out of roles.
            row["roles"] = MemberRoleIds(row, r.Guild);
            return Results.Json(row);
        });
        // rigel members.rs /@me: the literal self record (the {memberId} template also accepts
        // "@me", but the documented route is its own registration).
        Map(app, "GET", GuildPath + "/members/@me", GetSelfMember);
        Map(app, "PATCH", GuildPath + "/members/@me", EditMember);
        Map(app, "POST", GuildPath + "/transfer-ownership", TransferOwnership);
        Map(app, "PATCH", MemberPath, EditMember);
        Map(app, "PATCH", MemberPath + "/nick", EditMember);
        Map(app, "PATCH", GuildPath + "/profile/{memberId}", EditMember);
        Map(app, "PUT", MemberPath, JoinGuild);
        Map(app, "DELETE", MemberPath, r => RemoveMember(r, r.Member));
        Map(app, "PUT", MemberPath + "/roles/{roleId:long}", ChangeMemberRole);
        Map(app, "DELETE", MemberPath + "/roles/{roleId:long}", ChangeMemberRole);
    }

    private const string UserFields = """
        CONVERT(varchar(20),u.id) AS id,u.username,u.discriminator,u.public_flags,u.avatar,u.accent_color,u.banner,u.bio,u.bot,
        u.premium_since,u.premium_type,JSON_QUERY(u.theme_colors) AS theme_colors,u.pronouns,JSON_QUERY(u.badge_ids) AS badge_ids,
        JSON_QUERY(u.avatar_decoration_data) AS avatar_decoration_data,JSON_QUERY(u.display_name_styles) AS display_name_styles,
        JSON_QUERY(u.collectibles) AS collectibles,JSON_QUERY(u.primary_guild) AS primary_guild
        """;

    private static async Task<JsonElement> PublicUser(GuildRequest r, long userId)
    {
        var json = await r.Db.Scalar($"SELECT (SELECT {UserFields} FROM dbo.users u WHERE u.id=@u FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)", ("u", userId)) as string;
        return JsonSerializer.Deserialize<JsonElement>(json ?? throw GuildError.Member());
    }

    private const string MemberSelect = $"""
        SELECT TOP(@limit) m.id,m.guild_id,m.nick,m.joined_at,m.pending,m.deaf,m.mute,m.premium_since,m.avatar,m.banner,m.bio,
            m.theme_colors,m.pronouns,m.communication_disabled_until,m.unusual_dm_activity_until,m.flags,
            JSON_QUERY(m.avatar_decoration_data) AS avatar_decoration_data,JSON_QUERY(m.collectibles) AS collectibles,
            JSON_QUERY(m.display_name_styles) AS display_name_styles,
            (SELECT {UserFields} FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) AS [user],
            (SELECT CONCAT('[',STRING_AGG(CONVERT(nvarchar(max),CONCAT('"',r.id,'"')),',') WITHIN GROUP(ORDER BY r.position,r.id),']')
               FROM dbo.roles r JOIN dbo.member_roles mr ON mr.role_id=r.id WHERE mr.[index]=m.[index] AND r.guild_id=m.guild_id) AS roles
        FROM dbo.members m JOIN dbo.users u ON u.id=m.id WHERE m.guild_id=@g
        """;

    internal static async Task<GuildRow> MemberRow(GuildRequest r, long gid, long member) =>
        (await r.Db.Rows(MemberSelect + " AND m.id=@u", ("g", gid), ("u", member), ("limit", 1))).FirstOrDefault() ?? throw GuildError.Member();

    private static int QueryLimit(GuildRequest r, int max)
    {
        var query = r.Http.Request.Query;
        // discord-oss members/{index,search}.ts: const limit = Number(req.query.limit) || 1; then a
        // range check. A non-numeric, empty or zero value therefore means 1, not a 400.
        double limit = 1;
        if (query.ContainsKey("limit") && double.TryParse(query["limit"].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var requested) && requested != 0 && double.IsFinite(requested))
            limit = requested;
        if (limit > max || limit < 1) throw GuildError.Invalid("limit");
        return (int)limit;
    }

    private static async Task<IResult> ListMembers(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        var q = r.Http.Request.Query;
        // discord-oss members/index.ts: after = /^\d+$/.test(...) ? value : "0" (malformed is ignored).
        long after = long.TryParse(q["after"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var afterId) && q["after"].ToString().All(char.IsAsciiDigit) ? afterId : 0;
        bool search = r.Http.Request.Path.Value!.EndsWith("/search", StringComparison.OrdinalIgnoreCase);
        // members/search.ts: query is optional; a missing or non-string value matches every member.
        string needle = q["query"].ToString();
        // discord-oss members/search.ts matches a case-insensitive prefix on username/global_name/nick
        // (LIKE with the wildcard characters escaped) and orders by joined_at, unlike the plain list.
        if (search) needle = needle.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        int limit = QueryLimit(r, 1000);
        // search.ts fetches every match ordered by joined_at and slices in memory; the list route
        // keeps the DB-side TOP with id ordering.
        string select = search ? MemberSelect.Replace("TOP(@limit) ", "") : MemberSelect;
        string order = search ? "m.joined_at" : "m.id";
        var rows = await r.Db.Rows(select + $"""

            AND m.id>@after AND (@search=0 OR u.username COLLATE Latin1_General_100_CI_AS LIKE @needle + N'%' ESCAPE '\'
                OR JSON_VALUE(u.data,'$.global_name') COLLATE Latin1_General_100_CI_AS LIKE @needle + N'%' ESCAPE '\'
                OR m.nick COLLATE Latin1_General_100_CI_AS LIKE @needle + N'%' ESCAPE '\')
            ORDER BY {order}
            """, ("g", gid), ("after", after), ("limit", limit), ("search", search), ("needle", needle));
        if (search && rows.Count > limit) rows = rows.Take(limit).ToList();
        // Upstream member list/search strip the @everyone role from each member.
        foreach (var row in rows) row["roles"] = MemberRoleIds(row, gid);
        return Results.Json(rows);
    }

    private static async Task CheckGuildLimit(GuildRequest r, long? memberId = null)
    {
        long user = memberId ?? r.User;
        int max = await Setting(r, "limits_user_maxGuilds", 1048576);
        int count;
        await using (var ctx = GuildEfWrites.Bound(r))
            count = await ctx.Members.AsNoTracking().CountAsync(m => m.Id == user, r.Http.RequestAborted);
        if (count >= max && !await r.HasRight(1UL << 2)) throw new GuildError(403, 30001, $"Maximum number of guilds reached ({max})");
    }

    private static async Task<T> Setting<T>(GuildRequest r, string key, T fallback)
    {
        var section = r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
        if (section.Exists()) return section.Get<T>()!;
        string? json;
        await using (var ctx = GuildEfWrites.Bound(r))
            json = await ctx.ConfigEntries.AsNoTracking().Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(r.Http.RequestAborted);
        return json == null ? fallback : JsonSerializer.Deserialize<T>(json) ?? fallback;
    }

    private static async Task AddMember(GuildRequest r, long gid, string? inviteCode = null, int? joinSource = null, long? inviter = null, long? memberId = null)
    {
        // memberId is the OAuth2 guilds.join flow: the bot performs the request, the token owner joins.
        long user = memberId ?? r.User;
        await r.Db.Write("""
            INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,bio,flags,settings,source_invite_code,join_source_type,inviter_id)
              SELECT @u,id,SYSUTCDATETIME(),0,0,0,N'',0,
                JSON_MODIFY(N'{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}',
                   '$.message_notifications',COALESCE(default_message_notifications,1)),@invite,@source,@inviter FROM dbo.guilds WHERE id=@g;
            INSERT dbo.member_roles([index],role_id) SELECT [index],@g FROM dbo.members WHERE guild_id=@g AND id=@u;
            UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g
            """, ("g", gid), ("u", user), ("invite", inviteCode), ("source", joinSource), ("inviter", inviter));
        // discord-oss Member.addToGuild ends with GuildInsights.recordJoin(guild_id, source).
        await RecordInsightJoin(r.Db, gid, inviteCode, joinSource);
        // discord-oss safety.ts recordGuildJoin runs on the member-join path (join/DM raid
        // protection). Sequential on this request's connection, which the join transaction owns.
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            var accountCreatedAt = await ctx.Users.AsNoTracking().Where(u => u.Id == user)
                .Select(u => (DateTime?)u.CreatedAt).FirstOrDefaultAsync(r.Http.RequestAborted);
            if (accountCreatedAt is DateTime created)
                await r.Http.RequestServices.GetRequiredService<RaidProtection>()
                    .OnGuildJoinAsync(gid, user, created, r.Db.Connection, r.Http.RequestAborted, inviteCode, r.Db.Transaction);
        }
    }

    private static async Task<GuildRow> JoinedGuild(GuildRequest r, long gid, long? joinedMember = null)
    {
        long memberId = joinedMember ?? r.User;
        var guild = await LoadGuild(r, gid, true);
        var channels = await VisibleChannels(r, gid);
        var member = await MemberRow(r, gid, memberId);
        guild["channels"] = channels.Where(x => x.Int("type") is not (10 or 11 or 12)).ToList();
        guild["threads"] = channels.Where(x => x.Int("type") is 10 or 11 or 12).ToList();
        guild["members"] = new[] { member };
        // discord-oss Member.addToGuild emits GUILD_MEMBER_ADD to the guild and GUILD_CREATE to the joiner.
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_ADD", member);
        r.Emit([memberId], "GUILD_CREATE", guild);
        return guild;
    }

    private static async Task<IResult> JoinGuild(GuildRequest r)
    {
        if (r.Route("memberId") != "@me") return await AddMemberWithAccessToken(r);
        if (!await r.HasRight(1UL << 19)) throw GuildError.Denied();
        bool bot;
        await using (var ctx = GuildEfWrites.Bound(r))
            bot = await ctx.Users.AsNoTracking().Where(u => u.Id == r.User).Select(u => (bool?)u.Bot).FirstOrDefaultAsync(r.Http.RequestAborted) == true;
        if (bot && !await Setting(r, "user_botsCanUseInvites", false)) throw GuildError.Denied();
        long gid = r.Guild;
        string? json;
        bool banned, already, full;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            json = await ctx.Guilds.AsNoTracking().Where(g => g.Id == gid).Select(g => (string?)g.Features).FirstOrDefaultAsync(r.Http.RequestAborted);
            banned = await ctx.Bans.AsNoTracking().AnyAsync(b => b.GuildId == gid && b.UserId == r.User, r.Http.RequestAborted);
            already = await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == gid && m.Id == r.User, r.Http.RequestAborted);
            full = await ctx.Guilds.AsNoTracking().AnyAsync(g => g.Id == gid && g.MemberCount >= g.MaxMembers, r.Http.RequestAborted);
        }
        // discord-oss members/#member_id/index.ts PUT @me: an existing member is not an error and is
        // not re-checked for DISCOVERABLE/ban; it gets the hydrated guild back.
        if (already) return Results.Json(await LoadGuild(r, gid, true));
        if (json == null || !JsonSerializer.Deserialize<List<string>>(json)!.Contains("DISCOVERABLE")) throw GuildError.Guild();
        if (banned) throw new GuildError(403, 40007, "The user is banned from this guild");
        // discord-oss members/#member_id/index.ts:459: ?lurker=true is a temporary preview -- a
        // GUILD_CREATE with no members and joined_at null, and no membership row.
        if (r.Http.Request.Query["lurker"].ToString() == "true") return await LurkerPreview(r, gid);
        if (full) throw new GuildError(403, 30019, "Maximum number of guild members reached");
        await CheckGuildLimit(r);
        // discord-oss members/#member_id/index.ts:93 records join_source_type 1 for a @me join.
        await AddMember(r, gid, null, 1);
        return Results.Json(await JoinedGuild(r, gid));
    }

    // discord-oss members/#member_id/index.ts addMemberWithAccessToken: a bot holding a
    // guilds.join OAuth2 token adds the user who authorized it.
    private static async Task<IResult> AddMemberWithAccessToken(GuildRequest r)
    {
        long gid = r.Guild, target = r.Member;
        bool bot, targetExists;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            bot = await ctx.Users.AsNoTracking().Where(u => u.Id == r.User).Select(u => (bool?)u.Bot).FirstOrDefaultAsync(r.Http.RequestAborted) == true;
            targetExists = await ctx.Users.AsNoTracking().AnyAsync(u => u.Id == target, r.Http.RequestAborted);
        }
        // DiscordApiErrors.MISSING_REQUIRED_OAUTH2_SCOPE is a 400 with code 50026, not a 403.
        if (!bot) throw new GuildError(400, 50026, "Missing required OAuth2 scope");
        if (!targetExists) throw GuildError.Member();
        var body = await r.Body();
        Only(body, "access_token", "nick", "roles", "mute", "deaf");
        if (!body.TryGetProperty("access_token", out var accessValue) || accessValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(accessValue.GetString()))
            return Results.Json(new
            {
                code = 50035, message = "Invalid Form Body",
                errors = new { access_token = new { _errors = new[] { new { code = "BASE_TYPE_REQUIRED", message = "This field is required" } } } }
            }, statusCode: 400);
        string accessToken = accessValue.GetString()!;
        long? applicationId;
        await using (var ctx = GuildEfWrites.Bound(r))
            applicationId = await ctx.Applications.AsNoTracking().Where(a => a.BotUserId == r.User).Select(a => (long?)a.Id).FirstOrDefaultAsync(r.Http.RequestAborted);
        long? tokenUser = null;
        string? scopes = null;
        if (applicationId != null)
        {
            await using var read = AccountSql.Command(r.Db.Connection,
                "SELECT user_id,scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND application_id=@app AND expires_at>SYSUTCDATETIME()",
                r.Db.Transaction, ("hash", OAuth2Routes.Hash(accessToken)), ("app", applicationId.Value));
            await using var reader = await read.ExecuteReaderAsync(r.Http.RequestAborted);
            if (await reader.ReadAsync(r.Http.RequestAborted))
            {
                tokenUser = reader.GetInt64(0);
                scopes = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }
        if (tokenUser != target) throw new GuildError(400, 50025, "Invalid OAuth2 access token provided");
        bool hasScope;
        try { hasScope = scopes != null && (JsonSerializer.Deserialize<string[]>(scopes) ?? []).Contains("guilds.join", StringComparer.Ordinal); }
        catch (JsonException) { hasScope = false; }
        if (!hasScope) throw new GuildError(400, 50026, "Missing required OAuth2 scope");

        // CREATE_INSTANT_INVITE (bit 0) is the only gate for the join itself; role edits gate below.
        var auth = await r.Authority(gid, 1UL << 0);
        bool already, banned;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            already = await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == gid && m.Id == target, r.Http.RequestAborted);
            banned = await ctx.Bans.AsNoTracking().AnyAsync(b => b.GuildId == gid && b.UserId == target, r.Http.RequestAborted);
        }
        if (already) return Results.NoContent();
        if (banned) throw new GuildError(403, 40007, "The user is banned from this guild");

        string? nick = body.TryGetProperty("nick", out var nickValue) && nickValue.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nickValue.GetString())
            ? String(nickValue, "nick", 0, 32).Replace("\n", "").Replace("\t", "") : null;
        var roles = body.TryGetProperty("roles", out var rolesValue) && rolesValue.ValueKind == JsonValueKind.Array
            ? rolesValue.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => Id(x, "roles")).Where(id => id != gid).Distinct().ToArray()
            : Array.Empty<long>();
        bool mute = body.TryGetProperty("mute", out var muteValue) && muteValue.ValueKind == JsonValueKind.True;
        bool deaf = body.TryGetProperty("deaf", out var deafValue) && deafValue.ValueKind == JsonValueKind.True;
        if (mute && (auth.Bits & MuteMembers) == 0) throw GuildError.Denied();
        if (deaf && (auth.Bits & DeafenMembers) == 0) throw GuildError.Denied();
        if (nick != null && (auth.Bits & GuildPerm.Nicknames) == 0) throw GuildError.Denied();
        if (roles.Length != 0)
        {
            if ((auth.Bits & GuildPerm.Roles) == 0) throw GuildError.Denied();
            await r.RequireMfa(gid, GuildPerm.Roles);
            foreach (long roleId in roles)
            {
                var role = await RoleRow(r, gid, roleId);
                // Managed roles are UNKNOWN_ROLE upstream; position is MISSING_PERMISSIONS.
                if (role["managed"] is true) throw GuildError.Role();
                CanManageRole(auth, role);
            }
        }
        await CheckGuildLimit(r, target);
        await AddMember(r, gid, null, 1, r.User, target);
        var fields = new Dictionary<string, object?>();
        if (mute) fields["mute"] = true;
        if (deaf) fields["deaf"] = true;
        if (nick != null) fields["nick"] = nick;
        if (fields.Count != 0) await r.Db.Update("members", fields, "id=@m AND guild_id=@g", ("m", target), ("g", gid));
        foreach (long roleId in roles)
            await r.Db.Write("INSERT dbo.member_roles([index],role_id) SELECT [index],@role FROM dbo.members WHERE guild_id=@g AND id=@u",
                ("g", gid), ("u", target), ("role", roleId));
        var row = await MemberRow(r, gid, target);
        row["roles"] = MemberRoleIds(row, gid);
        await JoinedGuild(r, gid, target);
        return Results.Json(row, statusCode: 201);
    }

    private static async Task<IResult> LurkerPreview(GuildRequest r, long gid)
    {
        var guild = (await r.Db.Rows("SELECT " + GuildFields + " FROM dbo.guilds g WHERE g.id=@g", ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        ApplyBoostPerks(guild);
        var channels = await VisibleChannels(r, gid);
        guild["channels"] = channels.Where(x => x.Int("type") is not (10 or 11 or 12)).ToList();
        guild["threads"] = channels.Where(x => x.Int("type") is 10 or 11 or 12).ToList();
        guild["roles"] = await RoleRows(r, gid);
        guild["emojis"] = await r.Db.Rows("SELECT id,name,animated,available,managed,require_colons,roles FROM dbo.emojis WHERE guild_id=@g ORDER BY id", ("g", gid));
        guild["stickers"] = await r.Db.Rows("SELECT id,name,description,tags,available,pack_id,guild_id,user_id,type,format_type FROM dbo.stickers WHERE guild_id=@g ORDER BY id", ("g", gid));
        guild["approximate_presence_count"] = await r.Db.Scalar("SELECT presence_count FROM dbo.guilds WHERE id=@g", ("g", gid)) ?? 0;
        // ReadyGuildDTO for a lurker: no members, joined_at null and empty live collections.
        guild["members"] = Array.Empty<object>();
        guild["joined_at"] = null;
        guild["guild_hashes"] = new { };
        guild["guild_scheduled_events"] = Array.Empty<object>();
        guild["presences"] = Array.Empty<object>();
        guild["stage_instances"] = Array.Empty<object>();
        guild["embedded_activities"] = Array.Empty<object>();
        guild["voice_states"] = Array.Empty<object>();
        r.Emit([r.User], "GUILD_CREATE", guild);
        return Results.Json(guild);
    }

    private static async Task<GuildAuthority> TargetMember(GuildRequest r, long gid, long member, GuildAuthority auth, bool canBeSelf = false)
    {
        var target = await ChannelAccess.GuildAsync(r.Db, member, gid) ?? throw GuildError.Member();
        if (member == r.User && canBeSelf) return target;
        if (target.Owner || !auth.Owner && target.Highest >= auth.Highest) throw GuildError.Denied();
        return target;
    }

    private static async Task<IResult> RemoveMember(GuildRequest r, long member)
    {
        long gid = r.Guild;
        bool self = r.User == member;
        var auth = await r.Authority(gid, self ? 0 : GuildPerm.Kick);
        // discord-oss members/#member_id/index.ts:520: kicking requires a recent MFA ticket when the
        // guild raises its MFA level. Leaving (self) does not.
        if (!self) await r.RequireMfa(gid, GuildPerm.Kick);
        if (self && auth.Owner) throw new GuildError(400, 0, "You cannot leave your own guild");
        if (!await r.HasRight(self ? 1UL << 34 : 1UL << 33)) throw GuildError.Denied();
        if (self && await Setting(r, "guild_autoJoin_enabled", true) && !await Setting(r, "guild_autoJoin_canLeave", true) &&
            (await ConfiguredAutoJoinGuilds(r)).Contains(gid))
            throw new GuildError(400, 0, "Cannot leave an instance auto-join guild");
        await TargetMember(r, gid, member, auth, self);
        var user = await PublicUser(r, member);
        // discord-oss Member.removeFromGuild: GuildInsights.recordLeave(guild_id, joined_at) before the row goes.
        DateTime? joinedAt;
        await using (var ctx = GuildEfWrites.Bound(r))
            joinedAt = await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid && m.Id == member)
                .Select(m => (DateTime?)m.JoinedAt).FirstOrDefaultAsync(r.Http.RequestAborted);
        if (joinedAt != null) joinedAt = DateTime.SpecifyKind(joinedAt.Value, DateTimeKind.Utc);
        await RecordInsightLeave(r.Db, gid, joinedAt);
        await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@u; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g",
            ("g", gid), ("u", member));
        if (!self) await AuditMemberAction(r, gid, member, 20, null);
        r.Emit([member], "GUILD_DELETE", new { id = Snow(gid) });
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user });
        return Results.NoContent();
    }

    private static async Task<IResult> EditMember(GuildRequest r)
    {
        // The literal /members/@me registration has no memberId route value: it always targets self.
        bool selfMe = !r.Http.Request.RouteValues.ContainsKey("memberId");
        long gid = r.Guild, member = selfMe ? r.User : r.Member;
        var auth = await r.Authority(gid);
        var body = await r.Body();
        bool nicknameOnly = r.Http.Request.Path.Value!.TrimEnd('/').EndsWith("/nick", StringComparison.OrdinalIgnoreCase);
        if (nicknameOnly) { Only(body, "nick"); if (!body.TryGetProperty("nick", out _)) throw GuildError.Invalid("nick"); }
        // update_my_guild_member documents exactly nick/avatar/bio/banner for the self route.
        else if (selfMe) Only(body, "nick", "avatar", "bio", "banner");
        else if (r.Http.Request.Path.Value!.Contains("/profile/", StringComparison.OrdinalIgnoreCase)) Only(body, "nick", "avatar", "bio", "banner", "pronouns", "theme_colors");
        else Only(body, "nick", "roles", "bio", "avatar", "communication_disabled_until", "mute", "deaf", "channel_id");
        bool self = member == r.User;
        var target = await TargetMember(r, gid, member, auth, true);
        var before = await MemberRow(r, gid, member);
        var fields = new Dictionary<string, object?>();
        // discord-oss members/#member_id/index.ts: mute/deaf/channel_id act on the target's live voice state.
        // Each needs its permission on the guild AND on the voice channel the target is connected to,
        // and the target must be connected at all (TARGET_USER_IS_NOT_CONNECTED_TO_VOICE).
        long? voiceChannel;
        await using (var ctx = GuildEfWrites.Bound(r))
            voiceChannel = await ctx.VoiceStates.AsNoTracking()
                .Where(v => v.UserId == member && v.GuildId == gid && v.ChannelId != null)
                .Select(v => v.ChannelId).FirstOrDefaultAsync(r.Http.RequestAborted);
        foreach (var name in new[] { "mute", "deaf", "channel_id" })
            if (body.TryGetProperty(name, out _))
            {
                ulong needed = name == "mute" ? MuteMembers : name == "deaf" ? DeafenMembers : MoveMembers;
                if ((auth.Bits & needed) == 0) throw GuildError.Denied();
                if (voiceChannel == null) throw new GuildError(400, 10032, "Target user is not connected to voice");
                if ((await ChannelAccess.BitsAsync(r.Db, r.User, voiceChannel.Value) & needed) == 0) throw GuildError.Denied();
            }
        long? move = body.TryGetProperty("channel_id", out var destination) && destination.ValueKind != JsonValueKind.Null ? Id(destination, "channel_id") : body.TryGetProperty("channel_id", out _) ? null : null;
        bool moving = body.TryGetProperty("channel_id", out _);
        if (moving && move != null)
        {
            bool voiceChannelOk;
            await using (var ctx = GuildEfWrites.Bound(r))
                voiceChannelOk = await ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == move && c.GuildId == gid && (c.Type == 2 || c.Type == 13), r.Http.RequestAborted);
            if (!voiceChannelOk) throw GuildError.Channel();
            // Upstream also requires the caller to be able to CONNECT to the destination and the target to hold CONNECT there.
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, move.Value) & (GuildPerm.View | 1UL << 20)) != (GuildPerm.View | 1UL << 20)) throw GuildError.Denied();
            if ((await ChannelAccess.BitsAsync(r.Db, member, move.Value) & (GuildPerm.View | 1UL << 20)) != (GuildPerm.View | 1UL << 20)) throw GuildError.Denied();
        }
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "mute": case "deaf":
                    // Stored on the member row like upstream member.assign(changes) and on the voice state (setServerMute).
                    fields[p.Name] = Bool(p.Value, p.Name);
                    if (voiceChannel != null)
                    {
                        bool on = (bool)fields[p.Name]!;
                        await using var voiceCtx = GuildEfWrites.Bound(r);
                        if (p.Name == "mute")
                            await voiceCtx.VoiceStates.Where(v => v.UserId == member && v.GuildId == gid)
                                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Mute, on), r.Http.RequestAborted);
                        else
                            await voiceCtx.VoiceStates.Where(v => v.UserId == member && v.GuildId == gid)
                                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Deaf, on), r.Http.RequestAborted);
                    }
                    break;
                case "channel_id": break;
                case "nick":
                    ulong needed = self ? GuildPerm.Nick : GuildPerm.Nicknames;
                    if ((auth.Bits & needed) == 0) throw GuildError.Denied();
                    string? nick = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, "nick", 0, 32).Replace("\n", "").Replace("\t", "");
                    fields["nick"] = string.IsNullOrEmpty(nick) ? null : nick; break;
                case "bio": case "avatar": case "banner": case "pronouns": case "theme_colors":
                    if (!self && !await r.HasRight(1UL << 7)) throw GuildError.Denied();
                    if (p.Name is "avatar" or "banner")
                    {
                        fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : await SaveMemberImage(r, gid, member, p.Name, p.Value);
                        break;
                    }
                    fields[p.Name] = p.Name switch {
                        "bio" => String(p.Value, "bio", 0, 190),
                        _ when p.Value.ValueKind == JsonValueKind.Null => null,
                        "pronouns" => String(p.Value, "pronouns", 0, 40),
                        "theme_colors" when p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() == 2 =>
                            JsonSerializer.Serialize(p.Value.EnumerateArray().Select(x => Number(x, "theme_colors", 0, 0xffffff))),
                        _ => throw GuildError.Invalid(p.Name)
                    }; break;
                case "communication_disabled_until":
                    if ((auth.Bits & GuildPerm.Moderate) == 0 || self || target.Owner || (target.Base & GuildPerm.Admin) != 0) throw GuildError.Denied();
                    if (p.Value.ValueKind == JsonValueKind.Null) fields[p.Name] = null;
                    else if (p.Value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) && until <= DateTimeOffset.UtcNow.AddDays(28))
                        // Upstream stores null for a timestamp that is not in the future.
                        fields[p.Name] = until > DateTimeOffset.UtcNow ? until.UtcDateTime : null;
                    else throw GuildError.Invalid(p.Name);
                    break;
                case "roles":
                    if ((auth.Bits & GuildPerm.Roles) == 0) throw GuildError.Denied();
                    if (p.Value.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("roles");
                    var desired = p.Value.EnumerateArray().Select(x => Id(x, "roles")).ToHashSet();
                    desired.Add(gid);
                    foreach (long roleId in desired.Except(target.Roles).Concat(target.Roles.Except(desired)))
                    {
                        var role = await RoleRow(r, gid, roleId);
                        CanManageRole(auth, role);
                        if (desired.Contains(roleId)) CanGrant(auth, role);
                        await SetRole(r, target.MemberIndex, roleId, desired.Contains(roleId));
                    }
                    break;
            }
        }
        await r.Db.Update("members", fields, "id=@m AND guild_id=@g", ("m", member), ("g", gid));
        var updated = await MemberRow(r, gid, member);
        await AuditMemberUpdate(r, gid, member, before, updated);
        if (body.TryGetProperty("roles", out _)) await AuditMemberRoles(r, gid, member, MemberRoleIds(before, gid), MemberRoleIds(updated, gid));
        // GUILD_MEMBER_UPDATE (and the PATCH response) omit the implicit @everyone role, like upstream.
        updated["roles"] = MemberRoleIds(updated, gid);
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", updated);
        // VoiceChannels.setServerMute / move: publish one VOICE_STATE_UPDATE per affected channel audience.
        if (voiceChannel != null && (body.TryGetProperty("mute", out _) || body.TryGetProperty("deaf", out _)) && !moving)
            await PublishVoiceChange(r, gid, member, voiceChannel.Value);
        if (moving) await MoveVoiceMember(r, gid, member, move);
        // discord-oss members/#member_id/index.ts:352: a timeout disconnects the member from
        // voice (VoiceChannels.move(..., null)) unless an explicit channel move was requested.
        else if (fields.TryGetValue("communication_disabled_until", out var timeoutValue) && timeoutValue is DateTime)
            await MoveVoiceMember(r, gid, member, null);
        return Results.Json(updated);
    }

    // Mirrors the gateway's VOICE_STATE_UPDATE shape (GatewayVoice.VoiceFields) for a member in a channel.
    private static async Task PublishVoiceChange(GuildRequest r, long gid, long member, long channel)
    {
        // EF twin of the voice-state projection. Timestamps are stamped UTC the way GuildStore.Rows does.
        await using var ctx = GuildEfWrites.Bound(r);
        var state = await ctx.VoiceStates.AsNoTracking()
            .Where(v => v.UserId == member && v.ChannelId == channel)
            .Select(v => new { v.ChannelId, v.SessionId, v.Deaf, v.Mute, v.SelfDeaf, v.SelfMute, v.SelfVideo, v.SelfStream, v.Suppress, v.RequestToSpeakTimestamp })
            .SingleOrDefaultAsync(r.Http.RequestAborted);
        if (state == null) return;
        var payload = new JsonObject {
            ["guild_id"] = Snow(gid), ["channel_id"] = state.ChannelId == null ? null : Snow(channel), ["user_id"] = Snow(member), ["session_id"] = state.SessionId,
            ["deaf"] = state.Deaf, ["mute"] = state.Mute, ["self_deaf"] = state.SelfDeaf, ["self_mute"] = state.SelfMute,
            ["self_video"] = state.SelfVideo, ["self_stream"] = state.SelfStream, ["suppress"] = state.Suppress,
        };
        if (state.RequestToSpeakTimestamp is DateTime request) payload["request_to_speak_timestamp"] = DateTime.SpecifyKind(request, DateTimeKind.Utc);
        r.Emit(await r.Audience(gid, channel), "VOICE_STATE_UPDATE", payload);
    }

    // VoiceChannels.move: a null destination disconnects; otherwise the state moves to a voice/stage channel
    // (stage applies suppress), the previous channel audience sees the leave and the new one the join.
    private static async Task MoveVoiceMember(GuildRequest r, long gid, long member, long? destination)
    {
        long? from;
        await using (var ctx = GuildEfWrites.Bound(r))
            from = await ctx.VoiceStates.AsNoTracking()
                .Where(v => v.UserId == member && v.GuildId == gid && v.ChannelId != null)
                .Select(v => v.ChannelId).SingleOrDefaultAsync(r.Http.RequestAborted);
        if (destination == null)
        {
            await using var cleared = GuildEfWrites.Bound(r);
            await cleared.VoiceStates.Where(v => v.UserId == member && v.GuildId == gid).ExecuteUpdateAsync(s => s
                .SetProperty(v => v.ChannelId, (long?)null)
                .SetProperty(v => v.GuildId, (long?)null)
                .SetProperty(v => v.SelfStream, (bool?)false)
                .SetProperty(v => v.SelfVideo, false), r.Http.RequestAborted);
        }
        else
        {
            int? channelType;
            await using (var channelCtx = GuildEfWrites.Bound(r))
                channelType = await channelCtx.Channels.AsNoTracking().Where(c => c.Id == destination).Select(c => (int?)c.Type).FirstOrDefaultAsync(r.Http.RequestAborted);
            bool suppress = channelType == 13;
            await using var moved = GuildEfWrites.Bound(r);
            await moved.VoiceStates.Where(v => v.UserId == member && v.GuildId == gid).ExecuteUpdateAsync(s => s
                .SetProperty(v => v.ChannelId, destination)
                .SetProperty(v => v.Suppress, suppress)
                .SetProperty(v => v.SelfStream, (bool?)false), r.Http.RequestAborted);
        }
        if (from != null)
        {
            var left = new JsonObject { ["guild_id"] = Snow(gid), ["channel_id"] = null, ["user_id"] = Snow(member) };
            r.Emit(await r.Audience(gid, from.Value), "VOICE_STATE_UPDATE", left);
        }
        if (destination != null) await PublishVoiceChange(r, gid, member, destination.Value);
        // The member row follows upstream member.assign({ mute, deaf }) already; nothing else to project.
    }

    private static async Task SetRole(GuildRequest r, long index, long role, bool add)
    {
        if (add)
        {
            // IF NOT EXISTS ... INSERT is a multi-statement batch; it stays raw.
            await r.Db.Write("IF NOT EXISTS(SELECT 1 FROM dbo.member_roles WHERE [index]=@i AND role_id=@r) INSERT dbo.member_roles([index],role_id) VALUES(@i,@r)",
                ("i", index), ("r", role));
            return;
        }
        await using var ctx = GuildEfWrites.Bound(r);
        await ctx.MemberRoles.Where(mr => mr.Index == (int)index && mr.RoleId == role).ExecuteDeleteAsync(r.Http.RequestAborted);
    }

    private static void CanGrant(GuildAuthority auth, GuildRow role)
    {
        if ((ulong.Parse((string)role["permissions"]!, CultureInfo.InvariantCulture) & ~auth.Bits) != 0) throw GuildError.Denied();
    }

    private static async Task AssignRole(GuildRequest r, long gid, long member, GuildRow role, GuildAuthority auth, bool add, List<long> audience)
    {
        CanManageRole(auth, role);
        var target = await TargetMember(r, gid, member, auth, true);
        if (target.Roles.Contains(role.Id()) == add) return;
        if (add) CanGrant(auth, role);
        await SetRole(r, target.MemberIndex, role.Id(), add);
        var row = await MemberRow(r, gid, member);
        row["roles"] = MemberRoleIds(row, gid);
        r.Emit(audience, "GUILD_MEMBER_UPDATE", row);
    }

    private static async Task<IResult> ChangeMemberRole(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var role = await RoleRow(r, gid, r.Id("roleId"));
        bool add = HttpMethods.IsPut(r.Http.Request.Method);
        await AssignRole(r, gid, r.Member, role, auth, add, await r.Audience(gid));
        // discord-oss members/#member_id/roles/#role_id/index.ts logs MEMBER_ROLE_UPDATE for the change.
        await AuditMemberAction(r, gid, r.Member, 25, new[] { new Dictionary<string, object?> {
            ["key"] = add ? "$add" : "$remove",
            ["new_value"] = new[] { new { id = Snow(role.Id()), name = role["name"] } }
        } });
        return Results.NoContent();
    }

    // MEMBER_UPDATE (24): AuditLog.diff over the four member fields upstream watches.
    private static async Task AuditMemberUpdate(GuildRequest r, long gid, long member, GuildRow before, GuildRow after)
    {
        var changes = new List<Dictionary<string, object?>>();
        foreach (string key in new[] { "nick", "mute", "deaf", "communication_disabled_until" })
        {
            object? oldValue = before[key], newValue = after[key];
            if (JsonSerializer.Serialize(oldValue) == JsonSerializer.Serialize(newValue)) continue;
            changes.Add(new Dictionary<string, object?> { ["key"] = key, ["old_value"] = oldValue, ["new_value"] = newValue });
        }
        if (changes.Count > 0) await AuditMemberAction(r, gid, member, 24, changes);
    }

    // MEMBER_ROLE_UPDATE (25): $add / $remove with the role id+name, @everyone excluded like upstream.
    private static async Task AuditMemberRoles(GuildRequest r, long gid, long member, IEnumerable<string> before, IEnumerable<string> after)
    {
        var oldRoles = before.ToHashSet(StringComparer.Ordinal);
        var newRoles = after.ToHashSet(StringComparer.Ordinal);
        var added = newRoles.Except(oldRoles).ToArray();
        var removed = oldRoles.Except(newRoles).ToArray();
        if (added.Length == 0 && removed.Length == 0) return;
        Dictionary<string, string?> names;
        await using (var ctx = GuildEfWrites.Bound(r))
            names = await ctx.Roles.AsNoTracking().Where(x => x.GuildId == gid)
                .ToDictionaryAsync(x => Snow(x.Id), x => x.Name, r.Http.RequestAborted);
        var changes = new List<object>();
        if (added.Length > 0) changes.Add(new Dictionary<string, object?> { ["key"] = "$add", ["new_value"] = added.Select(id => new { id, name = names.GetValueOrDefault(id) }).ToArray() });
        if (removed.Length > 0) changes.Add(new Dictionary<string, object?> { ["key"] = "$remove", ["new_value"] = removed.Select(id => new { id, name = names.GetValueOrDefault(id) }).ToArray() });
        await AuditMemberAction(r, gid, member, 25, changes);
    }

    private static Task AuditMemberAction(GuildRequest r, long gid, long? target, int action, object? changes) =>
        r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,@target,@action,@changes,NULL,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User), ("target", target), ("action", action),
            ("changes", JsonSerializer.Serialize(changes ?? Array.Empty<object>())), ("reason", Reason(r)));

    // Member avatar/banner uploads: same data-URI validation and metadata stripping as the account
    // profile media, stored under the upstream guild-member CDN key. The member row keeps the hash.
    private static async Task<string> SaveMemberImage(GuildRequest r, long gid, long member, string field, JsonElement value)
    {
        var invalid = GuildError.Invalid(field);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string uri) throw invalid;
        int comma = uri.IndexOf(',');
        if (comma is <= 0 or > 64 || !uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw invalid;
        var policy = await CdnPolicy.Load(r.Http);
        if (uri.Length - comma - 1 > (policy.Max + 2L) / 3 * 4) throw invalid;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); } catch (FormatException) { throw invalid; }
        if (bytes.Length == 0 || bytes.Length > policy.Max) throw invalid;
        var info = MediaContent.Detect(bytes);
        if (!info.Mime.StartsWith("image/", StringComparison.Ordinal)) throw invalid;
        string hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes));
        var services = r.Http.RequestServices;
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
        await store.Write($"guilds/{gid}/users/{member}/{(field == "avatar" ? "avatars" : "banners")}/{hash}", info.StripMetadata(bytes), r.Http.RequestAborted);
        return hash;
    }

    // rigel members.rs GET /@me: the caller's own member record (the response omits the implicit
    // @everyone role, same as the member-id route).
    private static async Task<IResult> GetSelfMember(GuildRequest r)
    {
        await r.Authority(r.Guild);
        var row = await MemberRow(r, r.Guild, r.User);
        row["roles"] = MemberRoleIds(row, r.Guild);
        return Results.Json(row);
    }

    // rigel guilds/mod.rs POST /{guild_id}/transfer-ownership + services/guild/crud.rs
    // transfer_ownership: only the current owner may transfer, the target must be a live human
    // member, and a password-protected account must confirm its password (auth_service
    // verify_sudo_password). Answers the updated guild and dispatches GUILD_UPDATE.
    private static async Task<IResult> TransferOwnership(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        long owner = Convert.ToInt64(await r.Db.Scalar("SELECT owner_id FROM dbo.guilds WHERE id=@g", ("g", gid)) ?? throw GuildError.Guild(), CultureInfo.InvariantCulture);
        if (owner != r.User) throw GuildError.Denied();
        var body = await r.Body();
        Only(body, "new_owner_id", "password");
        if (!body.TryGetProperty("new_owner_id", out var newOwner)) throw GuildError.Invalid("new_owner_id");
        long target = Id(newOwner, "new_owner_id");
        if (target == r.User) throw GuildError.Invalid("new_owner_id");
        var targetRow = (await r.Db.Rows("SELECT u.bot,u.deleted FROM dbo.members m JOIN dbo.users u ON u.id=m.id WHERE m.guild_id=@g AND m.id=@t", ("g", gid), ("t", target)))
            .SingleOrDefault() ?? throw GuildError.Member();
        if (targetRow["deleted"] is true) throw GuildError.Member();
        if (targetRow["bot"] is true) throw new GuildError(400, 50035, "Cannot transfer guild ownership to a bot account");
        string? hash = await r.Db.Scalar("SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id=@u", ("u", r.User)) as string;
        if (!string.IsNullOrEmpty(hash))
        {
            string? password = body.TryGetProperty("password", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (string.IsNullOrEmpty(password)) throw new GuildError(400, 50018, "Password is required");
            if (password.Length > 1024 || !BCrypt.Net.BCrypt.Verify(password, hash)) throw new GuildError(400, 50018, "Password does not match");
        }
        await r.Db.Write("UPDATE dbo.guilds SET owner_id=@t WHERE id=@g AND owner_id=@u", ("t", target), ("g", gid), ("u", r.User));
        await r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,NULL,1,@changes,@options,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User),
            ("changes", JsonSerializer.Serialize(new[] { new { key = "owner_id", old_value = Snow(r.User), new_value = Snow(target) } })),
            ("options", JsonSerializer.Serialize(new { _target = Snow(gid) })), ("reason", Reason(r)));
        var guild = await LoadGuild(r, gid, true);
        guild.Remove("joined_at");
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", guild);
        return Results.Json(guild);
    }
}
