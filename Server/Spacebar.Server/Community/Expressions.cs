// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private static void MapExpressions(RouteGroupBuilder api)
    {
        const string emojis = "/guilds/{guild_id:long}/emojis", emoji = emojis + "/{emoji_id:long}";
        Route(api,"GET",emojis,r => Emojis(r,"list"));
        Route(api,"GET",emoji,r => Emojis(r,"get"));
        Route(api,"POST",emojis,r => Emojis(r,"create"));
        Route(api,"PATCH",emoji,r => Emojis(r,"update"));
        Route(api,"DELETE",emoji,r => Emojis(r,"delete"));
        const string stickers = "/guilds/{guild_id:long}/stickers", sticker = stickers + "/{sticker_id:long}";
        Route(api,"GET",stickers,r => Stickers(r,"list"));
        Route(api,"GET",sticker,r => Stickers(r,"get"));
        Route(api,"POST",stickers,r => Stickers(r,"create"));
        Route(api,"PATCH",sticker,r => Stickers(r,"update"));
        Route(api,"DELETE",sticker,r => Stickers(r,"delete"));
        Route(api,"GET","/emojis/{emoji_id:long}/source",EmojiSource);
        Route(api,"GET","/stickers/{sticker_id:long}",async r => JsonValue((await r.Rows(StickerFields + " WHERE s.id=@id",("id",r.Key("sticker_id")))).SingleOrDefault()));
        Route(api,"GET","/stickers/{sticker_id:long}/guild",StickerGuild);
        Route(api,"GET","/sticker-packs",StickerPacks);
    }
    private static IResult JsonValue(object? value) => value is null ? Results.Text("null","application/json") : Results.Json(value);
    private const string EmojiFields = "SELECT e.id,e.name,e.roles,e.groups,e.guild_id,e.application_id,e.user_id,e.animated,e.available,e.managed,e.require_colons,(" + PartialUserJson +
        " FROM dbo.users u WHERE u.id=e.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user] FROM dbo.emojis e ";
    private const string StickerFields = "SELECT s.id,s.name,s.description,s.available,s.tags,s.pack_id,s.guild_id,s.user_id,s.type,s.format_type FROM dbo.stickers s";

    private static async Task<IResult> Emojis(Request r,string operation)
    {
        bool write = operation is "create" or "update" or "delete";
        if (write) await r.Begin();
        await r.GuildPermission(r.Guild,write ? ManageExpressions : 0);
        const string scope = " WHERE e.guild_id=@g";
        if (operation=="list")
        {
            return Results.Json(await r.Rows(EmojiFields + scope + " ORDER BY e.id",("g",r.Guild)));
        }
        bool create = operation=="create";
        long id = create ? r.Next() : r.Key("emoji_id");
        var old = create ? null : (await r.Rows(EmojiFields + scope + " AND e.id=@id",("id",id),("g",r.Guild))).SingleOrDefault() ?? throw Missing(10014,"Emoji");
        if (operation=="get") return Results.Json(old);
        string assetKey = "emojis/"+Id(id);
        var store = ExpressionStore(r);
        Dictionary<string,object?>? saved = null;
        byte[]? image = null;
        if (operation=="delete") await r.Execute("DELETE FROM dbo.emojis WHERE guild_id=@g AND id=@id",("g",r.Guild),("id",id));
        else
        {
            int maxBytes = (await CdnPolicy.Load(r.Http)).Max;
            if (create) MediaStore.Limit(r.Http.Request,(maxBytes*4L/3)+65536);
            var body = await r.Body();
            string? name = Text(body,"name",64,1,create)?.Replace("-","") ?? old?["name"] as string;
            if (name is null || name.Length is <1 or >32 || name.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='_')) throw Invalid("Invalid emoji name");
            string[]? roles = body.TryGetProperty("roles",out _) ? IdArray(body,"roles",250) : null;
            if (roles!=null) await ValidateGuildRefs(r,roles,"roles");
            if (create)
            {
                int maximum = await r.Setting("limits_guild_maxEmojis",2000);
                if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.emojis WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g",("g",r.Guild)))! >= maximum) throw new Failure(400,30008,"Maximum number of emojis reached");
                var data = Text(body,"image",(maxBytes*4/3)+64,1,true)!;
                image = DecodeEmoji(data,maxBytes,out bool animated);
                bool colons = !body.TryGetProperty("require_colons",out var flag) || flag.ValueKind==JsonValueKind.Null || Bool(body,"require_colons",true);
                await r.Execute("INSERT dbo.emojis (id,guild_id,name,user_id,managed,available,require_colons,animated,roles) VALUES (@id,@g,@n,@u,0,1,@colons,@animated,N'[]')",
                    ("id",id),("g",r.Guild),("n",name),("u",r.User),("colons",colons),("animated",animated));
            }
            else await r.Execute("UPDATE dbo.emojis SET name=@n,roles=COALESCE(@roles,roles) WHERE id=@id AND guild_id=@g",("n",name),
                ("roles",roles!=null ? JsonSerializer.Serialize(roles) : null),("id",id),("g",r.Guild));
            saved = (await r.Rows(EmojiFields + scope + " AND e.id=@id",("id",id),("g",r.Guild))).Single();
        }
        await r.Audit(r.Guild,id,operation switch { "create"=>60,"update"=>61,_=>62 });
        if (image!=null) await store.Write(assetKey,image,r.Ct);
        await r.Commit();
        if (operation=="delete") store.Delete(assetKey);
        var emojis = await r.Rows(EmojiFields + scope + " ORDER BY e.id",("g",r.Guild));
        await r.Publish(r.Guild,"GUILD_EMOJIS_UPDATE",new { guild_id=Id(r.Guild),emojis });
        return operation=="delete" ? Results.NoContent() : Results.Json(saved,statusCode:create ? 201 : 200);
    }

    private static MediaStore ExpressionStore(Request r) => new(r.Http.RequestServices.GetRequiredService<IConfiguration>(),r.Http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
    private static byte[] DecodeEmoji(string data,int max,out bool animated)
    {
        int comma = data.IndexOf(',');
        if (!data.StartsWith("data:image/",StringComparison.OrdinalIgnoreCase) || comma<0 || comma>64 || !data[..comma].EndsWith(";base64",StringComparison.OrdinalIgnoreCase)) throw Invalid("image must be a base64 image data URI");
        byte[] bytes;
        try { bytes=Convert.FromBase64String(data[(comma+1)..]); } catch (FormatException) { throw Invalid("Invalid base64 image"); }
        if (bytes.Length>max) throw new Failure(413,40005,"Emoji image too large");
        var media = MediaContent.Detect(bytes);
        if (!media.Mime.StartsWith("image/",StringComparison.Ordinal)) throw Invalid("Unsupported emoji image");
        animated=media.Animated;
        return media.StripMetadata(bytes);
    }

    private static async Task<IResult> Stickers(Request r,string operation)
    {
        bool write = operation is "create" or "update" or "delete";
        if (write) await r.Begin();
        await r.GuildPermission(r.Guild,write ? ManageExpressions : 0);
        string scope = StickerFields + " WHERE s.guild_id=@g";
        if (operation=="list") return Results.Json(await r.Rows(scope + " ORDER BY id",("g",r.Guild)));
        bool create = operation=="create";
        long id = create ? r.Next() : r.Key("sticker_id");
        var old = create ? null : (await r.Rows(scope + " AND s.id=@id",("id",id),("g",r.Guild))).SingleOrDefault() ?? throw Missing(10060,"Sticker");
        if (operation=="get") return Results.Json(old);
        string key = "stickers/"+Id(id);
        var store = ExpressionStore(r);
        if (create)
        {
            int maximum = await r.Setting("limits_guild_maxStickers",500);
            if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.stickers WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g",("g",r.Guild)))! >= maximum) throw new Failure(400,30039,"Maximum number of stickers reached");
            var req = r.Http.Request;
            int max = (await CdnPolicy.Load(r.Http)).Max;
            MediaStore.Limit(req,max+65536L);
            if (!req.HasFormContentType || req.ContentType?.StartsWith("multipart/form-data",StringComparison.OrdinalIgnoreCase)!=true) throw Invalid("Expected multipart/form-data");
            var form = await req.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit=max,ValueCountLimit=10,ValueLengthLimit=1024 },r.Ct);
            var file = form.Files.GetFile("file");
            if (form.Files.Count!=1 || file==null) throw Invalid("Expected a single file field");
            string name = form["name"].ToString(), tags = form["tags"].ToString();
            string? description = form.ContainsKey("description") ? form["description"].ToString() : null;
            if (name.Length is <2 or >30 || tags.Length is <1 or >200 || description?.Length>100) throw Invalid("Invalid sticker name, description or tags");
            await using var stream = file.OpenReadStream();
            var bytes = await MediaStore.ReadBounded(stream,max,r.Ct);
            var media = MediaContent.Detect(bytes);
            int format = media.Mime switch { "image/png"=>1,"image/apng"=>2,"image/gif"=>4,_=>0 };
            if (format==0) throw Invalid("Invalid sticker image format");
            await r.Execute("INSERT dbo.stickers (id,guild_id,user_id,name,description,tags,type,format_type,available) VALUES (@id,@g,@u,@n,@d,@tags,2,@format,1)",
                ("id",id),("g",r.Guild),("u",r.User),("n",name),("d",description),("tags",tags),("format",format));
            await r.Audit(r.Guild,id,90);
            await store.Write(key,media.StripMetadata(bytes),r.Ct);
        }
        else if (operation=="delete")
        {
            await r.Execute("DELETE FROM dbo.stickers WHERE guild_id=@g AND id=@id",("id",id),("g",r.Guild));
            await r.Audit(r.Guild,id,92);
        }
        else
        {
            var body = await r.Body();
            string? name=Text(body,"name",30,2), tags=Text(body,"tags",200,1), description=Text(body,"description",100);
            await r.Execute("UPDATE dbo.stickers SET name=COALESCE(@n,name),tags=COALESCE(@t,tags),description=CASE WHEN @set=1 THEN @d ELSE description END WHERE id=@id AND guild_id=@g",
                ("id",id),("g",r.Guild),("n",name),("t",tags),("d",description),("set",body.TryGetProperty("description",out _)));
            await r.Audit(r.Guild,id,91);
        }
        var stickers = await r.Rows(scope + " ORDER BY id",("g",r.Guild));
        await r.Commit();
        if (operation=="delete") store.Delete(key);
        await r.Publish(r.Guild,"GUILD_STICKERS_UPDATE",new { guild_id=Id(r.Guild),stickers });
        return operation=="delete" ? Results.NoContent() : Results.Json(stickers.Single(s=>Equals(s["id"],Id(id))));
    }

    private static async Task<IResult> EmojiSource(Request r)
    {
        var e = (await r.Rows("SELECT guild_id,application_id FROM dbo.emojis WHERE id=@id",("id",r.Key("emoji_id")))).SingleOrDefault() ?? throw Missing(10014,"Emoji");
        if (e["guild_id"] is string guild)
        {
            var row = (await r.Rows("""
                SELECT g.id,g.name,g.icon,g.description,g.features,g.premium_tier,g.premium_subscription_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id) approximate_member_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id AND EXISTS(SELECT 1 FROM dbo.sessions s WHERE s.user_id=m.id AND s.status IN ('online','away','dnd'))) approximate_presence_count
                FROM dbo.guilds g WHERE g.id=@g
                """,("g",guild))).Single();
            return Results.Json(new { type="GUILD",guild=row });
        }
        var app = (await r.Rows("SELECT id,name FROM dbo.applications WHERE id=@id",("id",e["application_id"]))).SingleOrDefault() ?? throw Missing(10002,"Application");
        return Results.Json(new { type="APPLICATION",application=app });
    }
    private static async Task<IResult> StickerGuild(Request r)
    {
        var guild = (await r.Rows(DiscoveryFields + " JOIN dbo.stickers s ON s.guild_id=g.id WHERE s.id=@id AND g.discovery_excluded=0 AND " + Discoverable,
            ("id",r.Key("sticker_id")),("all",await r.Setting("guild_discovery_showAllGuilds",false)))).SingleOrDefault();
        if (guild!=null) CompleteDiscovery(guild);
        return JsonValue(guild);
    }
    private static async Task<IResult> StickerPacks(Request r)
    {
        var packs = await r.Rows("SELECT id,name,description,banner_asset_id,COALESCE(cover_sticker_id,CONVERT(varchar(20),cover_sticker_fk_id)) cover_sticker_id FROM dbo.sticker_packs ORDER BY id");
        var stickers = (await r.Rows(StickerFields + " WHERE s.pack_id IS NOT NULL ORDER BY s.id")).ToLookup(s=>s["pack_id"]);
        foreach (var pack in packs) pack["stickers"]=stickers[pack["id"]];
        return Results.Json(new { sticker_packs=packs });
    }
}
