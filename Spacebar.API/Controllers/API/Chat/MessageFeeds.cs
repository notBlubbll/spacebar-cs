using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a: src/api/routes/channels/preload-messages.ts, users/#user_id/messages.ts and users/@me/mentions.ts.
    private static async Task<IResult> Preload(Request r)
    {
        var body = await r.Body();
        var requested = ArrayField(body,body["channels"] == null ? "channel_ids" : "channels");
        // Upstream answers this one with code 400 (not the generic 50035) and the limit in the text.
        var maxPreload = r.Policy.Number("limits_message_maxPreloadCount",100);
        if (requested.Count > maxPreload) throw new ChatError(400,400,$"Cannot preload more than {maxPreload} channels at once.");
        var channels = requested.Select(n => Snowflake(n?.ToString(),"channels")).Distinct().ToArray();
        var ids = new List<long>();
        // discord-oss preload-messages.ts: newest message per channel, but an ephemeral row
        // (flags bit 6) is kept only when interaction_metadata.user_id is the requester.
        foreach (var ch in channels)
        {
            if (!await r.CanRead(ch)) continue;
            var last = await r.Scalar("""
                SELECT TOP(1) m.id FROM dbo.messages m WHERE m.channel_id=@c
                  AND ((m.flags & 64)<>64 OR JSON_VALUE(m.interaction_metadata,'$.user_id')=@requester)
                ORDER BY m.[timestamp] DESC, m.id DESC
                """, ("@c", ch), ("@requester", Id(r.User)));
            if (last is not null) ids.Add(Convert.ToInt64(last, System.Globalization.CultureInfo.InvariantCulture));
        }
        // The selected ephemeral row is the requester's own; LoadMessages normally hides
        // ephemeral history, so the preload read opts in after the channel-level check above.
        var messages = await ForViewer(r,await LoadMessages(r,ids,channels,false,includeEphemeral:true));
        foreach (var message in messages) message.Remove("reactions");
        return Results.Json(messages);
    }

    private static async Task<IResult> UserMessages(Request r)
    {
        var user = r.RouteId("userId");
        if (!await EfChatReads.UserExists(EfChatReads.Context(r.Services),r.Ct,user)) throw new ChatError(404,10013,"Unknown user");
        // Plain TOP(1) DM lookup on the request's own connection: both users are recipients and the
        // recipient count is 1 for a note-to-self, otherwise 2. Ordered by channel id.
        int expected = user == r.User ? 1 : 2;
        long? channel;
        await using (var ef = EfChatReads.Bound(r.Db))
            channel = await ef.Channels
                .Where(c => c.GuildId == null && c.Type == 1
                    && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == user)
                    && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == r.User)
                    && ef.Recipients.Count(rc => rc.ChannelId == c.Id) == expected)
                .OrderBy(c => c.Id).Select(c => (long?)c.Id).FirstOrDefaultAsync(r.Ct);
        if (channel == null || !await r.CanRead(channel.Value)) return Results.Json(new JsonArray());
        // users/#user_id/messages.ts clamps: Math.min(Math.max(limit ? Number(limit) : 50, 1), maxPreloadCount).
        int limit = r.ClampNumber("limit",50,1,r.Policy.Number("limits_message_maxPreloadCount",100));
        var ids = await EfChatReads.HistoryPage(EfChatReads.Context(r.Services),r.Ct,channel.Value,limit,null,null,null);
        var partials = (await LoadMessages(r,ids,[channel.Value],false)).Select(m => new {id=m["id"],channel_id=m["channel_id"],type=m["type"],
            content=m["content"],author=m["author"],flags=m["flags"]});
        return Results.Json(partials);
    }

    private static async Task<IResult> MentionInbox(Request r)
    {
        long? guild = QueryId(r,"guild_id");
        long? before = QueryId(r,"before");
        var candidates = await EfChatReads.MentionCandidates(EfChatReads.Context(r.Services),r.Ct,guild,r.User);
        var channels = new List<long>();
        var store = new GuildStore(r.Db, null, r.Ct);
        var memo = new ChannelAccess.LoopCache();
        foreach (var id in candidates) if ((await ChannelAccess.BitsAsync(store, r.User, id, memo) & View) != 0) channels.Add(id);
        var ids = await r.Rows($"""
            SELECT TOP(@limit) m.id FROM dbo.messages m JOIN OPENJSON(@channels) WITH (id bigint '$') j ON j.id=m.channel_id
            WHERE {VisibleMessage} AND (@before IS NULL OR m.id<@before) AND (m.author_id IS NULL OR m.author_id<>@u)
              AND NOT EXISTS (SELECT 1 FROM dbo.mention_dismissals d WHERE d.user_id=@u AND d.message_id=m.id)
              AND (NOT EXISTS (SELECT 1 FROM dbo.channels c WHERE c.id=m.channel_id AND c.type=12) OR EXISTS
                (SELECT 1 FROM dbo.thread_members t JOIN dbo.members mb ON mb.[index]=t.member_idx WHERE t.id=m.channel_id AND mb.id=@u)) AND (
              (@everyone=1 AND m.mention_everyone=1) OR EXISTS(SELECT 1 FROM dbo.message_user_mentions WHERE message_id=m.id AND user_id=@u)
              OR (@roles=1 AND EXISTS(SELECT 1 FROM dbo.message_role_mentions link JOIN dbo.roles role ON role.id=link.role_id AND role.mentionable=1
                  JOIN dbo.member_roles mr ON mr.role_id=role.id JOIN dbo.members mb ON mb.[index]=mr.[index]
                  WHERE link.message_id=m.id AND mb.guild_id=m.guild_id AND mb.id=@u)))
            ORDER BY m.id DESC
            """,row => row.GetInt64(0),("@channels",Ids(channels)),("@before",before),("@u",r.User),("@limit",r.Number("limit",25,1,100)),
            ("@everyone",r.Query("everyone") is not ("false" or "0")),("@roles",r.Query("roles") is not ("false" or "0")));
        return Results.Json(await ForViewer(r,await LoadMessages(r,ids,channels)));
    }
}
