// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/topics/cloud-uploads (pages/topics/cloud-uploads.mdx)
//   POST   /channels/{channel.id}/attachments               Cloud reservations (Media/MediaAttachments.cs)
//   POST   /guilds/{channel.id}/products/attachments        Cloud reservations for guild products
//   POST   /users/@me/gravity-attachments                   Cloud reservations for Gravity surfaces
//   DELETE /attachments/{cloud_attachment.upload_filename} Deletes an unused upload, 204 empty
//   POST   /attachments/refresh-urls                        {refreshed_urls:[{original,refreshed}]}
//
// The documented delete is global: it names the upload_filename and no channel. MediaAttachments.cs
// only serves the Spacebar-shaped /channels/{channel.id}/attachments/{upload} variant, so this file
// adds the documented route (owner-checked through dbo.cloud_attachments.user_id).
//
// dbo.cloud_attachments.channel_id is nullable with an FK to dbo.channels, and guild/product and
// Gravity uploads have no channel. Their reservations store channel_id NULL and use the upload path
// {batch}/{clientId}/{filename} (batch is still CLOUD_{user}_{random}); MapPut below serves that
// channel-less PUT. Message attachments keep using the channel-scoped path because dbo.attachments
// is reached through a channel.
//
// refresh-urls and the two reservation routes already have handlers elsewhere (AttachmentIndex.cs,
// Extras/MissingClientRoutes.cs, Missing/GuildsMissing.cs) whose shapes do not match the docs. They
// are mapped here with Order -1, which makes the duplicate-template endpoint win without editing
// those files (the same technique CheckpointDocGaps.cs uses).
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class CloudUploadsDocGapsEndpoints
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
        Earlier(app.MapPost("/api/attachments/refresh-urls", RefreshUrls))
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // docs: POST /users/@me/gravity-attachments
        Earlier(app.MapPost("/api/users/@me/gravity-attachments", (HttpContext ctx, SpacebarSessions sessions, SpacebarDatabase database, SpacebarSnowflake ids) =>
                Reserve(ctx, null, sessions, database, ids)))
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // docs: POST /guilds/{channel.id}/products/attachments
        Earlier(app.MapPost("/api/guilds/{id:long}/products/attachments", (HttpContext ctx, long id, SpacebarSessions sessions, SpacebarDatabase database, SpacebarSnowflake ids) =>
                Reserve(ctx, id, sessions, database, ids)))
            .AddEndpointFilter(MediaEndpoints.ErrorResult);

        // Channel-less cloud upload target, under the same prefixes as the CDN cloud route.
        foreach (var prefix in new[] { "", "/cdn" })
            app.MapPut(prefix + "/attachments/{batch}/{clientId}/{filename}", (HttpContext ctx, string batch, string clientId, string filename, SpacebarDatabase database) =>
                    PutUpload(ctx, batch, clientId, filename, database, store))
                .AddEndpointFilter(MediaEndpoints.ErrorResult);
    }

    // ------------------------------------------------------------------ reservations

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

    // ------------------------------------------------------------------ helpers

    // Lower Order wins between endpoints with the same route precedence, so this documented
    // handler replaces an existing same-template one without editing its file.
    private static T Earlier<T>(T builder) where T : IEndpointConventionBuilder
    {
        builder.Add(endpoint => ((Microsoft.AspNetCore.Routing.RouteEndpointBuilder)endpoint).Order = -1);
        return builder;
    }
}
