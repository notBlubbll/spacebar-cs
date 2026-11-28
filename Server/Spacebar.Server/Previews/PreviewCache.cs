// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal sealed class PreviewCache(PreviewPolicy policy, SpacebarSnowflake snowflakes)
{
    internal async Task<(JsonArray Raw, bool Fresh)> Read(SqlConnection db, Uri uri, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP(1) CASE WHEN DATALENGTH(embeds)<=262144 THEN embeds END,
                CASE WHEN DATALENGTH(embed)<=262144 THEN embed END,
                CAST(CASE WHEN created_at>DATEADD(day,-1,SYSUTCDATETIME()) THEN 1 ELSE 0 END AS bit)
            FROM dbo.embed_cache WHERE url=@url ORDER BY created_at DESC,id DESC
            """, null, ("url", uri.AbsoluteUri));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return ([], false);
        try
        {
            if (!reader.IsDBNull(0) && JsonNode.Parse(reader.GetString(0)) is JsonArray a) return (a, reader.GetBoolean(2));
            if (!reader.IsDBNull(1) && JsonNode.Parse(reader.GetString(1)) is JsonObject legacy) return (new JsonArray(legacy), reader.GetBoolean(2));
        }
        catch (System.Text.Json.JsonException) { /* Rebuild malformed historical entries. */ }
        return ([], false);
    }

    // Imported cache rows are not capabilities. Never replay stored proxy URLs, arbitrary players, or unrecognized fields.
    internal JsonObject? Rehydrate(Uri source, JsonNode? node)
    {
        if (node is not JsonObject input || policy.Target(Text(input,"url",2048))?.AbsoluteUri != source.AbsoluteUri ||
            Text(input,"type",16) is not ("link" or "image" or "video" or "rich" or "article")) return null;
        var result = new JsonObject { ["url"] = source.AbsoluteUri, ["type"] = input["type"]!.DeepClone() };
        CopyText(input,result,"title",256); CopyText(input,result,"description",2048);
        if (Integer(input,"color") is >=0 and <=16777215 and int color) result["color"] = color;
        foreach (var kind in new[]{"thumbnail","image","video"})
        {
            if (input[kind] is not JsonObject obj || policy.Target(Text(obj,"url",2048)) is not Uri target ||
                Integer(obj,"width") is not (>0 and <=8192 and int w) || Integer(obj,"height") is not (>0 and <=8192 and int h)) continue;
            if (kind=="video" && !(target.IdnHost is "www.youtube.com" or "www.youtube-nocookie.com" && target.AbsolutePath.StartsWith("/embed/",StringComparison.Ordinal))) continue;
            var media = new JsonObject { ["url"] = target.AbsoluteUri, ["width"] = w, ["height"] = h };
            if (kind!="video") media["proxy_url"] = policy.ImageUrl(target,w,h);
            result[kind] = media;
        }
        foreach (var kind in new[]{"provider","author","footer"})
        {
            if (input[kind] is not JsonObject obj) continue;
            string key = kind=="footer" ? "text" : "name";
            if (Text(obj,key,kind=="footer" ? 2048 : 256) is not string value) continue;
            var nested = new JsonObject { [key] = value };
            string? raw = Text(obj,"url",2048);
            if (policy.Target(raw) is Uri url) nested["url"] = url.AbsoluteUri;
            else if (raw is "https://spotify.com" or "https://pixiv.net" or "https://store.steampowered.com" or "https://www.youtube.com") nested["url"] = raw;
            result[kind] = nested;
        }
        if (input["fields"] is JsonArray fields)
        {
            var output = new JsonArray();
            foreach (var field in fields.OfType<JsonObject>().Take(25))
                if (Text(field,"name",256) is string n && Text(field,"value",1024) is string v)
                    output.Add(new JsonObject { ["name"]=n,["value"]=v,["inline"]=field["inline"] is JsonValue flag && flag.TryGetValue<bool>(out bool b) && b });
            result["fields"] = output;
        }
        if (result["type"]!.ToString()=="video" && result["video"]==null) result["type"]="link";
        return result["title"]==null && result["description"]==null && result["thumbnail"]==null && result["image"]==null ? null : result;
    }
    private static string? Text(JsonObject obj,string field,int max) => obj[field] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length<=max ? s : null;
    private static int? Integer(JsonObject obj,string field) => obj[field] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
    private static void CopyText(JsonObject input,JsonObject output,string field,int max) { if (Text(input,field,max) is {} s) output[field]=s; }

    internal async Task Write(SqlConnection db, Uri uri, JsonObject card, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = AccountSql.Command(db,"""
            DECLARE @key nvarchar(255)=N'Spacebar.Preview.'+CONVERT(varchar(64),HASHBYTES('SHA2_256',@url),2), @lock int;
            EXEC @lock=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=3000;
            IF @lock<0 THROW 51001,'Preview cache busy',1;
            DELETE FROM dbo.embed_cache WHERE url=@url;
            INSERT dbo.embed_cache (id,url,embeds,created_at) VALUES (@id,@url,@cards,SYSUTCDATETIME());
            """,tx,("url",uri.AbsoluteUri),("id",snowflakes.Next()),("cards",new JsonArray(card.DeepClone()).ToJsonString()));
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
