// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/message.mdx
// (https://docs.discord.food/resources/message, discord-userdoccers master), consolidated
// from Docs/MessageDocGaps.cs.
//
// Of the RouteHeader blocks on that page, these had no registration at all and are mapped
// here from MapChat:
//   POST   /users/{user.id}/messages                     Create DM Message
//   PATCH  /users/{user.id}/messages/{message.id}        Edit DM Message
//   DELETE /users/{user.id}/messages/{message.id}        Delete DM Message
//   POST   /channels/{channel.id}/messages/{message.id}/hide-guild-feed   Hide Message from Guild Feed
//   DELETE /channels/{channel.id}/messages/{message.id}/hide-guild-feed   Unhide Message from Guild Feed
//   GET    /channels/{channel.id}/summaries              List Conversation Summaries
//   DELETE /channels/{channel.id}/summaries/{summary.id} Delete Conversation Summary
//   GET    /partner-sdk/users/@me/channels               List User Message Summaries
//
// The DM verbs resolve the one-to-one DM with {user.id} and then reuse the native
// Create/Edit/Delete Message pipeline, so permissions, automod, gateway dispatch and the
// message projection stay identical to their /channels twins. hide-guild-feed toggles the
// documented GUILD_FEED_HIDDEN message flag (1 << 9) and fires MESSAGE_UPDATE.
//
// Wrong-shaped routes re-registered with the documented shape:
//   GET /channels/{channel.id}/media-post-preview  was a message preview -> {media:{...}}
//   GET /channels/{channel.id}/messages/pins and the deprecated /pins alias included the
//                                                  reactions key; the page documents it removed
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    public static void MapMessageDocs(this WebApplication app)
    {
        app.MapMethods("/api/users/{userId:long}/messages", [HttpMethods.Post],
            (Func<HttpContext, Task<IResult>>)MessageDocCreateDmEntry);
        app.MapMethods("/api/users/{userId:long}/messages/{messageId:long}", [HttpMethods.Patch],
            (Func<HttpContext, Task<IResult>>)MessageDocEditDmEntry);
        app.MapMethods("/api/users/{userId:long}/messages/{messageId:long}", [HttpMethods.Delete],
            (Func<HttpContext, Task<IResult>>)MessageDocDeleteDmEntry);
        app.MapMethods("/api/channels/{channelId:long}/messages/{messageId:long}/hide-guild-feed", [HttpMethods.Post, HttpMethods.Delete],
            (Func<HttpContext, Task<IResult>>)MessageDocGuildFeedEntry);
        app.MapGet("/api/channels/{channelId:long}/summaries",
            (Func<HttpContext, Task<IResult>>)MessageDocListSummariesEntry);
        app.MapDelete("/api/channels/{channelId:long}/summaries/{summaryId:long}",
            (Func<HttpContext, Task<IResult>>)MessageDocDeleteSummaryEntry);
        app.MapGet("/api/partner-sdk/users/@me/channels",
            (Func<HttpContext, Task<IResult>>)MessageDocUserMessageSummariesEntry);
        app.MapGet("/api/channels/{channelId:long}/media-post-preview",
            (Func<HttpContext, Task<IResult>>)MessageDocMediaPostPreviewEntry);
    }

    private const int GuildFeedHidden = 1 << 9; // message.mdx Message Flags: GUILD_FEED_HIDDEN

    internal static Task<IResult> MessageDocCreateDmEntry(HttpContext http) => Run(http, MessageDocCreateDm);
    internal static Task<IResult> MessageDocEditDmEntry(HttpContext http) => Run(http, MessageDocEditDm);
    internal static Task<IResult> MessageDocDeleteDmEntry(HttpContext http) => Run(http, MessageDocDeleteDm);
    internal static Task<IResult> MessageDocGuildFeedEntry(HttpContext http) => Run(http, MessageDocGuildFeed);
    internal static Task<IResult> MessageDocListSummariesEntry(HttpContext http) => Run(http, MessageDocListSummaries);
    internal static Task<IResult> MessageDocDeleteSummaryEntry(HttpContext http) => Run(http, MessageDocDeleteSummary);
    internal static Task<IResult> MessageDocUserMessageSummariesEntry(HttpContext http) => Run(http, MessageDocUserMessageSummaries);
    internal static Task<IResult> MessageDocMediaPostPreviewEntry(HttpContext http) => Run(http, MessageDocMediaPostPreview);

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
            id = messageId == 0 ? null : Id(messageId),
            channel_id = Id(ch.Id),
            content = content ?? "",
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
}
