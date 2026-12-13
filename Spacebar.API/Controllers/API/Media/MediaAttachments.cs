// SPDX-License-Identifier: AGPL-3.0-or-later
// spacebarchat/server fb69198a src/{api/routes/channels/#channel_id,cdn/routes}/attachments.ts.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class MediaAttachments
{
    private const string Object = "/attachments/{channel:long}/{attachment:long}/{filename}";
    private const string Cloud = "/attachments/{channel:long}/{batch}/{clientId}/{filename}";

    internal static void MapCdn(RouteGroupBuilder routes, MediaStore store)
    {
        routes.MapPost("/attachments/{channel:long}/{message:long}", async (HttpContext ctx, long channel, long message, SpacebarSnowflake ids) => {
            var policy = await CdnPolicy.Load(ctx);
            if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
            if (channel <= 0 || message <= 0) return Results.BadRequest();
            var (name, bytes) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
            var filename = MediaStore.CleanName(name);
            if (!MediaStore.Safe(filename)) return Results.BadRequest();
            var id = ids.Next().ToString(CultureInfo.InvariantCulture);
            var path = $"attachments/{channel}/{id}/{filename}";
            var type = MediaContent.Detect(bytes);
            await store.Write(path, type.StripMetadata(bytes), ctx.RequestAborted);
            return Results.Ok(new { id, channel_id = channel.ToString(), message_id = message.ToString(), content_type = type.Mime, filename, size = bytes.Length, url = policy.Endpoint(ctx) + "/" + path, path, width = type.Width, height = type.Height });
        });
        routes.MapMethods(Object, MediaEndpoints.ReadMethods, (HttpContext ctx, long channel, long attachment, string filename, SpacebarDatabase database) => ReadAttachment(ctx, store, channel, attachment, filename, database));
        routes.MapDelete(Object, async (HttpContext ctx, long channel, long attachment, string filename) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync($"attachments/{channel}/{attachment}/{filename}",ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });
        routes.MapPut(Cloud, (HttpContext ctx, long channel, string batch, string clientId, string filename) => ChangeCloud(ctx, store, channel, $"{channel}/{batch}/{clientId}/{filename}", "put"));
        routes.MapDelete(Cloud, (HttpContext ctx, long channel, string batch, string clientId, string filename) => ChangeCloud(ctx, store, channel, $"{channel}/{batch}/{clientId}/{filename}", "delete"));
        routes.MapPost(Cloud + "/clone_to_message/{message:long}", (HttpContext ctx, long channel, string batch, string clientId, string filename, long message) => {
            // Upstream lets the caller redirect the clone with ?channel_id= and ?attachment_id= (each only when it is digits).
            long target = long.TryParse(ctx.Request.Query["channel_id"], out var requestedChannel) && requestedChannel > 0 ? requestedChannel : channel;
            long destination = long.TryParse(ctx.Request.Query["attachment_id"], out var requestedAttachment) && requestedAttachment > 0 ? requestedAttachment : message;
            return ChangeCloud(ctx, store, channel, $"{channel}/{batch}/{clientId}/{filename}", "clone", message: destination, target: target);
        });
    }

    /// <summary>Read-only aliases under /media (rigel-server src/routes/media.rs), sharing the CDN handler.</summary>
    internal static void MapMedia(RouteGroupBuilder media, MediaStore store)
    {
        media.MapMethods("/attachments/{channel:long}/{attachment:long}/{filename}", MediaEndpoints.ReadMethods, (HttpContext ctx, long channel, long attachment, string filename, SpacebarDatabase database) => ReadAttachment(ctx, store, channel, attachment, filename, database));
    }

    internal static async Task<IResult> ReadAttachment(HttpContext ctx, MediaStore store, long channel, long attachment, string filename, SpacebarDatabase database)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.CanReadAttachment(ctx)) return Results.NotFound();
        var file = await store.OpenAsync($"attachments/{channel}/{attachment}/{filename}",false,ctx.RequestAborted);
        if (file == null)
        {
            await using var db = await database.OpenAsync(ctx.RequestAborted);
            await using var ef = EfMediaReads.Bound(db);
            if (await EfMediaReads.AttachmentMessage(ef, ctx.RequestAborted, attachment, channel, filename) is long message) file = await store.OpenAsync($"attachments/{channel}/{message}/{filename}",false,ctx.RequestAborted);
        }
        // Signed reads keep the CDN's public cache policy (upstream setCacheControl runs before
        // the attachment auth middleware); the signature only gates the origin fetch.
        return await MediaContent.Serve(ctx, file, filename);
    }

    internal static void MapApi(RouteGroupBuilder api, MediaStore store)
    {
        api.MapPost("/channels/{channel:long}/attachments", Reserve);
        api.MapDelete("/channels/{channel:long}/attachments/{**upload}", async (HttpContext ctx, long channel, string upload, SpacebarSessions sessions) => {
            var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization, ctx.RequestAborted);
            if (user == null) return Results.Unauthorized();
            return await ChangeCloud(ctx, store, channel, Uri.UnescapeDataString(upload), "delete", user);
        });
    }

    private sealed record Reservation(string Id, string Filename, int Size, bool? Clip, string? Mime);

    private static async Task<IResult> Reserve(HttpContext ctx, long channel, SpacebarSessions sessions, SpacebarDatabase database, SpacebarSnowflake ids)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return Results.Unauthorized();
        await using var db = await database.OpenAsync(ct);
        if (!await ChannelAccess.HasAsync(db, user.Value, channel, 1UL << 15, ct)) return Results.StatusCode(403);
        var policy = await CdnPolicy.Load(ctx);
        MediaStore.Limit(ctx.Request, 65536);
        var reservations = new List<Reservation>();
        var seen = new HashSet<string>();
        try
        {
            using var body = JsonDocument.Parse(await MediaStore.ReadBounded(ctx.Request.Body, 65536, ct));
            if (!body.RootElement.TryGetProperty("files", out var files) || files.GetArrayLength() is < 1 or > 10) return Results.BadRequest();
            foreach (var file in files.EnumerateArray())
            {
                var id = file.TryGetProperty("id", out var i) ? i.GetString() : "0";
                if (!MediaStore.Safe(id) || !seen.Add(id!) || id!.Length > 64 || !file.TryGetProperty("filename", out var f) || f.GetString() is not { } raw ||
                    !file.TryGetProperty("file_size", out var size) || !size.TryGetInt32(out int n) || n < 0 || n > policy.Max) return Results.BadRequest();
                var name = MediaStore.CleanName(raw);
                if (!MediaStore.Safe(name)) return Results.BadRequest();
                var mime = file.TryGetProperty("original_content_type", out var m) ? m.GetString() : null;
                if (mime?.Length > 255) return Results.BadRequest();
                reservations.Add(new(id, name, n, file.TryGetProperty("is_clip", out var clip) ? clip.GetBoolean() : null, mime));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return Results.BadRequest(); }
        string batch = "CLOUD_" + user + "_" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 128);
        var result = new List<object>();
        await using var tx = db.BeginTransaction();
        await using var ef = EfMediaReads.Bound(db, tx);
        foreach (var file in reservations)
        {
            string path = $"{channel}/{batch}/{file.Id}/{file.Filename}";
            ef.CloudAttachments.Add(new Data.Entities.CloudAttachment
            {
                Id = ids.Next(), UserId = user, ChannelId = channel, UploadFilename = path, UserAttachmentId = file.Id,
                UserFilename = file.Filename, UserFileSize = file.Size, UserOriginalContentType = file.Mime, UserIsClip = file.Clip
            });
            await ef.SaveChangesAsync(ct);
            result.Add(new { id = file.Id, upload_filename = path, upload_url = policy.Endpoint(ctx) + "/attachments/" + path, original_content_type = file.Mime });
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { attachments = result });
    }

    private static async Task<IResult> ChangeCloud(HttpContext ctx, MediaStore store, long channel, string path, string op, long? user = null, long? message = null, long? target = null)
    {
        var parts = path.Split('/');
        if (parts.Length != 4 || parts.Any(p => !MediaStore.Safe(p)) || parts[0] != channel.ToString(CultureInfo.InvariantCulture) || !parts[1].StartsWith("CLOUD_", StringComparison.Ordinal)) return Results.NotFound();
        var ct = ctx.RequestAborted;
        var policy = await CdnPolicy.Load(ctx);
        if (op != "put" && user == null && !policy.Internal(ctx.Request)) return Results.StatusCode(403);
        await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        // Look up the capability *before* reading the body. Recheck under an update lock before publishing it.
        async Task<(long Id, int? Size, bool Complete)?> Find(SqlTransaction? tx)
        {
            // The re-read under the transaction takes an update lock; EF cannot express the hint,
            // so only the unlocked first lookup moves.
            if (tx != null)
            {
                await using var cmd = Command(db, "SELECT id,user_file_size,size FROM dbo.cloud_attachments WITH (UPDLOCK, ROWLOCK) WHERE channel_id=@c AND upload_filename=@p AND user_filename=@f AND user_attachment_id=@a AND (@u IS NULL OR user_id=@u)", tx, ("c",channel), ("p",path), ("f",parts[3]), ("a",parts[2]), ("u",user));
                await using var r = await cmd.ExecuteReaderAsync(ct);
                return await r.ReadAsync(ct) ? (r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt32(1), !r.IsDBNull(2)) : null;
            }
            await using var ef = EfMediaReads.Bound(db);
            return await EfMediaReads.CloudAttachment(ef, ct, channel, path, parts[3], parts[2], user);
        }
        byte[]? bytes = null;
        if (op == "put")
        {
            var reservation = await Find(null);
            if (reservation == null) return Results.NotFound();
            int max = Math.Clamp(reservation.Value.Size ?? policy.Max, 0, policy.Max);
            MediaStore.Limit(ctx.Request, max);
            bytes = await MediaStore.ReadBounded(ctx.Request.Body, max, ct);
            if (reservation.Value.Size is int expected && expected != bytes.Length) return Results.BadRequest(new { message = "Upload size differs from reservation." });
        }
        await using var tx = db.BeginTransaction();
        var row = await Find(tx);
        if (row == null) return Results.NotFound();
        string key = "attachments/" + path;
        if (op == "put")
        {
            var info = MediaContent.Detect(bytes);
            var clean = info.StripMetadata(bytes!);
            if (row.Value.Complete)
            {
                await using var previous = await store.OpenAsync(key,false,ct);
                if (previous == null || previous.Length != clean.Length || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(previous,ct), SHA256.HashData(clean))) return Results.Conflict();
                return Results.Ok();
            }
            await store.Write(key, clean, ct);
            await using var ef = EfMediaReads.Bound(db, tx);
            await EfMediaReads.CompleteCloudAttachment(ef, ct, row.Value.Id, bytes!.Length, info.Mime, info.Width, info.Height);
        }
        else if (op == "clone")
        {
            if (!row.Value.Complete || message is null or <= 0) return Results.NotFound();
            var destination = $"attachments/{target ?? channel}/{message}/{parts[3]}";
            if (!await store.CloneAsync(key,destination,ct)) return Results.NotFound();
            await tx.CommitAsync(ct);
            return Results.Ok(new { success = true, new_path = destination });
        }
        else
        {
            await using var ef = EfMediaReads.Bound(db, tx);
            await EfMediaReads.DeleteCloudAttachment(ef, ct, row.Value.Id);
            // A transient remote delete failure must leave the reservation available for a retry.
            await store.DeleteAsync(key,ct);
        }
        await tx.CommitAsync(ct);
        return op == "delete" ? Results.Ok(new { success = true }) : Results.Ok();
    }

    internal static SqlCommand Command(SqlConnection connection, string sql, SqlTransaction? tx, params (string Key, object? Value)[] args)
    {
        var cmd = new SqlCommand(sql, connection, tx);
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue("@" + key, value ?? DBNull.Value);
        return cmd;
    }
}

internal static class CloudUploads
{
    // Same visibility rule as AttachmentIndex: unpublished cloud reservations and ephemeral
    // messages are not refreshed.
    private const string Visible = "FROM dbo.attachments a JOIN dbo.messages m ON m.id=a.message_id AND m.channel_id=a.channel_id WHERE (m.flags & 64)=0";

    public static void Map(WebApplication app)
    {
        var store = new MediaStore(app.Configuration, app.Environment.ContentRootPath);
        app.Lifetime.ApplicationStopped.Register(store.Shutdown);

        // docs: DELETE /attachments/{cloud_attachment.upload_filename} (supportsBot) -> 204
        app.MapDelete("/api/attachments/{**upload}", (HttpContext ctx, string upload, SpacebarSessions sessions, SpacebarDatabase database) =>
                DeleteUpload(ctx, upload, sessions, database, store))
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // docs: POST /attachments/refresh-urls (supportsBot)
        app.MapPost("/api/attachments/refresh-urls", RefreshUrls)
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // docs: POST /users/@me/gravity-attachments
        app.MapGet("/api/users/@me/gravity-attachments", () => Results.Json(Array.Empty<object>()))
            .AddEndpointFilter(InstanceEndpoints.RequireSession);
        app.MapPost("/api/users/@me/gravity-attachments", (HttpContext ctx, SpacebarSessions sessions, SpacebarDatabase database, SpacebarSnowflake ids) =>
                Reserve(ctx, null, sessions, database, ids))
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // Channel-less cloud upload target, under the same prefixes as the CDN cloud route.
        foreach (var prefix in new[] { "", "/cdn" })
            app.MapPut(prefix + "/attachments/{batch}/{clientId}/{filename}", (HttpContext ctx, string batch, string clientId, string filename, SpacebarDatabase database) =>
                    PutUpload(ctx, batch, clientId, filename, database, store))
                .AddEndpointFilter(MediaEndpoints.ErrorResult);
    }

    // ------------------------------------------------------------------ reservations

    // POST /guilds/{channel.id}/products/attachments is served by GuildsMissing's hub handler.
    internal static Task<IResult> ReserveForGuild(HttpContext ctx, long guild) =>
        Reserve(ctx, guild, ctx.RequestServices.GetRequiredService<SpacebarSessions>(),
            ctx.RequestServices.GetRequiredService<SpacebarDatabase>(),
            ctx.RequestServices.GetRequiredService<SpacebarSnowflake>());

    private sealed record UploadFile(string Id, string Filename, int Size, bool? Clip, string? Mime);

    private static async Task<IResult> Reserve(HttpContext ctx, long? guild, SpacebarSessions sessions, SpacebarDatabase database, SpacebarSnowflake ids)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return SpacebarHttp.Unauthenticated(ctx.Request);
        await using var db = await database.OpenAsync(ct);
        if (guild is long guildId)
        {
            await using (var exists = MediaAttachments.Command(db, "SELECT 1 FROM dbo.guilds WHERE id=@g", null, ("g", guildId)))
                if (await exists.ExecuteScalarAsync(ct) is null) return Results.NotFound(new { code = 10004, message = "Unknown Guild" });
            var authority = await ChannelAccess.GuildAsync(new GuildStore(db, null, ct), user.Value, guildId);
            if (authority == null) return Results.NotFound(new { code = 10007, message = "Unknown Member" });
            if ((authority.Bits & GuildPerm.Guild) == 0) return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        }
        var policy = await CdnPolicy.Load(ctx);
        var files = await ReadFiles(ctx, policy, ct);
        if (files == null) return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(ctx.Request) });
        string batch = "CLOUD_" + user.Value.ToString(CultureInfo.InvariantCulture) + "_" +
            RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 128);
        var attachments = new List<object>();
        await using var tx = db.BeginTransaction();
        await using var ef = EfMediaReads.Bound(db, tx);
        foreach (var file in files)
        {
            string path = $"{batch}/{file.Id}/{file.Filename}";
            ef.CloudAttachments.Add(new CloudAttachment {
                Id = ids.Next(), UserId = user, ChannelId = null, UploadFilename = path, UserAttachmentId = file.Id,
                UserFilename = file.Filename, UserFileSize = file.Size, UserOriginalContentType = file.Mime, UserIsClip = file.Clip,
            });
            await ef.SaveChangesAsync(ct);
            attachments.Add(new { id = file.Id, upload_url = policy.Endpoint(ctx) + "/attachments/" + path, upload_filename = path });
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { attachments });
    }

    // Upload Attachment Object: files is 1-10, every entry has filename + file_size; id, is_clip and
    // original_content_type are optional.
    private static async Task<List<UploadFile>?> ReadFiles(HttpContext ctx, CdnPolicy policy, CancellationToken ct)
    {
        MediaStore.Limit(ctx.Request, 65536);
        try
        {
            using var body = JsonDocument.Parse(await MediaStore.ReadBounded(ctx.Request.Body, 65536, ct));
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("files", out var files) ||
                files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > 10) return null;
            var result = new List<UploadFile>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object) return null;
                var id = file.TryGetProperty("id", out var idValue) ? idValue.GetString() : "0";
                if (id == null || !MediaStore.Safe(id) || id.Length > 64 || !seen.Add(id)) return null;
                if (!file.TryGetProperty("filename", out var nameValue) || nameValue.GetString() is not { } raw) return null;
                var name = MediaStore.CleanName(raw);
                if (!MediaStore.Safe(name)) return null;
                if (!file.TryGetProperty("file_size", out var sizeValue) || !sizeValue.TryGetInt32(out int size) || size < 0 || size > policy.Max) return null;
                string? mime = file.TryGetProperty("original_content_type", out var mimeValue) ? mimeValue.GetString() : null;
                if (mime?.Length > 255) return null;
                bool? clip = file.TryGetProperty("is_clip", out var clipValue) && clipValue.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? clipValue.GetBoolean() : null;
                result.Add(new(id, name, size, clip, mime));
            }
            return result;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // ------------------------------------------------------------------ channel-less PUT

    private static async Task<IResult> PutUpload(HttpContext ctx, string batch, string clientId, string filename, SpacebarDatabase database, MediaStore store)
    {
        var ct = ctx.RequestAborted;
        if (!batch.StartsWith("CLOUD_", StringComparison.Ordinal) || !MediaStore.Safe(batch) || !MediaStore.Safe(clientId) || !MediaStore.Safe(filename))
            return Results.NotFound();
        var segments = batch.Split('_');
        if (segments.Length != 3 || !long.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out long owner) || owner <= 0)
            return Results.NotFound();
        string path = $"{batch}/{clientId}/{filename}";
        var policy = await CdnPolicy.Load(ctx);
        await using var db = await database.OpenAsync(ct);
        (long Id, int? Size, bool Complete)? reservation;
        await using (var lookup = MediaAttachments.Command(db,
            "SELECT id,user_file_size,size FROM dbo.cloud_attachments WHERE upload_filename=@p AND user_id=@u AND user_filename=@f AND user_attachment_id=@a",
            null, ("p", path), ("u", owner), ("f", filename), ("a", clientId)))
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
            reservation = await reader.ReadAsync(ct)
                ? (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), !reader.IsDBNull(2))
                : null;
        if (reservation == null) return Results.NotFound();
        if (reservation.Value.Complete) return Results.Conflict();
        int max = Math.Clamp(reservation.Value.Size ?? policy.Max, 0, policy.Max);
        MediaStore.Limit(ctx.Request, max);
        var bytes = await MediaStore.ReadBounded(ctx.Request.Body, max, ct);
        if (reservation.Value.Size is int expected && expected != bytes.Length)
            return Results.BadRequest(new { message = "Upload size differs from reservation." });
        var info = MediaContent.Detect(bytes);
        await using var tx = db.BeginTransaction();
        // Recheck under an update lock so two uploads cannot both publish.
        await using (var check = MediaAttachments.Command(db, "SELECT size FROM dbo.cloud_attachments WITH (UPDLOCK, ROWLOCK) WHERE id=@id", tx, ("id", reservation.Value.Id)))
        {
            var current = await check.ExecuteScalarAsync(ct);
            if (current is null) return Results.NotFound();
            if (current is int) return Results.Conflict();
        }
        await store.Write("attachments/" + path, info.StripMetadata(bytes), ct);
        await using (var update = MediaAttachments.Command(db,
            "UPDATE dbo.cloud_attachments SET size=@s,content_type=@m,width=@w,height=@h WHERE id=@id", tx,
            ("s", bytes.Length), ("m", info.Mime), ("w", info.Width), ("h", info.Height), ("id", reservation.Value.Id)))
            await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok();
    }

    // ------------------------------------------------------------------ DELETE /attachments/{upload_filename}

    private static async Task<IResult> DeleteUpload(HttpContext ctx, string upload, SpacebarSessions sessions, SpacebarDatabase database, MediaStore store)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return SpacebarHttp.Unauthenticated(ctx.Request);
        string path;
        try { path = Uri.UnescapeDataString(upload); }
        catch (UriFormatException) { return UnknownAttachment(); }
        var parts = path.Split('/');
        if (parts.Length is < 2 or > 4 || parts.Any(part => !MediaStore.Safe(part))) return UnknownAttachment();
        var policy = await CdnPolicy.Load(ctx);
        bool internalRequest = policy.Internal(ctx.Request);
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        long id;
        await using (var find = MediaAttachments.Command(db,
            "SELECT TOP(1) id FROM dbo.cloud_attachments WITH (UPDLOCK, ROWLOCK) WHERE upload_filename=@p" + (internalRequest ? "" : " AND user_id=@u"),
            tx, ("p", path), ("u", user)))
        {
            if (await find.ExecuteScalarAsync(ct) is not long found) return UnknownAttachment();
            id = found;
        }
        await store.DeleteAsync("attachments/" + path, ct);
        await using (var delete = MediaAttachments.Command(db, "DELETE FROM dbo.cloud_attachments WHERE id=@id", tx, ("id", id)))
            await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static IResult UnknownAttachment() => Results.NotFound(new { code = 10005, message = "Unknown Attachment" });

    // ------------------------------------------------------------------ refresh-urls

    private static async Task<IResult> RefreshUrls(HttpContext ctx, SpacebarSessions sessions, SpacebarDatabase database)
    {
        var ct = ctx.RequestAborted;
        var user = await sessions.FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return SpacebarHttp.Unauthenticated(ctx.Request);
        MediaStore.Limit(ctx.Request, 65536);
        string[] urls;
        try
        {
            using var doc = JsonDocument.Parse(await MediaStore.ReadBounded(ctx.Request.Body, 65536, ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("attachment_urls", out var list) || list.ValueKind != JsonValueKind.Array)
                return InvalidRefreshBody(ctx);
            var parsed = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text || text.Length > 2048) return InvalidRefreshBody(ctx);
                parsed.Add(text);
            }
            if (parsed.Count is < 1 or > 50) return InvalidRefreshBody(ctx);
            urls = parsed.ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return InvalidRefreshBody(ctx); }
        var policy = await CdnPolicy.Load(ctx, forSigning: true);
        var cdn = new Uri(policy.Endpoint(ctx));
        var prefix = cdn.AbsolutePath.TrimEnd('/') + "/attachments/";
        var refreshed = new List<object>();
        await using var db = await database.OpenAsync(ct);
        var checkedChannels = new HashSet<long>();
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != cdn.Scheme || uri.Authority != cdn.Authority ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
                return InvalidRefreshBody(ctx);
            var p = uri.AbsolutePath[prefix.Length..].Split('/');
            if (p.Length != 3 || !MediaStore.Id(p[0]) || !MediaStore.Id(p[1]) || !MediaStore.Safe(p[2])) return Results.BadRequest();
            long channel = long.Parse(p[0], CultureInfo.InvariantCulture), id = long.Parse(p[1], CultureInfo.InvariantCulture);
            if (checkedChannels.Add(channel) && !await ChannelAccess.HasAsync(db, user.Value, channel, 1UL << 16, ct)) return Results.NotFound();
            await using var cmd = MediaAttachments.Command(db,
                "SELECT a.filename " + Visible + " AND a.id=@id AND a.channel_id=@ch AND a.filename=@f", null, ("id", id), ("ch", channel), ("f", p[2]));
            if (await cmd.ExecuteScalarAsync(ct) as string != p[2]) return Results.NotFound();
            var signed = policy.Sign(ctx, uri.GetLeftPart(UriPartial.Path));
            // Refreshed Attachment Structure: original is the provided URL, refreshed keeps any
            // non-signature query parameters the caller sent.
            var keep = PreservedQuery(uri.Query);
            if (keep.Length > 0) signed += "&" + keep;
            refreshed.Add(new { original = url, refreshed = signed });
        }
        return Results.Ok(new { refreshed_urls = refreshed });
    }

    private static string PreservedQuery(string query)
    {
        if (query.Length <= 1) return "";
        var kept = new List<string>();
        foreach (var pair in query[1..].Split('&'))
        {
            if (pair.Length == 0) continue;
            var key = pair.Split('=', 2)[0];
            if (key is "ex" or "is" or "hm") continue;
            kept.Add(pair);
        }
        return string.Join("&", kept);
    }

    private static IResult InvalidRefreshBody(HttpContext ctx) =>
        Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(ctx.Request) });

    }
