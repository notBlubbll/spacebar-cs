// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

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
        // rigel emojis.rs bulk/clone create the same rows as POST /guilds/{id}/emojis.
        Route(api,"POST",emojis+"/bulk",BulkEmojis);
        Route(api,"POST",emojis+"/clone",CloneEmoji);
        Route(api,"GET","/emojis/{emoji_id:long}/metadata",EmojiMetadata);
        const string stickers = "/guilds/{guild_id:long}/stickers", sticker = stickers + "/{sticker_id:long}";
        Route(api,"POST",stickers,r => Stickers(r,"create"));
        Route(api,"PATCH",sticker,r => Stickers(r,"update"));
        Route(api,"DELETE",sticker,r => Stickers(r,"delete"));
        Route(api,"POST",stickers+"/bulk",BulkStickers);
        Route(api,"POST",stickers+"/clone",CloneSticker);
        Route(api,"GET","/stickers/{sticker_id:long}/metadata",StickerMetadata);
        Route(api,"GET","/stickers/{sticker_id:long}/source",StickerSource);
        Route(api,"GET","/emojis/{emoji_id:long}/source",EmojiSource);
        // GET sticker / sticker guild / guild sticker reads (docs.discord.food sticker.mdx) live in
        // Expressions.StickerDocs.cs; they are the only registrations for those templates.
        StickerDocs.Map(api);
        Route(api,"GET","/sticker-packs",StickerPacks, anonymous: true);
    }
    private const string EmojiFields = "SELECT e.id,e.name,e.roles,e.groups,e.guild_id,e.application_id,e.user_id,e.animated,e.available,e.managed,e.require_colons,(" + PartialUserJson +
        " FROM dbo.users u WHERE u.id=e.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user] FROM dbo.emojis e ";

    // pages/resources/emoji.mdx Emoji Object: id, name, roles, user?, require_colons?, managed?,
    // animated?, available?. No internal bookkeeping columns (guild_id/application_id/groups/user_id).
    private const string EmojiReadFields = """
        SELECT e.id,e.name,e.roles,e.animated,e.available,e.managed,e.require_colons,
          (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
                  JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
           FROM dbo.users u WHERE u.id=e.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
        FROM dbo.emojis e
        """;

    private static bool CanReadEmojiUploader(GuildAuthority authority) =>
        (authority.Bits & (GuildPerm.CreateExpressions | GuildPerm.Emojis)) != 0;

    private static async Task<List<Dictionary<string, object?>>> ReadEmojis(Request r, long guild, long? emoji, bool includeUser)
    {
        var args = new List<(string, object?)> { ("g", guild) };
        string filter = " WHERE e.guild_id=@g";
        if (emoji != null) { filter += " AND e.id=@e"; args.Add(("e", emoji.Value)); }
        var rows = await r.Rows(EmojiReadFields + filter + " ORDER BY e.id", args.ToArray());
        foreach (var row in rows)
        {
            row.Remove("user_id");
            if (!includeUser) row.Remove("user");
        }
        return rows;
    }

    private static async Task<bool> GuildDiscoverable(Request r, long guild)
    {
        bool showAll = await r.Setting("guild_discovery_showAllGuilds", false);
        if (await r.Scalar("""
            SELECT 1 FROM dbo.guilds g WHERE g.id=@g AND g.discovery_excluded=0
              AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
            """, ("g", guild), ("all", showAll ? 1 : 0)) is null) return false;
        // discovery_metadata.emoji_discoverability_enabled defaults to true (Guilds/GuildMiscExtra.cs).
        if (await r.Scalar("SELECT discovery_metadata FROM dbo.guild_misc_profiles WHERE guild_id=@g", ("g", guild)) is string metadata)
        {
            try
            {
                using var document = JsonDocument.Parse(metadata);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("emoji_discoverability_enabled", out var enabled) &&
                    enabled.ValueKind == JsonValueKind.False) return false;
            }
            catch (JsonException) { }
        }
        return true;
    }
    private const string StickerFields = "SELECT s.id,s.name,s.description,s.available,s.tags,s.pack_id,s.guild_id,s.user_id,s.type,s.format_type FROM dbo.stickers s";

    private static async Task<IResult> Emojis(Request r,string operation)
    {
        bool write = operation is "create" or "update" or "delete";
        if (write) await r.Begin();
        await r.GuildPermission(r.Guild,write ? ManageExpressions : 0);
        if (write) await RequireGuildMfa(r, r.Guild, ManageExpressions);
        const string scope = " WHERE e.guild_id=@g";
        if (operation=="list")
        {
            var authority = await ChannelAccess.GuildAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.User, r.Guild) ?? throw Forbidden();
            return Results.Json(await ReadEmojis(r, r.Guild, null, CanReadEmojiUploader(authority)));
        }
        bool create = operation=="create";
        long id = create ? r.Next() : r.Key("emoji_id");
        var old = create ? null : (await r.Rows(EmojiFields + scope + " AND e.id=@id",("id",id),("g",r.Guild))).SingleOrDefault() ?? throw Missing(10014,"Emoji");
        if (operation=="get")
        {
            var authority = await ChannelAccess.GuildAsync(new GuildStore(r.Db, r.Tx, r.Ct), r.User, r.Guild) ?? throw Forbidden();
            var rows = await ReadEmojis(r, r.Guild, id, CanReadEmojiUploader(authority));
            return rows.Count == 0 ? throw Missing(10014, "Emoji") : Results.Json(rows[0]);
        }
        string assetKey = "emojis/"+Id(id);
        var store = ExpressionStore(r);
        Dictionary<string,object?>? saved = null;
        byte[]? image = null;
        if (operation=="delete")
        {
            // Single-statement DELETE over the shared connection inside the serializable transaction.
            await using var del = EfCommunityReads.Bound(r.Db, r.Tx);
            await del.Emojis.Where(e => e.GuildId == r.Guild && e.Id == id).ExecuteDeleteAsync(r.Ct);
        }
        else
        {
            int maxBytes = (await CdnPolicy.Load(r.Http)).Max;
            if (create) MediaStore.Limit(r.Http.Request,(maxBytes*4L/3)+65536);
            var body = await r.Body();
            // discord-oss emojis.ts normalizeName: strip every non [A-Za-z0-9_] character, then require
            // 2..32 characters. A create with no name defaults to "emoji"; an update keeps the old one.
            string? name = old?["name"] as string;
            if (body.TryGetProperty("name", out var nameValue) && nameValue.ValueKind != JsonValueKind.Null)
                name = NormalizeEmojiName(Text(body, "name", 32)!);
            else if (create) name = NormalizeEmojiName("emoji");
            // discord-oss emojis.ts stores body.roles unchecked (maxItems 1000 in the schema).
            string[]? roles = body.TryGetProperty("roles",out _) ? IdArray(body,"roles",1000) : null;
            if (create)
            {
                int maximum = await r.Setting("limits_guild_maxEmojis",2000);
                if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.emojis WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g",("g",r.Guild)))! >= maximum) throw new Failure(400,30008,"Maximum number of emojis reached");
                var data = Text(body,"image",(maxBytes*4/3)+64,1,true)!;
                image = DecodeEmoji(data,maxBytes,out bool animated);
                bool colons = !body.TryGetProperty("require_colons",out var flag) || flag.ValueKind==JsonValueKind.Null || Bool(body,"require_colons",true);
                // Single-statement INSERT over the shared connection; unset nullable columns
                // (groups/application_id) reach the DB as NULL exactly like the omitted SQL columns.
                await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
                {
                    ins.Emojis.Add(new Data.Entities.Emoji { Id=id,GuildId=r.Guild,UserId=r.User,Name=name,Managed=false,Available=true,RequireColons=colons,Animated=animated,Roles=roles==null ? "[]" : JsonSerializer.Serialize(roles) });
                    await ins.SaveChangesAsync(r.Ct);
                }
            }
            else
            {
                // Conditional update identical to the raw COALESCE form (CASE WHEN @roles IS NULL).
                await using var upd = EfCommunityReads.Bound(r.Db, r.Tx);
                var rolesJson = roles!=null ? JsonSerializer.Serialize(roles) : null;
                await upd.Emojis.Where(e => e.Id == id && e.GuildId == r.Guild)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.Name, name)
                        .SetProperty(e => e.Roles, e => rolesJson == null ? e.Roles : rolesJson), r.Ct);
            }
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

    private static string NormalizeEmojiName(string name)
    {
        string cleaned = new(name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
        if (cleaned.Length is < 2 or > 32) throw Invalid("Emoji name must be 2-32 characters and contain only letters, numbers and underscores");
        return cleaned;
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
        if (write) await RequireGuildMfa(r, r.Guild, ManageExpressions);
        // Sticker scan/string-snowflake quirk lives in EfCommunityReads.StickerRows; the raw
        // StickerFields layer stays for consumers outside this module's conversion subset.
        if (operation=="list") return Results.Json(await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild));
        bool create = operation=="create";
        long id = create ? r.Next() : r.Key("sticker_id");
        var old = create ? null : (await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild, id: id)).SingleOrDefault() ?? throw Missing(10060,"Sticker");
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
            // discord-oss getStickerFormat: the upload's content type decides. application/json is a
            // Lottie sticker and is stored verbatim; everything else must be a decodable image.
            int format;
            byte[] stored;
            if (string.Equals(file.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                format = 3;
                stored = bytes;
            }
            else
            {
                var media = MediaContent.Detect(bytes);
                format = media.Mime switch { "image/png"=>1,"image/apng"=>2,"image/gif"=>4,_=>0 };
                if (format==0) throw Invalid("Invalid sticker image format");
                stored = media.StripMetadata(bytes);
            }
            await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
            {
                // Single-statement INSERT; available is left NULL exactly like the omitted
                // SQL column (dbo.stickers has no default for it).
                ins.Stickers.Add(new Data.Entities.Sticker { Id=id,GuildId=r.Guild,UserId=r.User,Name=name,Description=description,Tags=tags,Type=2,FormatType=format });
                await ins.SaveChangesAsync(r.Ct);
            }
            await r.Audit(r.Guild,id,90);
            await store.Write(key,stored,r.Ct);
        }
        else if (operation=="delete")
        {
            // Single-statement DELETE over the shared connection.
            await using var del = EfCommunityReads.Bound(r.Db, r.Tx);
            await del.Stickers.Where(s => s.Id == id && s.GuildId == r.Guild).ExecuteDeleteAsync(r.Ct);
            await r.Audit(r.Guild,id,92);
        }
        else
        {
            var body = await r.Body();
            string? name=Text(body,"name",30,2), tags=Text(body,"tags",200,1), description=Text(body,"description",100);
            // Conditional updates identical to the raw COALESCE/CASE forms.
            await using var upd = EfCommunityReads.Bound(r.Db, r.Tx);
            bool setDescription = body.TryGetProperty("description", out _);
            await upd.Stickers.Where(s => s.Id == id && s.GuildId == r.Guild)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, x => name == null ? x.Name : name)
                    .SetProperty(x => x.Tags, x => tags == null ? x.Tags : tags)
                    .SetProperty(x => x.Description, x => setDescription ? description : x.Description), r.Ct);
            await r.Audit(r.Guild,id,91);
        }
        var stickers = await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild);
        await r.Commit();
        if (operation=="delete") store.Delete(key);
        await r.Publish(r.Guild,"GUILD_STICKERS_UPDATE",new { guild_id=Id(r.Guild),stickers });
        return operation=="delete" ? Results.NoContent() : Results.Json(stickers.Single(s=>Equals(s["id"],Id(id))));
    }

    // Emoji source (pages/resources/emoji.mdx#get-emoji-source): type is GUILD|APPLICATION, both
    // keys are present with the unused one null, and the guild object carries the documented
    // emojis array. A guild source also requires the guild to be discoverable, not auto-removed,
    // and to allow guild expression discoverability.
    private static async Task<IResult> EmojiSource(Request r)
    {
        long emoji = r.Key("emoji_id");
        var source = (await r.Rows("SELECT guild_id,application_id FROM dbo.emojis WHERE id=@id", ("id", emoji))).SingleOrDefault();
        if (source is null) throw Missing(10014, "Emoji");
        if (source["guild_id"] is string guildText)
        {
            long guild = long.Parse(guildText, CultureInfo.InvariantCulture);
            if (!await GuildDiscoverable(r, guild)) throw Missing(10004, "Guild");
            var row = (await r.Rows("""
                SELECT g.id,g.name,g.icon,g.description,g.features,COALESCE(g.premium_tier,0) premium_tier,
                  COALESCE(g.premium_subscription_count,0) premium_subscription_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id) approximate_member_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id AND EXISTS(SELECT 1 FROM dbo.sessions s WHERE s.user_id=m.id AND s.status IN ('online','away','dnd'))) approximate_presence_count
                FROM dbo.guilds g WHERE g.id=@g
                """, ("g", guild))).Single();
            row["emojis"] = await ReadEmojis(r, guild, null, false);
            return Results.Json(new Dictionary<string, object?> { ["type"] = "GUILD", ["guild"] = row, ["application"] = null });
        }
        if (source["application_id"] is not string applicationText) throw Missing(10002, "Application");
        long application = long.Parse(applicationText, CultureInfo.InvariantCulture);
        var app = (await r.Rows("SELECT id,name FROM dbo.applications WHERE id=@id", ("id", application))).SingleOrDefault();
        if (app is null) throw Missing(10002, "Application");
        return Results.Json(new Dictionary<string, object?> { ["type"] = "APPLICATION", ["guild"] = null, ["application"] = app });
    }

    private static async Task<IResult> StickerPacks(Request r)
    {
        await EnsureStandardStickerPacks(r);
        // dbo.sticker_packs has no DbSet: the pack scan stays raw; the packed-sticker scan is a
        // plain single-table SELECT converted to EF with identical string snowflakes and ordering.
        // EF twin of the pack scan. cover_sticker_id is already a string snowflake; the COALESCE falls
        // back to the bigint cover_sticker_fk_id rendered with the same invariant digits CONVERT produces.
        // findPickerStickerPacks: hidden packs stay out of the picker, and the rest follow position then id.
        // The single-pack route already returns position/hidden; this collection now uses the same columns.
        var packRows = await EfCommunityReads.Bound(r.Db, r.Tx).StickerPacks.AsNoTracking()
            .Where(p => !p.Hidden)
            .OrderBy(p => p.Position).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Name, p.Description, p.BannerAssetId, p.CoverStickerId, p.CoverStickerFkId, p.SkuId, p.Position, p.Hidden })
            .ToListAsync(r.Ct);
        var packs = packRows.Select(p => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = p.Id.ToString(CultureInfo.InvariantCulture),
            ["name"] = p.Name,
            ["description"] = p.Description,
            ["banner_asset_id"] = p.BannerAssetId,
            ["cover_sticker_id"] = p.CoverStickerId ?? (p.CoverStickerFkId.HasValue ? p.CoverStickerFkId.Value.ToString(CultureInfo.InvariantCulture) : null),
            ["sku_id"] = p.SkuId.HasValue ? p.SkuId.Value.ToString(CultureInfo.InvariantCulture) : null,
            ["position"] = p.Position,
            ["hidden"] = p.Hidden
        }).ToList();
        var stickers = (await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, packed: true))
            .OrderBy(s => s["sort_value"] is int sort ? sort : int.MaxValue).ThenBy(s => s["id"] as string, StringComparer.Ordinal)
            .ToLookup(s => s["pack_id"]);
        foreach (var pack in packs) pack["stickers"] = stickers[pack["id"]].ToList();
        // A pack with no stickers is not offered in the picker.
        packs.RemoveAll(pack => pack["stickers"] is not List<Dictionary<string, object?>> { Count: > 0 });
        return Results.Json(new { sticker_packs = packs });
    }

    // discord-oss utility/StickerPacks.ts ensureStandardStickerPacks: when the externalRequests policy
    // allows it and the table is empty, import Discord's standard packs once (at most hourly). The
    // upstream URL honours STICKER_PACKS_UPSTREAM ("off" disables, other hosts need thirdParty=true).
    private static DateTime lastStickerPackAttempt = DateTime.MinValue;
    private static readonly SemaphoreSlim StickerPackGate = new(1, 1);

    private static async Task EnsureStandardStickerPacks(Request r)
    {
        if (!ExternalRequestPolicy.Load(r.Http).DiscordStickerPacks) return;
        // EF twin of SELECT COUNT(*) FROM dbo.sticker_packs. The table is tiny (one row per standard pack)
        // and this probe runs before any transaction, so Bound just shares the request connection.
        if (await EfCommunityReads.Bound(r.Db, r.Tx).StickerPacks.CountAsync(r.Ct) > 0) return;
        if ((DateTime.UtcNow - lastStickerPackAttempt).TotalMinutes < 60 || !await StickerPackGate.WaitAsync(0)) return;
        try
        {
            lastStickerPackAttempt = DateTime.UtcNow;
            string upstream = Environment.GetEnvironmentVariable("STICKER_PACKS_UPSTREAM") ?? "https://discord.com/api/v9/sticker-packs";
            if (upstream == "off") return;
            if (!Uri.TryCreate(upstream, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0 || uri.Port != 443) return;
            if (uri.Host != "discord.com" && !ExternalRequestPolicy.Load(r.Http).ThirdParty) return;
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            using var response = await client.GetAsync(uri, r.Ct);
            if (!response.IsSuccessStatusCode) return;
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(r.Ct), cancellationToken: r.Ct);
            if (!document.RootElement.TryGetProperty("sticker_packs", out var packs) || packs.ValueKind != JsonValueKind.Array) return;
            await r.Begin();
            foreach (var pack in packs.EnumerateArray())
            {
                string id = pack.GetProperty("id").ToString()!;
                await r.Execute("""
                    IF NOT EXISTS(SELECT 1 FROM dbo.sticker_packs WITH (UPDLOCK,HOLDLOCK) WHERE id=@id)
                    INSERT dbo.sticker_packs(id,name,description,banner_asset_id) VALUES(@id,@name,@description,@banner)
                    """, ("id", long.Parse(id, CultureInfo.InvariantCulture)), ("name", pack.TryGetProperty("name", out var n) ? n.GetString() : null),
                    ("description", pack.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null),
                    ("banner", pack.TryGetProperty("banner_asset_id", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null));
                if (pack.TryGetProperty("stickers", out var stickers) && stickers.ValueKind == JsonValueKind.Array)
                    foreach (var sticker in stickers.EnumerateArray())
                    {
                        long stickerId = long.Parse(sticker.GetProperty("id").ToString()!, CultureInfo.InvariantCulture);
                        await r.Execute("""
                            IF NOT EXISTS(SELECT 1 FROM dbo.stickers WITH (UPDLOCK,HOLDLOCK) WHERE id=@id)
                            INSERT dbo.stickers(id,name,description,tags,type,format_type,available,pack_id) VALUES(@id,@name,@description,@tags,@type,@format,1,@pack)
                            """, ("id", stickerId), ("name", sticker.GetProperty("name").GetString()), ("description", sticker.TryGetProperty("description", out var sd) && sd.ValueKind == JsonValueKind.String ? sd.GetString() : null),
                            ("tags", sticker.TryGetProperty("tags", out var t) ? t.GetString() : null), ("type", 1), ("format", sticker.GetProperty("format_type").GetInt32()), ("pack", long.Parse(id, CultureInfo.InvariantCulture)));
                    }
                if (pack.TryGetProperty("cover_sticker_id", out var cover) && cover.ValueKind == JsonValueKind.String && long.TryParse(cover.GetString(), out var coverId))
                {
                    // Single-statement UPDATE over the shared connection inside the import transaction.
                    string? coverSticker = cover.GetString();
                    long packId = long.Parse(id, CultureInfo.InvariantCulture);
                    await using (var upd = EfCommunityReads.Bound(r.Db, r.Tx))
                        await upd.StickerPacks.Where(p => p.Id == packId)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CoverStickerId, coverSticker).SetProperty(p => p.CoverStickerFkId, coverId), r.Ct);
                }
            }
            await r.Commit();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            // Upstream logs and keeps serving whatever packs exist; the request itself must not fail.
        }
        finally { StickerPackGate.Release(); }
    }

    // ---- rigel emoji/sticker bulk create, clone and expression metadata ---------------------

    // rigel's expression metadata/source routes only resolve an expression when its guild is
    // discoverable or the viewer is a member; otherwise the expression reads as unknown.
    private static async Task RequireExpressionAccess(Request r, long guild, int code = 10014, string resource = "Emoji")
    {
        if (await GuildDiscoverable(r, guild)) return;
        if (await r.Scalar("SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u", ("g", guild), ("u", r.User)) is null) throw Missing(code, resource);
    }

    // A base64 data URI: the payload may be any media kind, the caller validates it.
    private static (string Mime, byte[] Bytes) DecodeDataUri(string data, int max)
    {
        int comma = data.IndexOf(',');
        if (comma < 0 || comma > 128 || !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw Invalid("image must be a base64 data URI");
        string mime = data[5..(comma - 7)];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data[(comma + 1)..]); } catch (FormatException) { throw Invalid("Invalid base64 image"); }
        if (bytes.Length > max) throw new Failure(413, 40005, "Image too large");
        return (mime, bytes);
    }

    // rigel guild sticker uploads are data URIs; Lottie (application/json) is stored verbatim and
    // image uploads share the single-create format mapping.
    private static (byte[] Bytes, int Format) DecodeSticker(string data, int max)
    {
        var (mime, bytes) = DecodeDataUri(data, max);
        if (mime.Equals("application/json", StringComparison.OrdinalIgnoreCase)) return (bytes, 3);
        var media = MediaContent.Detect(bytes);
        int format = media.Mime switch { "image/png" => 1, "image/apng" => 2, "image/gif" => 4, _ => 0 };
        if (format == 0) throw Invalid("Invalid sticker image format");
        return (media.StripMetadata(bytes), format);
    }

    private static string? StickerTags(JsonElement item)
    {
        if (!item.TryGetProperty("tags", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        string joined = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : throw Invalid("tags"))),
            _ => throw Invalid("tags")
        };
        if (joined.Length > 200) throw Invalid("tags");
        return joined.Length == 0 ? null : joined;
    }

    private static async Task<Dictionary<string, object?>> EmojiRow(Request r, long id) =>
        (await r.Rows(EmojiFields + " WHERE e.guild_id=@g AND e.id=@id", ("id", id), ("g", r.Guild))).Single();

    // POST /guilds/{id}/emojis/bulk (rigel emoji_service::bulk_create_emojis): 1-50
    // {name,image} objects, each validated exactly like the single create; per-item failures are
    // reported in "failed" instead of failing the whole request.
    private static async Task<IResult> BulkEmojis(Request r)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild, ManageExpressions);
        await RequireGuildMfa(r, r.Guild, ManageExpressions);
        var body = await r.Body();
        GuildInput.Only(body, "emojis");
        if (!body.TryGetProperty("emojis", out var list) || list.ValueKind != JsonValueKind.Array) throw Invalid("Invalid emojis");
        if (list.GetArrayLength() is < 1 or > 50) throw Invalid("Bulk create accepts between 1 and 50 emojis.");
        int maxBytes = (await CdnPolicy.Load(r.Http)).Max;
        MediaStore.Limit(r.Http.Request, 40L * 1024 * 1024);
        var store = ExpressionStore(r);
        var success = new List<Dictionary<string, object?>>();
        var failed = new List<object>();
        foreach (var item in list.EnumerateArray())
        {
            string itemName = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var rawName) && rawName.ValueKind == JsonValueKind.String ? rawName.GetString()! : "";
            try
            {
                GuildInput.Only(item, "name", "image", "roles", "require_colons");
                int maximum = await r.Setting("limits_guild_maxEmojis", 2000);
                if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.emojis WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g", ("g", r.Guild)))! >= maximum)
                    throw new Failure(400, 30008, "Maximum number of emojis reached");
                string name = NormalizeEmojiName(Text(item, "name", 32)!);
                string[]? roles = item.TryGetProperty("roles", out _) ? IdArray(item, "roles", 1000) : null;
                bool colons = !item.TryGetProperty("require_colons", out var flag) || flag.ValueKind == JsonValueKind.Null || Bool(item, "require_colons", true);
                byte[] image = DecodeEmoji(Text(item, "image", (maxBytes * 4 / 3) + 64, 1, true)!, maxBytes, out bool animated);
                long id = r.Next();
                await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
                {
                    ins.Emojis.Add(new Data.Entities.Emoji { Id = id, GuildId = r.Guild, UserId = r.User, Name = name, Managed = false, Available = true, RequireColons = colons, Animated = animated, Roles = roles == null ? "[]" : JsonSerializer.Serialize(roles) });
                    await ins.SaveChangesAsync(r.Ct);
                }
                await store.Write("emojis/" + Id(id), image, r.Ct);
                await r.Audit(r.Guild, id, 60);
                success.Add(await EmojiRow(r, id));
            }
            catch (Failure e) { failed.Add(new { name = itemName, error = e.Message }); }
            catch (GuildError e) { failed.Add(new { name = itemName, error = e.Message }); }
        }
        await r.Commit();
        if (success.Count > 0)
        {
            var emojis = await r.Rows(EmojiFields + " WHERE e.guild_id=@g ORDER BY e.id", ("g", r.Guild));
            await r.Publish(r.Guild, "GUILD_EMOJIS_UPDATE", new { guild_id = Id(r.Guild), emojis });
        }
        return Results.Json(new { success, failed });
    }

    // POST /guilds/{id}/emojis/clone (rigel emoji_service::clone_emoji): copies the stored image
    // of an accessible source emoji into this guild, reusing the create quota and audit action.
    private static async Task<IResult> CloneEmoji(Request r)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild, ManageExpressions);
        await RequireGuildMfa(r, r.Guild, ManageExpressions);
        var body = await r.Body();
        GuildInput.Only(body, "source_emoji_id");
        long source = ParseId(body.TryGetProperty("source_emoji_id", out var raw)
            ? raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.ValueKind == JsonValueKind.Number ? raw.ToString() : null : null, "source_emoji_id");
        var src = (await r.Rows("SELECT id,guild_id,name,animated FROM dbo.emojis WHERE id=@id", ("id", source))).SingleOrDefault() ?? throw Missing(10014, "Emoji");
        if (src["guild_id"] is not string guildText) throw Missing(10014, "Emoji");
        await RequireExpressionAccess(r, long.Parse(guildText, CultureInfo.InvariantCulture));
        int maximum = await r.Setting("limits_guild_maxEmojis", 2000);
        if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.emojis WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g", ("g", r.Guild)))! >= maximum)
            throw new Failure(400, 30008, "Maximum number of emojis reached");
        long id = r.Next();
        if (!await ExpressionStore(r).CloneAsync("emojis/" + Id(source), "emojis/" + Id(id), r.Ct)) throw Missing(10014, "Emoji");
        await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
        {
            ins.Emojis.Add(new Data.Entities.Emoji { Id = id, GuildId = r.Guild, UserId = r.User, Name = (string)src["name"]!, Managed = false, Available = true, RequireColons = true, Animated = (bool)src["animated"]!, Roles = "[]" });
            await ins.SaveChangesAsync(r.Ct);
        }
        await r.Audit(r.Guild, id, 60);
        await r.Commit();
        var emojis = await r.Rows(EmojiFields + " WHERE e.guild_id=@g ORDER BY e.id", ("g", r.Guild));
        await r.Publish(r.Guild, "GUILD_EMOJIS_UPDATE", new { guild_id = Id(r.Guild), emojis });
        return Results.Json(emojis.Single(e => Equals(e["id"], Id(id))));
    }

    // GET /emojis/{id}/metadata (rigel emoji_service::get_emoji_metadata).
    private static async Task<IResult> EmojiMetadata(Request r)
    {
        long emoji = r.Key("emoji_id");
        var row = (await r.Rows("SELECT id,guild_id,name,animated FROM dbo.emojis WHERE id=@id", ("id", emoji))).SingleOrDefault() ?? throw Missing(10014, "Emoji");
        if (row["guild_id"] is not string guildText) throw Missing(10014, "Emoji");
        long guild = long.Parse(guildText, CultureInfo.InvariantCulture);
        await RequireExpressionAccess(r, guild);
        return Results.Json(new { id = Id(emoji), guild_id = Id(guild), name = row["name"], animated = row["animated"], allow_cloning = true });
    }

    // POST /guilds/{id}/stickers/bulk (rigel sticker_service::bulk_create_stickers).
    private static async Task<IResult> BulkStickers(Request r)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild, ManageExpressions);
        await RequireGuildMfa(r, r.Guild, ManageExpressions);
        var body = await r.Body();
        GuildInput.Only(body, "stickers");
        if (!body.TryGetProperty("stickers", out var list) || list.ValueKind != JsonValueKind.Array) throw Invalid("Invalid stickers");
        if (list.GetArrayLength() is < 1 or > 50) throw Invalid("Bulk create accepts between 1 and 50 stickers.");
        int maxBytes = (await CdnPolicy.Load(r.Http)).Max;
        MediaStore.Limit(r.Http.Request, 40L * 1024 * 1024);
        var store = ExpressionStore(r);
        var success = new List<Dictionary<string, object?>>();
        var failed = new List<object>();
        foreach (var item in list.EnumerateArray())
        {
            string itemName = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var rawName) && rawName.ValueKind == JsonValueKind.String ? rawName.GetString()! : "";
            try
            {
                GuildInput.Only(item, "name", "description", "tags", "image");
                string name = Text(item, "name", 30, 2)!;
                string? description = Text(item, "description", 100);
                string? tags = StickerTags(item);
                var (bytes, format) = DecodeSticker(Text(item, "image", (maxBytes * 4 / 3) + 64, 1, true)!, maxBytes);
                int maximum = await r.Setting("limits_guild_maxStickers", 500);
                if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.stickers WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g", ("g", r.Guild)))! >= maximum)
                    throw new Failure(400, 30039, "Maximum number of stickers reached");
                long id = r.Next();
                await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
                {
                    ins.Stickers.Add(new Data.Entities.Sticker { Id = id, GuildId = r.Guild, UserId = r.User, Name = name, Description = description, Tags = tags, Type = 2, FormatType = format });
                    await ins.SaveChangesAsync(r.Ct);
                }
                await store.Write("stickers/" + Id(id), bytes, r.Ct);
                await r.Audit(r.Guild, id, 90);
                success.Add((await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild, id: id)).Single());
            }
            catch (Failure e) { failed.Add(new { name = itemName, error = e.Message }); }
            catch (GuildError e) { failed.Add(new { name = itemName, error = e.Message }); }
        }
        await r.Commit();
        if (success.Count > 0)
        {
            var stickers = await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild);
            await r.Publish(r.Guild, "GUILD_STICKERS_UPDATE", new { guild_id = Id(r.Guild), stickers });
        }
        return Results.Json(new { success, failed });
    }

    // POST /guilds/{id}/stickers/clone (rigel sticker_service::clone_sticker).
    private static async Task<IResult> CloneSticker(Request r)
    {
        await r.Begin();
        await r.GuildPermission(r.Guild, ManageExpressions);
        await RequireGuildMfa(r, r.Guild, ManageExpressions);
        var body = await r.Body();
        GuildInput.Only(body, "source_sticker_id");
        long source = ParseId(body.TryGetProperty("source_sticker_id", out var raw)
            ? raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.ValueKind == JsonValueKind.Number ? raw.ToString() : null : null, "source_sticker_id");
        var src = (await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, id: source)).SingleOrDefault() ?? throw Missing(10060, "Sticker");
        if (src["guild_id"] is not string guildText) throw Missing(10060, "Sticker");
        await RequireExpressionAccess(r, long.Parse(guildText, CultureInfo.InvariantCulture), 10060, "Sticker");
        int maximum = await r.Setting("limits_guild_maxStickers", 500);
        if ((int)(await r.Scalar("SELECT COUNT(*) FROM dbo.stickers WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g", ("g", r.Guild)))! >= maximum)
            throw new Failure(400, 30039, "Maximum number of stickers reached");
        long id = r.Next();
        if (!await ExpressionStore(r).CloneAsync("stickers/" + Id(source), "stickers/" + Id(id), r.Ct)) throw Missing(10060, "Sticker");
        await using (var ins = EfCommunityReads.Bound(r.Db, r.Tx))
        {
            ins.Stickers.Add(new Data.Entities.Sticker { Id = id, GuildId = r.Guild, UserId = r.User, Name = (string)src["name"]!, Description = src["description"] as string, Tags = src["tags"] as string, Type = 2, FormatType = Convert.ToInt32(src["format_type"], CultureInfo.InvariantCulture) });
            await ins.SaveChangesAsync(r.Ct);
        }
        await r.Audit(r.Guild, id, 90);
        await r.Commit();
        var stickers = await EfCommunityReads.StickerRows(EfCommunityReads.Bound(r.Db, r.Tx), r.Ct, guild: r.Guild);
        await r.Publish(r.Guild, "GUILD_STICKERS_UPDATE", new { guild_id = Id(r.Guild), stickers });
        return Results.Json(stickers.Single(s => Equals(s["id"], Id(id))));
    }

    // GET /stickers/{id}/metadata (rigel sticker_service::get_sticker_metadata). The native
    // sticker object keeps "tags" as the documented comma-separated string.
    private static async Task<IResult> StickerMetadata(Request r)
    {
        long sticker = r.Key("sticker_id");
        var row = (await r.Rows("SELECT id,guild_id,name,description,tags,format_type FROM dbo.stickers WHERE id=@id", ("id", sticker))).SingleOrDefault() ?? throw Missing(10060, "Sticker");
        if (row["guild_id"] is not string guildText) throw Missing(10060, "Sticker");
        long guild = long.Parse(guildText, CultureInfo.InvariantCulture);
        await RequireExpressionAccess(r, guild, 10060, "Sticker");
        return Results.Json(new { id = Id(sticker), guild_id = Id(guild), name = row["name"], description = row["description"], tags = row["tags"],
            animated = Convert.ToInt32(row["format_type"], CultureInfo.InvariantCulture) is 2 or 4, allow_cloning = true });
    }

    // GET /stickers/{id}/source (rigel sticker_service::get_sticker_source): the owning guild
    // with its DISCOVERABLE feature when listed.
    private static async Task<IResult> StickerSource(Request r)
    {
        long sticker = r.Key("sticker_id");
        var row = (await r.Rows("""
            SELECT s.id,s.guild_id,g.name,g.icon,g.features FROM dbo.stickers s JOIN dbo.guilds g ON g.id=s.guild_id WHERE s.id=@id
            """, ("id", sticker))).SingleOrDefault() ?? throw Missing(10060, "Sticker");
        long guild = ParseId(row["guild_id"] as string, "guild_id");
        await RequireExpressionAccess(r, guild, 10060, "Sticker");
        var features = row["features"] is JsonElement list && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.GetString()!).Where(x => x == "DISCOVERABLE").ToArray() : [];
        return Results.Json(new { id = Id(guild), name = row["name"], icon = row["icon"], features });
    }
}
