using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // fb69198a src/database/entities/Channel.ts:createDMChannel and src/util/dtos/DmChannelDTO.ts.
    private static async Task<List<JsonObject>> Dms(Request r, long? channel, long? sidebarUser)
    {
        return await r.Rows($"""
            SELECT c.id,c.type,c.last_message_id,c.owner_id,c.icon,c.name,
              (SELECT {UserFields},u.[system] FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id
               WHERE rc.channel_id=c.id ORDER BY rc.id FOR JSON PATH,INCLUDE_NULL_VALUES),
              (SELECT TOP(1) rc.message_request_timestamp FROM dbo.recipients rc WHERE rc.channel_id=c.id AND rc.user_id=@u),
              (SELECT TOP(1) rc.blocked_user_warning_dismissed FROM dbo.recipients rc WHERE rc.channel_id=c.id AND rc.user_id=@u)
            FROM dbo.channels c WHERE c.guild_id IS NULL AND c.type IN (1,3) AND (@c IS NULL OR c.id=@c)
              AND (@u IS NULL OR EXISTS(SELECT 1 FROM dbo.recipients a WHERE a.channel_id=c.id AND a.user_id=@u AND a.closed=0))
            ORDER BY c.last_message_id DESC,c.id DESC
            """, row =>
        {
            var dto = new JsonObject
            {
                ["id"]=Str(row,0),["type"]=Convert.ToInt32(row.GetValue(1)),["last_message_id"]=Str(row,2),
                ["icon"]=Str(row,4),["name"]=Str(row,5),["origin_channel_id"]=null,["recipients"]=Node(row,6) ?? new JsonArray()
            };
            if (Str(row,3) is string owner) dto["owner_id"] = owner;
            // discord-oss users/@me/channels.ts GET adds the viewer's message-request state per DM.
            if (sidebarUser != null)
            {
                var stamp = row.IsDBNull(7) ? (DateTime?)null : row.GetDateTime(7);
                dto["is_spam"] = false;
                dto["is_message_request"] = stamp != null;
                dto["is_message_request_timestamp"] = stamp == null ? null : DateTime.SpecifyKind(stamp.Value, DateTimeKind.Utc).ToString("O");
                if (Convert.ToInt32(row.GetValue(1)) == 3) dto["blocked_user_warning_dismissed"] = !row.IsDBNull(8) && Convert.ToBoolean(row.GetValue(8));
            }
            return dto;
        },("@c",channel),("@u",sidebarUser));
    }
    private static JsonObject WithoutRecipient(JsonObject dm, long viewer)
    {
        var dto = dm.DeepClone().AsObject();
        var recipients = dto["recipients"]!.AsArray();
        foreach (var item in recipients.Where(item => item?["id"]?.ToString() == Id(viewer)).ToArray()) recipients.Remove(item);
        return dto;
    }
    private static async Task<IResult> ListDms(Request r) =>
        Results.Json((await Dms(r,null,r.User)).Select(dm => WithoutRecipient(dm,r.User)));

    private static async Task<IResult> CreateDm(Request r)
    {
        var body = await r.Body();
        var others = ArrayField(body,"recipients").Select(n => Snowflake(n?.ToString(),"recipients")).ToHashSet();
        if (body["recipients"] == null && body["recipient_id"] != null) others.Add(Snowflake(body["recipient_id"]!.ToString(),"recipient_id"));
        // discord-oss users/@me/channels.ts:68: nobody can start a group with someone they blocked or
        // who blocked them.
        var targets = others.Where(id => id != r.User).ToList();
        if (targets.Count > 1 && (await BlockedAmong(r, r.User, targets)).Count > 0)
            throw new ChatError(403, 50007, "Cannot send messages to this user");
        await CheckDmCreation(r, targets);
        return Results.Json(await OpenDm(r,others,Text(body,"name")));
    }

    // discord-oss users/@me/channels.ts:68-94. A paused-DM incident on a shared guild refuses a
    // non-friend DM unless the caller moderates that guild, then spamGuard.checkContactSpam and
    // quarantine.enforceQuarantineDm run for a new conversation. The native raid state lives in
    // dbo.guild_raid_state.dms_paused_until (guilds.incidents_data does not exist here).
    private static async Task CheckDmCreation(Request r, IReadOnlyList<long> targets)
    {
        if (targets.Count == 0) return;
        bool bot; DateTime createdAt;
        await using (var ef = EfChatReads.Bound(r.Db))
        {
            var account = await ef.Users.AsNoTracking().Where(u => u.Id == r.User)
                .Select(u => new { u.Bot, u.CreatedAt }).SingleAsync(r.Ct);
            bot = account.Bot; createdAt = account.CreatedAt;
        }
        if (bot) return;
        var automod = r.Http.RequestServices.GetRequiredService<InstanceAutomod>();
        if (targets.Count == 1)
        {
            long other = targets[0];
            bool friends = await r.Scalar("SELECT 1 FROM dbo.relationships WHERE from_id=@u AND to_id=@o AND type=1", ("@u", r.User), ("@o", other)) is not null;
            bool existing = await r.Scalar("""
                SELECT 1 FROM dbo.recipients a JOIN dbo.recipients b ON a.channel_id=b.channel_id
                JOIN dbo.channels c ON c.id=a.channel_id WHERE a.user_id=@u AND b.user_id=@o AND c.type=1
                """, ("@u", r.User), ("@o", other)) is not null;
            if (!friends && !existing)
            {
                var paused = await r.Rows("""
                    SELECT g.id FROM dbo.guilds g
                    JOIN dbo.members a ON a.guild_id=g.id AND a.id=@u
                    JOIN dbo.members b ON b.guild_id=g.id AND b.id=@o
                    JOIN dbo.guild_raid_state s ON s.guild_id=g.id
                    WHERE s.dms_paused_until IS NOT NULL AND s.dms_paused_until > SYSUTCDATETIME()
                    """, row => row.GetInt64(0), ("@u", r.User), ("@o", other));
                foreach (long gid in paused)
                {
                    var authority = await ChannelAccess.GuildAsync(new GuildStore(r.Db, null, r.Ct), r.User, gid);
                    // KICK_MEMBERS (1), BAN_MEMBERS (2), MODERATE_MEMBERS (40), MANAGE_GUILD (5).
                    if (authority is null || (authority.Bits & (GuildPerm.Kick | (1UL << 2) | (1UL << 40) | GuildPerm.Guild)) == 0)
                        throw new ChatError(403, 0, "Direct messages between members of this server are paused.");
                }
                await CheckDmSpam(r, automod, other, createdAt);
                await EnforceQuarantineDm(r);
            }
        }
        else
        {
            foreach (long target in targets) await CheckDmSpam(r, automod, target, createdAt);
            await EnforceQuarantineDm(r);
        }
    }

    private static async Task CheckDmSpam(Request r, InstanceAutomod automod, long target, DateTime createdAt)
    {
        var result = await automod.CheckDmAsync(r.User, target, false, null, createdAt, r.Db, r.Ct);
        if (result is null || result.Action == InstanceAutomod.ActionLog) return;
        throw new ChatError(429, 40003, "You are opening direct messages too fast. This instance's spam protection stopped this one.");
    }

    private static async Task<JsonObject> OpenDm(Request r, HashSet<long> others, string? name)
    {
        others.Remove(r.User);
        // discord-oss users/@me/channels.ts: maxGroupDmRecipients counts the creator too.
        int maxOthers = (await ChatPolicy.Load(r)).Number("limits_channel_maxGroupDmRecipients", 25) - 1;
        if (others.Count > maxOthers) throw Invalid($"Must be {maxOthers} or fewer in length.");
        var recipients = others.Append(r.User).Order().ToArray();
        var group = others.Count > 1;
        var ids = Ids(recipients);
        // Symmetric participant-set lock: simultaneous A->B and B->A must select/create one DM.
        var key = "spacebar:dm:" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ids)));
        var lockResult = Convert.ToInt32(await r.Scalar("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @result;
            """,("@key",key)));
        if (lockResult < 0) throw new ChatError(503,0,"Could not acquire the DM creation lock; retry");
        if (Convert.ToInt64(await r.Scalar("SELECT COUNT_BIG(*) FROM dbo.users WHERE id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))",("@ids",ids))) != recipients.Length)
            throw new ChatError(400,50033,"Invalid recipient");
        var existing = LongValue(await r.Scalar("""
            SELECT TOP (1) c.id FROM dbo.channels c JOIN dbo.recipients own ON own.channel_id=c.id AND own.user_id=@u
            WHERE c.guild_id IS NULL AND c.type=@type AND (SELECT COUNT_BIG(*) FROM dbo.recipients p WHERE p.channel_id=c.id)=@count
            AND NOT EXISTS(SELECT 1 FROM dbo.recipients x WHERE x.channel_id=c.id AND x.user_id NOT IN
              (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))) ORDER BY c.id
            """,("@u",r.User),("@type",group ? 3 : 1),("@count",recipients.Length),("@ids",ids)));
        var id = existing ?? r.Next();
        bool notify;
        if (existing != null)
        {
            // Single-statement EF UPDATE over the request's own connection, inside the same
            // applock-guarded ambient scope: WHERE ... AND closed=1, SET closed=0.
            await using var efo = EfChatReads.Bound(r.Db);
            notify = await efo.Recipients
                .Where(rc => rc.ChannelId == id && rc.UserId == r.User && rc.Closed)
                .ExecuteUpdateAsync(s => s.SetProperty(rc => rc.Closed, false), r.Ct) > 0;
        }
        else
        {
            // The channel row keeps the raw SYSUTCDATETIME() server clock (deliberately raw);
            // recipients INSERT through EF on the same connection with pre-generated snowflake
            // ids (Recipient.Id is ValueGeneratedNever, so EF emits the explicit id column).
            await r.Execute("""
                INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES(@c,SYSUTCDATETIME(),@type,@name,@owner,0,0)
                """,("@c",id),("@type",group ? 3 : 1),("@name",name?.Trim()),("@owner",group ? r.User : (long?)null));
            await using var efi = EfChatReads.Bound(r.Db);
            foreach (var u in recipients)
                efi.Recipients.Add(new Recipient { Id = r.Next(), ChannelId = id, UserId = u, Closed = !group && u != r.User });
            await efi.SaveChangesAsync(r.Ct);
            notify = true;
        }
        var dto = (await Dms(r,id,null)).Single();
        if (notify)
        {
            var ch = new Channel(id,null,group ? 3 : 1,group ? r.User : null,false,0);
            if (group) foreach (var u in recipients) r.NotifyUser(u,"CHANNEL_CREATE",WithoutRecipient(dto,u),ch);
            else r.NotifyUser(r.User,"CHANNEL_CREATE",WithoutRecipient(dto,r.User),ch);
        }
        // discord-oss createDMChannel returns excludedRecipients([creator]) unless there is no
        // other recipient at all (note-to-self keeps the full DTO).
        return others.Count == 0 ? dto : WithoutRecipient(dto,r.User);
    }

    private static async Task<IResult> ChangeRecipient(Request r)
    {
        var ch = await r.GetChannel();
        if (!ch.Dm) throw Denied();
        // recipients.ts PUT/DELETE /@me is message-request consent, not a snowflake user id.
        // The literal route does not bind {userId}, so the path is checked too.
        if (r.Route("userId") == "@me" || (r.Http.Request.Path.Value?.TrimEnd('/').EndsWith("/recipients/@me", StringComparison.Ordinal) ?? false))
        {
            if (r.Method == "DELETE" && ch.Type == 3) return await ChangeRecipient(r, ch, r.User);
            return await MessageRequestConsent(r, ch);
        }
        return await ChangeRecipient(r, ch, r.RouteId("userId"));
    }

    private static async Task<IResult> ChangeRecipient(Request r, Channel ch, long target)
    {
        // Same-connection EF reads (Bound): recipient set and UserFields account row, both before
        // any write of the request. The account mapping mirrors the raw CONVERT(varchar(20),u.id)
        // projection exactly (six ordinal keys, id as an invariant string, plain boxed columns).
        await using var ef = EfChatReads.Bound(r.Db);
        var recipients = (await ef.Recipients.Where(rc => rc.ChannelId == ch.Id)
            .Select(rc => rc.UserId).ToListAsync(r.Ct)).ToHashSet();
        if (r.Method == "PUT" && ch.Type == 1)
        {
            recipients.Add(target);
            return Results.Json(await OpenDm(r,recipients,null),statusCode:201);
        }
        if (ch.Type != 3) throw Denied();
        var who = (await ef.Users.Where(u => u.Id == target)
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.PublicFlags })
            .ToListAsync(r.Ct)).Select(u => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = Convert.ToString(u.Id, CultureInfo.InvariantCulture),
                ["username"] = u.Username,
                ["discriminator"] = u.Discriminator,
                ["avatar"] = u.Avatar,
                ["bot"] = u.Bot,
                ["public_flags"] = u.PublicFlags
            }).SingleOrDefault() ?? throw new ChatError(400,50033,"Invalid recipient");
        if (r.Method == "PUT")
        {
            if (recipients.Contains(target)) throw new ChatError(400,50033,"User is already a recipient");
            int limit = (await ChatPolicy.Load(r)).Number("limits_channel_maxGroupDmRecipients", 25);
            if (recipients.Count >= limit) throw new ChatError(400, 30004, $"Maximum number of recipients reached ({limit})");
            // discord-oss recipients.ts: adding to a group refuses a blocked pair.
            if ((await BlockedAmong(r, r.User, [target])).Count > 0) throw new ChatError(403, 50007, "Cannot send messages to this user");
            // Single-statement EF INSERT on the same Bound connection: Recipient.Id is
            // ValueGeneratedNever, so EF emits the explicit snowflake id column.
            ef.Recipients.Add(new Recipient { Id = r.Next(), ChannelId = ch.Id, UserId = target, Closed = false });
            await ef.SaveChangesAsync(r.Ct);
            r.NotifyUser(target,"CHANNEL_CREATE",WithoutRecipient((await Dms(r,ch.Id,null)).Single(),target),ch);
            r.Notify(ch,"CHANNEL_RECIPIENT_ADD",new { channel_id=Id(ch.Id), user=who });
            // discord-oss recipients.ts:140 RECIPIENT_ADD system message.
            await DmSystemMessage(r,ch,1,"",[target]);
        }
        else
        {
            if (ch.Owner != r.User && r.User != target) throw Denied();
            if (!recipients.Remove(target)) throw new ChatError(400,50033,"Unknown recipient");
            var before = (await Dms(r,ch.Id,null)).Single();
            await ef.Recipients.Where(rc => rc.ChannelId == ch.Id && rc.UserId == target).ExecuteDeleteAsync(r.Ct);
            r.NotifyUser(target,"CHANNEL_DELETE",WithoutRecipient(before,target));
            if (recipients.Count == 0) await ef.Channels.Where(c => c.Id == ch.Id).ExecuteDeleteAsync(r.Ct);
            else
            {
                if (ch.Owner == target)
                {
                    // As in Guilds.DeleteChannel, transfer to a remaining recipient rather than an absent system account.
                    await ef.Channels.Where(c => c.Id == ch.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerId, recipients.Min()), r.Ct);
                    var after = (await Dms(r,ch.Id,null)).Single();
                    foreach (var u in recipients) r.NotifyUser(u,"CHANNEL_UPDATE",WithoutRecipient(after,u),ch);
                }
                r.Notify(ch,"CHANNEL_RECIPIENT_REMOVE",new { channel_id=Id(ch.Id),user=who });
                // discord-oss Channel.ts:500 RECIPIENT_REMOVE system message (not when the channel is gone).
                await DmSystemMessage(r,ch,2,"",[target]);
            }
        }
        return Results.NoContent();
    }

    // discord-oss DirectMessage.ts markDirectMessageStarted: a 1:1 DM created around a
    // system message carries HAS_ONLY_SYSTEM_MESSAGES (1 << 23); the first user message clears
    // it and re-emits the private channel to every recipient.
    private static async Task MarkDirectMessageStarted(Request r, Channel ch)
    {
        if (ch.Type != 1) return;
        const long flag = 1L << 23;
        int changed = await r.Execute("UPDATE dbo.channels SET flags = flags & ~@flag WHERE id=@id AND (flags & @flag) <> 0",
            ("@flag", flag), ("@id", ch.Id));
        if (changed == 0) return;
        await using var ef = EfChatReads.Bound(r.Db);
        var recipients = await ef.Recipients.Where(rc => rc.ChannelId == ch.Id).Select(rc => rc.UserId).ToListAsync(r.Ct);
        var dto = (await Dms(r, ch.Id, null)).Single();
        foreach (long u in recipients) r.NotifyUser(u, "CHANNEL_UPDATE", WithoutRecipient(dto, u), ch);
    }

    // Channel.sendSystemMessage for a DM/group DM: insert the system row, advance
    // last_message_id and dispatch MESSAGE_CREATE to the recipients.
    private static async Task DmSystemMessage(Request r, Channel ch, int type, string content, long[] mentions)
    {
        long id = r.Next();
        await r.Execute("""
            INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone)
            VALUES(@id,@c,NULL,@u,@type,@content,N'[]',N'[]',0,0);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@id THEN last_message_id ELSE @id END WHERE id=@c;
            """, ("@id",id), ("@c",ch.Id), ("@u",r.User), ("@type",type), ("@content",content));
        foreach (long mention in mentions)
            await r.Execute("INSERT dbo.message_user_mentions(message_id,user_id) VALUES(@m,@u)", ("@m",id), ("@u",mention));
        r.Notify(ch,"MESSAGE_CREATE",await OneMessage(r,ch.Id,id),true);
    }

    // Shared path for a system message created outside a chat HTTP route (friend accept): the
    // same row insert, last_message_id advance, full OneMessage projection and recipient fan-out.
    internal static async Task DmSystemMessageForUser(HttpContext http, Microsoft.Data.SqlClient.SqlConnection db,
        long author, long channelId, int type, string content, CancellationToken ct)
    {
        var request = new Request(http, db, author);
        request.Policy = await ChatPolicy.Load(request);
        var channel = await request.FindChannel(channelId) ?? throw new ChatError(404, 10003, "Unknown Channel");
        await DmSystemMessage(request, channel, type, content, []);
        await request.FlushEvents();
    }

    // discord-oss recipients.ts PUT/DELETE /@me. Group leave reuses ChangeRecipient; a DM close
    // keeps the row and only the caller is told (CHANNEL_DELETE). Consent 0/2 clears a request,
    // 1 stamps one if absent, anything else (including reject) only reopens the row.
    private static async Task<IResult> MessageRequestConsent(Request r, Channel ch)
    {
        var existing = await r.Rows("""
            SELECT message_request_timestamp FROM dbo.recipients WITH (UPDLOCK,HOLDLOCK)
            WHERE channel_id=@c AND user_id=@u
            """, row => row.IsDBNull(0) ? (DateTime?)null : row.GetDateTime(0), ("@c", ch.Id), ("@u", r.User));
        if (existing.Count == 0) throw new ChatError(404, 10003, "Unknown Channel");
        if (r.Method == "DELETE")
        {
            var before = (await Dms(r, ch.Id, null)).Single();
            // Single-statement close on the request's own connection.
            await using (var ef = EfChatReads.Bound(r.Db))
                await EfChatReads.CloseRecipient(ef, r.Ct, ch.Id, r.User);
            r.NotifyUser(r.User, "CHANNEL_DELETE", WithoutRecipient(before, r.User));
            return Results.NoContent();
        }
        int consent = Integer(await r.Body(), "consent_status", 2);
        DateTime? stamp = existing[0];
        if (consent is 0 or 2) stamp = null;
        else if (consent == 1 && stamp == null) stamp = DateTime.UtcNow;
        // Single-statement consent write on the request's own connection.
        await using (var ef = EfChatReads.Bound(r.Db))
            await EfChatReads.ConsentRecipient(ef, r.Ct, ch.Id, r.User, stamp);
        var dto = WithoutRecipient((await Dms(r, ch.Id, null)).Single(), r.User);
        dto["is_message_request"] = stamp != null;
        dto["is_message_request_timestamp"] = stamp == null ? null : DateTime.SpecifyKind(stamp.Value, DateTimeKind.Utc).ToString("O");
        dto["is_spam"] = false;
        r.NotifyUser(r.User, "CHANNEL_UPDATE", dto, ch);
        return Results.NoContent();
    }

    private static async Task ReopenDms(Request r, Channel ch)
    {
        var reopened = await r.Rows("UPDATE dbo.recipients SET closed=0 OUTPUT inserted.user_id WHERE channel_id=@c AND closed=1",
            row => row.GetInt64(0),("@c",ch.Id));
        if (reopened.Count == 0) return;
        var dto = (await Dms(r,ch.Id,null)).Single();
        foreach (var u in reopened) r.NotifyUser(u,"CHANNEL_CREATE",WithoutRecipient(dto,u),ch);
    }

    // A channel read marker can move backwards (manual unread); only the caller receives MESSAGE_ACK.
    // discord-oss ack.ts: last_message_id moves to the acked id, mention_count is reset to 0 unless
    // the client marks the channel unread manually (then it is the supplied count, clamped at 0),
    // flags only change when the body carries them, and badge_count is not touched by an ack.
    private static Task<int> SaveReadState(Request r, long channel, long user, long message, int mention, long? flags)
    {
        return r.Execute("""
            UPDATE dbo.read_states WITH (UPDLOCK,HOLDLOCK) SET
                last_message_id=@m,
                mention_count=@mention,
                flags=COALESCE(@flags,flags)
            WHERE channel_id=@c AND user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.read_states(id,user_id,channel_id,last_message_id,mention_count,read_state_type,badge_count,flags)
                VALUES(@id,@u,@c,@m,@mention,0,0,COALESCE(@flags,0));
            """,("@id",r.Next()),("@c",channel),("@u",user),("@m",message),("@mention",mention),("@flags",flags));
    }
    // Existing call sites outside this file pass either a message id (the author's own read state:
    // upstream UserMessage.ts resets mention_count) or null (a mentioned user: upstream
    // notifications.ts increments mention_count, and badge_count is not touched by either path).
    private static Task<int> SaveReadState(Request r, long channel, long user, long? message)
    {
        if (message is long id) return SaveReadState(r, channel, user, id, 0, null);
        return r.Execute("""
            UPDATE dbo.read_states WITH (UPDLOCK,HOLDLOCK) SET mention_count=mention_count+1
            WHERE channel_id=@c AND user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.read_states(id,user_id,channel_id,last_message_id,mention_count,read_state_type,badge_count,flags)
                VALUES(@id,@u,@c,NULL,1,0,0,0);
            """,("@id",r.Next()),("@c",channel),("@u",user));
    }
    private static async Task<IResult> Ack(Request r)
    {
        var ch = await r.GetChannel();
        var id = r.MessageId;
        var body = r.Http.Request.ContentLength is null or 0 ? new JsonObject() : await r.Body();
        bool manual = body["manual"] is JsonValue manualValue && manualValue.TryGetValue<bool>(out var marked) && marked;
        int mention = manual ? Math.Max(0, Integer(body,"mention_count",0)) : 0;
        long? flags = body["flags"] is JsonValue flagValue && long.TryParse(flagValue.ToJsonString(), out var rawFlags) ? rawFlags : null;
        await SaveReadState(r,ch.Id,r.User,id,mention,flags);
        r.NotifyUser(r.User,"MESSAGE_ACK",manual
            ? new { channel_id=Id(ch.Id), message_id=Id(id), version=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), manual=true, mention_count=mention }
            : new { channel_id=Id(ch.Id), message_id=Id(id), version=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return Results.Json(new { token=(string?)null });
    }
    private static async Task<IResult> DeleteAck(Request r)
    {
        var body = await r.Body();
        if (Integer(body,"version",-1) != 2 || Integer(body,"read_state_type",-1) != 0) throw Unsupported("This read state type/version");
        var ch = await r.GetChannel();
        // Single-statement EF DELETE over the request's own connection (same ambient scope).
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.ReadStates.Where(rs => rs.ChannelId == ch.Id && rs.UserId == r.User).ExecuteDeleteAsync(r.Ct);
        return Results.NoContent();
    }
    private static async Task<IResult> BulkAck(Request r)
    {
        var body = await r.Body();
        if (body["read_states"] is not JsonArray states) throw Invalid("read_states must be an array");
        // AckBulkSchema maxItems is 100 (discord-oss schemas/uncategorised/MessageAcknowledgeSchema.ts).
        if (states.Count > 100) throw Invalid("Must be 100 or fewer in length.");
        var markers = new Dictionary<long,long>();
        foreach (var entry in states)
        {
            if (entry is not JsonObject obj) throw Invalid("Invalid read state");
            if (Integer(obj,"read_state_type") != 0) throw Unsupported("Non-channel read states");
            markers[Snowflake(Text(obj,"channel_id"),"channel_id")] = Snowflake(Text(obj,"message_id"),"message_id");
        }
        // Always lock channels in the same order for overlapping multi-channel acknowledgements.
        // Upstream emits MESSAGE_ACK per marker (version = Date.now()); only the caller receives it.
        foreach (var (channel,id) in markers.OrderBy(x => x.Key))
        {
            await r.GetChannel(channel);
            await SaveReadState(r,channel,r.User,id,0,null);
            r.NotifyUser(r.User,"MESSAGE_ACK",new { channel_id=Id(channel),message_id=Id(id),version=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }
        return Results.NoContent();
    }
}
