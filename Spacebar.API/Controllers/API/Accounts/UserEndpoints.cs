// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const string PublicColumns = "id,username,discriminator,public_flags,avatar,accent_color,banner,bio,bot,premium_since,premium_type,theme_colors,pronouns,badge_ids,avatar_decoration_data,display_name_styles,collectibles,primary_guild,pride_badges";
    private const string PrivateColumns = ",flags,mfa_enabled,email,phone,verified,nsfw_allowed,premium,purchased_flags,premium_usage_flags,disabled";
    private static readonly string[] UserJson = ["theme_colors","badge_ids","avatar_decoration_data","display_name_styles","collectibles","primary_guild","pride_badges"];

    internal static Task<Dictionary<string,object?>> GatewayUser(SqlConnection db,long id,bool self,SqlTransaction? tx,CancellationToken ct) => ReadUser(db,id,self,tx,ct);

    private static void MapUsers(RouteGroupBuilder auth)
    {
        auth.MapGet("/users/@me", GetSelf);
        auth.MapPatch("/users/@me", PatchSelf);
        auth.MapPost("/users/@me/disable", Disable);
        auth.MapPost("/users/@me/mfa/totp/enable", EnableTotp);
        auth.MapPost("/users/@me/mfa/totp/disable", DisableTotp);
        auth.MapGet("/users/{userId:long}", GetPublic);
        auth.MapGet("/users/{userId}/profile", GetProfile);
        auth.MapPatch("/users/@me/profile", PatchProfile);
        auth.MapGet("/users/@me/settings", GetSettings);
        auth.MapPatch("/users/@me/settings", PatchSettings);
        auth.MapGet("/users/@me/notes/{userId:long}", GetNote);
        auth.MapPut("/users/@me/notes/{userId:long}", PutNote);
    }

    private static async Task<Dictionary<string,object?>> ReadUser(SqlConnection db, long id, bool self, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,"SELECT " + PublicColumns + (self ? PrivateColumns : "") + " FROM dbo.users WHERE id=@id;",tx,("id",id));
        Dictionary<string,object?> row;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new AccountError(Error(404,10013,"Unknown User"));
            row = AccountSql.Row(reader,UserJson);
        }
        if (self) row["settings"] = await ReadSettings(db,id,tx,ct);
        return row;
    }
    private static async Task<IResult> GetSelf(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var row = await EfAccountReads.User(http,Me(http).UserId,true,ct) ?? throw new AccountError(Error(404,10013,"Unknown User"));
        await using var db = await database.OpenAsync(ct);
        row["settings"] = await ReadSettings(db,Me(http).UserId,null,ct);
        return Results.Json(row);
    }
    private static async Task<IResult> GetPublic(HttpContext http,long userId,CancellationToken ct)
    {
        return Results.Json(await EfAccountReads.User(http,userId,false,ct) ?? throw new AccountError(Error(404,10013,"Unknown User")));
    }
    private static async Task<IResult> GetProfile(string userId,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        long self = Me(http).UserId;
        long id = self;
        if (userId != "@me" && !long.TryParse(userId,NumberStyles.None,CultureInfo.InvariantCulture,out id)) return Error(404,10013,"Unknown User");
        await using var db = await database.OpenAsync(ct);
        var user = await ReadUser(db,id,false,null,ct);
        var data = new Dictionary<string,object?> {
            ["user"]=user, ["premium_type"]=user["premium_type"], ["premium_since"]=user["premium_since"], ["profile_themes_experiment_bucket"]=4,
            ["guild_member"]=new { user }, ["user_profile"]=Profile(user)
        };
        async Task<List<Dictionary<string,object?>>> Rows(string sql, string[]? json = null, long? guild = null)
        {
            await using var cmd = AccountSql.Command(db,sql,null,("id",id),("me",self),("guild",guild));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<Dictionary<string,object?>>();
            while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader,json ?? []));
            return rows;
        }
        // Plain autocommit projections on the caller's connection. id columns stringify and the
        // metadata JSON column deserializes, matching AccountSql.Row.
        List<(long Id, string Type, string Name, bool Verified, string? Metadata)> connections;
        await using (var ef = EfAccountReads.Bound(db))
            connections = await EfAccountReads.ConnectedAccounts(ef, id, ct);
        data["connected_accounts"] = connections.Select(a => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(a.Id), ["type"] = a.Type, ["name"] = a.Name, ["verified"] = a.Verified,
            ["metadata"] = a.Metadata is string json ? JsonSerializer.Deserialize<JsonElement>(json) : null
        }).ToList();
        data["badges"] = await Rows("SELECT b.id,b.description,b.icon,b.link FROM dbo.badges b WHERE b.id IN (SELECT j.value FROM dbo.users u CROSS APPLY OPENJSON(u.badge_ids) j WHERE u.id=@id);");
        bool Requested(string name) => string.Equals(http.Request.Query[name],"true",StringComparison.OrdinalIgnoreCase);
        if (Requested("with_mutual_guilds"))
        {
            List<(long Guild, string? Nick)> guilds;
            await using (var ef = EfAccountReads.Bound(db))
                guilds = await EfAccountReads.MutualGuilds(ef, id, self, ct);
            data["mutual_guilds"] = guilds.Select(g => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(g.Guild), ["nick"] = g.Nick
            }).ToList();
        }
        bool friends=Requested("with_mutual_friends"), count=Requested("with_mutual_friends_count");
        if (friends || count)
        {
            var mutual=await MutualFriends(db,self,id,ct);
            if (friends) data["mutual_friends"]=mutual;
            if (count) data["mutual_friends_count"]=mutual.Count;
        }
        if (http.Request.Query.TryGetValue("guild_id",out var g))
        {
            if (!long.TryParse(g,out long guild)) throw Field("guild_id","BASE_TYPE_INVALID","Invalid guild ID.");
            (long Guild, string? Nick, string? Avatar, string? Banner, string Bio, DateTime Joined, long? Premium)? memberRow;
            List<long> roleIds;
            await using (var ef = EfAccountReads.Bound(db))
            {
                memberRow = await EfAccountReads.ProfileMember(ef, id, self, guild, ct);
                roleIds = memberRow is null ? [] : await EfAccountReads.ProfileRoles(ef, id, guild, ct);
            }
            if (memberRow is null) return Error(404,10007,"Unknown Member");
            var found = memberRow.Value;
            var member = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["guild_id"] = AccountSql.Id(found.Guild), ["nick"] = found.Nick, ["avatar"] = found.Avatar,
                ["banner"] = found.Banner, ["bio"] = found.Bio, ["joined_at"] = AccountSql.Utc(found.Joined),
                ["premium_since"] = found.Premium, ["user"] = user, ["roles"] = roleIds.Select(AccountSql.Id)
            };
            data["guild_member"]=member;
            data["guild_member_profile"]=new { guild_id=AccountSql.Id(guild), accent_color=(int?)null, banner=member["banner"], bio=member["bio"] ?? "" };
        }
        return Results.Json(data);
    }

    private static object Profile(Dictionary<string,object?> user) => new { bio=user["bio"],banner=user["banner"],accent_color=user["accent_color"],pronouns=user["pronouns"],theme_colors=user["theme_colors"] };
    private static Task<IResult> PatchSelf(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,CancellationToken ct) => UpdateUser(body,http,database,sessions,config,false,ct);
    private static Task<IResult> PatchProfile(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,CancellationToken ct) => UpdateUser(body,http,database,sessions,config,true,ct);

    private static async Task<IResult> UpdateUser(JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSessions sessions,IConfiguration config,bool profile,CancellationToken ct)
    {
        Object(body);
        var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        var policy=await Policy.Read(db,config,ct);
        var changes=new Dictionary<string,object?>();
        var images=new List<ProfileImage>();
        var styleFields=new Dictionary<string,JsonElement>();
        long? decorationId=null; bool decorationChanged=false;
        string? supplied=null, newPassword=null;
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "avatar" when !profile: case "banner":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else
                    {
                        var image=await DecodeProfileImage(http,p.Name,p.Value);
                        images.Add(image); changes[p.Name]=image.Hash;
                    }
                    break;
                case "avatar_decoration_sku_id" when !profile:
                    decorationChanged=true;
                    if(p.Value.ValueKind!=JsonValueKind.Null)
                    {
                        var value=Text(body,p.Name,20,true);
                        if(!long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var sku) || sku<=0) throw Field(p.Name,"50057","Invalid SKU.");
                        decorationId=sku;
                    }
                    break;
                case "display_name_font_id" or "display_name_effect_id" or "display_name_colors" when !profile:
                    styleFields[p.Name[13..]]=p.Value; break;
                case "username" when !profile: changes[p.Name]=Username(Text(body,p.Name,256,true)!,policy.Get("limits_user_maxUsername",32)); break;
                case "email" when !profile: changes[p.Name]=Email(Text(body,p.Name,254,true)!); break;
                case "discriminator" when !profile:
                    var tag=Text(body,p.Name,4,true)!;
                    if (tag.Length!=4 || !tag.All(char.IsAsciiDigit) || tag=="0000") throw Field(p.Name,"DISCRIMINATOR_INVALID","Expected a discriminator from 0001 to 9999.");
                    changes[p.Name]=tag; break;
                case "bio": changes[p.Name]=Text(body,p.Name,policy.Get("limits_user_maxBio",190)) ?? ""; break;
                case "pronouns" when profile: changes[p.Name]=Text(body,p.Name,policy.Get("limits_user_maxPronouns",40)); break;
                case "accent_color":
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (Color(p.Value,out var color)) changes[p.Name]=color;
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected an RGB color.");
                    break;
                case "theme_colors" when profile:
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (p.Value.ValueKind==JsonValueKind.Array && p.Value.GetArrayLength()==2 && p.Value.EnumerateArray().All(v=>Color(v,out _))) changes[p.Name]=p.Value.GetRawText();
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected two RGB colors.");
                    break;
                case "primary_guild" when profile:
                    if (p.Value.ValueKind==JsonValueKind.Null) changes[p.Name]=null;
                    else if (p.Value.ValueKind==JsonValueKind.Object)
                    {
                        string? identity=p.Value.TryGetProperty("identity_guild_id",out var g)&&g.ValueKind==JsonValueKind.String?g.GetString():null;
                        if (identity is { Length:>0 } && !long.TryParse(identity,NumberStyles.None,CultureInfo.InvariantCulture,out _))
                            throw Field(p.Name,"BASE_TYPE_INVALID","identity_guild_id must be a snowflake string.");
                        bool? enabled=p.Value.TryGetProperty("identity_enabled",out var e)&&e.ValueKind is JsonValueKind.True or JsonValueKind.False?e.ValueKind==JsonValueKind.True:null;
                        changes[p.Name]=JsonSerializer.Serialize(new Dictionary<string,object?>(StringComparer.Ordinal)
                        {
                            ["identity_enabled"]=enabled,["identity_guild_id"]=identity,
                            ["tag"]=p.Value.TryGetProperty("tag",out var t)&&t.ValueKind==JsonValueKind.String?t.GetString():null,
                            ["badge"]=p.Value.TryGetProperty("badge",out var b)&&b.ValueKind==JsonValueKind.String?b.GetString():null,
                        });
                    }
                    else throw Field(p.Name,"BASE_TYPE_INVALID","Expected an object.");
                    break;
                case "password" when !profile: supplied=Text(body,p.Name,72,true); break;
                // Upstream profile PATCH may carry the single-use token mailed to the current address
                // when changing a verified email; consumed inside this transaction below.
                case "email_token" when !profile: break;
                case "new_password" when !profile: newPassword=Text(body,p.Name,72,true); ValidatePassword(newPassword!,policy.Get("register_password_minLength",8),p.Name); break;
                default: throw Field(p.Name,"BASE_TYPE_INVALID","Unsupported account field.");
            }
        }
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        string? hash; string name,tagNow;
        await using (var cmd=AccountSql.Command(db,"""
            SELECT JSON_VALUE(data,'$.hash'),username,discriminator FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND deleted=0 AND disabled=0
              AND EXISTS(SELECT 1 FROM dbo.sessions WHERE user_id=@id AND session_id=@device);
            """,tx,("id",me.UserId),("device",me.DeviceId)))
        await using (var reader=await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return SpacebarHttp.Unauthenticated(http.Request);
            hash=reader.IsDBNull(0)?null:reader.GetString(0); name=reader.GetString(1); tagNow=reader.GetString(2);
        }
        bool sensitive=changes.ContainsKey("email") || changes.ContainsKey("username") || changes.ContainsKey("discriminator") || newPassword is not null;
        if ((sensitive || supplied is not null) && (hash is not null ? !Matches(supplied,hash) : supplied is null)) throw Field("password","INVALID_PASSWORD","Invalid password.");
        if (hash is null && supplied is not null) ValidatePassword(supplied,policy.Get("register_password_minLength",8),"password");
        if (decorationChanged)
        {
            changes["avatar_decoration_id"]=decorationId;
            changes["avatar_decoration_data"]=decorationId is long sku ? await DecorationData(db,tx,me.UserId,sku,ct) : null;
        }
        if (styleFields.Count>0) changes["display_name_styles"]=await DisplayStyle(db,tx,me.UserId,styleFields,ct);
        if (changes.ContainsKey("email"))
        {
            await CheckEmailChangeToken(db,tx,me.UserId,body,(string)changes["email"]!,ct);
            await using var email=AccountSql.Command(db,"SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE email=@email AND id<>@id;",tx,("email",changes["email"]),("id",me.UserId));
            if (await email.ExecuteScalarAsync(ct) is not null) throw Field("email","EMAIL_ALREADY_REGISTERED","Email is already registered.");
            changes["verified"]=policy.Get("defaults_user_verified",true);
        }
        if (changes.ContainsKey("username") || changes.ContainsKey("discriminator"))
        {
            await using var collision=AccountSql.Command(db,"SELECT 1 FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE username=@name AND discriminator=@tag AND id<>@id;",tx,("name",changes.GetValueOrDefault("username",name)),("tag",changes.GetValueOrDefault("discriminator",tagNow)),("id",me.UserId));
            if (await collision.ExecuteScalarAsync(ct) is not null) throw Field("discriminator","INVALID_DISCRIMINATOR","This discriminator is already in use.");
        }
        if (changes.Count!=0)
        {
            // The column set is the closed switch above, so this is one UPDATE of those properties on
            // the caller's connection and Serializable transaction (the account row is already locked).
            await using var ef = EfAccountReads.Bound(db, tx);
            // Bound queries are NoTracking; this write must track so only the changed columns are UPDATEd.
            var user = await ef.Users.AsTracking().FirstAsync(u => u.Id == me.UserId, ct);
            foreach (var (key, value) in changes) ApplyUserChange(user, key, value);
            await ef.SaveChangesAsync(ct);
        }
        if (changes.TryGetValue("email", out var newAddress))
        {
            await using var revokeMail = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.reset_mail',NULL),'$.verify_mail',NULL),'$.backup_challenge',NULL) WHERE id=@id;", tx, ("id", me.UserId));
            await revokeMail.ExecuteNonQueryAsync(ct);
            if (changes["verified"] is false)
            {
                var mailer = await AccountMailer.Open(db, tx, config, ct);
                await SendAction(db, tx, mailer, me.UserId, (string)newAddress!, false, ct);
            }
        }
        string? newToken=null;
        if (newPassword is not null || (hash is null && supplied is not null))
        {
            await using var reset=AccountSql.Command(db,"""
                UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.hash',@hash),'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z'),'$.reset_mail',NULL),'$.legacy_disabled',CAST(1 AS bit)),totp_last_ticket=NULL WHERE id=@id;
                DELETE FROM dbo.sessions WHERE user_id=@id;
                """,tx,("hash",BCrypt.Net.BCrypt.HashPassword(newPassword ?? supplied!,12)),("id",me.UserId));
            await reset.ExecuteNonQueryAsync(ct);
            newToken=await sessions.IssueAsync(db,tx,me.UserId,Ip(http),ct);
        }
        var result=await ReadUser(db,me.UserId,true,tx,ct);
        if (images.Count>0)
        {
            var store=new MediaStore(config,http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
            foreach (var image in images) await store.Write($"{image.Category}/{AccountSql.Id(me.UserId)}/{image.Hash}",image.Bytes,ct);
        }
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId,"USER_UPDATE",new Dictionary<string,object?>(result));
        if (newToken is not null) result["newToken"]=newToken;
        return Results.Json(profile ? Profile(result) : result);
    }
    // Maps the closed set of PATCH keys onto the user entity. Values are already typed by the switch
    // that filled the dictionary (string, long?, int?, bool).
    private static void ApplyUserChange(User user, string key, object? value)
    {
        switch (key)
        {
            case "avatar": user.Avatar = (string?)value; break;
            case "banner": user.Banner = (string?)value; break;
            case "avatar_decoration_id": user.AvatarDecorationId = value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture); break;
            case "avatar_decoration_data": user.AvatarDecorationData = (string?)value; break;
            case "display_name_styles": user.DisplayNameStyles = (string?)value; break;
            case "username": user.Username = (string)value!; break;
            case "email": user.Email = (string?)value; break;
            case "discriminator": user.Discriminator = (string)value!; break;
            case "bio": user.Bio = (string)value!; break;
            case "pronouns": user.Pronouns = (string?)value; break;
            case "accent_color": user.AccentColor = value is null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture); break;
            case "theme_colors": user.ThemeColors = (string?)value; break;
            case "primary_guild": user.PrimaryGuild = (string?)value; break;
            case "verified": user.Verified = (bool)value!; break;
            default: throw new InvalidOperationException("Unsupported account field " + key);
        }
    }
    private static bool Color(JsonElement v,out int color)
    {
        color=0;
        return v.ValueKind==JsonValueKind.Number && v.TryGetInt32(out color) && color is >=0 and <=0xFFFFFF;
    }

    private static async Task<IResult> Disable(JsonElement body,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        var supplied=Text(body,"password",72); var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var lookup=AccountSql.Command(db,"SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;",tx,("id",me.UserId));
        if (await lookup.ExecuteScalarAsync(ct) is string hash && !Matches(supplied,hash)) return Error(400,50018,"Password does not match.");
        await using var update=AccountSql.Command(db,"UPDATE dbo.users SET disabled=1,totp_last_ticket=NULL,data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.legacy_disabled',CAST(1 AS bit)),'$.reset_mail',NULL),'$.backup_challenge',NULL) WHERE id=@id; DELETE FROM dbo.sessions WHERE user_id=@id;",tx,("id",me.UserId));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
    private static async Task<IResult> GetNote(long userId,HttpContext http,SpacebarDatabase database,CancellationToken ct)
    {
        var me=Me(http);
        await using var db=await database.OpenAsync(ct);
        // Pinned notes.ts: an absent note is an empty note, not a 404.
        // Plain autocommit read on the caller's connection.
        string? note;
        await using (var ef = EfAccountReads.Bound(db))
            note = await EfAccountReads.NoteContent(ef, me.UserId, userId, ct);
        return Results.Json(new { note=note ?? "",note_user_id=AccountSql.Id(userId),user_id=AccountSql.Id(me.UserId) });
    }
    private static async Task<IResult> PutNote(long userId,JsonElement body,HttpContext http,SpacebarDatabase database,SpacebarSnowflake snowflakes,CancellationToken ct)
    {
        string? note=Text(body,"note",1024);
        await using var db=await database.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await using var cmd=AccountSql.Command(db,"""
            IF NOT EXISTS (SELECT 1 FROM dbo.users WHERE id=@target) SELECT 0;
            ELSE BEGIN
              IF @note IS NULL OR @note=N'' DELETE FROM dbo.notes WHERE owner_id=@me AND target_id=@target;
              ELSE BEGIN
                UPDATE dbo.notes WITH (UPDLOCK,HOLDLOCK) SET content=@note WHERE owner_id=@me AND target_id=@target;
                IF @@ROWCOUNT=0 INSERT dbo.notes (id,owner_id,target_id,content) VALUES (@id,@me,@target,@note);
              END;
              SELECT 1;
            END;
            """,tx,("me",Me(http).UserId),("target",userId),("note",note),("id",snowflakes.Next()));
        if ((int)(await cmd.ExecuteScalarAsync(ct))! == 0) return Error(404,10013,"Unknown User");
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(Me(http).UserId,"USER_NOTE_UPDATE",new { note, id=AccountSql.Id(userId) });
        return Results.NoContent();
    }
}
