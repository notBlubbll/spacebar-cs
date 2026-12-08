// SPDX-License-Identifier: AGPL-3.0-or-later
// fb69198a src/api/routes/guilds/#guild_id/voice-states/#user_id/index.ts and src/api/routes/stage-instances.ts.
using System.Data;
using System.Text.Json;

namespace Spacebar.Server;

internal static class StageVoice
{
    internal static void Map(WebApplication app)
    {
        app.MapStageInstances();
        app.MapPatch("/api/guilds/{guild:long}/voice-states/{target}", Update).AddEndpointFilter(MediaEndpoints.ErrorResult);
    }

    private static async Task<IResult> Update(HttpContext ctx,long guild,string target,SpacebarSessions sessions,SpacebarDatabase database,SpacebarEvents events)
    {
        var ct = ctx.RequestAborted;
        var actor = await sessions.FindUserAsync(ctx.Request.Headers.Authorization,ct);
        if (actor == null) return Results.Unauthorized();
        if (target != "@me" && !MediaStore.Id(target)) return Results.BadRequest();
        var user = target == "@me" ? actor.Value : long.Parse(target);
        long channel;
        DateTime? timestamp = null;
        bool changeTimestamp;
        bool? suppress, mute, deaf, video;
        try
        {
            MediaStore.Limit(ctx.Request,16384);
            using var doc = JsonDocument.Parse(await MediaStore.ReadBounded(ctx.Request.Body,16384,ct));
            var body = doc.RootElement;
            if (body.GetProperty("channel_id").GetString() is not string id || !MediaStore.Id(id)) return Results.BadRequest();
            channel = long.Parse(id);
            if (body.TryGetProperty("guild_id",out var g) && g.GetString() != guild.ToString()) return Results.BadRequest();
            bool? Flag(string name) => body.TryGetProperty(name,out var f) ? f.GetBoolean() : null;
            suppress=Flag("suppress"); mute=Flag("self_mute"); deaf=Flag("self_deaf"); video=Flag("self_video");
            changeTimestamp=body.TryGetProperty("request_to_speak_timestamp",out var ts);
            if (changeTimestamp && ts.ValueKind != JsonValueKind.Null)
            {
                if (!ts.TryGetDateTimeOffset(out var when)) return Results.BadRequest();
                timestamp = when.UtcDateTime;
            }
            else if (!changeTimestamp && suppress == false) { changeTimestamp = true; timestamp = DateTime.UtcNow; }
        }
        catch (Exception e) when (e is KeyNotFoundException or JsonException or InvalidOperationException) { return Results.BadRequest(); }

        await using var conn = await database.OpenAsync(ct);
        await using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        var store = new GuildStore(conn,tx,ct);
        int? chan;
        await using (var ef = EfMediaReads.Bound(conn, tx))
            chan = await EfMediaReads.ChannelType(ef, ct, guild, channel);
        if (chan == null) return Results.NotFound();
        if (chan != 13) return Results.BadRequest(new { code=50024,message="Cannot execute action on this channel type" });
        ulong perms = await ChannelAccess.BitsAsync(store,actor.Value,channel);
        const ulong view=1UL<<10, moderate=1UL<<22, request=1UL<<32;
        if ((perms & view)==0 || (user!=actor || suppress==false) && (perms & moderate)==0 || timestamp != null && (perms & (request|moderate))==0) return Results.StatusCode(403);
        // Another member's self flags describe their device. A moderator can only change suppression and a request to speak.
        if (user != actor && suppress==null && !changeTimestamp) return Results.BadRequest();
        if (user != actor) { mute = deaf = video = null; }
        await using var cmd = MediaAttachments.Command(conn,"""
            UPDATE vs SET suppress=COALESCE(@sup,vs.suppress),self_mute=COALESCE(@mute,vs.self_mute),self_deaf=COALESCE(@deaf,vs.self_deaf),self_video=COALESCE(@video,vs.self_video),
               request_to_speak_timestamp=CASE WHEN @change=1 THEN @ts ELSE vs.request_to_speak_timestamp END
            OUTPUT inserted.guild_id,inserted.channel_id,inserted.user_id,inserted.session_id,inserted.suppress,inserted.deaf,inserted.mute,inserted.self_deaf,inserted.self_mute,inserted.self_stream,inserted.self_video,inserted.request_to_speak_timestamp
            FROM dbo.voice_states vs WHERE guild_id=@g AND channel_id=@c AND user_id=@u AND EXISTS(SELECT 1 FROM dbo.members WHERE id=@u AND guild_id=@g)
            """,tx,("sup",suppress),("mute",mute),("deaf",deaf),("video",video),("change",changeTimestamp),("ts",timestamp),("g",guild),("c",channel),("u",user));
        cmd.Parameters["@ts"].SqlDbType = SqlDbType.DateTime2;
        Dictionary<string,object?> state;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return Results.Json(new { code=10065,message="Unknown Voice State" },statusCode:404);
            state = AccountSql.Row(r);
        }
        var member = (await store.Rows("""
            SELECT m.id,m.guild_id,m.nick,m.joined_at,m.deaf,m.mute,m.flags,m.pending,m.avatar,
                (SELECT CONVERT(varchar(20),u.id) id,u.username,u.avatar,u.discriminator,u.bot,u.public_flags FROM dbo.users u WHERE u.id=m.id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
            FROM dbo.members m WHERE m.id=@u AND m.guild_id=@g
            """,("u",user),("g",guild))).Single();
        member["roles"] = (await store.Rows("SELECT role_id FROM dbo.member_roles WHERE [index]=(SELECT [index] FROM dbo.members WHERE id=@u AND guild_id=@g) AND role_id<>@g",("u",user),("g",guild))).Select(row=>row["role_id"]).ToArray();
        state["member"] = member;
        var audience = new List<long>();
        // One channel swept for the whole guild: the identical dbo.channels row repeats per member.
        var memo = new ChannelAccess.LoopCache();
        List<long> members;
        await using (var ef = EfMediaReads.Bound(conn, tx))
            members = await EfMediaReads.MemberIds(ef, ct, guild);
        foreach (var memberId in members)
            if ((await ChannelAccess.BitsAsync(store,memberId,channel,memo) & view)!=0) audience.Add(memberId);
        await tx.CommitAsync(ct);
        foreach (long recipient in audience) events.PublishToUser(recipient,"VOICE_STATE_UPDATE",state);
        return Results.NoContent();
    }
}
