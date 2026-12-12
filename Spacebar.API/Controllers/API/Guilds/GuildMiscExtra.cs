// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild management routes from discord-oss 5ca66ac3. Side fields use migration 0021.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    public static void MapGuildMiscExtra(this WebApplication app)
    {
        // GET /profile already exists in GuildExtras; use ReadMiscProfile for its handler.
        Map(app, "PATCH", GuildPath + "/profile", PatchMiscProfile);
        Map(app, "GET", GuildPath + "/discovery-metadata", DiscoveryMetadata);
        Map(app, "PATCH", GuildPath + "/discovery-metadata", DiscoveryMetadata);
        Map(app, "PUT", GuildPath + "/discovery-categories/{categoryId}", DiscoveryMetadata);
        Map(app, "DELETE", GuildPath + "/discovery-categories/{categoryId}", DiscoveryMetadata);
        // discord-oss e9d908f3 src/api/routes/guilds/#guild_id/powerups.ts — fixture catalog, not a table.
        Map(app, "GET", GuildPath + "/powerups", Powerups);
        CommunityEndpoints.MapGuildModerationExtra(app.MapGroup("/api"));
    }

    private static Task EnsureMiscProfile(GuildRequest r) => r.Db.Write("""
        IF NOT EXISTS (SELECT 1 FROM dbo.guild_misc_profiles WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g)
        INSERT dbo.guild_misc_profiles(guild_id) VALUES(@g)
        """, ("g", r.Guild));

    private static async Task<GuildRow> MiscProfile(GuildRequest r)
    {
        var row = (await r.Db.Rows("""
            SELECT g.id,g.name,g.icon icon_hash,COALESCE(g.member_count,0) member_count,COALESCE(g.description,N'') description,
              (SELECT COUNT(DISTINCT s.user_id) FROM dbo.sessions s JOIN dbo.members m ON m.id=s.user_id
               WHERE m.guild_id=g.id AND s.status NOT IN ('offline','invisible')) online_count,
              p.brand_color_primary,p.game_application_ids,p.tag,p.badge,p.badge_color_primary,p.badge_color_secondary,
              JSON_VALUE(p.discovery_metadata,'$._badge_hash') badge_hash,p.traits,g.features,COALESCE(p.visibility,1) visibility,
              g.discovery_splash custom_banner_hash,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
              COALESCE(g.premium_tier,0) premium_tier FROM dbo.guilds g LEFT JOIN dbo.guild_misc_profiles p ON p.guild_id=g.id WHERE g.id=@g
            """, ("g",r.Guild))).SingleOrDefault() ?? throw GuildError.Guild();
        row["badge_hash"] ??= "";
        row["banner_hash"] = null;
        row["game_activity"] = new JsonObject();
        foreach (string key in new[]{"game_application_ids","traits"}) row[key] = JsonNode.Parse((string?)row[key] ?? "[]");
        if (row["brand_color_primary"] == null) row.Remove("brand_color_primary");
        return row;
    }

    internal static async Task<IResult> ReadMiscProfile(GuildRequest r) => Results.Json(await MiscProfile(r));

    private static string? NullableText(JsonElement value,string key,int max) => value.ValueKind == JsonValueKind.Null ? null : String(value,key,0,max);

    private static JsonArray ProfileTraits(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength()>5) throw GuildError.Invalid("traits");
        var traits = new JsonArray();
        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null) continue;
            Only(item,"label","position","emoji_id","emoji_name","emoji_animated");
            if (!item.TryGetProperty("label",out var label)) continue;
            string text = String(label,"label",0,40);
            if (text.Length==0) continue;
            traits.Add(new JsonObject { ["label"]=text, ["position"]=item.TryGetProperty("position",out var pos)?Number(pos,"position",int.MinValue,int.MaxValue):traits.Count,
                ["emoji_id"]=item.TryGetProperty("emoji_id",out var id)?NullableText(id,"emoji_id",20):null,
                ["emoji_name"]=item.TryGetProperty("emoji_name",out var name)?NullableText(name,"emoji_name",32):null,
                ["emoji_animated"]=item.TryGetProperty("emoji_animated",out var anim)&&anim.ValueKind!=JsonValueKind.Null&&Bool(anim,"emoji_animated") });
        }
        return traits;
    }

    private static async Task<IResult> PatchMiscProfile(GuildRequest r)
    {
        await r.Authority(r.Guild,GuildPerm.Guild);
        string reason = Uri.UnescapeDataString(r.Http.Request.Headers["X-Audit-Log-Reason"].ToString());
        if (reason.Length > 512) throw GuildError.Invalid("X-Audit-Log-Reason");
        var body = await r.Body();
        Only(body,"name","description","icon","custom_banner","visibility","brand_color_primary","game_application_ids","traits","tag","badge","badge_color_primary","badge_color_secondary");
        await EnsureMiscProfile(r);
        var before = await MiscProfile(r);
        var core = new Dictionary<string,object?>();
        var profile = new Dictionary<string,object?>();
        foreach (var (key,v) in body.EnumerateObject().Select(p=>(p.Name,p.Value)))
        {
            switch(key)
            {
                case "name": core[key]=String(v,key,2,100); break;
                case "description": core[key]=NullableText(v,key,300); break;
                case "icon": case "custom_banner":
                    string? current=(string?)before[key=="icon"?"icon_hash":"custom_banner_hash"];
                    core[key=="icon"?"icon":"discovery_splash"]=v.ValueKind==JsonValueKind.Null ? null : v.ValueKind==JsonValueKind.String && v.GetString()==current ? current :
                        await AccountEndpoints.SaveGuildProfileImage(r,key,v);
                    break;
                case "tag":
                    string? tag=NullableText(v,key,32);
                    if (tag!=null && (tag.EnumerateRunes().Count() is <2 or >4 || !tag.EnumerateRunes().All(Rune.IsLetterOrDigit))) throw GuildError.Invalid(key);
                    profile[key]=tag; break;
                case "badge": profile[key]=v.ValueKind==JsonValueKind.Null ? null : Number(v,key,0,40); break;
                case "visibility": profile[key]=Number(v,key,int.MinValue,int.MaxValue); break;
                case "brand_color_primary": profile[key]=NullableText(v,key,16); break;
                case "badge_color_primary": case "badge_color_secondary": profile[key]=NullableText(v,key,16) is {Length:>0} color ? color : null; break;
                case "traits": profile[key]=ProfileTraits(v).ToJsonString(); break;
                case "game_application_ids":
                    if (v.ValueKind!=JsonValueKind.Array || v.GetArrayLength()>20) throw GuildError.Invalid(key);
                    profile[key]=JsonSerializer.Serialize(v.EnumerateArray().Select(x=>String(x,key,1,20))); break;
            }
        }
        await r.Db.Update("guilds",core,"id=@g",("g",r.Guild));
        await r.Db.Update("guild_misc_profiles",profile,"guild_id=@g",("g",r.Guild));
        if (profile.Keys.Any(k=>k.StartsWith("badge",StringComparison.Ordinal)))
        {
            // 0021 has no dedicated badge_hash column. Preserve the content identifier in the private part of the metadata JSON.
            string Part(string k) => (profile.TryGetValue(k,out var value) ? value?.ToString() ?? "null" : before[k]?.ToString() ?? "undefined");
            string hash=Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{Part("badge")}:{Part("badge_color_primary")}:{Part("badge_color_secondary")}")));
            await r.Db.Write("UPDATE dbo.guild_misc_profiles SET discovery_metadata=JSON_MODIFY(discovery_metadata,'$._badge_hash',@h) WHERE guild_id=@g",("h",hash),("g",r.Guild));
        }
        var result=await MiscProfile(r);
        if (profile.ContainsKey("tag") || profile.Keys.Any(k=>k.StartsWith("badge",StringComparison.Ordinal)))
            await r.Db.Write("""
                UPDATE u SET primary_guild=(SELECT @g identity_guild_id,CAST(CASE WHEN @tag IS NULL THEN 0 WHEN JSON_VALUE(u.primary_guild,'$.identity_enabled')='false' THEN 0 ELSE 1 END AS bit) identity_enabled,
                    @tag tag,CASE WHEN @tag IS NOT NULL THEN NULLIF(@hash,'') END badge FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER)
                FROM dbo.users u WHERE JSON_VALUE(u.primary_guild,'$.identity_guild_id')=@g
                """,("g",Snow(r.Guild)),("tag",result["tag"]),("hash",result["badge_hash"]));
        var changes=core.Select(p=>new {key=p.Key,old_value=before[p.Key switch {"icon"=>"icon_hash","discovery_splash"=>"custom_banner_hash",_=>p.Key}],new_value=p.Value})
            .Where(p=>!Equals(p.old_value,p.new_value)).ToArray();
        if (changes.Length>0)
            await r.Db.Write("INSERT dbo.audit_logs(id,guild_id,user_id,action_type,changes,options,reason) VALUES(@id,@g,@u,1,@changes,@opts,@reason)",
                ("id",r.Next()),("g",Snow(r.Guild)),("u",r.User),("changes",JsonSerializer.Serialize(changes)),("opts",JsonSerializer.Serialize(new {_target=Snow(r.Guild)})),("reason",reason.Length==0?null:reason));
        var guild=await LoadGuild(r,r.Guild,true);
        guild.Remove("joined_at");
        r.Emit(await r.Audience(r.Guild),"GUILD_UPDATE",guild);
        return Results.Json(result);
    }

    private static async Task<IResult> DiscoveryMetadata(GuildRequest r)
    {
        await r.Authority(r.Guild,GuildPerm.Guild);
        bool read=HttpMethods.IsGet(r.Http.Request.Method);
        if (!read) await EnsureMiscProfile(r);
        var row=(await r.Db.Rows("""
            SELECT g.features,COALESCE(g.primary_category_id,0) category,p.discovery_category_ids ids,p.discovery_metadata metadata
            FROM dbo.guilds g LEFT JOIN dbo.guild_misc_profiles p ON p.guild_id=g.id WHERE g.id=@g
            """,("g",r.Guild))).Single();
        var data=JsonNode.Parse((string?)row["metadata"]??"{}")!.AsObject();
        int primary=row.Int("category");
        var ids=JsonSerializer.Deserialize<List<int>>((string?)row["ids"]??"[]")!;
        async Task CheckCategory(int id,int status)
        {
            if (await r.Db.Scalar("SELECT 1 FROM dbo.categories WHERE id=@id",("id",id))==null) throw new GuildError(status,0,"Unknown discovery category");
        }
        if (r.Http.Request.RouteValues.ContainsKey("categoryId"))
        {
            if (!int.TryParse(r.Route("categoryId"),out int id)) throw new GuildError(404,0,"Unknown discovery category");
            await CheckCategory(id,404);
            if (HttpMethods.IsDelete(r.Http.Request.Method)) ids.Remove(id);
            else if (id!=primary && !ids.Contains(id))
            {
                if (ids.Count>=4) throw GuildError.Invalid("A server can have at most 4 secondary categories");
                ids.Add(id);
            }
            await r.Db.Write("UPDATE dbo.guild_misc_profiles SET discovery_category_ids=@ids WHERE guild_id=@g",("g",r.Guild),("ids",JsonSerializer.Serialize(ids)));
            return Results.NoContent();
        }
        if (!read)
        {
            var body=await r.Body();
            if (body.TryGetProperty("primary_category_id",out var cat) && cat.ValueKind!=JsonValueKind.Null)
            {
                primary=Number(cat,"primary_category_id",0,short.MaxValue);
                await CheckCategory(primary,400);
                ids.Remove(primary);
                await r.Db.Write("UPDATE dbo.guilds SET primary_category_id=@id WHERE id=@g",("g",r.Guild),("id",primary));
            }
            foreach (var key in new[]{"keywords","about","emoji_discoverability_enabled","social_links","reasons_to_join"})
            {
                if (!body.TryGetProperty(key,out var value)) continue;
                if (value.ValueKind==JsonValueKind.Null) { if (key is not ("reasons_to_join" or "emoji_discoverability_enabled")) data[key]=null; continue; }
                if (key=="about") {data[key]=String(value,key,0,2400);continue;}
                if (key=="emoji_discoverability_enabled") {data[key]=Bool(value,key);continue;}
                if (value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>(key switch {"keywords"=>10,"social_links"=>9,_=>4})) throw GuildError.Invalid(key);
                if (key=="keywords")
                {
                    var rawWords=value.EnumerateArray().Select(x=>String(x,key,0,int.MaxValue).Trim()).ToArray();
                    if (rawWords.Any(w=>w.Length>30)) throw GuildError.Invalid(key);
                    var words=rawWords.Select(x=>Regex.Replace(x,@"\s+"," ")).Where(s=>s.Length>0);
                    data[key]=JsonSerializer.SerializeToNode(words.Distinct(StringComparer.OrdinalIgnoreCase));
                }
                else
                {
                    foreach (var item in value.EnumerateArray())
                    {
                        if (key=="social_links") {String(item,key,0,256);continue;}
                        if (item.ValueKind!=JsonValueKind.Object) throw GuildError.Invalid(key);
                        foreach (var (name,max) in new[]{("reason",100),("emoji_id",20),("emoji_name",32)})
                            if(item.TryGetProperty(name,out var field)) NullableText(field,name,max);
                    }
                    data[key]=JsonNode.Parse(value.GetRawText());
                }
            }
            await r.Db.Write("UPDATE dbo.guild_misc_profiles SET discovery_metadata=@data,discovery_category_ids=@ids WHERE guild_id=@g",("g",r.Guild),("data",data.ToJsonString()),("ids",JsonSerializer.Serialize(ids)));
        }
        return Results.Json(new {guild_id=Snow(r.Guild),primary_category_id=primary,keywords=data["keywords"],emoji_discoverability_enabled=(bool?)data["emoji_discoverability_enabled"]??true,
            partner_actioned_timestamp=(string?)null,partner_application_timestamp=(string?)null,is_published=((JsonElement)row["features"]!).EnumerateArray().Any(x=>x.GetString()=="DISCOVERABLE"),
            reasons_to_join=data["reasons_to_join"]??new JsonArray(),social_links=data["social_links"],about=data["about"],category_ids=ids});
    }

    // guildPowerupEntitlements (src/api/util/utility/GuildPowerups.ts): every perk SKU, none of the level
    // SKUs, stamped with the caller's user id and the path guild id. No membership or existence check.
    private static readonly JsonSerializerOptions PowerupJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private static Task<IResult> Powerups(GuildRequest r) => Task.FromResult(Results.Json(GuildPowerupEntitlements(Snow(r.Guild), Snow(r.User)), PowerupJson));

    private const string PowerupApplication = "1340102344645283891";

    private static object GuildPowerupEntitlements(string guild, string user) => new[]
    {
        Perk(guild, user, "1493634428604252161", "Server Theme", "server-theme", 3, "GUILD_THEME", "theme"),
        Perk(guild, user, "1351706802684952639", "Server Tag", "server-tag", 3, "GUILD_TAGS", "tag"),
        Perk(guild, user, "1395150519886024775", "Pets Badge Pack", "pets-badge-pack", 3, "GUILD_TAGS_BADGE_PACK_PETS", "tag"),
        Perk(guild, user, "1395150923734581339", "Flex Badge Pack", "flex-badge-pack", 5, "GUILD_TAGS_BADGE_PACK_FLEX", "tag"),
        Perk(guild, user, "1466209416922667288", "Plant Badge Pack", "plant-badge-pack", 3, "GUILD_TAGS_BADGE_PACK_PLANT", "tag"),
        Perk(guild, user, "1466209416931055898", "Creepy Crawlies Badge Pack", "creepy-crawlies-badge-pack", 2, "GUILD_TAGS_BADGE_PACK_CREEPY_CRAWLIES", "tag"),
        Perk(guild, user, "1354906318279807056", "Enhanced Role Styles", "enhanced-role-styles", 3, "ENHANCED_ROLE_COLORS", "roles"),
        Perk(guild, user, "1387197800336330924", "Custom Invite Link", "custom-invite-link", 5, "VANITY_URL", "invite"),
        Perk(guild, user, "1479204648718958665", "250MB Uploads", "250mb-uploads", 3, "MAX_FILE_SIZE_250_MB", "uploads"),
    };

    private static object Perk(string guild, string user, string sku, string name, string slug, int price, string feature, string image) => new
    {
        id = sku, sku_id = sku, application_id = PowerupApplication, user_id = user, guild_id = guild, type = 4,
        deleted = false, consumed = false, starts_at = (string?)null, ends_at = (string?)null, gift_code_flags = 0,
        sku = new
        {
            id = sku, type = 5, application_id = PowerupApplication, product_line = 9, name, slug, flags = 0, access_type = 1,
            features = Array.Empty<string>(), show_age_gate = false, premium = false, dependent_sku_id = (string?)null,
            manifest_labels = (string?)null, release_date = (string?)null,
            powerup_metadata = new
            {
                boost_price = price,
                guild_features = new { features = new[] { feature }, additional_emoji_slots = 0, additional_sticker_slots = 0, additional_sound_slots = 0 },
                animated_image_url = "/assets/powerups/" + image + ".svg",
                static_image_url = "/assets/powerups/" + image + ".svg",
            },
        },
    };
}

public static partial class CommunityEndpoints
{
    internal static void MapGuildModerationExtra(RouteGroupBuilder api)
    {
        const string guild="/guilds/{guild_id:long}", automod=guild+"/auto-moderation";
        Route(api,"GET",guild+"/prune/v2",PreviewPrune);
        Route(api,"POST",guild+"/bulk-ban/v2",BulkBanV2);
        Route(api,"POST",guild+"/members/supplemental",SupplementalMembers);
        Route(api,"POST",automod+"/rules/validate",ValidateRuleOnly);
        Route(api,"POST",automod+"/alert-action",AlertAction);
        Route(api,"POST",automod+"/false-alarm",r=>RaidAction(r,"false-alarm"));
        Route(api,"POST",automod+"/report-raid",r=>RaidAction(r,"report-raid"));
        Route(api,"POST",automod+"/clear-mention-raid",r=>RaidAction(r,"clear-mention-raid"));
    }

    private static async Task<IResult> SupplementalMembers(Request r)
    {
        await r.GuildPermission(r.Guild,ManageGuild);
        var body=await r.Body(true);
        if (!body.TryGetProperty("user_ids",out var list)) return Results.Json(Array.Empty<object>());
        if (list.ValueKind!=JsonValueKind.Array) throw Invalid("Invalid user_ids");
        var ids=list.EnumerateArray().Take(200).Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString());
        return Results.Json(await r.Rows("""
            SELECT m.id user_id,NULL source_invite_code,0 join_source_type,NULL inviter_id,NULL integration_type
            FROM dbo.members m WHERE m.guild_id=@g AND m.id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids))
            """,("g",r.Guild),("ids",JsonSerializer.Serialize(ids))));
    }

    // docs (discord-userdoccers PR #571, guild.mdx): GET /guilds/{guild.id}/prune/v2 requires BOTH
    // MANAGE_GUILD and KICK_MEMBERS, returns a 204 empty response, and asynchronously fires the
    // Guild Prune Update gateway event for the current user. Query: days? (1-30, default 7) and
    // include_roles?. The deprecated GET/POST /guilds/{guild.id}/prune stay in Moderation.cs.
    private static async Task<IResult> PreviewPrune(Request r)
    {
        await r.GuildPermission(r.Guild,ManageGuild|Kick);
        var actor=(await ChannelAccess.GuildAsync(new GuildStore(r.Db,r.Tx,r.Ct),r.User,r.Guild))!;
        int days=int.TryParse(r.Query("days"),out int n)?Math.Clamp(n,1,30):7;
        var include_roles=(r.Query("include_roles")??"").Split(',',StringSplitOptions.RemoveEmptyEntries);
        var cutoff=DateTimeOffset.UtcNow.AddDays(-days);
        var count=await r.Scalar("""
            SELECT COUNT(*) FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id WHERE g.id=@g AND m.id NOT IN (g.owner_id,@u)
            AND m.joined_at<@date AND (m.last_message_id IS NULL OR m.last_message_id<@cutoff)
            AND NOT EXISTS(SELECT 1 FROM dbo.member_roles mr JOIN dbo.roles ro ON ro.id=mr.role_id WHERE mr.[index]=m.[index]
                AND ((ro.id<>g.id AND NOT EXISTS (SELECT 1 FROM OPENJSON(@ids) j WHERE TRY_CONVERT(bigint,j.value)=ro.id))
                   OR (@owner=0 AND ro.position>=@highest)))
            """,("g",r.Guild),("u",r.User),("date",cutoff.UtcDateTime),("cutoff",(cutoff.ToUnixTimeMilliseconds()-1420070400000L)<<22),
            ("ids",JsonSerializer.Serialize(include_roles)),("owner",actor.Owner),("highest",actor.Highest));
        r.Events.PublishToUser(r.User,"GUILD_PRUNE_UPDATE",new {guild_id=Id(r.Guild),prune=new {is_preview=true,is_finished=true,days,prune_count=count,include_roles}});
        return Results.NoContent();
    }

    private static async Task<IResult> BulkBanV2(Request r)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild,Ban|ManageGuild);
        var body=await r.Body();
        if (!body.TryGetProperty("user_ids",out var list)||list.ValueKind!=JsonValueKind.Array) throw Invalid("user_ids is required");
        var ids=list.EnumerateArray().Select(x=>x.ToString()).Distinct().ToArray();
        if (ids.Length==0 || ids.Length>await r.Setting("limits_guild_maxBulkBanUsers",200)) throw Invalid("Invalid user_ids length");
        int seconds=body.TryGetProperty("delete_message_seconds",out _) ? Number(body,"delete_message_seconds",0,0,604800) : Number(body,"delete_message_days",0,0,7)*86400;
        string reason=Uri.UnescapeDataString(r.Http.Request.Headers["X-Audit-Log-Reason"].ToString());
        if (reason.Length>512) throw Invalid("Invalid audit reason");
        var store=new GuildStore(r.Db,r.Tx,r.Ct);
        var actor=(await ChannelAccess.GuildAsync(store,r.User,r.Guild))!;
        var failed=new List<string>();
        var banned=new List<BannedUser>();
        await using var ctx=EfCommunityReads.Bound(r.Db,r.Tx);
        foreach (string value in ids)
        {
            if (!long.TryParse(value,out long user)||user<=0||Id(user)!=value||user==r.User) {failed.Add(value);continue;}
            var member=await ChannelAccess.GuildAsync(store,user,r.Guild);
            if (member!=null && (member.Owner||!actor.Owner && member.Highest>=actor.Highest)) {failed.Add(value);continue;}
            var target=await EfCommunityReads.PublicUser(ctx,user,r.Ct);
            if (target==null || await r.Scalar("SELECT 1 FROM dbo.bans WITH(UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND user_id=@u",("g",r.Guild),("u",user))!=null) {failed.Add(value);continue;}
            await r.Execute("INSERT dbo.bans(id,guild_id,user_id,executor_id,reason) VALUES(@id,@g,@target,@u,@reason)",("id",r.Next()),("g",r.Guild),("target",user),("u",r.User),("reason",reason.Length==0?null:reason));
            bool removed=await RemoveCommunityMember(r,user);
            if(removed) await r.Execute("""
                DELETE dbo.voice_states WHERE guild_id=@guild AND user_id=@u;
                UPDATE dbo.users SET primary_guild=NULL WHERE id=@u AND JSON_VALUE(primary_guild,'$.identity_guild_id')=@g
                """,("u",user),("g",Id(r.Guild)),("guild",r.Guild));
            await r.Audit(r.Guild,user,22,options:seconds==0?null:new {delete_member_days=Math.Round(seconds/86400d,MidpointRounding.AwayFromZero).ToString()});
            banned.Add(new(user,target,removed));
        }
        if (banned.Count==0) throw new Failure(400,500000,"Failed to ban users");
        var result=new {banned_users=banned.Select(b=>Id(b.Id)).ToArray(),failed_users=failed};
        var deleted=new List<(long Channel,string[] Ids)>();
        if(seconds!=0)
        {
            var rows=await r.Rows("""
                SELECT m.id,m.channel_id FROM dbo.messages m WHERE m.guild_id=@g AND m.[timestamp]>DATEADD(second,-@secs,SYSUTCDATETIME())
                AND m.author_id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@users)) AND m.channel_id IS NOT NULL
                """,("g",r.Guild),("secs",seconds),("users",JsonSerializer.Serialize(result.banned_users)));
            foreach(var group in rows.GroupBy(x=>ParseId((string)x["channel_id"]!,"channel_id")))
            {
                var messageIds=group.Select(x=>(string)x["id"]!).ToArray();
                await r.Execute("""
                    DELETE dbo.messages WHERE guild_id=@g AND channel_id=@c AND id IN (SELECT TRY_CONVERT(bigint,value) FROM OPENJSON(@ids));
                    UPDATE dbo.channels SET last_message_id=(SELECT MAX(id) FROM dbo.messages WHERE channel_id=@c AND (flags & 64)=0),
                       message_count=CASE WHEN type NOT IN(10,11,12) THEN message_count WHEN message_count>@n THEN message_count-@n ELSE 0 END WHERE id=@c
                    """,("g",r.Guild),("c",group.Key),("ids",JsonSerializer.Serialize(messageIds)),("n",messageIds.Length));
                deleted.Add((group.Key,messageIds));
            }
        }
        await r.Commit();
        foreach (var (channel,messages) in deleted) await r.Publish(r.Guild,"MESSAGE_DELETE_BULK",new {guild_id=Id(r.Guild),channel_id=Id(channel),ids=messages},(long)GuildPerm.View,channel);
        foreach (var target in banned)
        {
            if (target.Removed) await MemberRemovalEvent(r,target.Id,target.User);
            await r.Publish(r.Guild,"GUILD_BAN_ADD",new {guild_id=Id(r.Guild),user=target.User,delete_message_secs=seconds},Ban);
        }
        r.Events.PublishToUser(r.User,"GUILD_BULK_BAN_UPDATE",new {guild_id=Id(r.Guild),bulk_ban=result});
        return Results.Json(result);
    }

    private static async Task<IResult> ValidateRuleOnly(Request r)
    {
        await r.GuildPermission(r.Guild,ManageGuild);
        await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.Guild, r.User, GuildPerm.Guild, r.Ct);
        var body=await r.Body();
        string? id=Text(body,"id",20);
        var previous=long.TryParse(id,out long key)?(await r.Rows(RuleFields+" AND id=@id",("g",r.Guild),("id",key))).SingleOrDefault():null;
        var merged=JsonSerializer.SerializeToNode(previous??new Dictionary<string,object?>())!.AsObject();
        foreach (var p in body.EnumerateObject()) if(p.Value.ValueKind!=JsonValueKind.Null) merged[p.Name]=JsonNode.Parse(p.Value.GetRawText());
        var rule=JsonSerializer.SerializeToElement(merged);
        int trigger=Number(rule,"trigger_type",0,1,8);
        if (trigger is 0 or 2 || previous!=null && Convert.ToInt32(previous["trigger_type"])!=trigger) throw Invalid("Invalid trigger_type");
        string name=Text(rule,"name",100,1,true)!.Trim();
        if(name.Length==0) throw Invalid("Invalid name");
        int expected=trigger==6?2:1;
        if (Number(rule,"event_type",expected,1,2)!=expected) throw Invalid("Invalid event_type");
        var meta=merged["trigger_metadata"] as JsonObject ?? new JsonObject();
        var metadata=new JsonObject();
        string[] Words(string field,bool trim=true) => (meta[field] as JsonArray??new JsonArray()).OfType<JsonValue>()
            .Where(v=>v.TryGetValue<string>(out _)).Select(v=>trim?v.GetValue<string>().Trim():v.GetValue<string>()).Where(v=>v.Length>0).ToArray();
        if(trigger is 1 or 4 or 6)
        {
            var allow=Words("allow_list");
            if(trigger!=4 && allow.Length>100) throw Invalid("Invalid allow_list");
            metadata["allow_list"]=JsonSerializer.SerializeToNode(allow);
            if(trigger==4) metadata["presets"]=JsonSerializer.SerializeToNode((meta["presets"] as JsonArray??new JsonArray()).OfType<JsonValue>().Where(v=>v.TryGetValue<int>(out var i)&&i is >=1 and <=3).Select(v=>v.GetValue<int>()).Distinct());
            else
            {
                var patterns=Words("regex_patterns",false);
                metadata["keyword_filter"]=JsonSerializer.SerializeToNode(Words("keyword_filter"));
                metadata["regex_patterns"]=JsonSerializer.SerializeToNode(patterns);
            }
        }
        if(trigger==5)
        {
            var fields=JsonSerializer.SerializeToElement(meta);
            metadata["mention_total_limit"]=Number(fields,"mention_total_limit",20,1,50);
            metadata["mention_raid_protection_enabled"]=Bool(fields,"mention_raid_protection_enabled",false);
        }
        // APPLICATION (8) names the installed application that judges the message and accepts no
        // other field, so the id is carried through exactly as Community/Automod.cs stores it.
        if(trigger==AutomodApplication.TriggerApplication)
            metadata["application_id"]=meta["application_id"] is JsonValue appValue && appValue.TryGetValue<string>(out var appId)
                && long.TryParse(appId,out var appKey)&&appKey>0 ? Id(appKey) : throw Invalid("Invalid application_id");
        merged["trigger_metadata"]=metadata;
        ValidateTrigger(JsonSerializer.SerializeToElement(merged),trigger);
        if(metadata["regex_patterns"] is JsonArray regexes) foreach(var pattern in regexes)
            try { _=new Regex((string)pattern!,RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)); } catch(ArgumentException) {throw Invalid("Invalid regex pattern");}
        var actions=new JsonArray();
        if (!rule.TryGetProperty("actions",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()==0) throw Invalid("Invalid actions");
        foreach(var action in list.EnumerateArray())
        {
            if(action.ValueKind!=JsonValueKind.Object) throw Invalid("Invalid action");
            int type=Number(action,"type",0,1,4);
            if(type switch {1=>trigger==6,2=>false,3=>trigger is not(1 or 5),4=>trigger!=6,_=>true}) throw Invalid("Invalid action type for trigger");
            var fields=action.TryGetProperty("metadata",out var f)?f:JsonSerializer.SerializeToElement(new {});
            if(fields.ValueKind!=JsonValueKind.Object) throw Invalid("Invalid action metadata");
            var normalized=new JsonObject();
            if(type==1 && Text(fields,"custom_message",150)?.Trim() is {Length:>0} msg) normalized["custom_message"]=msg;
            if(type==2)
            {
                long c=ParseId(Text(fields,"channel_id",20),"channel_id");
                if(await r.Scalar("SELECT 1 FROM dbo.channels WHERE guild_id=@g AND id=@c AND type IN(0,5)",("g",r.Guild),("c",c))==null) throw Invalid("Invalid alert channel");
                normalized["channel_id"]=Id(c);
            }
            if(type==3)
            {
                int duration=Number(fields,"duration_seconds",0,1,2419200);
                if(duration==0) throw Invalid("Invalid duration_seconds");
                normalized["duration_seconds"]=duration;
            }
            actions.Add(new JsonObject{["type"]=type,["metadata"]=normalized});
        }
        if(previous==null && Convert.ToInt32(await r.Scalar("SELECT COUNT(*) FROM dbo.automod_rules WHERE guild_id=@g AND trigger_type=@t",("g",r.Guild),("t",trigger))) >= (trigger==1?6:1)) throw Invalid("Maximum number of rules of this type reached");
        return Results.Json(new {id,guild_id=Id(r.Guild),creator_id=previous?["creator_id"]??Id(r.User),position=previous?["position"]??0,name,event_type=expected,trigger_type=trigger,
            trigger_metadata=metadata,actions,enabled=Bool(rule,"enabled",false),exempt_roles=IdArray(rule,"exempt_roles",20),exempt_channels=IdArray(rule,"exempt_channels",50)});
    }

    private static async Task<IResult> AlertAction(Request r)
    {
        var body=await r.Body();
        int type=0;
        if(body.TryGetProperty("alert_action_type",out var alertType))
        {
            if(alertType.ValueKind==JsonValueKind.Number) alertType.TryGetInt32(out type);
            else if(alertType.ValueKind==JsonValueKind.String) int.TryParse(alertType.GetString(),out type);
        }
        // alert-action.ts throws FieldErrors({alert_action_type:{code:"BASE_TYPE_CHOICES",...}}),
        // which ErrorHandler renders as 50035 "Invalid Form Body" with the field map and request line.
        if(type is not (1 or 2 or 3 or 4))
            return Results.Json(new {
                code=50035,message="Invalid Form Body",
                errors=new Dictionary<string,object>{["alert_action_type"]=new{_errors=new[]{new{code="BASE_TYPE_CHOICES",message="Value must be one of (1, 2, 3, 4)."}}}},
                request=SpacebarHttp.RequestLine(r.Http.Request)
            },statusCode:400);
        if(!long.TryParse(Text(body,"channel_id",20),out var channel)||!long.TryParse(Text(body,"message_id",20),out var message)) throw Missing(10008,"Message");
        await r.Begin();
        await r.GuildPermission(r.Guild,0);
        await r.ChannelPermission(channel,1UL<<13);
        await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.Guild, r.User, 1UL<<13, r.Ct);
        var json=await r.Scalar("""
            SELECT m.embeds FROM dbo.messages m JOIN dbo.channels c ON c.id=m.channel_id AND c.guild_id=m.guild_id
            WHERE m.guild_id=@g AND m.channel_id=@c AND m.id=@m AND m.type=24
            """,("g",r.Guild),("c",channel),("m",message)) as string;
        if (json==null || JsonNode.Parse(json) is not JsonArray {Count:>0} embeds || embeds[0] is not JsonObject embed) throw Missing(10008,"Message");
        // The legacy enforcer writes rich AutoMod Alert embeds on the same system message type.
        if ((string?)embed["type"]!="auto_moderation_message" && !((string?)embed["type"]=="rich" && (string?)embed["title"]=="AutoMod Alert")) throw Missing(10008,"Message");
        var fields=embed["fields"] as JsonArray;
        if(fields==null) embed["fields"]=fields=new JsonArray();
        var field=fields.OfType<JsonObject>().FirstOrDefault(x=>(string?)x["name"]=="alert_actions_execution");
        JsonObject state=new();
        if(field?["value"] is JsonValue raw && raw.TryGetValue<string>(out var text)) try {state=JsonNode.Parse(text) as JsonObject??new();} catch(JsonException) { }
        if(state["actions"] is not JsonObject) state["actions"]=new JsonObject();
        var actions=state["actions"]!.AsObject();
        // new Date().toISOString(): UTC with exactly three fractional digits.
        if(type==2) actions.Remove("1"); else actions[type.ToString()]=new JsonObject{["actor"]=Id(r.User),["ts"]=DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",System.Globalization.CultureInfo.InvariantCulture)};
        if(field==null) fields.Add(field=new JsonObject{["name"]="alert_actions_execution",["inline"]=false});
        field["value"]=state.ToJsonString();
        await r.Execute("UPDATE dbo.messages SET embeds=@json WHERE guild_id=@g AND channel_id=@c AND id=@m",("g",r.Guild),("c",channel),("m",message),("json",embeds.ToJsonString()));
        await r.Commit();
        // alert-action.ts emits MessageUpdateEvent with the full message.toJSON(), not a stub.
        var updated = await ChatEndpoints.GatewayMessage(r.Http,r.Db,r.User,channel,message);
        await r.Publish(r.Guild,"MESSAGE_UPDATE",updated,(long)GuildPerm.View,channel);
        return Results.NoContent();
    }

    private static async Task<IResult> RaidAction(Request r,string action)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild,ManageGuild);
        await GuildMfa.RequireAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.Guild, r.User, GuildPerm.Guild, r.Ct);
        bool mention=action=="clear-mention-raid", falseAlarm=action=="false-alarm";
        if(mention || falseAlarm)
            await r.Execute("""
                UPDATE dbo.raid_incidents SET status='resolved',ended_at=SYSUTCDATETIME(),metadata=JSON_MODIFY(COALESCE(metadata,'{}'),'$.resolved_by',@u)
                WHERE guild_id=@g AND status='active' AND ((@mention=1 AND type='mention_raid') OR (@mention=0 AND type IN('dm_raid','join_raid')))
                """,("g",r.Guild),("u",Id(r.User)),("mention",mention));
        if(mention) {await r.Commit();return Results.NoContent();}
        object? incident=null,updatedAlert=null;
        long alertChannel=0;
        if(falseAlarm)
        {
            var body=await r.Body(true);
            await r.Execute("UPDATE dbo.guild_incident_actions SET raid_detected_at=NULL,dm_spam_detected_at=NULL WHERE guild_id=@g",("g",r.Guild));
            incident=(await r.Rows("SELECT invites_disabled_until,dms_disabled_until,lockdown_duration_hours,raid_detected_at,dm_spam_detected_at FROM dbo.guild_incident_actions WHERE guild_id=@g",("g",r.Guild))).SingleOrDefault()??new Dictionary<string,object?> { ["invites_disabled_until"]=null,["dms_disabled_until"]=null,["lockdown_duration_hours"]=null,["raid_detected_at"]=null,["dm_spam_detected_at"]=null };
            if(long.TryParse(Text(body,"alert_message_id",20),out long alert))
            {
                var row=(await r.Rows("SELECT channel_id,embeds FROM dbo.messages WHERE guild_id=@g AND id=@m",("g",r.Guild),("m",alert))).SingleOrDefault();
                if(row?["embeds"] is string json && JsonNode.Parse(json) is JsonArray {Count:>0} embeds && embeds[0] is JsonObject embed && (string?)embed["type"]=="auto_moderation_notification")
                {
                    alertChannel=ParseId((string?)row["channel_id"],"channel_id");
                    var fields=embed["fields"] as JsonArray;
                    if(fields==null) embed["fields"]=fields=new JsonArray();
                    foreach(var f in fields.OfType<JsonObject>().Where(f=>(string?)f["name"]=="resolved_reason").ToArray()) fields.Remove(f);
                    fields.Add(new JsonObject{["name"]="resolved_reason",["value"]=Text(body,"reason",4096)??"OTHER",["inline"]=false});
                    await r.Execute("UPDATE dbo.messages SET embeds=@json WHERE guild_id=@g AND id=@m",("g",r.Guild),("m",alert),("json",embeds.ToJsonString()));
                    updatedAlert=new {id=Id(alert),guild_id=Id(r.Guild),channel_id=Id(alertChannel),embeds};
                }
            }
        }
        // safety.ts safetyChannelId: the safety alerts channel wins, then the public updates channel.
        var dest=await r.Scalar("SELECT c.id FROM dbo.guilds g JOIN dbo.channels c ON c.id=COALESCE(g.safety_alerts_channel_id,g.public_updates_channel_id) AND c.guild_id=g.id WHERE g.id=@g",("g",r.Guild));
        object? created=null;
        if(dest is long channel)
        {
            int type=falseAlarm?39:38;
            long id=r.Next();
            var timestamp=DateTime.UtcNow;
            await r.Execute("""
                INSERT dbo.messages(id,channel_id,guild_id,author_id,type,content,[timestamp],embeds,reactions,mention_everyone,tts)
                VALUES(@id,@c,@g,@u,@t,N'',@ts,N'[]',N'[]',0,0);
                UPDATE dbo.channels SET last_message_id=@id WHERE id=@c AND (last_message_id IS NULL OR last_message_id<@id)
                """,("g",r.Guild),("id",id),("c",channel),("t",type),("u",r.User),("ts",timestamp));
            await using var ctx=EfCommunityReads.Bound(r.Db,r.Tx);
            var author=await EfCommunityReads.PublicUser(ctx,r.User,r.Ct);
            var empty=Array.Empty<object>();
            created=new {id=Id(id),guild_id=Id(r.Guild),channel_id=Id(channel),author,type,content="",timestamp,embeds=empty,attachments=empty,components=empty,reactions=empty,mentions=empty,mention_roles=empty,tts=false,mention_everyone=false,pinned=false,flags=0};
        }
        await r.Commit();
        if(falseAlarm) await r.Publish(r.Guild,"GUILD_UPDATE",new {id=Id(r.Guild),incidents_data=incident});
        if(updatedAlert!=null) await r.Publish(r.Guild,"MESSAGE_UPDATE",updatedAlert,(long)GuildPerm.View,alertChannel);
        if(created!=null) await r.Publish(r.Guild,"MESSAGE_CREATE",created,(long)GuildPerm.View,(long)dest!);
        return Results.NoContent();
    }
}

public static partial class AccountEndpoints
{
    internal static async Task<string> SaveGuildProfileImage(GuildRequest r,string field,JsonElement value)
    {
        try
        {
            var image=await DecodeProfileImage(r.Http,field,value);
            var services=r.Http.RequestServices;
            var store=new MediaStore(services.GetRequiredService<IConfiguration>(),services.GetRequiredService<IHostEnvironment>().ContentRootPath);
            await store.Write($"{(field=="icon"?"icons":"discovery-splashes")}/{r.Guild}/{image.Hash}",image.Bytes,r.Http.RequestAborted);
            return image.Hash;
        }
        catch (AccountError) {throw GuildError.Invalid(field);}
    }
}
