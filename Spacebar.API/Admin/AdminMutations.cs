// SPDX-License-Identifier: AGPL-3.0-or-later
using Spacebar.Models.AdminApi;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

internal static partial class AdminRoutes
{
    private static async Task<IResult> ForceJoin(Request r)
    {
        var join = await r.Body<ForceJoinRequest>();
        if (join.UserId is not long uid || uid <= 0) throw new AdminError(400, "An explicit user_id is required.");
        var gid = r.Id!.Value;
        if (await r.Db.Scalar("SELECT id FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g", ("g",gid)) is null) return Results.NotFound();
        if (await r.Db.Scalar("SELECT id FROM dbo.users WHERE id=@u AND disabled=0 AND deleted=0", ("u",uid)) is null) return Results.NotFound();
        if (await r.Db.Scalar("SELECT id FROM dbo.roles WHERE id=@g AND guild_id=@g", ("g",gid)) is null)
            throw new AdminError(409, "Guild has no @everyone role.");
        var guild = r.ForGuild(uid);
        await GuildEndpoints.AdminJoin(guild, gid, join);
        r.Events.AddRange(guild.Events);
        return Results.Ok(new { entity = "Guild", id = Snow(gid), message = "Guild join forced" });
    }

    private static async Task<IResult> DeleteChannel(Request r)
    {
        long id = r.Id!.Value;
        var channel = (await r.Db.Rows("SELECT id,guild_id,type,parent_id FROM dbo.channels WITH (UPDLOCK) WHERE id=@c", ("c",id))).SingleOrDefault();
        if (channel is null) return Results.NotFound();
        if (await r.Db.Scalar("SELECT TOP (1) id FROM dbo.channels WHERE parent_id=@c", ("c",id)) is not null)
            throw new AdminError(409, "Move or remove child channels before deleting their parent.");
        var guild = r.ForGuild(0);
        var audience = await ChannelAudience(guild, channel);
        if (channel["guild_id"] is not null)
        {
            await GuildEndpoints.AdminUnlinkChannel(guild, channel.Id("guild_id"), id);
        }
        await r.Db.Write("DELETE FROM dbo.channels WHERE id=@c", ("c",id));
        guild.Emit(audience, channel.Int("type") is 10 or 11 or 12 ? "THREAD_DELETE" : "CHANNEL_DELETE", channel);
        r.Events.AddRange(guild.Events);
        return Results.NoContent();
    }

    private static async Task<List<long>> ChannelAudience(GuildRequest r, GuildRow channel) => channel["guild_id"] is not null
        ? await r.Audience(channel.Id("guild_id"), channel.Id())
        : (await r.Db.Rows("SELECT user_id FROM dbo.recipients WHERE channel_id=@c", ("c",channel.Id()))).Select(row => row.Id("user_id")).ToList();

    private static async Task<IResult> DeleteUser(Request r)
    {
        long uid = r.Id!.Value;
        var user = (await r.Db.Rows("SELECT id,username,discriminator,avatar,bot FROM dbo.users WITH (UPDLOCK) WHERE id=@u", ("u",uid))).SingleOrDefault();
        if (user is null) return Results.NotFound();
        bool ban = r.Flag("ban");
        int chunk = r.Number("messageDeleteChunkSize", 100, 1, 1000);
        if (ban) await BanUser(r, uid);

        // The native user-delete trigger includes member_id as well as author_id. Capture
        // the same set for recipient-scoped notifications and channel counters, including DMs.
        var channels = await r.Db.Rows("""
            SELECT c.id,c.guild_id FROM dbo.channels c WHERE EXISTS
              (SELECT 1 FROM dbo.messages m WHERE m.channel_id=c.id AND (m.author_id=@u OR m.member_id=@u))
            """, ("u",uid));
        var guild = r.ForGuild(uid);
        foreach (var channel in channels)
        {
            var cid = channel.Id();
            var visible = await r.Db.Rows("SELECT id FROM dbo.messages WHERE channel_id=@c AND (author_id=@u OR member_id=@u) AND (flags&64)=0 ORDER BY id", ("c",cid),("u",uid));
            var audience = await ChannelAudience(guild, channel);
            foreach (var batch in visible.Select(row => Snow(row.Id())).Chunk(chunk))
                guild.Emit(audience, "MESSAGE_DELETE_BULK", new { ids = batch, channel_id = Snow(cid), guild_id = channel["guild_id"] });
        }
        var memberships = await r.Db.Rows("SELECT guild_id FROM dbo.members WHERE id=@u", ("u",uid));
        foreach (var membership in memberships)
        {
            long gid = membership.Id("guild_id");
            guild.Emit(await guild.Audience(gid), "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user });
        }
        await r.Db.Write("""
            DECLARE @settings int=(SELECT settings_index FROM dbo.users WHERE id=@u);
            UPDATE g SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE member_count END
              FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id WHERE m.id=@u;
            DELETE FROM dbo.user_settings_protos WHERE user_id=@u;
            DELETE FROM dbo.users WHERE id=@u;
            DELETE FROM dbo.user_settings WHERE [index]=@settings AND NOT EXISTS (SELECT 1 FROM dbo.users WHERE settings_index=@settings);
            """, ("u",uid));
        foreach (var channel in channels)
            await r.Db.Write("""
                UPDATE c SET last_message_id=(SELECT MAX(id) FROM dbo.messages WHERE channel_id=c.id AND (flags&64)=0),
                             message_count=CASE WHEN type IN (10,11,12) THEN (SELECT COUNT(*) FROM dbo.messages WHERE channel_id=c.id) ELSE message_count END
                  FROM dbo.channels c WHERE c.id=@c
                """, ("c",channel.Id()));
        r.Events.AddRange(guild.Events);
        r.Events.Add((uid, "SB_SESSION_REMOVE", new { }));
        return Results.NoContent();
    }

    private static async Task BanUser(Request r, long uid)
    {
        var addresses = await r.Db.Rows("SELECT DISTINCT last_seen_ip FROM dbo.sessions WHERE user_id=@u AND last_seen_ip IS NOT NULL", ("u",uid));
        // The source schema's unique origin FK admits at most one derived IP ban per
        // parent. Keep each pair linked while retaining a user ban even with no sessions.
        foreach (var ip in addresses.Select(row => (string?)row["last_seen_ip"]).DefaultIfEmpty())
        {
            var parent = r.Next();
            await r.Db.Write("INSERT dbo.instance_bans(id,user_id,reason) VALUES(@id,@u,N'Admin API: user deletion')", ("id",parent),("u",uid));
            if (ip is not null)
                await r.Db.Write("""
                    INSERT dbo.instance_bans(id,ip_address,is_from_other_instance_ban,origin_instance_ban_id,reason)
                    VALUES(@id,@ip,1,@parent,N'Admin API: user deletion')
                    """, ("id",r.Next()),("ip",ip),("parent",parent));
        }
    }
}

// Share the HTTP domain's membership defaults, ACL projections and committed gateway
// payloads. The operator identity is the mTLS peer, never the target Spacebar account.
public static partial class GuildEndpoints
{
    internal static async Task AdminJoin(GuildRequest r, long gid, ForceJoinRequest join)
    {
        bool newMember = await r.Db.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g",gid),("u",r.User)) is null;
        if (newMember) await AddMember(r, gid);
        if (join.MakeOwner)
        {
            if (await r.Db.Write("UPDATE dbo.guilds SET owner_id=@u WHERE id=@g AND (owner_id IS NULL OR owner_id<>@u)", ("g",gid),("u",r.User)) != 0)
                r.Emit(await r.Audience(gid), "GUILD_UPDATE", await LoadGuild(r, gid));
        }
        else if (join.MakeAdmin)
        {
            var existingRole = await r.Db.Scalar("SELECT TOP (1) id FROM dbo.roles WHERE guild_id=@g AND id<>@g AND managed=0 AND permissions IN ('8','9') ORDER BY position,id", ("g",gid));
            long role = existingRole is long id ? id : r.Next();
            if (existingRole is null)
            {
                await r.Db.Write("""
                    INSERT dbo.roles(id,guild_id,name,permissions,color,colors,position,hoist,mentionable)
                    SELECT @role,@g,N'Instance administrator',N'8',0,N'{"primary_color":0}',MAX(position)+1,0,0 FROM dbo.roles WHERE guild_id=@g
                    """, ("g",gid),("role",role));
                r.Emit(await r.Audience(gid), "GUILD_ROLE_CREATE", new { guild_id = Snow(gid), role = await RoleRow(r,gid,role) });
            }
            int assigned = await r.Db.Write("""
                INSERT dbo.member_roles([index],role_id) SELECT m.[index],@role FROM dbo.members m WHERE m.guild_id=@g AND m.id=@u
                AND NOT EXISTS(SELECT 1 FROM dbo.member_roles x WHERE x.[index]=m.[index] AND x.role_id=@role)
                """, ("g",gid),("u",r.User),("role",role));
            if (assigned != 0 && !newMember) r.Emit(await r.Audience(gid), "GUILD_MEMBER_UPDATE", await MemberRow(r,gid,r.User));
        }
        if (newMember) await JoinedGuild(r, gid);
    }

    internal static async Task AdminUnlinkChannel(GuildRequest r, long gid, long cid)
    {
        var order = await ChannelOrder(r,gid);
        order.RemoveAll(id => id == Snow(cid));
        await SaveOrder(r,gid,order);
        await r.Db.Write("""
            UPDATE dbo.guilds SET afk_channel_id=NULLIF(afk_channel_id,@c),system_channel_id=NULLIF(system_channel_id,@c),
                rules_channel_id=NULLIF(rules_channel_id,@c),public_updates_channel_id=NULLIF(public_updates_channel_id,@c),
                widget_channel_id=NULLIF(widget_channel_id,@c),safety_alerts_channel_id=NULLIF(safety_alerts_channel_id,@c) WHERE id=@g
            """, ("g",gid),("c",cid));
    }
}
