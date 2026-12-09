using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a's crosspost.ts returns a hard-coded empty message; followers.ts has no handler.
    // Implement Discord's Follow Announcement Channel / Crosspost Message contracts using the
    // upstream type-2 webhooks' source_channel_id,source_guild_id → channel_id,guild_id relation.
    private static async Task<IResult> FollowAnnouncements(Request r)
    {
        var source = await r.GetChannel();
        // followers.ts: CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE when the source is not a GUILD_NEWS channel.
        if (source.Type != 5 || source.Guild == null) throw new ChatError(400, 50024, "Cannot execute action on this channel type");
        var body = await r.Body();
        var dest = await r.GetChannel(Snowflake(body["webhook_channel_id"]?.ToString(),"webhook_channel_id"));
        if (dest.Guild == null || dest.Id == source.Id || dest.Type is not (0 or 5)) throw Invalid("Invalid follower destination");
        await r.Require(dest,1UL<<29); // MANAGE_WEBHOOKS in the destination, not the source.
        await using var ef = EfChatReads.Bound(r.Db);
        var hook = await EfChatReads.CrosspostHook(ef,r.Ct,source.Id,dest.Id);
        if (hook == null)
        {
            var max = r.Policy.Number("limits_channel_maxWebhooks",100);
            if (max > 0 && await EfChatReads.WebhookCount(ef,r.Ct,dest.Id) >= max)
                throw new ChatError(400,30007,"Maximum number of webhooks reached");
            hook = r.Next();
            await r.Execute("""
                INSERT dbo.webhooks(id,type,name,channel_id,guild_id,source_channel_id,source_guild_id,user_id)
                SELECT @id,2,CONCAT(g.name,N' #',s.name),@c,@g,s.id,s.guild_id,@u FROM dbo.channels s JOIN dbo.guilds g ON g.id=s.guild_id WHERE s.id=@s;
                """,("@id",hook),("@c",dest.Id),("@g",dest.Guild),("@s",source.Id),("@u",r.User));
            var notice = r.Next();
            await r.Execute("""
                INSERT dbo.messages(id,channel_id,guild_id,author_id,type,embeds,reactions,message_reference)
                VALUES(@m,@c,@g,@u,12,N'[]',N'[]',@ref);
                UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@m THEN last_message_id ELSE @m END WHERE id=@c;
                """,("@m",notice),("@c",dest.Id),("@g",dest.Guild),("@u",r.User),("@ref",EventIds(source).ToJsonString()));
            r.Notify(dest,"WEBHOOKS_UPDATE",EventIds(dest));
            r.Notify(dest,"MESSAGE_CREATE",await OneMessage(r,dest.Id,notice,false),true);
        }
        return Results.Json(new {channel_id=Id(source.Id),webhook_id=Id(hook.Value)});
    }

    // follower-stats.ts: follower webhook rows for this source, plus the sum of those guilds' member_count.
    private static async Task<IResult> FollowerStats(Request r)
    {
        var source = await r.GetChannel();
        var ctx = EfChatReads.Context(r.Services);
        var guilds = await ctx.Webhooks.Where(w => w.Type == 2 && w.SourceChannelId == source.Id && w.GuildId != null)
            .Select(w => w.GuildId!.Value).ToListAsync(r.Ct);
        int channels = await ctx.Webhooks.CountAsync(w => w.Type == 2 && w.SourceChannelId == source.Id, r.Ct);
        var distinct = guilds.Distinct().ToArray();
        int members = distinct.Length == 0 ? 0
            : await ctx.Guilds.Where(g => distinct.Contains(g.Id)).SumAsync(g => g.MemberCount ?? 0, r.Ct);
        return Results.Json(new
        {
            channels_following = channels,
            guilds_following = distinct.Length,
            guild_members = members,
            users_seen_ever = members,
            subscribers_gained_since_last_post = 0,
            subscribers_lost_since_last_post = 0,
        });
    }

    private static async Task<IResult> Crosspost(Request r)
    {
        var source = await r.GetChannel();
        if (source.Type != 5 || source.Guild == null) throw Invalid("Crossposts require an announcement channel");
        await r.Require(source,Send);
        var msg = await OneMessage(r,source.Id,r.MessageId,false);
        if (msg["author"]?["id"]?.ToString() != Id(r.User)) await r.Require(source,Manage | History);
        var flags = Integer(msg,"flags");
        if ((flags & 1) != 0) throw new ChatError(400,40033,"This message has already been crossposted");
        if (Integer(msg,"type") != 0 || (flags & (2|64|16384)) != 0 || msg["poll"] != null || ArrayField(msg,"components").Count != 0)
            throw Invalid("This message type cannot be published");
        var followers = await r.Rows("""
            SELECT MIN(w.id),w.channel_id,w.guild_id FROM dbo.webhooks w WITH (HOLDLOCK) JOIN dbo.channels c ON c.id=w.channel_id AND c.guild_id=w.guild_id
            WHERE w.type=2 AND w.source_channel_id=@s AND w.source_guild_id=@g AND w.channel_id<>@s AND c.type IN(0,5)
            GROUP BY w.channel_id,w.guild_id ORDER BY w.channel_id
            """,row => (Hook:row.GetInt64(0),Channel:row.GetInt64(1),Guild:row.GetInt64(2)),("@s",source.Id),("@g",source.Guild));
        var reference = EventIds(source,r.MessageId);
        reference["type"] = 0;
        foreach (var follower in followers)
        {
            var dest = await r.FindChannel(follower.Channel);
            if (dest == null || dest.Guild != follower.Guild || dest.Type is not (0 or 5)) continue;
            long id = r.Next();
            await r.Execute("""
                INSERT dbo.messages(id,channel_id,guild_id,author_id,webhook_id,username,avatar,content,type,flags,embeds,reactions,tts,mention_everyone,
                    message_reference,message_reference_id)
                SELECT @id,@c,@g,author_id,@hook,username,avatar,content,0,(flags & 4)|2,embeds,N'[]',0,0,@ref,id FROM dbo.messages WHERE id=@m AND channel_id=@s;
                UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
                INSERT dbo.message_stickers(message_id,sticker_id) SELECT @id,sticker_id FROM dbo.message_stickers WHERE message_id=@m;
                """,("@id",id),("@c",dest.Id),("@g",dest.Guild),("@hook",follower.Hook),("@ref",reference.ToJsonString()),("@m",r.MessageId),("@s",source.Id));
            await CopyAttachments(r,source.Id,r.MessageId,dest.Id,id);
            r.Notify(dest,"MESSAGE_CREATE",await OneMessage(r,dest.Id,id,false),true);
        }
        // Single-statement EF UPDATE (bitwise column op translates to SET flags=flags|1) over the
        // request's own connection: this follows the crosspost INSERTs in the same ambient scope.
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.Messages.Where(m => m.Id == r.MessageId && m.ChannelId == source.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Flags, m => m.Flags | 1), r.Ct);
        var published = await OneMessage(r,source.Id,r.MessageId,false);
        r.Notify(source,"MESSAGE_UPDATE",published,true);
        return Results.Json(await ForViewer(r,published,r.User));
    }

    private static async Task CopyAttachments(Request r,long sourceChannel,long source,long destChannel,long dest)
    {
        // Same-connection EF read (Bound): rows this request just wrote stay observable on the same
        // connection inside the ambient scope. No ORDER BY, exactly like the raw query had none.
        await using var ef = EfChatReads.Bound(r.Db);
        var files = (await ef.Attachments
            .Where(a => a.MessageId == source && (a.ChannelId == sourceChannel || a.ChannelId == null))
            .Select(a => new { a.Id, a.Filename })
            .ToListAsync(r.Ct))
            .Select(a => (Id: a.Id, Name: a.Filename))
            .ToList();
        foreach (var file in files)
        {
            if (!MediaStore.Safe(file.Name)) throw new ChatError(409,0,"Cannot publish an unavailable attachment");
            await using var stream = await r.Store.OpenAsync($"attachments/{sourceChannel}/{file.Id}/{file.Name}",false,r.Ct)
                ?? await r.Store.OpenAsync($"attachments/{sourceChannel}/{source}/{file.Name}",false,r.Ct)
                ?? throw new ChatError(409,0,"Cannot publish an unavailable attachment");
            long id = r.Next();
            await r.Execute("""
                INSERT dbo.attachments(id,channel_id,message_id,filename,size,height,width,content_type,description,flags,content_scan_version,
                    placeholder_version,placeholder,duration_secs,waveform,title,clip_created_at)
                SELECT @id,@c,@m,filename,size,height,width,content_type,description,flags,content_scan_version,placeholder_version,placeholder,
                    duration_secs,waveform,title,clip_created_at FROM dbo.attachments WHERE id=@src AND message_id=@source
                """,("@id",id),("@c",destChannel),("@m",dest),("@src",file.Id),("@source",source));
            var path = $"attachments/{destChannel}/{id}/{file.Name}";
            r.CreatedBlobs.Add(path);
            await r.Store.Write(path,await MediaStore.ReadBounded(stream,r.FileLimit,r.Ct),r.Ct);
        }
    }

    private static async Task UpdateCrossposts(Request r,Channel source,IReadOnlyCollection<long> sources,bool deleted,bool changeFiles = false)
    {
        if (source.Type != 5 || sources.Count == 0) return;
        var copies = await r.Rows("""
            SELECT m.channel_id,m.id,m.message_reference_id FROM dbo.messages m JOIN OPENJSON(@ids) WITH(id bigint '$') ids ON ids.id=m.message_reference_id
            WHERE (m.flags & 2)<>0 AND JSON_VALUE(m.message_reference,'$.channel_id')=CONVERT(varchar(20),@source) AND m.channel_id<>@source
            ORDER BY m.channel_id,m.id
            """,row => (Channel:row.GetInt64(0),Id:row.GetInt64(1),Source:row.GetInt64(2)),("@ids",Ids(sources)),("@source",source.Id));
        foreach (var copy in copies)
        {
            var dest = await r.FindChannel(copy.Channel);
            if (dest == null || dest.Guild == null) continue;
            if (deleted)
            {
                // Single-statement EF UPDATE (bitwise column op translates to SET flags=flags|8)
                // on the same Bound connection, mirroring the CrosspostMessage path.
                // SOURCE_MESSAGE_DELETED (1<<3) plus a cleared body. Upstream
                // syncCrosspostCopies blanks content and embeds; the flag alone left the copy readable.
                await using var eff = EfChatReads.Bound(r.Db);
                await eff.Messages.Where(m => m.Id == copy.Id && m.ChannelId == dest.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.Flags, m => m.Flags | 8)
                        .SetProperty(m => m.Content, "")
                        .SetProperty(m => m.Embeds, "[]"), r.Ct);
            }
            else
            {
                await r.Execute("""
                    UPDATE m SET content=s.content,embeds=s.embeds,edited_timestamp=s.edited_timestamp,flags=(m.flags & ~4)|(s.flags & 4)
                    FROM dbo.messages m JOIN dbo.messages s ON s.id=m.message_reference_id WHERE m.id=@id AND s.id=@src AND s.channel_id=@source;
                    DELETE dbo.message_stickers WHERE message_id=@id;
                    INSERT dbo.message_stickers(message_id,sticker_id) SELECT @id,sticker_id FROM dbo.message_stickers WHERE message_id=@src;
                    """,("@id",copy.Id),("@src",copy.Source),("@source",source.Id));
                if (changeFiles)
                {
                    // Plain attachment projection on the request's own connection. No ORDER BY.
                    List<(long Id, string Name)> old;
                    await using (var files = EfChatReads.Bound(r.Db))
                        old = await EfChatReads.AttachmentFiles(files, r.Ct, copy.Id);
                    r.RetiredBlobs.AddRange(old.Where(f => MediaStore.Safe(f.Name)).Select(f => $"attachments/{dest.Id}/{f.Id}/{f.Name}"));
                    await r.Execute("DELETE dbo.attachments WHERE message_id=@m",("@m",copy.Id));
                    await CopyAttachments(r,source.Id,copy.Source,dest.Id,copy.Id);
                }
            }
            r.Notify(dest,"MESSAGE_UPDATE",await OneMessage(r,dest.Id,copy.Id,false),true);
        }
    }
}
