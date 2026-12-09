// SPDX-License-Identifier: AGPL-3.0-or-later
// fb69198a src/api/routes/attachments/refresh-urls.ts and routes_toplevel/_spacebar/api/v1/channels/#channel_id/attachments.ts.
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

internal static class AttachmentIndex
{
    // Match native message history: unpublished cloud reservations and ephemeral messages do not become listable.
    private const string Visible = "FROM dbo.attachments a JOIN dbo.messages m ON m.id=a.message_id AND m.channel_id=a.channel_id JOIN dbo.channels c ON c.id=a.channel_id WHERE (m.flags & 64)=0";
    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/attachments/refresh-urls", Refresh).AddEndpointFilter(MediaEndpoints.ErrorResult);
        app.MapGet("/_spacebar/api/v1/channels/{channel:long}/attachments", List).AddEndpointFilter(MediaEndpoints.ErrorResult);
    }

    private static async Task<IResult> Refresh(HttpContext ctx, SpacebarSessions sessions, SpacebarDatabase database)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization,ct);
        // route() default authentication: the upstream route never accepts an anonymous caller.
        if (user == null) return SpacebarHttp.Unauthenticated(ctx.Request);
        MediaStore.Limit(ctx.Request, 65536);
        string[] urls;
        try
        {
            using var doc = JsonDocument.Parse(await MediaStore.ReadBounded(ctx.Request.Body,65536,ct));
            // RefreshUrlsRequestSchema: attachment_urls is required, <=50 entries, each <=2048 chars.
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("attachment_urls", out var list) || list.ValueKind != JsonValueKind.Array)
                return InvalidRefreshBody(ctx);
            var parsed = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text || text.Length > 2048) return InvalidRefreshBody(ctx);
                parsed.Add(text);
            }
            if (parsed.Count > 50) return InvalidRefreshBody(ctx);
            urls = parsed.ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return InvalidRefreshBody(ctx); }
        var policy = await CdnPolicy.Load(ctx,forSigning:true);
        var cdn = new Uri(policy.Endpoint(ctx));
        var prefix = cdn.AbsolutePath.TrimEnd('/') + "/attachments/";
        var result = new List<string>();
        await using var db = await database.OpenAsync(ct);
        var checkedChannels = new HashSet<long>();
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme != cdn.Scheme || uri.Authority != cdn.Authority || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.StartsWith(prefix,StringComparison.Ordinal)) return InvalidRefreshBody(ctx);
            var p = uri.AbsolutePath[prefix.Length..].Split('/');
            if (p.Length != 3 || !MediaStore.Id(p[0]) || !MediaStore.Id(p[1]) || !MediaStore.Safe(p[2])) return Results.BadRequest();
            long channel = long.Parse(p[0]), id = long.Parse(p[1]);
            if (checkedChannels.Add(channel) && !await ChannelAccess.HasAsync(db,user.Value,channel,1UL<<16,ct)) return Results.NotFound();
            await using var cmd = MediaAttachments.Command(db,"SELECT a.filename " + Visible + " AND a.id=@id AND a.channel_id=@ch AND a.filename=@f",null,("id",id),("ch",channel),("f",p[2]));
            if (await cmd.ExecuteScalarAsync(ct) as string != p[2]) return Results.NotFound();
            result.Add(policy.Sign(ctx,uri.GetLeftPart(UriPartial.Path)));
        }
        return Results.Ok(new { refreshed_urls = result });
    }

    private static IResult InvalidRefreshBody(HttpContext ctx) =>
        Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(ctx.Request) });

    private static async Task<IResult> List(HttpContext ctx,long channel,SpacebarSessions sessions,SpacebarDatabase database)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization,ct);
        if (user == null) return Results.Unauthorized();
        var q = ctx.Request.Query;
        string order = q["sort_order"].FirstOrDefault() ?? "desc";
        if (order is not ("asc" or "desc")) return Results.BadRequest(new { code=50035,message="Invalid sort_order" });
        int limit = 50;
        if (q.TryGetValue("limit",out var l) && (!int.TryParse(l,NumberStyles.None,null,out limit) || limit is < 1 or > 100)) return Results.UnprocessableEntity(new { message="limit must be between 1 and 100" });
        long? after = null;
        if (q.TryGetValue("after",out var cursor))
        {
            if (!long.TryParse(cursor,NumberStyles.None,null,out var a) || a < 0) return Results.BadRequest();
            after = a;
        }
        await using var db = await database.OpenAsync(ct);
        if (!await EfMediaReads.ChannelExists(EfMediaReads.Context(ctx), ct, channel)) return Results.NotFound();
        if (!await ChannelAccess.HasAsync(db,user.Value,channel,1UL<<10,ct)) return Results.StatusCode(403);
        if (!await ChannelAccess.HasAsync(db,user.Value,channel,1UL<<16,ct)) return Results.Ok(new {items=Array.Empty<object>(),total=0});
        var policy = await CdnPolicy.Load(ctx,forSigning:true);
        var endpoint = policy.Endpoint(ctx);
        string cmp = order == "asc" ? ">" : "<";
        // Pinned upstream starts descending at last_message_id + 1. Use <= instead to avoid bigint overflow.
        string start = order == "asc" ? "a.id>0" : "a.id<=COALESCE(c.last_message_id,-1)";
        const string fields = "a.id,a.filename,a.size,a.height,a.width,a.content_type,a.message_id,a.channel_id,a.description,a.flags,a.content_scan_version,a.placeholder_version,a.placeholder,a.duration_secs,a.waveform,a.title,a.clip_created_at,c.guild_id";
        string sql = "SELECT COUNT_BIG(*) " + Visible + " AND a.channel_id=@ch; SELECT TOP(@limit) " + fields + " " + Visible + $" AND a.channel_id=@ch AND ((@after IS NULL AND {start}) OR a.id {cmp} @after) ORDER BY a.id {order}";
        await using var cmd = MediaAttachments.Command(db,sql,null,("ch",channel),("limit",limit),("after",after));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct); long total = r.GetInt64(0);
        await r.NextResultAsync(ct);
        var items = new List<object>();
        while (await r.ReadAsync(ct))
        {
            var data = AccountSql.Row(r);
            var guild = data["guild_id"]; data.Remove("guild_id");
            var filename = (string)data["filename"]!;
            var url = policy.Sign(ctx,$"{endpoint}/attachments/{channel}/{data["id"]}/{Uri.EscapeDataString(filename)}");
            data["url"] = data["proxy_url"] = url;
            items.Add(new { attachment=data, message_reference=new { message_id=data["message_id"], channel_id=channel.ToString(), guild_id=guild } });
        }
        return Results.Ok(new {items,total});
    }
}
