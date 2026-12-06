// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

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
        if (!body.TryGetProperty("discriminator",out var tag) || tag.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || !int.TryParse(tag.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out int discriminator) || discriminator is <1 or >9999)
            throw Field("discriminator","DISCRIMINATOR_INVALID","Invalid discriminator.");
        await using var db=await database.OpenAsync(ct);
        // Plain autocommit user-resolution read (no lock hints); the Serializable mutation path
        // below re-validates both users under UPDLOCK before any change.
        var target=await EfAccountReads.UserIdByName(http,username,discriminator.ToString("D4",CultureInfo.InvariantCulture),ct);
        if (target is null) return Error(404,10013,"Unknown User");
        return await ChangeRelationship(db,http,target.Value,Friend,snowflakes,config,ct);
    }
    private static async Task<IResult> PutRelationship(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        Object(body); int type=Friend;
        if (body.TryGetProperty("type",out var value) && (value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out type) || type is not (-1 or Friend or Blocked)))
            throw Field("type","BASE_TYPE_INVALID","Only a friend request or a block may be created.");
        await using var db=await database.OpenAsync(ct);
        return await ChangeRelationship(db,http,userId,type,snowflakes,config,ct);
    }
    private static async Task<IResult> DeleteRelationship(long userId,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        await using var db=await database.OpenAsync(ct);
        return await ChangeRelationship(db,http,userId,0,snowflakes,config,ct);
    }
    private static async Task<IResult> Nickname(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        string? nickname=Text(body,"nickname",32);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
        var me=Me(http).UserId;
        await using var cmd=AccountSql.Command(db,"UPDATE dbo.relationships SET nickname=@nickname WHERE from_id=@me AND to_id=@target;",tx,("me",me),("target",userId),("nickname",nickname));
        if (await cmd.ExecuteNonQueryAsync(ct)!=1) return Error(404,0,"Unknown relationship.");
        var relation=(await RelationshipRows(db,me,userId,tx,ct)).Single();
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me,"RELATIONSHIP_UPDATE",relation);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeRelationship(SqlConnection db,HttpContext http,long target,int action,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        long self=Me(http).UserId;
        var events=new List<(long User,string Name,object Data)>();
        long? openedDm=null;
        if (self==target) return Error(400,50007,"Cannot create or remove a relationship with yourself.");
        var policy=await Policy.Read(db,config,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        // Lock the two account rows in the same order for both directions, including initially absent relationships.
        foreach (long id in new[] { Math.Min(self,target), Math.Max(self,target) })
        {
            await using var check=AccountSql.Command(db,"SELECT id FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;",tx,("id",id));
            if (await check.ExecuteScalarAsync(ct) is null) return Error(404,10013,"Unknown User");
        }
        int own=0,other=0;
        await using (var lookup=AccountSql.Command(db,"SELECT from_id,type FROM dbo.relationships WHERE (from_id=@me AND to_id=@target) OR (from_id=@target AND to_id=@me);",tx,("me",self),("target",target)))
        await using (var reader=await lookup.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) { if (reader.GetInt64(0)==self) own=reader.GetInt32(1); else other=reader.GetInt32(1); }
        async Task Remove(long from,long to)
        {
            var before=(await RelationshipRows(db,from,to,tx,ct)).Single();
            await using var cmd=AccountSql.Command(db,"DELETE dbo.relationships WHERE from_id=@from AND to_id=@to;",tx,("from",from),("to",to));
            await cmd.ExecuteNonQueryAsync(ct);
            events.Add((from,"RELATIONSHIP_REMOVE",before));
        }
        async Task Set(long from,long to,int type,bool? stranger=null)
        {
            await using var cmd=AccountSql.Command(db,"""
                UPDATE dbo.relationships SET type=@type,stranger_request=@stranger WHERE from_id=@from AND to_id=@to;
                IF @@ROWCOUNT=0 INSERT INTO dbo.relationships (id,from_id,to_id,type,user_ignored,since,stranger_request) VALUES (@id,@from,@to,@type,0,SYSUTCDATETIME(),@stranger);
                """,tx,("id",snowflakes.Next()),("from",from),("to",to),("type",type),("stranger",stranger));
            await cmd.ExecuteNonQueryAsync(ct);
            var after=(await RelationshipRows(db,from,to,tx,ct)).Single();
            if (from==target && type is Incoming or Friend) after["should_notify"]=true;
            events.Add((from,"RELATIONSHIP_ADD",after));
        }
        if (action==0)
        {
            if (own==0) return Error(404,0,"Unknown relationship.");
            await Remove(self,target);
            if (own!=Blocked && other is not (0 or Blocked)) await Remove(target,self);
        }
        else if (action==Blocked)
        {
            if (own==Blocked) return Error(400,0,"You already blocked this user.");
            await Set(self,target,Blocked);
            if (other is not (0 or Blocked)) await Remove(target,self);
        }
        else
        {
            if (own==Blocked || other==Blocked) return Error(400,50007,"Cannot send a friend request to this user.");
            if (own==Friend || other==Friend) return Error(400,0,"You are already friends.");
            if (own==Outgoing) return Error(400,0,"You already sent a friend request.");
            long? friendDm=null;
            if (own==Incoming && other==Outgoing)
            {
                // Accepting their request is always allowed. New friends get a DM opened between them (pinned
                // openNewFriendDirectMessage), announced once the relationship rows are committed.
                await Set(self,target,Friend); await Set(target,self,Friend);
                friendDm=await OpenFriendDm(db,tx,snowflakes,self,target,ct);
            }
            else
            {
                if (own!=0 || other!=0) return Error(409,0,"Inconsistent relationship state.");
                await using var count=AccountSql.Command(db,"SELECT COUNT_BIG(*) FROM dbo.relationships WHERE from_id=@me;",tx,("me",self));
                if ((long)(await count.ExecuteScalarAsync(ct))! >= policy.Get("limits_user_maxFriends",5000)) return Error(400,30002,"Maximum number of friends reached.");
                await using var mutual=AccountSql.Command(db,"SELECT TOP (1) 1 FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id WHERE a.id=@me AND b.id=@target;",tx,("me",self),("target",target));
                bool stranger=await mutual.ExecuteScalarAsync(ct) is null;
                // A new request has to get past the recipient's "allow friend requests from" setting
                // (everyone, mutual servers or mutual friends). An unset setting allows everyone.
                if (!await AcceptsFriendRequestFrom(db,tx,self,target,stranger,ct)) return Error(400,80000,"Incoming friend requests disabled.");
                await Set(self,target,Outgoing); await Set(target,self,Incoming,stranger);
            }
            openedDm=friendDm;
        }
        await tx.CommitAsync(ct);
        var gateway=http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var e in events) gateway.PublishToUser(e.User,e.Name,e.Data);
        if (openedDm is long channel) await AnnounceFriendDm(db,gateway,channel,self,target,ct);
        return Results.NoContent();
    }

    private const int FriendSourceMutualFriends = 2, FriendSourceMutualGuilds = 4, FriendSourceEveryone = 8, FriendSourceAll = 14;

    /// <summary>The recipient's "allow friend requests from" setting (pinned relationships.ts acceptsFriendRequestFrom).</summary>
    private static async Task<bool> AcceptsFriendRequestFrom(SqlConnection db,SqlTransaction tx,long self,long target,bool noSharedGuild,CancellationToken ct)
    {
        await using var privacy = AccountSql.Command(db,"""
            SELECT p.user_settings,ISNULL(s.friend_source_flags,N''),ISNULL(s.restricted_guilds,N'') FROM dbo.users u
            LEFT JOIN dbo.user_settings_protos p ON p.user_id=u.id LEFT JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@target;
            """,tx,("target",target));
        string? proto; string legacyFlags,legacyGuilds;
        await using (var reader = await privacy.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return true;
            proto = reader.IsDBNull(0) ? null : reader.GetString(0); legacyFlags = reader.GetString(1); legacyGuilds = reader.GetString(2);
        }
        // Upstream reads the proto privacy block; the legacy settings columns are this port's fallback for a
        // client that only PATCHed /users/@me/settings. Either way the bits mean the same thing.
        int flags = FriendSourceAll;
        var restricted = new HashSet<long>();
        var source = proto is not null && JsonNode.Parse(proto) is JsonObject root && root["privacy"] is JsonObject p ? p
            : legacyFlags.Length > 0 && JsonNode.Parse(legacyFlags) is JsonObject legacy ? legacy : null;
        if (source is not null)
        {
            // Proto shape: {"friendSourceFlags":{"value":14}}. Legacy shape: {"all":true} or {"mutual_friends":bool,"mutual_guilds":bool}.
            JsonNode? value = source["friendSourceFlags"] is JsonObject wrapper ? wrapper["value"] : null;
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
        if ((flags & FriendSourceMutualFriends) != 0
            && await AccountSql.Command(db,"SELECT TOP (1) 1 FROM dbo.relationships a JOIN dbo.relationships b ON b.to_id=a.to_id WHERE a.from_id=@self AND b.from_id=@target AND a.type=1 AND b.type=1;",tx,("self",self),("target",target)).ExecuteScalarAsync(ct) is not null) return true;
        return false;
    }

    private static async Task<bool> SharedGuilds(SqlConnection db,SqlTransaction tx,long self,long target,HashSet<long> restricted,CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT a.guild_id FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id WHERE a.id=@self AND b.id=@target;",tx,("self",self),("target",target));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) if (!restricted.Contains(reader.GetInt64(0))) return true;
        return false;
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
            // A DM that was closed or sat in the message-request folder is reopened for both friends.
            await using var reopen = AccountSql.Command(db,"UPDATE dbo.recipients SET closed=0 WHERE channel_id=@c AND (closed=1 OR user_id IN (@a,@b));",tx,("c",channel),("a",accepter),("b",requester));
            await reopen.ExecuteNonQueryAsync(ct);
        }
        else
        {
            channel=snowflakes.Next();
            await using var create = AccountSql.Command(db,"INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES (@c,SYSUTCDATETIME(),1,NULL,NULL,0,0);",tx,("c",channel));
            await create.ExecuteNonQueryAsync(ct);
            await using var recipients = AccountSql.Command(db,"INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@r1,@c,@a,0),(@r2,@c,@b,0);",tx,("r1",snowflakes.Next()),("r2",snowflakes.Next()),("c",channel),("a",accepter),("b",requester));
            await recipients.ExecuteNonQueryAsync(ct);
        }
        return channel;
    }

    // CHANNEL_CREATE of the shared DM to each friend, with the other recipient's row shaped like Accounts.RelationshipRows.
    private static async Task AnnounceFriendDm(SqlConnection db,SpacebarEvents gateway,long channel,long accepter,long requester,CancellationToken ct)
    {
        foreach (long viewer in new[] { accepter, requester })
        {
            await using var cmd = AccountSql.Command(db,"""
                SELECT c.id,c.type,c.last_message_id,c.name,
                  (SELECT u.id,u.username,u.discriminator,u.avatar,u.public_flags,u.bot,u.accent_color,u.banner,u.avatar_decoration_data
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
