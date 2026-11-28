// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapInvites(RouteGroupBuilder api)
    {
        const string code = "/invites/{code}", channel = "/channels/{channel_id:long}/invites", guild = "/guilds/{guild_id:long}";
        Route(api,"GET",code,async r => Results.Json(await PublicInvite(r,r.Param("code"))),anonymous:true);
        Route(api,"POST",code,JoinInvite);
        Route(api,"DELETE",code,DeleteInvite);
        Route(api,"GET",channel,r => ListInvites(r,true));
        Route(api,"POST",channel,CreateInvite);
        Route(api,"GET",guild + "/invites",r => ListInvites(r,false));
        Route(api,"GET",guild + "/vanity-url",r => Vanity(r,false));
        Route(api,"PATCH",guild + "/vanity-url",r => Vanity(r,true));
    }

    private const string PartialUserJson = """
        SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
               JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
        """;
    private const string InviteFields = """
        SELECT i.code,0 type,i.guild_id,i.flags,i.expires_at,g.member_count approximate_member_count,g.presence_count approximate_presence_count,
          CAST(1 AS bit) is_nickname_changeable,CAST(1 AS bit) new_member,CAST(0 AS bit) show_verification_form,N'[]' roles,
          (SELECT CONVERT(varchar(20),c.id) id,CONVERT(varchar(20),c.guild_id) guild_id,c.type,c.name,c.topic,c.nsfw,CONVERT(varchar(20),c.parent_id) parent_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) channel,
          (SELECT CONVERT(varchar(20),g.id) id,g.name,g.icon,g.description,g.banner,g.splash,COALESCE(g.verification_level,0) verification_level,
           JSON_QUERY(g.features) features,NULL vanity_url_code,g.premium_subscription_count,COALESCE(g.premium_tier,0) premium_tier,g.nsfw,COALESCE(g.nsfw_level,0) nsfw_level
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) guild,
          (SELECT CONVERT(varchar(20),g.id) id,g.name,g.icon icon_hash,g.member_count,g.presence_count online_count,COALESCE(g.description,'') description,
           JSON_QUERY('[]') game_application_ids,JSON_QUERY('{}') game_activity,NULL tag,NULL badge,'' badge_color_primary,'' badge_color_secondary,'' badge_hash,
           JSON_QUERY('[]') traits,JSON_QUERY(g.features) features,1 visibility,g.discovery_splash custom_banner_hash,g.premium_subscription_count,g.premium_tier,NULL banner_hash
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) profile,
        """ + "(" + PartialUserJson + " FROM dbo.users u WHERE u.id=i.inviter_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) inviter " +
        "FROM dbo.invites i JOIN dbo.guilds g ON g.id=i.guild_id JOIN dbo.channels c ON c.id=i.channel_id AND c.guild_id=g.id ";
    private const string ActiveInvite = "(i.max_age=0 OR i.expires_at IS NULL OR i.expires_at>SYSUTCDATETIME()) AND (i.max_uses=0 OR i.uses<i.max_uses)";
    private static async Task<Dictionary<string,object?>> PublicInvite(Request r,string code) =>
        (await r.Rows(InviteFields + " WHERE i.code=@code AND " + ActiveInvite,("code",code))).SingleOrDefault() ?? throw Missing(10006,"Invite");

    private static async Task<IResult> ListInvites(Request r,bool byChannel)
    {
        if (byChannel)
        {
            long channel = r.Key("channel_id");
            await r.ChannelPermission(channel,ManageChannels);
            return Results.Json(await r.Rows(InviteFields + " WHERE i.channel_id=@c AND " + ActiveInvite,("c",channel)));
        }
        await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        await r.Execute("DELETE i FROM dbo.invites i WHERE i.guild_id=@g AND NOT (" + ActiveInvite + ")",("g",r.Guild));
        var rows = await r.Rows(InviteFields + " WHERE i.guild_id=@g",("g",r.Guild));
        await r.Commit();
        return Results.Json(rows);
    }

    private static async Task<IResult> CreateInvite(Request r)
    {
        long channel = r.Key("channel_id");
        var body = await r.Body(true);
        int age = Number(body,"max_age",0,0,int.MaxValue), max = Number(body,"max_uses",0,0,int.MaxValue), flags = Number(body,"flags",0,0,int.MaxValue);
        bool temporary = Bool(body,"temporary",true);
        await r.Begin();
        await r.Right(15);
        await r.ChannelPermission(channel,1);
        long guild = (long?)await r.Scalar("SELECT guild_id FROM dbo.channels WHERE id=@c",("c",channel)) ?? throw Missing(10003,"Channel");
        string code;
        do { code = RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",6); }
        while (await r.Scalar("SELECT 1 FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code",("code",code)) != null);
        var raw = (await r.Rows("""
            INSERT dbo.invites (code,temporary,uses,max_uses,max_age,created_at,expires_at,guild_id,channel_id,inviter_id,flags)
            OUTPUT inserted.code,inserted.guild_id,inserted.channel_id,inserted.created_at,inserted.expires_at,inserted.temporary,inserted.uses,inserted.max_uses,inserted.max_age
            VALUES (@code,@temp,0,@max,@age,SYSUTCDATETIME(),CASE WHEN @age=0 THEN NULL ELSE DATEADD(second,@age,SYSUTCDATETIME()) END,@g,@c,@u,@flags)
            """,("code",code),("temp",temporary),("max",max),("age",age),("g",guild),("c",channel),("u",r.User),("flags",flags))).Single();
        var invite = await PublicInvite(r,code);
        raw["type"]=0;
        raw["role_ids"]=Array.Empty<string>();
        raw["inviter"]=invite["inviter"];
        await r.Audit(guild,null,40,changes:new[] { new { key="code",new_value=code } });
        await r.Commit();
        await r.Publish(guild,"INVITE_CREATE",raw,ManageChannels,channel);
        return Results.Json(invite,statusCode:201);
    }
    private const string RawInvite = "SELECT code,guild_id,channel_id,inviter_id,created_at,expires_at,temporary,uses,max_age,max_uses,target_user_id,target_user_type,vanity_url,flags FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code";
    private static async Task<IResult> DeleteInvite(Request r)
    {
        string code = r.Param("code");
        await r.Begin();
        var invite = (await r.Rows(RawInvite,("code",code))).SingleOrDefault() ?? throw Missing(10006,"Invite");
        long guild = ParseId(invite["guild_id"] as string,"guild_id"), channel = ParseId(invite["channel_id"] as string,"channel_id");
        if (!await r.HasGuild(guild,r.User,ManageGuild)) await r.ChannelPermission(channel,ManageChannels);
        await r.Execute("DELETE FROM dbo.invites WHERE code=@code",("code",code));
        await r.Audit(guild,null,42,changes:new[] { new { key="code",old_value=code } });
        await r.Commit();
        await r.Publish(guild,"INVITE_DELETE",new { guild_id=Id(guild),channel_id=Id(channel),code },ManageChannels,channel);
        return Results.Json(new { invite });
    }

    private static async Task<IResult> JoinInvite(Request r)
    {
        string code = r.Param("code");
        await r.Begin();
        await r.Right(43);
        var raw = (await r.Rows(RawInvite,("code",code))).SingleOrDefault() ?? throw Missing(10006,"Invite");
        long guild = ParseId(raw["guild_id"] as string,"guild_id");
        var invite = await PublicInvite(r,code);
        var features = ((JsonElement)invite["guild"]!).GetProperty("features").EnumerateArray().Select(f => f.GetString()).ToHashSet();
        if (features.Contains("INVITES_DISABLED")) throw new Failure(403,0,"Sorry, this guild has joins closed.");
        var user = (await r.Rows($"SELECT {PublicUserFields} FROM dbo.users u WHERE u.id=@u",("u",r.User))).Single();
        long flags = Convert.ToInt64(user["public_flags"]);
        if ((flags & (1L << 44)) != 0) throw Missing(10006,"Invite");
        if (features.Contains("INTERNAL_EMPLOYEE_ONLY") && (flags & 1)==0) throw new Failure(401,0,"Only intended for the staff of this instance.");
        if (Equals(user["bot"],true) && !await r.Setting("user_botsCanUseInvites",false)) throw new Failure(403,20001,"Bots cannot use this endpoint");
        if (await r.Scalar("SELECT 1 FROM dbo.bans WHERE guild_id=@g AND (user_id=@u OR ip=@ip)",("g",guild),("u",r.User),("ip",r.Http.Connection.RemoteIpAddress?.ToString())) != null)
            throw new Failure(403,40007,"The user is banned from this guild");
        if (await r.Scalar("SELECT 1 FROM dbo.members WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND id=@u",("g",guild),("u",r.User)) != null) throw Invalid("You are already a member of this guild");
        if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.members WHERE id=@u",("u",r.User)))! >= await r.Setting("limits_user_maxGuilds",1048576)) throw new Failure(403,30001,"Maximum number of guilds reached");
        if (await r.Scalar("SELECT 1 FROM dbo.guilds WITH (UPDLOCK) WHERE id=@g AND member_count>=max_members",("g",guild))!=null) throw new Failure(403,30019,"Maximum number of guild members reached");
        var join = new GuildRequest(r.Http,new GuildStore(r.Db,r.Tx,r.Ct),r.User,r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        await GuildEndpoints.JoinByInvite(join,guild);
        await r.Execute("UPDATE dbo.invites SET uses=uses+1 WHERE code=@code",("code",code));
        raw["uses"]=Convert.ToInt32(raw["uses"])+1;
        await WelcomeMessage(join,guild,user);
        await r.Commit();
        foreach (var (recipient,name,data) in join.Events) r.Events.PublishToUser(recipient,name,data);
        return Results.Json(raw);
    }

    private static async Task WelcomeMessage(GuildRequest r,long guild,Dictionary<string,object?> user)
    {
        if (await r.Db.Scalar("SELECT c.id FROM dbo.guilds g JOIN dbo.channels c ON c.id=g.system_channel_id AND c.guild_id=g.id WHERE g.id=@g",("g",guild)) is not long channel) return;
        long id = r.Next();
        var timestamp = DateTime.UtcNow;
        await r.Db.Write("""
            INSERT dbo.messages (id,guild_id,channel_id,author_id,type,content,[timestamp],embeds,reactions,mention_everyone,tts)
            VALUES (@id,@g,@c,@u,7,N'',@ts,N'[]',N'[]',0,0);
            UPDATE dbo.channels SET last_message_id=@id WHERE id=@c AND (last_message_id IS NULL OR last_message_id<@id)
            """,("id",id),("g",guild),("c",channel),("u",r.User),("ts",timestamp));
        var empty = Array.Empty<object>();
        r.Emit(await r.Audience(guild,channel),"MESSAGE_CREATE",new { id=Id(id),guild_id=Id(guild),channel_id=Id(channel),author=user,type=7,content="",timestamp,edited_timestamp=(string?)null,
            tts=false,mention_everyone=false,pinned=false,flags=0,embeds=empty,reactions=empty,components=empty,mentions=empty,mention_roles=empty,attachments=empty,sticker_items=empty });
    }

    private static async Task<IResult> Vanity(Request r,bool edit)
    {
        if (edit) await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        string[] features = JsonSerializer.Deserialize<string[]>((string)(await r.Scalar("SELECT features FROM dbo.guilds WHERE id=@g",("g",r.Guild)))!)!;
        bool aliases = features.Contains("ALIASABLE_NAMES");
        if (!edit)
        {
            var invites = await r.Rows("SELECT code,uses FROM dbo.invites WHERE guild_id=@g AND vanity_url=1 ORDER BY created_at",("g",r.Guild));
            return Results.Json<object>(invites.Count==0 ? new { code=(string?)null } : aliases ? invites : invites[0]);
        }
        if (!features.Contains("VANITY_URL")) throw Invalid("Your guild doesn't support vanity urls");
        var body = await r.Body();
        string code = Regex.Replace(Text(body,"code",850,1,true)!,"[^A-Za-z0-9_]","");
        if (code.Length==0) throw Invalid("Code cannot be null or empty");
        if (await r.Scalar("SELECT 1 FROM dbo.invites WITH (UPDLOCK,HOLDLOCK) WHERE code=@code",("code",code)) != null) throw Invalid("Invite already exists");
        var channel = await r.Scalar("SELECT TOP (1) id FROM dbo.channels WHERE guild_id=@g AND type=0 ORDER BY id",("g",r.Guild)) ?? throw Missing(10003,"Channel");
        if (!aliases) await r.Execute("DELETE FROM dbo.invites WHERE guild_id=@g AND vanity_url=1",("g",r.Guild));
        await r.Execute("INSERT dbo.invites (code,vanity_url,temporary,uses,max_uses,max_age,created_at,guild_id,channel_id,flags) VALUES (@code,1,0,0,0,0,SYSUTCDATETIME(),@g,@c,0)",("code",code),("g",r.Guild),("c",channel));
        await r.Audit(r.Guild,null,1,changes:new[]{new { key="vanity_url_code",new_value=code }});
        await r.Commit();
        return Results.Json(new {code});
    }
}

public static partial class GuildEndpoints
{
    // Invite use and membership are one transaction, with exactly the same roles, settings and
    // gateway projection as discovery joins. The caller publishes the queued events after commit.
    internal static async Task JoinByInvite(GuildRequest request,long guild)
    {
        await AddMember(request,guild);
        await JoinedGuild(request,guild);
    }
}
