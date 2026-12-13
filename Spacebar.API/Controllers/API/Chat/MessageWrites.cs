using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // Automod blocked message error code (Discord API: 200000)
    private const int AutomodBlockedCode = 200000;

    // fb69198a src/api/util/handlers/Message.ts and routes/channels/#channel_id/messages/{index,#message_id/index,bulk-delete}.ts.
    private static void CheckMessageFeatures(JsonObject body, bool edit)
    {
        // JSON file parts remain unsupported; interaction envelopes, avatars and forum tags persist.
        if (body["file"] != null) throw Unsupported("file");
        if (edit && body["poll"] != null) throw Invalid("A poll cannot be added during an edit");
        if (edit && body["message_reference"] != null) throw Invalid("A message reference cannot be changed");
        if (body["allowed_mentions"] is not (null or JsonObject)) throw Invalid("allowed_mentions must be an object");
    }
    private static JsonArray Embeds(Request r, JsonObject body, JsonObject? original = null)
    {
        var embeds = body.ContainsKey("embeds") || body.ContainsKey("embed") ? ArrayField(body,"embeds").DeepClone().AsArray()
            : original?["embeds"]?.DeepClone().AsArray() ?? [];
        if (body["embed"] != null) embeds.Add(body["embed"]!.DeepClone());
        if (embeds.Count > r.Policy.Number("limits_message_maxEmbeds",20)) throw Invalid("Too many embeds");
        foreach (var entry in embeds)
        {
            if (entry is not JsonObject embed) throw Invalid("Each embed must be an object");
            embed["type"] ??= "rich";
        }
        return embeds;
    }
    private static JsonObject ForumStarterBody(JsonObject body)
    {
        var starter = new JsonObject();
        foreach (var key in new[] { "content", "embeds", "embed", "components", "sticker_ids", "allowed_mentions", "poll", "attachments", "tts", "flags", "message_reference", "nonce" })
            if (body[key] is { } value) starter[key] = value.DeepClone();
        return starter;
    }

    private static List<long> StickerIds(JsonObject body) => ArrayField(body,"sticker_ids").Select(x => Snowflake(x?.ToString(),"sticker_ids")).Distinct().ToList();
    private static void ValidateContent(Request r, string content, bool hasMedia)
    {
        if (content.Length > r.Policy.Number("limits_message_maxCharacters",1048576)) throw Invalid("Content length exceeds the message limit");
        if (content.Length == 0 && !hasMedia) throw new ChatError(400,50006,"Cannot send an empty message");
    }
    private static int Flags(JsonObject body,int previous = 0,bool forwarding = false)
    {
        if (!body.ContainsKey("flags")) return previous;
        var flags = Integer(body,"flags");
        const int clientFlags = 4 | 4096 | ComponentsV2;
        if (forwarding) flags &= ~HasSnapshot; // Only the server-generated snapshot can set this bit.
        if ((flags & ~clientFlags) != (previous & ~clientFlags) && (flags & ~clientFlags) != 0)
            throw Invalid("Unsupported message flags");
        return (previous & ~clientFlags) | (flags & clientFlags);
    }
    private static async Task SetStickers(Request r, long id, List<long> stickers)
    {
        await r.Execute("DELETE dbo.message_stickers WHERE message_id=@m",("@m",id));
        if (stickers.Count == 0) return;
        var count = await r.Execute("""
            INSERT dbo.message_stickers(message_id,sticker_id) SELECT @m,s.id FROM dbo.stickers s
            JOIN OPENJSON(@ids) WITH (id bigint '$') j ON j.id=s.id
            """,("@m",id),("@ids",Ids(stickers)));
        if (count != stickers.Count) throw Invalid("Unknown sticker");
    }
    private static async Task<long> Cooldown(Request r, Channel ch)
    {
        if (ch.Slowmode <= 0) return 0;
        var delay = LongValue(await r.Scalar("""
            SELECT CAST(@seconds AS bigint)*1000-DATEDIFF_BIG(millisecond,MAX([timestamp]),SYSUTCDATETIME())
            FROM dbo.messages WHERE channel_id=@c AND author_id=@u
            """,("@c",ch.Id),("@u",r.User),("@seconds",ch.Slowmode))) ?? 0;
        if (delay <= 0 || await r.Has(ch,Manage) || await r.Has(ch,1UL<<4) || await r.Has(ch,1UL<<52)) return 0;
        return delay;
    }
    private static async Task<JsonObject?> Member(Request r, Channel ch, long user)
    {
        if (ch.Guild == null) return null;
        return (await r.Rows($"""
            SELECT m.nick,m.joined_at,m.deaf,m.mute,m.pending,m.avatar,m.flags,
              (SELECT CONVERT(varchar(20),role_id) AS id FROM dbo.member_roles WHERE [index]=m.[index] AND role_id<>m.guild_id FOR JSON PATH),
              (SELECT {UserFields} FROM dbo.users u WHERE u.id=m.id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)
            FROM dbo.members m WHERE m.guild_id=@g AND m.id=@u
            """,row =>
        {
            var roles = new JsonArray();
            foreach (var role in Node(row,7)?.AsArray() ?? []) roles.Add(role?["id"]?.ToString());
            return new JsonObject { ["nick"]=Str(row,0),["joined_at"]=Utc(row,1),["deaf"]=row.GetBoolean(2),
                ["mute"]=row.GetBoolean(3),["pending"]=row.GetBoolean(4),["avatar"]=Str(row,5),["flags"]=Convert.ToInt32(row.GetValue(6)),
                ["roles"]=roles,["user"]=Node(row,8) };
        },("@g",ch.Guild),("@u",user))).SingleOrDefault();
    }
    private static JsonObject EventIds(Channel ch,long? message = null)
    {
        var data = new JsonObject { ["channel_id"]=Id(ch.Id) };
        if (ch.Guild != null) data["guild_id"] = Id(ch.Guild.Value);
        if (message != null) data["message_id"] = Id(message.Value);
        return data;
    }
    private static async Task<IResult> Typing(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,ch.IsThread ? ThreadSend : Send);
        var delay = await Cooldown(r,ch);
        if (delay > 0) return Results.Json(new { message_send_cooldown_ms=delay });
        var data = EventIds(ch);
        data["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        data["user_id"] = Id(r.User);
        if (await Member(r,ch,r.User) is {} member) data["member"] = member;
        // PR #648: TYPING_START carries the typing user's stored style object when set.
        if (await r.Scalar("SELECT typing_indicator_style FROM dbo.users WHERE id=@u", ("@u", r.User)) is string stored
            && !string.IsNullOrEmpty(stored))
        {
            try { data["typing_indicator_style"] = JsonNode.Parse(stored); }
            catch (System.Text.Json.JsonException) { }
        }
        r.Notify(ch,"TYPING_START",data);
        return Results.NoContent();
    }
    private static async Task<IResult> SendMessage(Request r)
    {
        var ch = await r.GetChannel();
        await r.Right(RightSend);
        await r.Require(ch,ch.IsThread ? ThreadSend : Send);
        var body = await r.Body();
        if (ch.Locked) throw new ChatError(403,160005,"Thread is locked");
        // Upstream Channel.isWritable: category, forum, media and directory cannot receive plain
        // messages; stage/voice/news/store/text/threads/DMs can. A forum/media post carries
        // thread_name and creates the thread instead.
        if (ch.Type is 4 or 14) throw new ChatError(400,0,$"Cannot send messages to channel of type {ch.Type}");
        if (ch.Type is 15 or 16)
        {
            if (body["thread_name"] is not JsonValue) throw new ChatError(400,0,$"Cannot send messages to channel of type {ch.Type}");
            var forum = new JsonObject
            {
                ["name"] = body["thread_name"]!.DeepClone(),
                ["applied_tags"] = body["applied_tags"]?.DeepClone() ?? new JsonArray(),
                ["message"] = ForumStarterBody(body),
            };
            return await CreateThreadCore(r, forum, fromMessage: false);
        }
        // Intentional native extra (CHAT-S03): PUT /channels/{channelId}/messages/{messageId} is
        // registered in ChatEndpoints.MapChat as a staff-gated backfill. discord-oss e9d908f3 has
        // no handler for it, but the documented OpenAPI and both route inventories list the PUT
        // pair and ContractRoutes validates its payload, so the route stays deliberately.
        var backfill = r.Method == "PUT";
        if (backfill) await r.Right(RightBackdate);
        // Same-connection EF probe: inside the write transaction the Bound() context sees the same
        // connection-local state the raw layer would (blocked relationship type 2, any recipient).
        bool blocked = false;
        if (ch.Type == 1)
        {
            await using var gate = EfChatReads.Bound(r.Db);
            blocked = await EfChatReads.RecipientBlocked(gate, r.Ct, ch.Id, r.User);
        }
        if (blocked)
            throw new ChatError(403,50007,"Cannot send messages to this user");
        var nonce = body["nonce"] switch
        {
            null => null, JsonValue v when v.TryGetValue<string>(out var text) => text,
            JsonValue v when v.TryGetValue<long>(out var number) => Id(number), _ => throw Invalid("Invalid nonce")
        };
        if (!backfill && !string.IsNullOrEmpty(nonce))
        {
            // Same-connection EF probe: inside the write transaction the Bound() context observes
            // exactly the connection-local state the raw layer would see.
            await using var ef = EfChatReads.Bound(r.Db);
            var found = await EfChatReads.NonceMessage(ef,r.Ct,ch.Id,r.User,nonce);
            // Upstream only deduplicates a nonce from the last five minutes; an older row with the
            // same client nonce is not the same send and must not suppress the new message.
            if (found != null && await r.Scalar("SELECT 1 FROM dbo.messages WHERE id=@m AND [timestamp]>DATEADD(minute,-5,SYSUTCDATETIME())", ("@m", found.Value)) != null)
            {
                var duplicate = await ForViewer(r,await OneMessage(r,ch.Id,found.Value,await r.Has(ch,History)),r.User);
                duplicate["nonce"] = nonce;
                return Results.Json(duplicate);
            }
        }
        CheckMessageFeatures(body,false);
        // discord-oss applyE2eeToMessage: an encrypted channel stores the envelope and the
        // fallback placeholder, never the plaintext. Plain channels reject an envelope.
        // The id is not known yet, so a create envelope must not carry mid (upstream rejects it).
        bool channelEncrypted = Convert.ToInt32(await r.Scalar("SELECT CASE WHEN e2ee_enabled_at IS NULL THEN 0 ELSE 1 END FROM dbo.channels WHERE id=@c", ("@c", ch.Id)) ?? 0) == 1;
        var envelope = await MessageEnvelope.ForWriteAsync(body, false, null, r.User, ch.Id, channelEncrypted, nonce, r.Db, r.Ct);
        var content = (Text(body,"content") ?? "").Trim();
        var embeds = Embeds(r,body);
        var stickers = StickerIds(body);
        bool greeting = r.Http.Request.Path.Value?.EndsWith("/greet",StringComparison.OrdinalIgnoreCase) == true;
        // discord-oss greet.ts:21: exactly one sticker. The reference is optional; without one
        // only a DM is valid (checked below).
        if (greeting && stickers.Count != 1) throw Invalid("Must include exactly one sticker.");
        var requestedReference = body["message_reference"] as JsonObject;
        bool forward = requestedReference != null && Integer(requestedReference,"type") == 1;
        var flags = Flags(body,forwarding:forward);
        if (envelope != null) { embeds.Clear(); flags |= 4; } // SUPPRESS_EMBEDS, same bit applyE2eeToMessage sets
        var components = Components(r,body,flags);
        var tts = Bool(body,"tts");
        if (tts) await r.Require(ch,Tts);
        var date = DateTime.UtcNow;
        var id = backfill ? r.MessageId : r.Next();
        if (backfill)
        {
            date = DateTimeOffset.FromUnixTimeMilliseconds((id >> 22) + Epoch).UtcDateTime;
            if (date > DateTime.UtcNow) throw Invalid("Cannot backfill a future message");
            if (await r.Scalar("SELECT 1 FROM dbo.messages WITH (UPDLOCK,HOLDLOCK) WHERE id=@m",("@m",id)) != null)
                throw Invalid("Cannot replace an existing message by backfill");
        }
        var poll = body["poll"] == null ? null : await CreatePoll(r,ch,body["poll"],date);
        if (await Cooldown(r,ch) > 0) throw new ChatError(429,20016,"You are being rate limited by channel slowmode");
        long? parent = null;
        JsonObject? reference = null;
        var snapshots = new JsonArray();
        if (body["message_reference"] != null)
        {
            var req = body["message_reference"] as JsonObject ?? throw Invalid("Invalid message_reference");
            if (Integer(req,"type") is not (0 or 1) || greeting && forward) throw Invalid("Invalid reference type");
            await r.Require(ch,History);
            parent = Snowflake(Text(req,"message_id"),"message_reference.message_id");
            var sourceId = req["channel_id"] == null ? ch.Id : Snowflake(Text(req,"channel_id"),"channel_id");
            if (!forward && sourceId != ch.Id) throw Invalid("Only same-channel replies are supported");
            var source = sourceId == ch.Id ? ch : await r.GetChannel(sourceId);
            await r.Require(source,History);
            if (req["guild_id"] != null && Snowflake(Text(req,"guild_id"),"guild_id") != source.Guild) throw MissingMessage();
            var original = await OneMessage(r,source.Id,parent.Value,false);
            if (greeting && !ch.Dm && Integer(original,"type") != 7) throw Invalid("Guild greetings can reference only a member join message");
            reference = EventIds(source,parent);
            if (forward)
            {
                reference["type"] = 1;
                var snapshot = Snapshot(await ForViewer(r,original,r.User,false));
                snapshots.Add(new JsonObject { ["message"]=snapshot });
                flags |= HasSnapshot;
            }
        }
        // greet.ts:56: no reference is only allowed in a DM.
        else if (greeting && !ch.Dm) throw new ChatError(400,50024,"Cannot execute action on this channel type");
        if (!backfill && r.Policy.Flag("limits_absoluteRate_sendMessage_enabled",true) && !await r.HasRight(1L<<9))
        {
            // Upstream counts this author's messages in this channel inside the window, not every
            // member's, so a busy channel does not rate-limit an unrelated sender.
            var count = await r.Scalar("SELECT COUNT_BIG(*) FROM dbo.messages WHERE channel_id=@c AND author_id=@u AND [timestamp]>DATEADD(millisecond,-@window,SYSUTCDATETIME())",
                ("@c",ch.Id),("@u",r.User),("@window",r.Policy.Number("limits_absoluteRate_sendMessage_window",60000)));
            if (Convert.ToInt64(count) >= r.Policy.Number("limits_absoluteRate_sendMessage_limit",200)) throw new ChatError(429,0,"Too many messages");
        }
        bool attachments = ArrayField(body,"attachments").Count > 0 || r.Uploads.Count > 0;
        if (attachments) await r.Require(ch,1UL<<15);
        ValidateContent(r,content,embeds.Count != 0 || stickers.Count != 0 || attachments || poll != null || components.Count != 0 || forward);
        // discord-oss messages/index.ts:381 enforceQuarantine before spam/automod.
        await EnforceQuarantineMessage(r,content,ArrayField(body,"attachments").Count + r.Uploads.Count,embeds.Count);

        // Automod enforcement: evaluate message against guild rules before commit
        if (ch.Guild != null && !backfill)
        {
            var automodResult = await EvaluateAutomod(r, ch, content, ArrayField(body,"attachments").Count + r.Uploads.Count);
            if (automodResult != null)
            {
                if (automodResult.Blocked)
                {
                    // Execute non-blocking actions (alert, timeout) before returning error
                    if (automodResult.Triggered != null)
                    {
                        var events = r.Services.GetRequiredService<SpacebarEvents>();
                        var snowflake = r.Services.GetRequiredService<SpacebarSnowflake>();
                        await AutomodEnforcer.ExecuteActionsAsync(r.Db, events, snowflake, automodResult.Triggered, r.Ct);
                        await RecordMentionRaid(r, ch, automodResult.Triggered);
                    }
                    throw new ChatError(400, AutomodBlockedCode, automodResult.CustomMessage ?? "Message blocked by AutoMod");
                }
                // Non-blocking trigger: execute actions but allow message
                if (automodResult.Triggered != null)
                {
                    var events = r.Services.GetRequiredService<SpacebarEvents>();
                    var snowflake = r.Services.GetRequiredService<SpacebarSnowflake>();
                    await AutomodEnforcer.ExecuteActionsAsync(r.Db, events, snowflake, automodResult.Triggered, r.Ct);
                    await RecordMentionRaid(r, ch, automodResult.Triggered);
                }
            }
        }

        await r.Execute("""
            INSERT dbo.messages (id,channel_id,guild_id,author_id,member_id,content,[timestamp],tts,mention_everyone,embeds,
                reactions,nonce,type,flags,message_reference,message_reference_id,message_snapshots,poll,components,encrypted)
            VALUES(@m,@c,@g,@u,@member,@content,@date,@tts,0,@embeds,N'[]',@nonce,@type,@flags,@reference,@parent,@snapshots,@poll,@components,@encrypted);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@m THEN last_message_id ELSE @m END,
              message_count=CASE WHEN type IN (10,11,12) THEN ISNULL(message_count,0)+1 ELSE message_count END,
              total_message_sent=CASE WHEN type IN (10,11,12) THEN ISNULL(total_message_sent,0)+1 ELSE total_message_sent END WHERE id=@c;
            """,("@m",id),("@c",ch.Id),("@g",ch.Guild),("@u",r.User),("@member",ch.Guild != null ? r.User : (long?)null),
            ("@content",content),("@date",date),("@tts",tts),("@embeds",embeds.ToJsonString()),("@nonce",nonce),
            ("@type",parent == null || forward ? 0 : 19),("@flags",flags),("@reference",reference?.ToJsonString()),("@parent",parent),("@poll",poll?.ToJsonString()),
            ("@components",components.ToJsonString()),("@snapshots",snapshots.ToJsonString()),("@encrypted",envelope),
    ("@interaction",body["interaction"]?.ToJsonString()),("@interactionMeta",body["interaction_metadata"]?.ToJsonString()),
    ("@application",long.TryParse(body["interaction_metadata"]?["application_id"]?.ToString(), out long interactionApp) ? interactionApp : (long?)null),
    ("@activity",body["activity"]?.ToJsonString()),("@username",body["username"]?.ToString()),("@avatar",body["avatar_url"]?.ToString()));
        if (ch.IsThread) await JoinThread(r,ch);
        if (ch.Dm) { await ReopenDms(r,ch); await MarkDirectMessageStarted(r,ch); }
        if (ch.Type == 1) await RecordDmSent(r,ch);
        if (stickers.Count > 0) await SetStickers(r,id,stickers);
        if (attachments) await AttachFiles(r,ch,id,body,null);
        if (embeds.Count > 0 || components.Count > 0) await BindMedia(r,ch,id,embeds,components);
        await SaveMentions(r,ch,id,r.User,content,forward ? null : parent,body["allowed_mentions"] as JsonObject,!backfill);
        if (!backfill)
        {
            await SaveReadState(r,ch.Id,r.User,id);
            // Single-statement member stamp on the request's own connection.
            if (ch.Guild != null)
                await using (var stamp = EfChatReads.Bound(r.Db))
                    await EfChatReads.SetMemberLastMessage(stamp, r.Ct, ch.Guild.Value, r.User, id);
        }
        var saved = await OneMessage(r,ch.Id,id);
        if (await Member(r,ch,r.User) is {} member) saved["member"] = member;
        r.Notify(ch,"MESSAGE_CREATE",saved,true);
        if (content.Length != 0) await r.PreparePreview(ch,id,r.User,content);
        var created = await ForViewer(r,saved,r.User);
        // messages/index.ts appends the nonce to the create response explicitly (toJSON drops it).
        if (nonce != null) created["nonce"] = nonce;
        return Results.Json(created);
    }
    // discord-oss messages/index.ts:435 recordGuildMemberDm(dmViaGuilds, sender, recipient):
    // one DM send feeds every mutual guild's raid window (never once per recipient).
    private static async Task RecordDmSent(Request r, Channel ch)
    {
        object? value = await r.Scalar("SELECT TOP(1) user_id FROM dbo.recipients WHERE channel_id=@c AND user_id<>@u ORDER BY id",
            ("@c",ch.Id),("@u",r.User));
        if (value is null) return;
        long other = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        var guilds = await r.Rows("SELECT a.guild_id FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id WHERE a.id=@u AND b.id=@o",
            row => row.GetInt64(0), ("@u",r.User),("@o",other));
        if (guilds.Count == 0) return;
        var raids = r.Http.RequestServices.GetRequiredService<RaidProtection>();
        foreach (long guild in guilds) await raids.OnDmSentAsync(guild, r.User, other, r.Db, r.Ct);
    }

    private static async Task RecordMentionRaid(Request r, Channel ch, AutomodTriggered? triggered)
    {
        if (triggered is null || triggered.TriggerType != 5 || ch.Guild is not long guild) return;
        await r.Http.RequestServices.GetRequiredService<RaidProtection>().OnMentionSpamAsync(guild, r.User, r.Db, r.Ct);
    }

    private static async Task JoinThread(Request r, Channel ch)
    {
        var count = await r.Execute("""
            INSERT dbo.thread_members(id,member_idx,join_timestamp,muted,flags)
            SELECT @c,m.[index],SYSUTCDATETIME(),0,2 FROM dbo.members m WHERE m.guild_id=@g AND m.id=@u
            AND NOT EXISTS (SELECT 1 FROM dbo.thread_members t WHERE t.id=@c AND t.member_idx=m.[index])
            """,("@c",ch.Id),("@g",ch.Guild),("@u",r.User));
        if (count == 0) return;
        var n = await r.Scalar("DECLARE @out TABLE (member_count int); UPDATE dbo.channels SET member_count=ISNULL(member_count,0)+1 OUTPUT inserted.member_count INTO @out WHERE id=@c; SELECT member_count FROM @out",("@c",ch.Id));
        r.Notify(ch,"THREAD_MEMBERS_UPDATE",new { guild_id=Id(ch.Guild!.Value),id=Id(ch.Id),member_count=n,
            added_members=new[] { new { user_id=Id(r.User),id=Id(ch.Id),join_timestamp=DateTime.UtcNow,flags=2 } } });
    }

    private static async Task SaveMentions(Request r, Channel ch,long id,long author,string content,long? parent,JsonObject? allowed,bool notify)
    {
        // Ignore code spans. Use bounded, linear scans even at the upstream 1 MiB message limit.
        var plain = Regex.Replace(content,"`[^`]*`","",RegexOptions.NonBacktracking);
        static HashSet<long> Matches(string text,string regex) => Regex.Matches(text,regex,RegexOptions.NonBacktracking)
            .Select(m => long.TryParse(m.Groups[1].Value,out var n) ? n : 0).Where(n => n > 0).ToHashSet();
        var users = Matches(plain,@"<@!?(\d{1,19})>");
        var roles = Matches(plain,@"<@&(\d{1,19})>");
        var parse = allowed == null ? null : ArrayField(allowed,"parse").Select(n => n?.ToString()).ToHashSet();
        if (allowed != null && !parse!.Contains("users")) users.IntersectWith(ArrayField(allowed,"users").Select(n => Snowflake(n?.ToString(),"users")));
        if (allowed != null && !parse!.Contains("roles")) roles.IntersectWith(ArrayField(allowed,"roles").Select(n => Snowflake(n?.ToString(),"roles")));
        if (parent != null && (allowed == null || Bool(allowed,"replied_user",true)))
        {
            // Same twin probe as GetMessage's author fallback (id AND channel_id).
            await using var ef = EfChatReads.Bound(r.Db);
            if (await EfChatReads.MessageAuthor(ef,r.Ct,ch.Id,parent.Value) is long replied && replied != author)
                users.Add(replied);
        }
        bool mass = (parse == null || parse.Contains("everyone")) && (plain.Contains("@everyone") || plain.Contains("@here")) &&
            (ch.Dm || await r.Has(ch,MentionEveryone,author));
        bool everyone = mass && plain.Contains("@everyone");
        bool here = mass && plain.Contains("@here");
        await r.Execute("""
            DELETE dbo.message_user_mentions WHERE message_id=@m;
            DELETE dbo.message_role_mentions WHERE message_id=@m;
            UPDATE dbo.messages SET mention_everyone=@everyone WHERE id=@m;
            INSERT dbo.message_user_mentions(message_id,user_id)
              SELECT @m,u.id FROM dbo.users u JOIN OPENJSON(@users) WITH (id bigint '$') j ON u.id=j.id;
            INSERT dbo.message_role_mentions(message_id,role_id)
              SELECT @m,rl.id FROM dbo.roles rl JOIN OPENJSON(@roles) WITH (id bigint '$') j ON rl.id=j.id
              WHERE rl.guild_id=@g AND (rl.mentionable=1 OR @manage=1);
            """,("@m",id),("@everyone",everyone),("@users",Ids(users)),("@roles",Ids(roles)),("@g",ch.Guild),
            ("@manage",roles.Count != 0 && await r.Has(ch,ManageRoles,author)));
        if (!notify || !(everyone || here || users.Count != 0 || roles.Count != 0)) return;
        List<long> pinged;
        if (everyone) pinged = await r.Audience(ch);
        else
        {
            // The raw UNION of three plain projections, on the request's own connection. A null guild
            // (a DM) matches no member row, exactly like `guild_id=@g` with a NULL parameter.
            await using var ef = EfChatReads.Bound(r.Db);
            var mentioned = ef.MessageUserMentions.Where(x => x.MessageId == id).Select(x => x.UserId);
            var rolePinged = ef.Members.Where(m => ch.Guild != null && m.GuildId == ch.Guild &&
                    ef.MemberRoles.Any(rr => rr.Index == m.Index &&
                        ef.MessageRoleMentions.Any(mr => mr.MessageId == id && mr.RoleId == rr.RoleId)))
                .Select(m => m.Id);
            var query = mentioned.Union(rolePinged);
            if (here && ch.Guild != null)
                query = query.Union(ef.Members.Where(m => m.GuildId == ch.Guild && ef.Sessions.Any(s => s.UserId == m.Id)).Select(m => m.Id));
            pinged = await query.ToListAsync(r.Ct);
        }
        foreach (var target in pinged.Where(u => u != author).Order())
            if (everyone || await r.Has(ch,View,target)) await SaveReadState(r,ch.Id,target,null);
    }

    private static async Task<IResult> EditMessage(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch,ch.IsThread ? ThreadSend : Send);
        await r.Right(RightSend);
        var id = r.MessageId;
        var m = await OneMessage(r,ch.Id,id);
        await using var ef = EfChatReads.Bound(r.Db);
        var author = await EfChatReads.MessageAuthorById(ef,r.Ct,id);
        bool moderation = author != r.User && !await r.HasRight(RightManage);
        if (author == r.User) await r.Right(RightEdit);
        else
        {
            if (moderation) await r.Require(ch,Manage);
            await r.Require(ch,History); // a successful edit returns the complete existing message
        }
        var body = await r.Body();
        if (m["poll"] != null) throw new ChatError(400,520003,"Cannot edit a poll message");
        if ((Integer(m,"flags") & 2) != 0) throw Invalid("Edit the original announcement instead of a published copy");
        if (moderation)
        {
            if (!body.ContainsKey("flags") || body.Any(p => p.Key != "flags") || (Integer(body,"flags") & ~4) != (Integer(m,"flags") & ~4) && (Integer(body,"flags") & ~4) != 0) throw Denied();
            // Single-statement flag write on the request's own connection. edited_timestamp is the
            // client UTC clock; the raw statement used SYSUTCDATETIME(), the same instant.
            int suppress = Integer(body,"flags") & 4;
            await using (var flag = EfChatReads.Bound(r.Db))
                await flag.Messages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Flags, m => (m.Flags & ~4) | suppress)
                    .SetProperty(m => m.EditedTimestamp, DateTime.UtcNow), r.Ct);
        }
        else
        {
            CheckMessageFeatures(body,true);
            // An edit carries the stored nonce into the signature (openEnvelope binds n:{nonce}
            // unless the envelope names this message as mid). The column is rewritten only when
            // the body includes encrypted; omitting it leaves the stored envelope in place.
            bool channelEncrypted = Convert.ToInt32(await r.Scalar("SELECT CASE WHEN e2ee_enabled_at IS NULL THEN 0 ELSE 1 END FROM dbo.channels WHERE id=@c", ("@c", ch.Id)) ?? 0) == 1;
            string? storedNonce = Text(m, "nonce");
            string? envelope = body.ContainsKey("encrypted")
                ? await MessageEnvelope.ForWriteAsync(body, true, id, author ?? r.User, ch.Id, channelEncrypted, storedNonce, r.Db, r.Ct)
                : null;
            var content = body.ContainsKey("content") ? (Text(body,"content") ?? "").Trim() : Text(m,"content") ?? "";
            var embeds = Embeds(r,body,m);
            var flags = Flags(body,Integer(m,"flags"));
            if (envelope != null) { embeds.Clear(); flags |= 4; }
            var components = body.ContainsKey("components") ? Components(r,body,flags) : ArrayField(m,"components");
            if ((flags & ComponentsV2) == 0 && components.OfType<JsonObject>().Any(c => Integer(c,"type") != 1)) throw Invalid("Must be comp v2");
            if ((Integer(m,"flags") & 1) != 0 && components.Count > 0) throw Invalid("Published announcements cannot contain components");
            var stickers = body.ContainsKey("sticker_ids") ? StickerIds(body) : null;
            bool changeFiles = body.ContainsKey("attachments") || r.Uploads.Count > 0;
            if (changeFiles)
            {
                if (ArrayField(body,"attachments").Count > 0 || r.Uploads.Count > 0) await r.Require(ch,1UL<<15);
                await AttachFiles(r,ch,id,body,ArrayField(m,"attachments"));
            }
            // Plain attachment probe on the request's own connection.
            bool hasFiles;
            if (!changeFiles) hasFiles = ArrayField(m,"attachments").Count > 0;
            else
            {
                await using var files = EfChatReads.Bound(r.Db);
                hasFiles = await EfChatReads.HasAttachment(files, r.Ct, id);
            }
            ValidateContent(r,content,embeds.Count > 0 || (stickers?.Count ?? ArrayField(m,"sticker_items").Count) > 0 || hasFiles || components.Count > 0 || ArrayField(m,"message_snapshots").Count > 0);
            if (ch.Guild != null)
            {
                // discord-oss message edit: applicationOnly when content is omitted or unchanged,
                // so keyword rules do not re-fire and an application rule still sees attachment_count.
                string previous = Text(m,"content") ?? "";
                bool applicationOnly = !body.ContainsKey("content") || content == previous;
                int attachments = changeFiles ? ArrayField(body,"attachments").Count + r.Uploads.Count : ArrayField(m,"attachments").Count;
                var automodResult = await EvaluateAutomod(r, ch, content, attachments, applicationOnly);
                if (automodResult?.Blocked == true)
                {
                    if (automodResult.Triggered != null)
                    {
                        var events = r.Services.GetRequiredService<SpacebarEvents>();
                        var snowflake = r.Services.GetRequiredService<SpacebarSnowflake>();
                        await AutomodEnforcer.ExecuteActionsAsync(r.Db, events, snowflake, automodResult.Triggered, r.Ct);
                        await RecordMentionRaid(r, ch, automodResult.Triggered);
                    }
                    throw new ChatError(400, AutomodBlockedCode, automodResult.CustomMessage ?? "Message blocked by AutoMod");
                }
            }
            var tts = Bool(body,"tts",Bool(m,"tts"));
            if (body.ContainsKey("tts") && tts) await r.Require(ch,Tts);
            // Single-statement content write on the request's own connection. edited_timestamp is the
            // client UTC clock; the raw statement used SYSUTCDATETIME(), the same instant.
            await using (var edit = EfChatReads.Bound(r.Db))
                await EfChatReads.EditMessageRow(edit, r.Ct, id, ch.Id, content, embeds.ToJsonString(), components.ToJsonString(), tts, flags);
            if (body.ContainsKey("encrypted"))
                await r.Execute("UPDATE dbo.messages SET encrypted=@e WHERE id=@m AND channel_id=@c;", ("@e", envelope), ("@m", id), ("@c", ch.Id));
            if (body.ContainsKey("components") || body.ContainsKey("embeds") || body.ContainsKey("embed")) await BindMedia(r,ch,id,embeds,components);
            if (stickers != null) await SetStickers(r,id,stickers);
            if (body.ContainsKey("content") || body.ContainsKey("allowed_mentions"))
            {
                long? parent = Integer(m,"type") == 19 && long.TryParse(m["message_reference"]?["message_id"]?.ToString(),out var parentId) ? parentId : null;
                await SaveMentions(r,ch,id,author ?? r.User,content,parent,body["allowed_mentions"] as JsonObject,false);
            }
        }
        var updated = await OneMessage(r,ch.Id,id,await r.Has(ch,History));
        if ((Integer(m,"flags") & 1) != 0) await UpdateCrossposts(r,ch,[id],false,body.ContainsKey("attachments") || r.Uploads.Count > 0);
        var eventData = updated.DeepClone().AsObject();
        eventData.Remove("nonce");
        r.Notify(ch,"MESSAGE_UPDATE",eventData,true);
        if (!moderation && body.ContainsKey("content") && author != null) await r.PreparePreview(ch,id,author.Value,Text(updated,"content") ?? "");
        return Results.Json(await ForViewer(r,updated,r.User));
    }

    private static async Task<IResult> DeleteMessages(Request r)
    {
        var ch = await r.GetChannel();
        var bulk = r.Method == "POST";
        bool purge = r.Http.Request.Path.Value?.EndsWith("/purge",StringComparison.OrdinalIgnoreCase) == true;
        List<long> ids;
        if (purge)
        {
            if (ch.Dm) throw Invalid("Cannot purge DM channels");
            if (!await r.HasRight(RightManage)) await r.Require(ch,Manage | (1UL<<4));
            var body = await r.Body();
            long before = Snowflake(Text(body,"before"),"before"), after = Snowflake(Text(body,"after"),"after",true);
            await using var ef = EfChatReads.Bound(r.Db);
            ids = await EfChatReads.PurgePage(ef,r.Ct,ch.Id,after,before,r.User,await r.HasRight(RightDelete));
            if (ids.Count == 0) return Results.StatusCode(304);
        }
        else if (bulk)
        {
            if (ch.Dm) throw Invalid("Cannot bulk delete DM channel messages");
            await r.Right(RightDelete);
            bool instance = await r.HasRight(RightManage);
            if (!instance) await r.Require(ch,Manage);
            var body = await r.Body();
            if (body["messages"] is not JsonArray items) throw Invalid("messages must be an array");
            // bulk-delete.ts enforces maxBulkDelete for every caller, superuser included (the
            // request schema already caps the array at 2..1000).
            if (items.Count > r.Policy.Number("limits_message_maxBulkDelete",1000)) throw Invalid("Invalid bulk delete size");
            ids = items.Select(x => Snowflake(x?.ToString(),"messages")).Distinct().ToList();
        }
        else
        {
            var message = await OneMessage(r,ch.Id,r.MessageId,false);
            if (message["author"]?["id"]?.ToString() == Id(r.User)) await r.Right(RightDelete);
            else if (!await r.HasRight(RightManage)) await r.Require(ch,Manage);
            ids = [r.MessageId];
        }
        var deleted = await r.Rows($"SELECT m.id FROM dbo.messages m JOIN OPENJSON(@ids) WITH (id bigint '$') j ON j.id=m.id WHERE m.channel_id=@c AND {VisibleMessage}",
            row => row.GetInt64(0),("@ids",Ids(ids)),("@c",ch.Id));
        var blobs = await r.Rows("SELECT id,filename FROM dbo.attachments WHERE message_id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'))",
            row => (Id:row.GetInt64(0),Name:row.GetString(1)),("@ids",Ids(deleted)));
        r.RetiredBlobs.AddRange(blobs.Where(b => MediaStore.Safe(b.Name)).Select(b => $"attachments/{ch.Id}/{b.Id}/{b.Name}"));
        await UpdateCrossposts(r,ch,deleted,true);
        await r.Execute("""
            DELETE dbo.messages WHERE channel_id=@c AND id IN (SELECT id FROM OPENJSON(@ids) WITH (id bigint '$'));
            UPDATE dbo.channels SET last_message_id=(SELECT MAX(id) FROM dbo.messages m WHERE channel_id=@c AND (m.flags & 64)=0),
               message_count=CASE WHEN type NOT IN (10,11,12) THEN message_count WHEN message_count>@count THEN message_count-@count ELSE 0 END
            WHERE id=@c;
            """,("@ids",Ids(deleted)),("@count",deleted.Count),("@c",ch.Id));
        var data = EventIds(ch);
        if (bulk) data["ids"] = JsonNode.Parse(Ids(deleted)); else data["id"] = Id(r.MessageId);
        r.Notify(ch,bulk ? "MESSAGE_DELETE_BULK" : "MESSAGE_DELETE",data);
        return Results.NoContent();
    }

    /// <summary>
    /// Evaluates a message against automod rules for the channel's guild.
    /// Returns null if no rules apply or automod is disabled.
    /// </summary>
    private static async Task<AutomodResult?> EvaluateAutomod(Request r, Channel ch, string content, int attachmentCount, bool applicationOnly = false, bool title = false)
    {
        if (ch.Guild == null) return null;
        // An application rule (trigger 8) judges messages that carry no content at all -- the
        // installed application reads the attachment count instead -- so the empty-content
        // short-circuit applies only when the guild has no such rule.
        if (string.IsNullOrWhiteSpace(content) && !await AutomodEnforcer.HasApplicationRuleAsync(r.Db, ch.Guild.Value, r.Ct))
            return null;

        // Get user's roles in this guild
        // Plain role-id projection on the request's own connection.
        List<long> userRoles;
        await using (var roles = EfChatReads.Bound(r.Db))
            userRoles = await EfChatReads.MemberRoleIds(roles, r.Ct, ch.Guild!.Value, r.User);
        var roleSet = userRoles.ToHashSet();

        // Count mentions in content (users + roles + @everyone/@here)
        var plain = Regex.Replace(content, "`[^`]*`", "", RegexOptions.NonBacktracking);
        var userMentions = Regex.Matches(plain, @"<@!?(\d{1,19})>", RegexOptions.NonBacktracking).Count;
        var roleMentions = Regex.Matches(plain, @"<@&(\d{1,19})>", RegexOptions.NonBacktracking).Count;
        int mentionCount = userMentions + roleMentions;
        if (plain.Contains("@everyone") || plain.Contains("@here")) mentionCount += 1;

        return await AutomodEnforcer.EvaluateAsync(r.Db, ch.Guild.Value, ch.Id, r.User, content, roleSet, mentionCount, attachmentCount, r.Services, r.Ct, applicationOnly, title);
    }
}

