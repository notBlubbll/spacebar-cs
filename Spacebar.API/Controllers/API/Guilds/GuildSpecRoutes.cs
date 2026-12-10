// SPDX-License-Identifier: AGPL-3.0-or-later
// Official discord-api-spec routes for guilds: self member PATCH, computed member/role
// permissions, guild preview and self voice-state GET/PATCH.
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // Registered from MapGuilds. The literal "@me" segments outrank the parameter routes
    // ({memberId}, {userId}, {target}) in ASP.NET's route precedence order.
    private static void MapSpecRoutes(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/permissions/member/{userId}", MemberPermissions);
        Map(app, "GET", GuildPath + "/permissions/role/{roleId}", RolePermissions);
        Map(app, "GET", GuildPath + "/preview", Preview);
        Map(app, "GET", GuildPath + "/voice-states/@me", GetSelfVoiceState);
        Map(app, "PATCH", GuildPath + "/voice-states/@me", UpdateSelfVoiceState);
    }

    private static ulong RoleBits(GuildRow role) =>
        ulong.TryParse(role["permissions"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) ? bits : 0;

    // PermissionsResponse: { permissions: "<bitfield>" }. The member answer is the fully cascaded
    // guild-level set: every role including @everyone, with owner/admin elevated to ALL and the
    // timeout/quarantine restriction applied (ChannelAccess.GuildAsync).
    private static async Task<IResult> MemberPermissions(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        long userId = r.Id("userId");
        var authority = await ChannelAccess.GuildAsync(r.Db, userId, gid) ?? throw GuildError.Member();
        return Results.Json(new { permissions = authority.Bits.ToString(CultureInfo.InvariantCulture) });
    }

    // PermissionsResponse: the role's own permissions ORed with @everyone's, with ADMINISTRATOR
    // expanded to ALL. @everyone itself resolves to its stored bits.
    private static async Task<IResult> RolePermissions(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        long roleId = r.Id("roleId");
        var everyone = await RoleRow(r, gid, gid);
        var role = roleId == gid ? everyone : await RoleRow(r, gid, roleId);
        ulong bits = RoleBits(everyone) | RoleBits(role);
        if ((bits & GuildPerm.Admin) != 0) bits = GuildPerm.All;
        return Results.Json(new { permissions = bits.ToString(CultureInfo.InvariantCulture) });
    }

    // GuildPreviewResponse. discord-oss preview.ts is readable by guild members and by anyone
    // for a DISCOVERABLE guild; every other caller gets UNKNOWN_GUILD.
    private static async Task<IResult> Preview(GuildRequest r)
    {
        long gid = r.Guild;
        var guild = (await r.Db.Rows("""
            SELECT id,name,icon,description,home_header,splash,discovery_splash,features,
                (SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g) AS member_count,
                (SELECT COUNT(*) FROM dbo.members m
                    OUTER APPLY (SELECT TOP(1) s.status FROM dbo.sessions s WHERE s.user_id=m.id AND s.is_admin_session=0
                        ORDER BY CASE s.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 WHEN 'dnd' THEN 2 WHEN 'testing' THEN 3 WHEN 'invisible' THEN 4 WHEN 'offline' THEN 5 ELSE 6 END,
                            s.last_seen DESC) p
                    WHERE m.guild_id=@g AND p.status IN ('online','idle','dnd','testing')) AS presence_count
            FROM dbo.guilds WHERE id=@g
            """, ("g", gid))).SingleOrDefault() ?? throw GuildError.Guild();
        bool member = await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", gid), ("u", r.User)) != null;
        bool discoverable = guild["features"] is JsonElement features && features.ValueKind == JsonValueKind.Array &&
            features.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "DISCOVERABLE");
        if (!member && !discoverable) throw GuildError.Guild();
        var emojis = await r.Db.Rows("SELECT id,name,animated,available,managed,require_colons,roles FROM dbo.emojis WHERE guild_id=@g ORDER BY id", ("g", gid));
        var stickers = await r.Db.Rows("SELECT id,name,description,available,tags,pack_id,guild_id,type,format_type FROM dbo.stickers WHERE guild_id=@g ORDER BY id", ("g", gid));
        return Results.Json(new
        {
            id = guild["id"], name = guild["name"], icon = guild["icon"], description = guild["description"],
            home_header = guild["home_header"], splash = guild["splash"], discovery_splash = guild["discovery_splash"],
            features = guild["features"],
            approximate_member_count = guild["member_count"] is int members ? members : 0,
            approximate_presence_count = guild["presence_count"] is int presences ? presences : 0,
            emojis, stickers
        });
    }

    // VoiceStateResponse for the caller, or null when there is no state (or no channel).
    // Cells mirror GuildStore.Rows: ids stringify, booleans box, the timestamp is stamped UTC.
    private static async Task<Dictionary<string, object?>?> ReadSelfVoiceState(GuildRequest r, long gid)
    {
        var voice = (await r.Db.Rows("""
            SELECT channel_id,session_id,deaf,mute,self_deaf,self_mute,self_video,self_stream,suppress,request_to_speak_timestamp
            FROM dbo.voice_states WHERE guild_id=@g AND user_id=@u
            """, ("g", gid), ("u", r.User))).SingleOrDefault();
        if (voice == null || voice["channel_id"] == null) return null;
        var member = await MemberRow(r, gid, r.User);
        member["roles"] = MemberRoleIds(member, gid);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["guild_id"] = Snow(gid), ["channel_id"] = voice["channel_id"], ["user_id"] = Snow(r.User),
            ["session_id"] = voice["session_id"], ["deaf"] = voice["deaf"], ["mute"] = voice["mute"],
            ["self_deaf"] = voice["self_deaf"], ["self_mute"] = voice["self_mute"], ["self_video"] = voice["self_video"],
            ["self_stream"] = voice["self_stream"] is bool stream && stream, ["suppress"] = voice["suppress"],
            ["request_to_speak_timestamp"] = voice["request_to_speak_timestamp"], ["member"] = member,
        };
    }

    private static async Task<IResult> GetSelfVoiceState(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        return Results.Json(await ReadSelfVoiceState(r, gid) ?? throw new GuildError(404, 10065, "Unknown Voice State"));
    }

    // UpdateSelfVoiceStateRequestPartial: channel_id (join/move/disconnect), suppress and
    // request_to_speak_timestamp. 204 on success, like the StageVoice PATCH.
    private static async Task<IResult> UpdateSelfVoiceState(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        var body = await r.Body();
        Only(body, "request_to_speak_timestamp", "suppress", "channel_id");
        var current = (await r.Db.Rows("SELECT channel_id FROM dbo.voice_states WHERE guild_id=@g AND user_id=@u",
            ("g", gid), ("u", r.User))).SingleOrDefault() ?? throw new GuildError(404, 10065, "Unknown Voice State");
        long? from = current["channel_id"] is string text ? long.Parse(text, CultureInfo.InvariantCulture) : null;

        bool moving = body.TryGetProperty("channel_id", out var channelValue);
        long? destination = from;
        if (moving)
        {
            destination = channelValue.ValueKind == JsonValueKind.Null ? null : Id(channelValue, "channel_id");
            if (destination != null)
            {
                var channel = (await r.Db.Rows("SELECT type FROM dbo.channels WHERE id=@c AND guild_id=@g",
                    ("c", destination), ("g", gid))).SingleOrDefault() ?? throw GuildError.Channel();
                if (channel.Int("type") is not (2 or 13)) throw new GuildError(400, 50024, "Cannot execute action on this channel type");
                const ulong connect = 1UL << 20;
                if ((await ChannelAccess.BitsAsync(r.Db, r.User, destination.Value) & (GuildPerm.View | connect)) != (GuildPerm.View | connect))
                    throw GuildError.Denied();
            }
        }

        bool? suppress = body.TryGetProperty("suppress", out var suppressValue) && suppressValue.ValueKind != JsonValueKind.Null
            ? Bool(suppressValue, "suppress") : null;
        bool changeTimestamp = body.TryGetProperty("request_to_speak_timestamp", out var stampValue);
        DateTime? timestamp = null;
        if (changeTimestamp && stampValue.ValueKind != JsonValueKind.Null)
        {
            if (!stampValue.TryGetDateTimeOffset(out var when)) throw GuildError.Invalid("request_to_speak_timestamp");
            timestamp = when.UtcDateTime;
        }
        long? permissionChannel = destination ?? from;
        if (permissionChannel != null)
        {
            ulong permissions = await ChannelAccess.BitsAsync(r.Db, r.User, permissionChannel.Value);
            const ulong moderate = 1UL << 22, requestToSpeak = 1UL << 32;
            // Clearing suppression and raising a speak request are moderator actions; self-suppression is not.
            if (suppress == false && (permissions & moderate) == 0) throw GuildError.Denied();
            if (timestamp != null && (permissions & (requestToSpeak | moderate)) == 0) throw GuildError.Denied();
        }

        await r.Db.Write("""
            UPDATE dbo.voice_states SET
                channel_id=CASE WHEN @moving=1 THEN @channel ELSE channel_id END,
                guild_id=CASE WHEN @moving=1 THEN @guild ELSE guild_id END,
                suppress=COALESCE(@suppress,suppress),
                request_to_speak_timestamp=CASE WHEN @change=1 THEN @timestamp ELSE request_to_speak_timestamp END
            WHERE guild_id=@g AND user_id=@u
            """, ("moving", moving), ("channel", destination), ("guild", destination == null ? null : gid),
            ("suppress", suppress), ("change", changeTimestamp), ("timestamp", timestamp), ("g", gid), ("u", r.User));

        if (from != null && from != destination)
            r.Emit(await r.Audience(gid, from.Value), "VOICE_STATE_UPDATE",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["guild_id"] = Snow(gid), ["channel_id"] = null, ["user_id"] = Snow(r.User) });
        if (destination != null)
            r.Emit(await r.Audience(gid, destination.Value), "VOICE_STATE_UPDATE", await ReadSelfVoiceState(r, gid) ?? new Dictionary<string, object?>());
        return Results.NoContent();
    }
}
