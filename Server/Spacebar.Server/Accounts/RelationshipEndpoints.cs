// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Globalization;
using System.Text.Json;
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
    private static async Task<IResult> GetRelationships(HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        await using var db=await database.OpenAsync(ct);
        return Results.Json(await RelationshipRows(db,Me(http).UserId,null,null,ct));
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
    private static async Task<IResult> GetMutual(long userId,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        await using var db=await database.OpenAsync(ct);
        await using var exists=AccountSql.Command(db,"SELECT 1 FROM dbo.users WHERE id=@target;",null,("target",userId));
        if (await exists.ExecuteScalarAsync(ct) is null) return Error(404,10013,"Unknown User");
        return Results.Json(await MutualFriends(db,Me(http).UserId,userId,ct));
    }
    private static async Task<IResult> FriendByName(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,IConfiguration config,CancellationToken ct)
    {
        var username=Text(body,"username",256,true)!;
        if (!body.TryGetProperty("discriminator",out var tag) || tag.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || !int.TryParse(tag.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out int discriminator) || discriminator is <1 or >9999)
            throw Field("discriminator","DISCRIMINATOR_INVALID","Invalid discriminator.");
        await using var db=await database.OpenAsync(ct);
        await using var lookup=AccountSql.Command(db,"SELECT id FROM dbo.users WHERE username=@name AND discriminator=@tag;",null,("name",username),("tag",discriminator.ToString("D4",CultureInfo.InvariantCulture)));
        if (await lookup.ExecuteScalarAsync(ct) is not long target) return Error(404,10013,"Unknown User");
        return await ChangeRelationship(db,http,target,Friend,snowflakes,config,ct);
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
            if (own==Incoming && other==Outgoing)
            {
                await Set(self,target,Friend); await Set(target,self,Friend);
            }
            else
            {
                if (own!=0 || other!=0) return Error(409,0,"Inconsistent relationship state.");
                await using var count=AccountSql.Command(db,"SELECT COUNT_BIG(*) FROM dbo.relationships WHERE from_id=@me;",tx,("me",self));
                if ((long)(await count.ExecuteScalarAsync(ct))! >= policy.Get("limits_user_maxFriends",5000)) return Error(400,30002,"Maximum number of friends reached.");
                await using var mutual=AccountSql.Command(db,"SELECT TOP (1) 1 FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id WHERE a.id=@me AND b.id=@target;",tx,("me",self),("target",target));
                bool stranger=await mutual.ExecuteScalarAsync(ct) is null;
                await Set(self,target,Outgoing); await Set(target,self,Incoming,stranger);
            }
        }
        await tx.CommitAsync(ct);
        var gateway=http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var e in events) gateway.PublishToUser(e.User,e.Name,e.Data);
        return Results.NoContent();
    }
}
