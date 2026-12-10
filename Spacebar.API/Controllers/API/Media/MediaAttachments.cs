// SPDX-License-Identifier: AGPL-3.0-or-later
// spacebarchat/server fb69198a src/{api/routes/channels/#channel_id,cdn/routes}/attachments.ts.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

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
        routes.MapMethods(Object, MediaEndpoints.ReadMethods, async (HttpContext ctx, long channel, long attachment, string filename, SpacebarDatabase database) => {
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
        });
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
