// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const int Friend = 1, Blocked = 2, Incoming = 3, Outgoing = 4;
    private static void MapRelationships(RouteGroupBuilder auth)
    {
        auth.MapGet("/users/@me/relationships", GetRelationships);
        auth.MapPost("/users/@me/relationships", FriendByName);
        auth.MapPut("/users/@me/relationships/{userId:long}", PutRelationship);
        auth.MapDelete("/users/@me/relationships/{userId:long}", DeleteRelationship);
        auth.MapPatch("/users/@me/relationships/{userId:long}", Nickname);
        auth.MapGet("/users/{userId:long}/relationships", GetMutual);
    }
    private static async Task<IResult> GetRelationships(HttpContext http,CancellationToken ct)
    {
        return Results.Json(await EfAccountReads.RelationshipList(http,Me(http).UserId,null,ct));
    }
    private static async Task<List<Dictionary<string,object?>>> RelationshipRows(SqlConnection db,long self,long? target,SqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=AccountSql.Command(db,"""
            SELECT r.to_id AS id,r.type,r.nickname,r.note,r.since,r.user_ignored,r.stranger_request,r.is_spam_request,
              u.username,u.avatar,u.discriminator,u.public_flags,u.bot,u.system,u.accent_color,u.banner,u.avatar_decoration_data
            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id WHERE r.from_id=@me AND (@target IS NULL OR r.to_id=@target) ORDER BY r.id;
            """,tx,("me",self),("target",target));
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var rows=new List<Dictionary<string,object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row=AccountSql.Row(reader,"avatar_decoration_data");
            var user=new Dictionary<string,object?> { ["id"]=row["id"] };
            for (int i=8; i<reader.FieldCount; i++)
            {
                var name=reader.GetName(i);
                user[name]=row[name]; row.Remove(name);
            }
            row["user"]=user; rows.Add(row);
        }
        return rows;
    }
    private static async Task<List<Dictionary<string,object?>>> MutualFriends(SqlConnection db,long self,long target,CancellationToken ct)
    {
        await using var cmd=AccountSql.Command(db,"""
            SELECT u.id,u.username,u.discriminator,u.avatar,u.public_flags FROM dbo.relationships a
            JOIN dbo.relationships b ON b.to_id=a.to_id JOIN dbo.users u ON u.id=a.to_id
            WHERE a.from_id=@self AND b.from_id=@target AND a.type=1 AND b.type=1 ORDER BY u.id;
            """,null,("self",self),("target",target));
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var rows=new List<Dictionary<string,object?>>();
        while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
        return rows;
    }
    private static async Task<IResult> GetMutual(long userId,HttpContext http,CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http,userId,ct)) return Error(404,10013,"Unknown User");
        return Results.Json(await EfAccountReads.MutualFriends(http,Me(http).UserId,userId,ct));
    }
    private static async Task<IResult> FriendByName(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        var username=Text(body,"username",256,true)!;
        // relationships.ts: a non-zero numeric discriminator is padded to four digits and matched
        // exactly; anything else (absent, null, non-numeric or 0) is the pomelo lookup against
        // discriminator "0" with a case-insensitive username.
        int discriminator=0;
        if (body.TryGetProperty("discriminator",out var tag) && tag.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            int.TryParse(tag.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out discriminator);
        await using var db=await database.OpenAsync(ct);
        // Plain autocommit user-resolution read (no lock hints); the Serializable mutation path
        // below re-validates both users under UPDLOCK before any change.
        long? target;
        if (discriminator!=0)
            target=await EfAccountReads.UserIdByName(http,username,discriminator.ToString("D4",CultureInfo.InvariantCulture),ct);
        else
        {
            await using var pomelo=AccountSql.Command(db,"SELECT TOP (1) id FROM dbo.users WHERE username=@name AND discriminator=N'0';",null,("name",username));
            target=await pomelo.ExecuteScalarAsync(ct) is long id ? id : null;
        }
        if (target is null) return Error(404,10013,"Unknown User");
        return await ChangeRelationship(db,http,target.Value,Friend,RequestNote(body),snowflakes,config,ct);
    }
    private static async Task<IResult> PutRelationship(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        Object(body); int type=Friend;
        if (body.TryGetProperty("type",out var value) && (value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out type) || type is not (-1 or Friend or Blocked)))
            throw Field("type","BASE_TYPE_INVALID","Only a friend request or a block may be created.");
        await using var db=await database.OpenAsync(ct);
        return await ChangeRelationship(db,http,userId,type,RequestNote(body),snowflakes,config,ct);
    }
    private static async Task<IResult> DeleteRelationship(long userId,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        await using var db=await database.OpenAsync(ct);
        return await ChangeRelationship(db,http,userId,0,null,snowflakes,config,ct);
    }
    private static async Task<IResult> Nickname(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        string? nickname=Text(body,"nickname",32);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
        var me=Me(http).UserId;
        // Single-statement write on the caller's connection and transaction; the readback below
        // stays raw so it sees this uncommitted row.
        int renamed;
        await using (var ef = EfAccountReads.Bound(db, tx))
            renamed = await EfAccountReads.SetNickname(ef, me, userId, nickname, ct);
        if (renamed!=1) return Error(404,0,"Unknown relationship.");
        var relation=(await RelationshipRows(db,me,userId,tx,ct)).Single();
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me,"RELATIONSHIP_UPDATE",relation);
        return Results.NoContent();
    }

    /// <summary>The optional request note: newlines collapse to spaces, trimmed, empty means absent, 120 max (pinned relationships.ts).</summary>
    private static string? RequestNote(JsonElement body)
    {
        var note = body.ValueKind==JsonValueKind.Object && body.TryGetProperty("note",out var value) && value.ValueKind==JsonValueKind.String
            ? value.GetString()!.Replace("\n"," ").Trim() : "";
        if (note.Length > 120) throw Field("note","BASE_TYPE_MAX_LENGTH","Must be 120 or fewer in length.");
        return note.Length == 0 ? null : note;
    }

    /// <summary>The recipient's privacy.hideFriendRequestNotes flag (pinned relationships.ts reads targetPrivacy).</summary>
    private static async Task<bool> HidesFriendRequestNotes(SqlConnection db,SqlTransaction tx,long target,CancellationToken ct)
    {
        string? proto;
        await using (var ef = EfAccountReads.Bound(db, tx))
        {
            var privacy = await EfAccountReads.FriendPrivacy(ef, target, ct);
            if (privacy is null) return false;
            proto = privacy.Value.Proto;
        }
        var parsed = proto is null ? null : JsonNode.Parse(proto);
        if (parsed is not JsonObject root) return false;
        if (root["privacy"] is not JsonObject settings) return false;
        // google.protobuf.BoolValue is a bare JSON boolean; older rows may keep the {"value":bool} wrapper.
        var value = settings["hideFriendRequestNotes"] is JsonObject wrapper ? wrapper["value"] : settings["hideFriendRequestNotes"];
        return value is JsonValue flag && flag.TryGetValue<bool>(out var hidden) && hidden;
    }

    private static async Task<IResult> ChangeRelationship(SqlConnection db,HttpContext http,long target,int action,string? note,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        long self=Me(http).UserId;
        var events=new List<(long User,string Name,object Data)>();
        long? openedDm=null; string? acceptedNote=null; bool becameFriends=false;
        if (self==target) return action==0
            ? Error(400,0,"You can't remove yourself as a friend")
            : Error(400,80003,"Cannot send friend request to self");
        var policy=await Policy.Read(db,config,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        // Lock the two account rows in the same order for both directions, including initially absent relationships.
        foreach (long id in new[] { Math.Min(self,target), Math.Max(self,target) })
        {
            await using var check=AccountSql.Command(db,"SELECT id FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;",tx,("id",id));
            if (await check.ExecuteScalarAsync(ct) is null) return Error(404,10013,"Unknown User");
        }
        int own=0,other=0;
        // Plain two-row read on the caller's connection and Serializable transaction (the user rows
        // above are the ones held under UPDLOCK).
        List<(long From, int Type)> pair;
        await using (var ef = EfAccountReads.Bound(db, tx))
            pair = await EfAccountReads.RelationshipPair(ef, self, target, ct);
        foreach (var (from, type) in pair) { if (from==self) own=type; else other=type; }
        async Task Remove(long from,long to,bool partial=false)
        {
            var before=(await RelationshipRows(db,from,to,tx,ct)).Single();
            await using var cmd=AccountSql.Command(db,"DELETE dbo.relationships WHERE from_id=@from AND to_id=@to;",tx,("from",from),("to",to));
            await cmd.ExecuteNonQueryAsync(ct);
            // toPartialRelationship: the counterpart row removed by a block carries only these fields.
            events.Add((from,"RELATIONSHIP_REMOVE",partial
                ? before.Where(x => x.Key is "id" or "nickname" or "type" or "user_ignored" or "since" or "stranger_request").ToDictionary()
                : before));
        }
        // writeStranger/writeNote/stampSince mirror the upstream branches that leave a column
        // untouched (blocking keeps an existing note and since; accepting only stamps since).
        async Task Set(long from,long to,int type,bool? stranger=null,bool writeStranger=false,string? note=null,bool writeNote=false,bool stampSince=false)
        {
            await using var cmd=AccountSql.Command(db,"""
                UPDATE dbo.relationships SET type=@type,
                    stranger_request=CASE WHEN @writeStranger=1 THEN CAST(@stranger AS bit) ELSE stranger_request END,
                    note=CASE WHEN @writeNote=1 THEN @note ELSE note END,
                    since=CASE WHEN @stampSince=1 THEN SYSUTCDATETIME() ELSE since END
                WHERE from_id=@from AND to_id=@to;
                IF @@ROWCOUNT=0 INSERT INTO dbo.relationships (id,from_id,to_id,type,user_ignored,since,stranger_request,note) VALUES (@id,@from,@to,@type,0,SYSUTCDATETIME(),CAST(@stranger AS bit),@note);
                """,tx,("id",snowflakes.Next()),("from",from),("to",to),("type",type),("stranger",stranger),("writeStranger",writeStranger),("note",note),("writeNote",writeNote),("stampSince",stampSince));
            await cmd.ExecuteNonQueryAsync(ct);
            var after=(await RelationshipRows(db,from,to,tx,ct)).Single();
            if (from==target && type is Incoming or Friend) after["should_notify"]=true;
            events.Add((from,"RELATIONSHIP_ADD",after));
        }
        if (action==0)
        {
            if (own==0) return Error(404,0,"You are not friends with the user");
            await Remove(self,target);
            if (own!=Blocked && other is not (0 or Blocked)) await Remove(target,self);
        }
        else if (action==Blocked)
        {
            if (own==Blocked) return Error(400,0,"You already blocked this user.");
            await Set(self,target,Blocked);
            if (other is not (0 or Blocked)) await Remove(target,self,partial:true);
        }
        else
        {
            // Upstream checks the cap for every non-block action, including accepting a request.
            await using (var ef = EfAccountReads.Bound(db, tx))
                if (await EfAccountReads.RelationshipCount(ef, self, ct) >= policy.Get("limits_user_maxFriends",5000)) return Error(400,30002,"Maximum number of friends reached.");
            // Same order as relationships.ts: their blocked/friend row, then your outgoing, blocked, friend.
            if (other==Blocked) return Error(400,80001,"Friend request blocked");
            if (other==Friend) return Error(400,80007,"You are already friends with this user");
            if (own==Outgoing) return Error(400,0,"You already sent a friend request.");
            if (own==Blocked) return Error(400,0,"Unblock the user before sending a friend request");
            if (own==Friend) return Error(400,80007,"You are already friends with this user");
            long? friendDm=null;
            if (own==Incoming && other==Outgoing)
            {
                // Accepting their request is always allowed. New friends get a DM opened between them (pinned
                // openNewFriendDirectMessage), announced once the relationship rows are committed. Both rows
                // become FRIEND with a fresh since and no request note (pinned relationships.ts).
                // acceptedNote is the request note still on the accepter's row before it is cleared.
                acceptedNote=(await RelationshipRows(db,self,target,tx,ct)).Single()["note"] as string;
                await Set(self,target,Friend,writeNote:true,stampSince:true); await Set(target,self,Friend,writeNote:true,stampSince:true);
                friendDm=await OpenFriendDm(db,tx,snowflakes,self,target,ct);
                becameFriends=true;
            }
            else
            {
                if (own!=0 || other!=0) return Error(409,0,"Inconsistent relationship state.");
                bool stranger;
                await using (var ef = EfAccountReads.Bound(db, tx))
                    stranger = !await EfAccountReads.ShareGuild(ef, self, target, ct);
                // A new request has to get past the recipient's "allow friend requests from" setting
                // (everyone, mutual servers or mutual friends). An unset setting allows everyone.
                if (!await AcceptsFriendRequestFrom(db,tx,self,target,stranger,ct)) return Error(400,80000,"Incoming friend requests disabled.");
                // spamGuard.checkContactSpam runs for a new request, never for an accept, and skips bots.
                DateTime createdAt; bool bot;
                await using (var info=AccountSql.Command(db,"SELECT created_at,bot FROM dbo.users WHERE id=@self;",tx,("self",self)))
                await using (var reader=await info.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) return Error(404,10013,"Unknown User");
                    createdAt=AccountSql.Utc(reader.GetValue(0)).UtcDateTime; bot=!reader.IsDBNull(1) && reader.GetBoolean(1);
                }
                if (!bot)
                {
                    var spam=await http.RequestServices.GetRequiredService<InstanceAutomod>().CheckDmAsync(self,target,true,note,createdAt,db,ct);
                    if (spam is not null && spam.Action != InstanceAutomod.ActionLog)
                        return Error(429,40003,"You are sending friend requests too fast. This instance's spam protection stopped this one.");
                }
                // "show personalized messages" off leaves the note off their side of the request.
                var theirNote = await HidesFriendRequestNotes(db,tx,target,ct) ? null : note;
                await Set(self,target,Outgoing,writeNote:true,note:note);
                await Set(target,self,Incoming,stranger,writeStranger:true,writeNote:true,note:theirNote);
            }
            openedDm=friendDm;
        }
        await tx.CommitAsync(ct);
        var gateway=http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var e in events) gateway.PublishToUser(e.User,e.Name,e.Data);
        if (openedDm is long channel)
        {
            // newFriends.ts sends the system message before the CHANNEL_CREATE events.
            await SendFriendAcceptedMessage(db,gateway,channel,self,target,acceptedNote,snowflakes,ct);
            await AnnounceFriendDm(db,gateway,channel,self,target,ct);
        }
        // relationships.ts refreshes both users' presence once they are friends (two targeted events).
        if (becameFriends)
        {
            await PublishPresenceTo(db,gateway,self,target,ct);
            await PublishPresenceTo(db,gateway,target,self,ct);
        }
        return Results.NoContent();
    }

    private const int FriendSourceMutualFriends = 2, FriendSourceMutualGuilds = 4, FriendSourceEveryone = 8, FriendSourceAll = 14;

    /// <summary>The recipient's "allow friend requests from" setting (pinned relationships.ts acceptsFriendRequestFrom).</summary>
    private static async Task<bool> AcceptsFriendRequestFrom(SqlConnection db,SqlTransaction tx,long self,long target,bool noSharedGuild,CancellationToken ct)
    {
        // Plain three-column read (two LEFT JOINs, no lock hints) on the caller's connection and
        // transaction. A missing user allows the request, matching the raw reader's empty result.
        string? proto; string legacyFlags, legacyGuilds;
        await using (var ef = EfAccountReads.Bound(db, tx))
        {
            var privacy = await EfAccountReads.FriendPrivacy(ef, target, ct);
            if (privacy is null) return true;
            proto = privacy.Value.Proto; legacyFlags = privacy.Value.LegacyFlags; legacyGuilds = privacy.Value.LegacyGuilds;
        }
        // Upstream reads the proto privacy block; the legacy settings columns are this port's fallback for a
        // client that only PATCHed /users/@me/settings. Either way the bits mean the same thing.
        int flags = FriendSourceAll;
        var restricted = new HashSet<long>();
        var source = proto is not null && JsonNode.Parse(proto) is JsonObject root && root["privacy"] is JsonObject p ? p
            : legacyFlags.Length > 0 && JsonNode.Parse(legacyFlags) is JsonObject legacy ? legacy : null;
        if (source is not null)
        {
            // Proto shape: {"friendSourceFlags":14} (google.protobuf.UInt32Value is a bare JSON
            // number); older rows may still hold the {"value":14} wrapper. Legacy shape:
            // {"all":true} or {"mutual_friends":bool,"mutual_guilds":bool}.
            JsonNode? value = source["friendSourceFlags"] is JsonObject wrapper ? wrapper["value"] : source["friendSourceFlags"];
            if (value is JsonValue protoFlags)
            {
                if (protoFlags.TryGetValue<int>(out var narrow)) flags = narrow;
                else if (long.TryParse(protoFlags.ToString(), out var wide)) flags = (int)wide;
            }
            else if (source["all"] is JsonValue allowAll && allowAll.GetValue<bool>()) flags = FriendSourceAll;
            else if (source.ContainsKey("mutual_friends") || source.ContainsKey("mutual_guilds"))
                flags = (source["mutual_friends"] is JsonValue mf && mf.GetValue<bool>() ? FriendSourceMutualFriends : 0)
                    | (source["mutual_guilds"] is JsonValue mg && mg.GetValue<bool>() ? FriendSourceMutualGuilds : 0);
        }
        JsonNode? guildList = source?["restrictedGuildIds"] ?? (legacyGuilds.Length > 0 ? JsonNode.Parse(legacyGuilds) : null);
        if (guildList is JsonArray guilds)
            foreach (var id in guilds) if (long.TryParse(id?.ToString(),out var g)) restricted.Add(g);
        if ((flags & FriendSourceEveryone) != 0) return true;
        // Only from servers where they also allow direct messages.
        if ((flags & FriendSourceMutualGuilds) != 0 && !noSharedGuild
            && await SharedGuilds(db,tx,self,target,restricted,ct)) return true;
        bool shareFriend;
        await using (var ef = EfAccountReads.Bound(db, tx))
            shareFriend = await EfAccountReads.ShareFriend(ef, self, target, ct);
        if ((flags & FriendSourceMutualFriends) != 0 && shareFriend) return true;
        return false;
    }

    private static async Task<bool> SharedGuilds(SqlConnection db,SqlTransaction tx,long self,long target,HashSet<long> restricted,CancellationToken ct)
    {
        // Plain guild-id projection on the caller's connection and transaction; any unrestricted
        // shared guild is enough, so the raw scan order does not matter.
        List<long> guilds;
        await using (var ef = EfAccountReads.Bound(db, tx))
            guilds = await EfAccountReads.SharedGuildIds(ef, self, target, ct);
        return guilds.Any(g => !restricted.Contains(g));
    }

    /// <summary>Finds the existing one-to-one DM of two users, or creates it with both recipients open (pinned findDirectMessage/openNewFriendDirectMessage).</summary>
    private static async Task<long> OpenFriendDm(SqlConnection db,SqlTransaction tx,SpacebarSnowflake snowflakes,long accepter,long requester,CancellationToken ct)
    {
        // Same participant-set lock as POST /users/@me/channels (Chat/DirectMessages.cs OpenDm: recipients ordered
        // numerically, then Chat/MessageReads.cs Ids = a JSON array of id strings): a simultaneous DM open between
        // the same two users must select the one channel, never create a second.
        var ids = JsonSerializer.Serialize(new[] { accepter, requester }.OrderBy(x => x).Select(AccountSql.Id));
        var key = "spacebar:dm:" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ids)));
        await using (var applock = AccountSql.Command(db,"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",tx,("key",(object)key)))
            if (Convert.ToInt32(await applock.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture) < 0) throw new AccountError(Error(503,0,"Could not acquire the DM creation lock; retry"));
        await using var find = AccountSql.Command(db,"""
            SELECT TOP (1) c.id FROM dbo.channels c JOIN dbo.recipients mine ON mine.channel_id=c.id AND mine.user_id=@a
            JOIN dbo.recipients theirs ON theirs.channel_id=c.id AND theirs.user_id=@b
            WHERE c.guild_id IS NULL AND c.type=1 AND (SELECT COUNT_BIG(*) FROM dbo.recipients x WHERE x.channel_id=c.id)=2
            ORDER BY c.id;
            """,tx,("a",accepter),("b",requester));
        var existing = await find.ExecuteScalarAsync(ct);
        long channel;
        if (existing is long id)
        {
            channel=id;
            // newFriends.ts: a DM with no user-authored message gets HAS_ONLY_SYSTEM_MESSAGES back, and any
            // recipient still closed or in the message-request folder is reopened with no request timestamp.
            await using (var reset = AccountSql.Command(db, """
                UPDATE dbo.recipients SET closed=0,message_request_timestamp=NULL
                WHERE channel_id=@c AND (closed=1 OR message_request_timestamp IS NOT NULL);
                UPDATE dbo.channels SET flags=flags|8388608
                WHERE id=@c AND (flags & 8388608)=0
                  AND NOT EXISTS (SELECT 1 FROM dbo.messages m WHERE m.channel_id=@c AND m.type IN (0,19,20,23));
                """, tx, ("c", channel)))
                await reset.ExecuteNonQueryAsync(ct);
        }
        else
        {
            channel=snowflakes.Next();
            // HAS_ONLY_SYSTEM_MESSAGES (1 << 23): the friend-request-accepted message is the first one.
            await using var create = AccountSql.Command(db,"INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES (@c,SYSUTCDATETIME(),1,NULL,NULL,8388608,0);",tx,("c",channel));
            await create.ExecuteNonQueryAsync(ct);
            await using var recipients = AccountSql.Command(db,"INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@r1,@c,@a,0),(@r2,@c,@b,0);",tx,("r1",snowflakes.Next()),("r2",snowflakes.Next()),("c",channel),("a",accepter),("b",requester));
            await recipients.ExecuteNonQueryAsync(ct);
        }
        return channel;
    }

    // FRIEND_REQUEST_ACCEPTED (type 67): Channel.sendSystemMessage in newFriends.ts inserts the message,
    // advances last_message_id and emits MESSAGE_CREATE to the channel. The note the requester left is the content.
    private static async Task SendFriendAcceptedMessage(SqlConnection db,SpacebarEvents gateway,long channel,long accepter,long requester,string? note,SpacebarSnowflake snowflakes,CancellationToken ct)
    {
        long id=snowflakes.Next();
        var timestamp=DateTime.UtcNow;
        await using (var insert=AccountSql.Command(db, """
            INSERT dbo.messages (id,channel_id,guild_id,author_id,type,content,embeds,reactions,tts,mention_everyone,[timestamp])
            VALUES (@id,@c,NULL,@u,67,@note,N'[]',N'[]',0,0,@ts);
            UPDATE dbo.channels SET last_message_id=@id WHERE id=@c AND (last_message_id IS NULL OR last_message_id<@id);
            """, null, ("id",id), ("c",channel), ("u",accepter), ("note",note??""), ("ts",timestamp)))
            await insert.ExecuteNonQueryAsync(ct);
        Dictionary<string,object?> author;
        await using (var cmd=AccountSql.Command(db,"""
            SELECT id,username,discriminator,avatar,public_flags,bot,accent_color,banner,avatar_decoration_data
            FROM dbo.users WHERE id=@u;
            """, null, ("u",accepter)))
        await using (var reader=await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            author=AccountSql.Row(reader,"avatar_decoration_data");
        }
        var dto=new Dictionary<string,object?> {
            ["id"]=AccountSql.Id(id), ["type"]=67, ["content"]=note??"", ["channel_id"]=AccountSql.Id(channel),
            ["author"]=author, ["timestamp"]=timestamp, ["edited_timestamp"]=(object?)null,
            ["tts"]=false, ["mention_everyone"]=false, ["mentions"]=Array.Empty<object>(),
            ["mention_roles"]=Array.Empty<object>(), ["mention_channels"]=Array.Empty<object>(),
            ["attachments"]=Array.Empty<object>(), ["embeds"]=Array.Empty<object>(),
            ["reactions"]=Array.Empty<object>(), ["pinned"]=false, ["flags"]=0,
            ["components"]=Array.Empty<object>(), ["sticker_items"]=Array.Empty<object>()
        };
        foreach (long viewer in new[] { accepter, requester }) gateway.PublishToUser(viewer,"MESSAGE_CREATE",dto);
    }

    // Targeted twin of UserSettings.BroadcastPresence: same public presence row, delivered only to the
    // viewer relationships.ts / friendInvites.ts name (getUserPresence + one PRESENCE_UPDATE each).
    private static async Task PublishPresenceTo(SqlConnection db,SpacebarEvents gateway,long subject,long viewer,CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,$"""
            SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.public_flags,u.accent_color,u.banner,u.bio,u.bot,
              u.premium_since,u.premium_type,u.theme_colors,u.pronouns,u.badge_ids,u.avatar_decoration_data,u.display_name_styles,u.collectibles,u.primary_guild,
              s.status,s.activities,s.client_status
            FROM dbo.users u OUTER APPLY (SELECT TOP (1) x.status,x.activities,x.client_status FROM dbo.sessions x
              WHERE x.user_id=u.id AND x.is_admin_session=0
              ORDER BY CASE x.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 WHEN 'dnd' THEN 2 WHEN 'invisible' THEN 3 WHEN 'offline' THEN 4 ELSE 5 END
                + 2*(SELECT COUNT(*) FROM OPENJSON(x.activities)),x.last_seen DESC,x.session_id) s
            WHERE u.id=@u;
            """,null,("u",subject));
        Dictionary<string,object?> row;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            row = AccountSql.Row(reader,"theme_colors","badge_ids","avatar_decoration_data","display_name_styles","collectibles","primary_guild","activities","client_status");
        }
        string status = row["status"] as string switch { "online" => "online", "idle" => "idle", "dnd" => "dnd", _ => "offline" };
        var presence = new Dictionary<string,object?> {
            ["user"] = new Dictionary<string,object?> {
                ["id"]=row["id"], ["username"]=row["username"], ["discriminator"]=row["discriminator"], ["avatar"]=row["avatar"],
                ["public_flags"]=row["public_flags"], ["accent_color"]=row["accent_color"], ["banner"]=row["banner"], ["bio"]=row["bio"], ["bot"]=row["bot"],
                ["premium_since"]=row["premium_since"], ["premium_type"]=row["premium_type"], ["theme_colors"]=row["theme_colors"], ["pronouns"]=row["pronouns"],
                ["badge_ids"]=row["badge_ids"], ["avatar_decoration_data"]=row["avatar_decoration_data"], ["display_name_styles"]=row["display_name_styles"],
                ["collectibles"]=row["collectibles"], ["primary_guild"]=row["primary_guild"] },
            ["status"] = status,
            ["activities"] = status == "offline" ? new JsonArray() : row["activities"] ?? new JsonArray(),
            ["client_status"] = status == "offline" ? new JsonObject() : row["client_status"] ?? new JsonObject() };
        gateway.PublishPresence(subject,presence,new HashSet<long> { viewer },null);
    }

    // friendInvites.ts accept side effects, reused by NetworkInvites: presence to both, then the shared DM
    // with its FRIEND_REQUEST_ACCEPTED message and CHANNEL_CREATE. Runs on its own transaction.
    internal static async Task OpenFriendDirectMessageAfterAccept(SqlConnection db,SpacebarEvents gateway,SpacebarSnowflake snowflakes,long accepter,long requester,CancellationToken ct)
    {
        await PublishPresenceTo(db,gateway,accepter,requester,ct);
        await PublishPresenceTo(db,gateway,requester,accepter,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
        var channel=await OpenFriendDm(db,tx,snowflakes,accepter,requester,ct);
        await tx.CommitAsync(ct);
        await SendFriendAcceptedMessage(db,gateway,channel,accepter,requester,null,snowflakes,ct);
        await AnnounceFriendDm(db,gateway,channel,accepter,requester,ct);
    }

    // CHANNEL_CREATE of the shared DM to each friend, with the other recipient's row shaped like Accounts.RelationshipRows.
    private static async Task AnnounceFriendDm(SqlConnection db,SpacebarEvents gateway,long channel,long accepter,long requester,CancellationToken ct)
    {
        foreach (long viewer in new[] { accepter, requester })
        {
            await using var cmd = AccountSql.Command(db,"""
                SELECT c.id,c.type,c.last_message_id,c.name,
                  (SELECT CONVERT(varchar(20),u.id) AS id,u.username,u.discriminator,u.avatar,u.public_flags,u.bot,u.accent_color,u.banner,u.avatar_decoration_data
                   FROM dbo.recipients rc JOIN dbo.users u ON u.id=rc.user_id WHERE rc.channel_id=c.id AND u.id<>@viewer FOR JSON PATH,INCLUDE_NULL_VALUES)
                FROM dbo.channels c WHERE c.id=@c;
                """,null,("c",channel),("viewer",viewer));
            string? id,type,last,name,users;
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return;
                id=AccountSql.Id(reader.GetInt64(0)); type=Convert.ToString(reader.GetValue(1)); last=reader.IsDBNull(2) ? null : AccountSql.Id(reader.GetInt64(2)); name=reader.IsDBNull(3) ? null : reader.GetString(3); users=reader.IsDBNull(4) ? null : reader.GetString(4);
            }
            var dto = new Dictionary<string,object?> { ["id"]=id, ["type"]=int.Parse(type!), ["last_message_id"]=last, ["icon"]=(string?)null, ["name"]=name, ["origin_channel_id"]=null,
                ["recipients"]=users is null ? new JsonArray() : JsonNode.Parse(users) };
            gateway.PublishToUser(viewer,"CHANNEL_CREATE",dto);
        }
    }
}
