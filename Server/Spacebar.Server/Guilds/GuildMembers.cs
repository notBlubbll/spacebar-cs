// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapMembers(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/members", ListMembers);
        Map(app, "GET", GuildPath + "/members/search", ListMembers);
        Map(app, "GET", MemberPath, async r => { await r.Authority(r.Guild); return Results.Json(await MemberRow(r, r.Guild, r.Member)); });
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
            m.theme_colors,m.pronouns,m.communication_disabled_until,m.flags,
            (SELECT {UserFields} FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) AS [user],
            (SELECT CONCAT('[',STRING_AGG(CONVERT(nvarchar(max),CONCAT('"',r.id,'"')),',') WITHIN GROUP(ORDER BY r.position,r.id),']')
               FROM dbo.roles r JOIN dbo.member_roles mr ON mr.role_id=r.id WHERE mr.[index]=m.[index] AND r.guild_id=m.guild_id) AS roles
        FROM dbo.members m JOIN dbo.users u ON u.id=m.id WHERE m.guild_id=@g
        """;

    private static async Task<GuildRow> MemberRow(GuildRequest r, long gid, long member) =>
        (await r.Db.Rows(MemberSelect + " AND m.id=@u", ("g", gid), ("u", member), ("limit", 1))).FirstOrDefault() ?? throw GuildError.Member();

    private static int QueryLimit(GuildRequest r, int max)
    {
        var query = r.Http.Request.Query;
        if (!query.ContainsKey("limit")) return 1;
        if (!int.TryParse(query["limit"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit < 1 || limit > max) throw GuildError.Invalid("limit");
        return limit;
    }

    private static async Task<IResult> ListMembers(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        var q = r.Http.Request.Query;
        long after = q.ContainsKey("after") && q["after"] != "0" ? Id(q["after"].ToString(), "after") : 0;
        bool search = r.Http.Request.Path.Value!.EndsWith("/search", StringComparison.OrdinalIgnoreCase);
        string needle = q["query"].ToString();
        if (search && (!q.ContainsKey("query") || needle.Length > 100)) throw GuildError.Invalid("query");
        return Results.Json(await r.Db.Rows(MemberSelect + """

            AND m.id>@after AND (@search=0 OR CHARINDEX(@needle,u.username COLLATE Latin1_General_100_CI_AS)>0
                OR CHARINDEX(@needle,m.nick COLLATE Latin1_General_100_CI_AS)>0) ORDER BY m.id
            """, ("g", gid), ("after", after), ("limit", QueryLimit(r, 1000)), ("search", search), ("needle", needle)));
    }

    private static async Task CheckGuildLimit(GuildRequest r)
    {
        int max = await Setting(r, "limits_user_maxGuilds", 1048576);
        var count = Convert.ToInt32(await r.Db.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=@u", ("u", r.User)));
        if (count >= max && !await r.HasRight(1UL << 2)) throw new GuildError(403, 30001, $"Maximum number of guilds reached ({max})");
    }

    private static async Task<T> Setting<T>(GuildRequest r, string key, T fallback)
    {
        var section = r.Http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
        if (section.Exists()) return section.Get<T>()!;
        var json = await r.Db.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@k", ("k", key)) as string;
        return json == null ? fallback : JsonSerializer.Deserialize<T>(json) ?? fallback;
    }

    private static async Task AddMember(GuildRequest r, long gid, string? inviteCode = null, int? joinSource = null)
    {
        await r.Db.Write("""
            INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,bio,flags,settings)
              SELECT @u,id,SYSUTCDATETIME(),0,0,0,N'',0,
                JSON_MODIFY(N'{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}',
                   '$.message_notifications',COALESCE(default_message_notifications,1)) FROM dbo.guilds WHERE id=@g;
            INSERT dbo.member_roles([index],role_id) SELECT [index],@g FROM dbo.members WHERE guild_id=@g AND id=@u;
            UPDATE dbo.guilds SET member_count=COALESCE(member_count,0)+1 WHERE id=@g
            """, ("g", gid), ("u", r.User));
        // discord-oss Member.addToGuild ends with GuildInsights.recordJoin(guild_id, source).
        await RecordInsightJoin(r.Db, gid, inviteCode, joinSource);
    }

    private static async Task<GuildRow> JoinedGuild(GuildRequest r, long gid)
    {
        var guild = await LoadGuild(r, gid, true);
        var channels = await VisibleChannels(r, gid);
        var member = await MemberRow(r, gid, r.User);
        guild["channels"] = channels.Where(x => x.Int("type") is not (10 or 11 or 12)).ToList();
        guild["threads"] = channels.Where(x => x.Int("type") is 10 or 11 or 12).ToList();
        guild["members"] = new[] { member };
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_ADD", member);
        r.Emit([r.User], "GUILD_CREATE", guild);
        return guild;
    }

    private static async Task<IResult> JoinGuild(GuildRequest r)
    {
        if (r.Route("memberId") != "@me") throw new GuildError(403, 50026, "Missing required OAuth2 scope");
        if (!await r.HasRight(1UL << 19)) throw GuildError.Denied();
        if (await r.Db.Scalar("SELECT bot FROM dbo.users WHERE id=@u", ("u", r.User)) is true && !await Setting(r, "user_botsCanUseInvites", false)) throw GuildError.Denied();
        long gid = r.Guild;
        var json = await r.Db.Scalar("SELECT features FROM dbo.guilds WHERE id=@g", ("g", gid)) as string;
        if (json == null || !JsonSerializer.Deserialize<List<string>>(json)!.Contains("DISCOVERABLE")) throw GuildError.Guild();
        if (await r.Db.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND user_id=@u", ("g", gid), ("u", r.User)) != null) throw new GuildError(403, 40007, "The user is banned from this guild");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) != null) throw new GuildError(400, 0, "Already a member");
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g AND member_count>=max_members", ("g", gid)) != null) throw new GuildError(403, 30019, "Maximum number of guild members reached");
        await CheckGuildLimit(r);
        await AddMember(r, gid);
        return Results.Json(await JoinedGuild(r, gid));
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
        if (self && auth.Owner) throw new GuildError(400, 0, "You cannot leave your own guild");
        if (!await r.HasRight(self ? 1UL << 34 : 1UL << 33)) throw GuildError.Denied();
        if (self && await Setting(r, "guild_autoJoin_enabled", true) && !await Setting(r, "guild_autoJoin_canLeave", true) &&
            (await ConfiguredAutoJoinGuilds(r)).Contains(gid))
            throw new GuildError(400, 0, "Cannot leave an instance auto-join guild");
        await TargetMember(r, gid, member, auth, self);
        var user = await PublicUser(r, member);
        // discord-oss Member.removeFromGuild: GuildInsights.recordLeave(guild_id, joined_at) before the row goes.
        var joined = (await r.Db.Rows("SELECT joined_at FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", member))).FirstOrDefault();
        await RecordInsightLeave(r.Db, gid, joined?["joined_at"] as DateTime?);
        await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@u; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g",
            ("g", gid), ("u", member));
        r.Emit([member], "GUILD_DELETE", new { id = Snow(gid) });
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user });
        return Results.NoContent();
    }

    private static async Task<IResult> EditMember(GuildRequest r)
    {
        long gid = r.Guild, member = r.Member;
        var auth = await r.Authority(gid);
        var body = await r.Body();
        bool nicknameOnly = r.Http.Request.Path.Value!.TrimEnd('/').EndsWith("/nick", StringComparison.OrdinalIgnoreCase);
        if (nicknameOnly) { Only(body, "nick"); if (!body.TryGetProperty("nick", out _)) throw GuildError.Invalid("nick"); }
        else if (r.Http.Request.Path.Value!.Contains("/profile/", StringComparison.OrdinalIgnoreCase)) Only(body, "nick", "avatar", "bio", "banner", "pronouns", "theme_colors");
        else Only(body, "nick", "roles", "bio", "avatar", "communication_disabled_until", "mute", "deaf", "channel_id");
        bool self = member == r.User;
        var target = await TargetMember(r, gid, member, auth, true);
        var fields = new Dictionary<string, object?>();
        // discord-oss members/#member_id/index.ts: mute/deaf/channel_id act on the target's live voice state.
        // Each needs its permission on the guild AND on the voice channel the target is connected to,
        // and the target must be connected at all (TARGET_USER_IS_NOT_CONNECTED_TO_VOICE).
        var voice = (await r.Db.Rows("SELECT id,channel_id FROM dbo.voice_states WHERE user_id=@m AND guild_id=@g AND channel_id IS NOT NULL", ("m", member), ("g", gid))).FirstOrDefault();
        foreach (var name in new[] { "mute", "deaf", "channel_id" })
            if (body.TryGetProperty(name, out _))
            {
                ulong needed = name == "mute" ? MuteMembers : name == "deaf" ? DeafenMembers : MoveMembers;
                if ((auth.Bits & needed) == 0) throw GuildError.Denied();
                if (voice == null) throw new GuildError(400, 10032, "Target user is not connected to voice");
                if ((await ChannelAccess.BitsAsync(r.Db, r.User, voice.Id("channel_id")) & needed) == 0) throw GuildError.Denied();
            }
        long? move = body.TryGetProperty("channel_id", out var destination) && destination.ValueKind != JsonValueKind.Null ? Id(destination, "channel_id") : body.TryGetProperty("channel_id", out _) ? null : null;
        bool moving = body.TryGetProperty("channel_id", out _);
        if (moving && move != null)
        {
            if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g AND type IN (2,13)", ("c", move), ("g", gid)) == null) throw GuildError.Channel();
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
                    if (voice != null) await r.Db.Write($"UPDATE dbo.voice_states SET {p.Name}=@v WHERE user_id=@m AND guild_id=@g", ("v", fields[p.Name]), ("m", member), ("g", gid));
                    break;
                case "channel_id": break;
                case "nick":
                    ulong needed = self ? GuildPerm.Nick : GuildPerm.Nicknames;
                    if ((auth.Bits & needed) == 0) throw GuildError.Denied();
                    string? nick = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, "nick", 0, 32).Replace("\n", "").Replace("\t", "");
                    fields["nick"] = string.IsNullOrEmpty(nick) ? null : nick; break;
                case "bio": case "avatar": case "banner": case "pronouns": case "theme_colors":
                    if (!self && !await r.HasRight(1UL << 7)) throw GuildError.Denied();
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
                    else if (p.Value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) && until <= DateTimeOffset.UtcNow.AddDays(28)) fields[p.Name] = until.UtcDateTime;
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
        r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", updated);
        // VoiceChannels.setServerMute / move: publish one VOICE_STATE_UPDATE per affected channel audience.
        if (voice != null && (body.TryGetProperty("mute", out _) || body.TryGetProperty("deaf", out _)) && !moving)
            await PublishVoiceChange(r, gid, member, voice.Id("channel_id"));
        if (moving) await MoveVoiceMember(r, gid, member, move);
        return Results.Json(updated);
    }

    // Mirrors the gateway's VOICE_STATE_UPDATE shape (GatewayVoice.VoiceFields) for a member in a channel.
    private static async Task PublishVoiceChange(GuildRequest r, long gid, long member, long channel)
    {
        var state = (await r.Db.Rows("SELECT guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,self_stream,suppress,request_to_speak_timestamp FROM dbo.voice_states WHERE user_id=@u AND channel_id=@c", ("u", member), ("c", channel))).SingleOrDefault();
        if (state == null) return;
        // GuildRow cells are plain CLR values: hand them to JSON as native values (bools stay bools).
        var payload = new JsonObject {
            ["guild_id"] = Snow(gid), ["channel_id"] = state["channel_id"] == null ? null : Snow(channel), ["user_id"] = Snow(member), ["session_id"] = state["session_id"]?.ToString(),
            ["deaf"] = Convert.ToBoolean(state["deaf"]), ["mute"] = Convert.ToBoolean(state["mute"]), ["self_deaf"] = Convert.ToBoolean(state["self_deaf"]), ["self_mute"] = Convert.ToBoolean(state["self_mute"]),
            ["self_video"] = Convert.ToBoolean(state["self_video"]), ["self_stream"] = state["self_stream"] == null ? null : Convert.ToBoolean(state["self_stream"]), ["suppress"] = Convert.ToBoolean(state["suppress"]),
        };
        if (state["request_to_speak_timestamp"] is DateTime request) payload["request_to_speak_timestamp"] = request;
        r.Emit(await r.Audience(gid, channel), "VOICE_STATE_UPDATE", payload);
    }

    // VoiceChannels.move: a null destination disconnects; otherwise the state moves to a voice/stage channel
    // (stage applies suppress), the previous channel audience sees the leave and the new one the join.
    private static async Task MoveVoiceMember(GuildRequest r, long gid, long member, long? destination)
    {
        var previous = (await r.Db.Rows("SELECT channel_id FROM dbo.voice_states WHERE user_id=@u AND guild_id=@g AND channel_id IS NOT NULL", ("u", member), ("g", gid))).SingleOrDefault();
        long? from = previous?["channel_id"] == null ? null : previous.Id("channel_id");
        if (destination == null)
        {
            await r.Db.Write("UPDATE dbo.voice_states SET channel_id=NULL,guild_id=NULL,self_stream=0,self_video=0 WHERE user_id=@u AND guild_id=@g", ("u", member), ("g", gid));
        }
        else
        {
            await r.Db.Write("UPDATE dbo.voice_states SET channel_id=@c,suppress=CASE WHEN (SELECT type FROM dbo.channels WHERE id=@c)=13 THEN 1 ELSE 0 END,self_stream=0 WHERE user_id=@u AND guild_id=@g",
                ("c", destination), ("u", member), ("g", gid));
        }
        if (from != null)
        {
            var left = new JsonObject { ["guild_id"] = Snow(gid), ["channel_id"] = null, ["user_id"] = Snow(member) };
            r.Emit(await r.Audience(gid, from.Value), "VOICE_STATE_UPDATE", left);
        }
        if (destination != null) await PublishVoiceChange(r, gid, member, destination.Value);
        // The member row follows upstream member.assign({ mute, deaf }) already; nothing else to project.
    }

    private static Task SetRole(GuildRequest r, long index, long role, bool add) => r.Db.Write(add ?
        "IF NOT EXISTS(SELECT 1 FROM dbo.member_roles WHERE [index]=@i AND role_id=@r) INSERT dbo.member_roles([index],role_id) VALUES(@i,@r)" :
        "DELETE FROM dbo.member_roles WHERE [index]=@i AND role_id=@r", ("i", index), ("r", role));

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
        r.Emit(audience, "GUILD_MEMBER_UPDATE", await MemberRow(r, gid, member));
    }

    private static async Task<IResult> ChangeMemberRole(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var role = await RoleRow(r, gid, r.Id("roleId"));
        await AssignRole(r, gid, r.Member, role, auth, HttpMethods.IsPut(r.Http.Request.Method), await r.Audience(gid));
        return Results.NoContent();
    }
}
