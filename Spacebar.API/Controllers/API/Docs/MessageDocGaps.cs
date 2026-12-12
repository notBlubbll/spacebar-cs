// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/message.mdx
// (https://docs.discord.food/resources/message, discord-userdoccers master).
//
// Of the RouteHeader blocks on that page, these had no registration at all:
//   POST   /users/{user.id}/messages                     Create DM Message
//   PATCH  /users/{user.id}/messages/{message.id}        Edit DM Message
//   DELETE /users/{user.id}/messages/{message.id}        Delete DM Message
//   POST   /channels/{channel.id}/messages/{message.id}/hide-guild-feed   Hide Message from Guild Feed
//   DELETE /channels/{channel.id}/messages/{message.id}/hide-guild-feed   Unhide Message from Guild Feed
//   GET    /channels/{channel.id}/summaries              List Conversation Summaries
//   DELETE /channels/{channel.id}/summaries/{summary.id} Delete Conversation Summary
//   GET    /partner-sdk/users/@me/channels               List User Message Summaries
//   POST   /unfurler/unfurl                              Unfurl Embed
// The DM verbs resolve the one-to-one DM with {user.id} and then reuse the native
// Create/Edit/Delete Message pipeline, so permissions, automod, gateway dispatch and the
// message projection stay identical to their /channels twins. hide-guild-feed toggles the
// documented GUILD_FEED_HIDDEN message flag (1 << 9) and fires MESSAGE_UPDATE.
//
// Wrong-shaped routes re-registered with Order = -1 (the documented shape wins; the shared
// controllers are owned by other slices and are not edited):
//   POST /unfurler/embed-urls                  was the generic "[]" default -> {embeds:[...]}
//   GET  /channels/{channel.id}/media-post-preview  was a message preview -> {media:{...}}
//   GET  /channels/{channel.id}/messages/pins  and the deprecated /pins alias included the
//                                             reactions key; the page documents it removed
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static class MessageDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // ---- routes with no native registration -------------------------------------------
        app.MapMethods("/api/users/{userId:long}/messages", [HttpMethods.Post],
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocCreateDmEntry);
        app.MapMethods("/api/users/{userId:long}/messages/{messageId:long}", [HttpMethods.Patch],
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocEditDmEntry);
        app.MapMethods("/api/users/{userId:long}/messages/{messageId:long}", [HttpMethods.Delete],
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocDeleteDmEntry);
        app.MapMethods("/api/channels/{channelId:long}/messages/{messageId:long}/hide-guild-feed", [HttpMethods.Post, HttpMethods.Delete],
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocGuildFeedEntry);
        app.MapGet("/api/channels/{channelId:long}/summaries",
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocListSummariesEntry);
        app.MapDelete("/api/channels/{channelId:long}/summaries/{summaryId:long}",
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocDeleteSummaryEntry);
        app.MapGet("/api/partner-sdk/users/@me/channels",
            (Func<HttpContext, Task<IResult>>)ChatEndpoints.MessageDocUserMessageSummariesEntry);

        // ---- documented-shape overrides ---------------------------------------------------
        Override(app, "POST", "/api/unfurler/unfurl", Unfurl);
        Override(app, "POST", "/api/unfurler/embed-urls", EmbedUrls);
        Override(app, "GET", "/api/channels/{channelId:long}/media-post-preview", ChatEndpoints.MessageDocMediaPostPreviewEntry);
        Override(app, "GET", "/api/channels/{channelId:long}/messages/pins", ChatEndpoints.MessageDocListPinsEntry);
        Override(app, "GET", "/api/channels/{channelId:long}/pins", ChatEndpoints.MessageDocListPinsEntry);
    }

    // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
    private static void Override(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], handler).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });

    private static IResult InvalidBody() =>
        Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400);

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    // ---- POST /unfurler/unfurl --------------------------------------------------------------
    // message.mdx: debug information about an embed for one URL:
    // { response?, error?, context_errors, embeds? }. The raw origin response (headers/body) is
    // not echoed: this instance only exposes the parsed embeds through its preview pipeline.
    private static async Task<IResult> Unfurl(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        JsonObject body;
        try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return InvalidBody(); }
        var policy = await PreviewPolicy.LoadAsync(
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestServices.GetRequiredService<SpacebarDatabase>(), http.RequestAborted);
        if (!policy.Enabled)
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "Previews are disabled on this instance" });
        var target = policy.Target(body["url"]?.ToString());
        if (target is null)
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "The URL is not an allowed preview origin" });
        using var client = new PublicPreviewHttp(policy);
        try
        {
            var card = await new PreviewGenerator(policy, client).Generate(target, http.RequestAborted);
            return Results.Json(new { context_errors = Array.Empty<string>(), embeds = card is null ? new JsonArray() : new JsonArray(card) });
        }
        catch (PreviewFailure failure)
        {
            return Results.Json(new { context_errors = Array.Empty<string>(), error = $"Origin request failed with status {failure.Status}" });
        }
        catch (HttpRequestException)
        {
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "Origin request failed" });
        }
    }

    // ---- POST /unfurler/embed-urls ----------------------------------------------------------
    // message.mdx: { embeds: [...] } for up to 4 URLs. The generic missing-routes default used
    // to answer a bare [] here; that is not the documented document.
    private static async Task<IResult> EmbedUrls(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        JsonObject body;
        try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return InvalidBody(); }
        if (body["urls"] is not JsonArray urls || urls.Count > 4)
            return Results.Json(new { code = 50035, message = "urls must be an array of at most 4 strings" }, statusCode: 400);
        var policy = await PreviewPolicy.LoadAsync(
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestServices.GetRequiredService<SpacebarDatabase>(), http.RequestAborted);
        var embeds = new JsonArray();
        if (policy.Enabled)
        {
            using var client = new PublicPreviewHttp(policy);
            var generator = new PreviewGenerator(policy, client);
            foreach (var item in urls)
            {
                var target = policy.Target(item?.ToString());
                if (target is null) continue;
                try { if (await generator.Generate(target, http.RequestAborted) is JsonObject card) embeds.Add(card); }
                catch (PreviewFailure) { }
                catch (HttpRequestException) { }
            }
        }
        return Results.Json(new { embeds });
    }
}

public static partial class ChatEndpoints
{
    private const int GuildFeedHidden = 1 << 9; // message.mdx Message Flags: GUILD_FEED_HIDDEN

    internal static Task<IResult> MessageDocCreateDmEntry(HttpContext http) => Run(http, MessageDocCreateDm);
    internal static Task<IResult> MessageDocEditDmEntry(HttpContext http) => Run(http, MessageDocEditDm);
    internal static Task<IResult> MessageDocDeleteDmEntry(HttpContext http) => Run(http, MessageDocDeleteDm);
    internal static Task<IResult> MessageDocGuildFeedEntry(HttpContext http) => Run(http, MessageDocGuildFeed);
    internal static Task<IResult> MessageDocListSummariesEntry(HttpContext http) => Run(http, MessageDocListSummaries);
    internal static Task<IResult> MessageDocDeleteSummaryEntry(HttpContext http) => Run(http, MessageDocDeleteSummary);
    internal static Task<IResult> MessageDocUserMessageSummariesEntry(HttpContext http) => Run(http, MessageDocUserMessageSummaries);
    internal static Task<IResult> MessageDocMediaPostPreviewEntry(HttpContext http) => Run(http, MessageDocMediaPostPreview);
    internal static Task<IResult> MessageDocListPinsEntry(HttpContext http) => Run(http, MessageDocListPins);

    // The DM channel between the caller and {user.id}: both are recipients and a one-to-one DM
    // has exactly two (one for a note-to-self). Same lookup as GET /users/{user.id}/messages.
    private static async Task<long?> MessageDocDmChannel(Request r, long other)
    {
        int expected = other == r.User ? 1 : 2;
        await using var ef = EfChatReads.Bound(r.Db);
        return await ef.Channels
            .Where(c => c.GuildId == null && c.Type == 1
                && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == other)
                && ef.Recipients.Any(rc => rc.ChannelId == c.Id && rc.UserId == r.User)
                && ef.Recipients.Count(rc => rc.ChannelId == c.Id) == expected)
            .OrderBy(c => c.Id).Select(c => (long?)c.Id).FirstOrDefaultAsync(r.Ct);
    }

    // ---- POST /users/{user.id}/messages -----------------------------------------------------
    private static async Task<IResult> MessageDocCreateDm(Request r)
    {
        long target = r.RouteId("userId");
        await using (var users = EfChatReads.Bound(r.Db))
            if (!await users.Users.AsNoTracking().AnyAsync(u => u.Id == target, r.Ct))
                throw new ChatError(404, 10013, "Unknown user");
        long channel = await MessageDocDmChannel(r, target) ?? throw new ChatError(404, 10003, "Unknown channel");
        r.Http.Request.RouteValues["channelId"] = Id(channel);
        return await SendMessage(r);
    }

    // ---- PATCH /users/{user.id}/messages/{message.id} ---------------------------------------
    private static async Task<IResult> MessageDocEditDm(Request r)
    {
        long target = r.RouteId("userId");
        long channel = await MessageDocDmChannel(r, target) ?? throw MissingMessage();
        await using (var check = EfChatReads.Bound(r.Db))
            if (!await check.Messages.AsNoTracking().AnyAsync(m => m.Id == r.MessageId && m.ChannelId == channel, r.Ct))
                throw MissingMessage();
        r.Http.Request.RouteValues["channelId"] = Id(channel);
        return await EditMessage(r);
    }

    // ---- DELETE /users/{user.id}/messages/{message.id} --------------------------------------
    private static async Task<IResult> MessageDocDeleteDm(Request r)
    {
        long target = r.RouteId("userId");
        long channel = await MessageDocDmChannel(r, target) ?? throw MissingMessage();
        await using (var check = EfChatReads.Bound(r.Db))
            if (!await check.Messages.AsNoTracking().AnyAsync(m => m.Id == r.MessageId && m.ChannelId == channel, r.Ct))
                throw MissingMessage();
        r.Http.Request.RouteValues["channelId"] = Id(channel);
        return await DeleteMessages(r);
    }

    // ---- POST/DELETE /channels/{channel.id}/messages/{message.id}/hide-guild-feed ------------
    // message.mdx only documents the side effects (204 + MESSAGE_UPDATE); the flag it toggles is
    // GUILD_FEED_HIDDEN. Hiding someone else's message needs MANAGE_MESSAGES, like delete.
    private static async Task<IResult> MessageDocGuildFeed(Request r)
    {
        var ch = await r.GetChannel();
        bool hide = r.Method == "POST";
        var message = await OneMessage(r, ch.Id, r.MessageId, false);
        if (message["author"]?["id"]?.ToString() != Id(r.User)) await r.Require(ch, Manage);
        int flags = Integer(message, "flags");
        int updated = hide ? flags | GuildFeedHidden : flags & ~GuildFeedHidden;
        if (updated != flags)
        {
            await r.Execute("UPDATE dbo.messages SET flags=@f WHERE id=@m AND channel_id=@c",
                ("@f", updated), ("@m", r.MessageId), ("@c", ch.Id));
            r.Notify(ch, "MESSAGE_UPDATE", await OneMessage(r, ch.Id, r.MessageId, false), true);
        }
        return Results.NoContent();
    }

    // ---- GET /channels/{channel.id}/summaries -----------------------------------------------
    // No summary store exists on this server (conversation summaries are Discord LLM output),
    // so the honest answer is an empty documented envelope after the permission check.
    private static async Task<IResult> MessageDocListSummaries(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch, History);
        return Results.Json(new { summaries = Array.Empty<object>() });
    }

    // ---- DELETE /channels/{channel.id}/summaries/{summary.id} -------------------------------
    private static async Task<IResult> MessageDocDeleteSummary(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch, Manage);
        _ = r.RouteId("summaryId");
        throw new ChatError(404, 10008, "Unknown Summary");
    }

    // ---- GET /partner-sdk/users/@me/channels ------------------------------------------------
    // message.mdx User Message Summary Structure: { user_id, last_message_id } per DM channel.
    private static async Task<IResult> MessageDocUserMessageSummaries(Request r)
    {
        var rows = await r.Rows("""
            SELECT other.user_id,
              COALESCE(c.last_message_id,(SELECT MAX(m.id) FROM dbo.messages m WHERE m.channel_id=c.id)) last_message_id
            FROM dbo.channels c
            JOIN dbo.recipients mine ON mine.channel_id=c.id AND mine.user_id=@u
            JOIN dbo.recipients other ON other.channel_id=c.id AND other.user_id<>@u
            WHERE c.guild_id IS NULL AND c.type=1
            ORDER BY c.id
            """, row => new
            {
                user_id = Id(row.GetInt64(0)),
                last_message_id = row.IsDBNull(1) ? null : Id(row.GetInt64(1))
            }, ("@u", r.User));
        return Results.Json(rows.Where(x => x.last_message_id != null));
    }

    // ---- GET /channels/{channel.id}/media-post-preview --------------------------------------
    // message.mdx Media Preview Structure. The post is a thread whose starter message shares
    // the thread id and lives in the media channel (parent). Paywall and discoverability gates
    // are not modelled (the instance has no role-subscription paywall); VIEW_CHANNEL is.
    private static async Task<IResult> MessageDocMediaPostPreview(Request r)
    {
        var ch = await r.GetChannel();
        var channel = (await r.Rows("SELECT id,guild_id,parent_id,name,type FROM dbo.channels WHERE id=@c",
            row => new { Id = row.GetInt64(0), Guild = Long(row, 1), Parent = Long(row, 2), Name = Str(row, 3), Type = Convert.ToInt32(row.GetValue(4)) },
            ("@c", ch.Id))).SingleOrDefault();
        if (channel is null) throw new ChatError(404, 10003, "Unknown channel");
        bool thread = channel.Type is 10 or 11 or 12;
        long parent = thread && channel.Parent is long p ? p : channel.Id;
        long messageId = thread ? channel.Id
            : await r.Scalar("SELECT MAX(id) FROM dbo.messages WHERE channel_id=@c", ("@c", channel.Id)) is object latest
                ? Convert.ToInt64(latest, CultureInfo.InvariantCulture) : 0;
        string? author = null, content = null, embeds = null;
        if (messageId != 0)
        {
            var message = (await r.Rows("SELECT author_id,content,embeds FROM dbo.messages WHERE id=@m AND channel_id=@c",
                row => new { Author = Long(row, 0), Content = Str(row, 1), Embeds = Str(row, 2) },
                ("@m", messageId), ("@c", thread ? parent : channel.Id))).SingleOrDefault();
            if (message != null) { author = message.Author?.ToString(CultureInfo.InvariantCulture); content = message.Content; embeds = message.Embeds; }
        }
        JsonObject? thumbnail = null;
        bool hasMedia = false;
        if (messageId != 0)
        {
            var files = await r.Rows("SELECT id,filename,size,width,height,content_type FROM dbo.attachments WHERE message_id=@m ORDER BY id",
                row => new { Id = row.GetInt64(0), Filename = Str(row, 1), Size = Long(row, 2), Width = Long(row, 3), Height = Long(row, 4), ContentType = Str(row, 5) },
                ("@m", messageId));
            foreach (var file in files)
            {
                bool media = file.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
                    || file.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
                if (!media) continue;
                hasMedia = true;
                if (thumbnail != null || file.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) continue;
                var url = await r.SignMedia($"{r.Cdn}/attachments/{Id(thread ? parent : channel.Id)}/{Id(file.Id)}/{Uri.EscapeDataString(file.Filename ?? "")}");
                thumbnail = new JsonObject { ["id"] = Id(file.Id), ["filename"] = file.Filename, ["content_type"] = file.ContentType };
                if (file.Size is long size) thumbnail["size"] = size;
                if (file.Width is long width) thumbnail["width"] = width;
                if (file.Height is long height) thumbnail["height"] = height;
                thumbnail["url"] = url;
                thumbnail["proxy_url"] = url;
            }
        }
        if (!hasMedia && embeds is { Length: > 0 })
        {
            try
            {
                if (JsonNode.Parse(embeds) is JsonArray cards)
                    hasMedia = cards.OfType<JsonObject>().Any(card =>
                        card["type"]?.ToString() is "image" or "video" or "gifv" || card["image"] != null || card["video"] != null || card["thumbnail"] != null);
            }
            catch (JsonException) { }
        }
        string? guildName = null, guildIcon = null;
        if (channel.Guild is long guild)
        {
            var row = (await r.Rows("SELECT name,icon FROM dbo.guilds WHERE id=@g",
                row => new { Name = Str(row, 0), Icon = Str(row, 1) }, ("@g", guild))).SingleOrDefault();
            guildName = row?.Name;
            guildIcon = row?.Icon;
        }
        return Results.Json(new
        {
            media = new
            {
                guild_id = channel.Guild is long guildId ? Id(guildId) : null,
                guild_name = guildName,
                guild_icon = guildIcon,
                channel_id = Id(ch.Id),
                parent_channel_id = Id(parent),
                message_id = messageId == 0 ? null : Id(messageId),
                author_id = author,
                title = channel.Name ?? "",
                description = content is { Length: > 64 } text ? text[..64] : content ?? "",
                has_media_attachment = hasMedia,
                thumbnail
            }
        });
    }

    // ---- GET /channels/{channel.id}/messages/pins and /pins ---------------------------------
    // Same paging as ChatEndpoints.ListPins, but the documented Message Pin Object message is
    // returned without the reactions key (the old shape kept it).
    private static async Task<IResult> MessageDocListPins(Request r)
    {
        var ch = await r.GetChannel();
        await r.Require(ch, History);
        bool paged = r.Http.Request.Path.Value?.Contains("/messages/pins", StringComparison.OrdinalIgnoreCase) == true;
        int? take = null;
        DateTime? before = null;
        if (paged)
        {
            int limit = 50;
            if (r.Query("limit") is string raw && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed != 0)
                limit = Math.Clamp(parsed, 1, 50);
            if (r.Query("before") is string instant && DateTime.TryParse(instant, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedAt))
                before = parsedAt;
            take = limit + 1;
        }
        var ids = await EfChatReads.PinnedIds(EfChatReads.Context(r.Services), r.Ct, ch.Id, take, before);
        bool hasMore = take != null && ids.Count >= take;
        if (hasMore) ids = ids.Take(take!.Value - 1).ToList();
        var messages = await ForViewer(r, await LoadMessages(r, ids, [ch.Id]));
        foreach (var message in messages) message.Remove("reactions");
        if (paged)
            return Results.Json(new { items = messages.Select(m => new { message = m, pinned_at = m["pinned_at"] }), has_more = hasMore });
        return Results.Json(messages);
    }
}
