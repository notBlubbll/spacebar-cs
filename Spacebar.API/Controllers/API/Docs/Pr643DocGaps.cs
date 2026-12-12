// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for discord-userdoccers PR #643
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/643). The PR changes
// pages/resources/user.mdx (saved messages, bookmarks, scheduled messages) and lib/endpoints.ts
// (scheduled_message -> /resources/user#scheduled-message-structure).
//
// Every RouteHeader of the changed pages is already served:
//   GET    /users/@me/saved-messages                              Chat/SavedMessages.cs
//   GET    /users/@me/saved-messages/bookmarks                    Chat/SavedMessages.cs
//   PUT    /users/@me/saved-messages/{channel.id}/{message.id}    Chat/SavedMessages.cs
//   DELETE /users/@me/saved-messages/{channel.id}/{message.id}    Chat/SavedMessages.cs
//   GET    /users/@me/scheduled-messages                          Chat/ScheduledMessages.cs
//   POST   /users/@me/scheduled-messages                          Chat/ScheduledMessages.cs
//   PATCH  /users/@me/scheduled-messages/{scheduled_message.id}   Chat/ScheduledMessages.cs
//   DELETE /users/@me/scheduled-messages/{scheduled_message.id}   Chat/ScheduledMessages.cs
//   POST   /users/@me/scheduled-messages/{scheduled_message.id}/send  Chat/ScheduledMessages.cs
//
// The routes below are registered a second time with endpoint Order -1 (the same override as
// ApplicationDirectoryDocGaps.cs / EmojiDocGaps.cs): when the route pattern and HTTP method tie,
// the lower Order wins, so these handlers complete the documented shapes without editing the
// controllers that own the earlier registrations. Concretely:
//   * GET saved-messages returned bookmark_ids as JSON numbers; user.mdx types them array[snowflake].
//     save_data.guild_id is documented optional but the shared serializer writes "0" for DMs.
//   * GET/POST/PATCH scheduled-messages returned a legacy {channel_id,content,send_at} object.
//     user.mdx documents {id,user_id,scheduled_message_id,send_at_timestamp,create_args,state,
//     attachment_uploads?,message_preview,scheduled_message}; state 0 is STATE_SCHEDULED in the
//     official client's ScheduledMessageState. The extra create data (flags/message_reference/
//     allowed_mentions/poll/sticker_ids/attachments) is stored in the existing
//     dbo.scheduled_messages.payload column (ScheduledMessage.Payload), not a new migration.
//   * POST .../send answered 204; user.mdx says it returns the sent message object. The override
//     runs the existing handler unchanged and returns the MESSAGE_CREATE event it queued.
// PUT saved-messages' undocumented "source?" body field has no documented behaviour and is ignored,
// like any other unknown body field.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class Pr643DocGapsEndpoints
{
    public static void Map(WebApplication app) => ChatEndpoints.MapPr643DocGaps(app);
}

public static partial class ChatEndpoints
{
    internal static void MapPr643DocGaps(WebApplication app)
    {
        Pr643Override(app, "GET", SavedRoute, Pr643SavedList);
        Pr643Override(app, "GET", SavedRoute + "/bookmarks", Pr643BookmarkPage);
        Pr643Override(app, "GET", ScheduledRoute, Pr643ScheduledList);
        Pr643Override(app, "POST", ScheduledRoute, Pr643ScheduleMessage);
        Pr643Override(app, "PATCH", ScheduledRoute + "/{jobId:long}", Pr643EditScheduled);
        Pr643Override(app, "POST", ScheduledRoute + "/{jobId:long}/send", Pr643SendScheduledNow);
    }

    // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
    private static void Pr643Override(WebApplication app, string method, string pattern, Func<Request, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handler)))
            .Add(builder =>
            {
                if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
            });

    // ---- GET /users/@me/saved-messages -----------------------------------------------------------
    // Same listing as SavedMessages.SavedList; bookmark_ids is projected through Id() so the array
    // holds snowflake strings, and the DM sentinel guild_id "0" is dropped (the field is optional).
    private static async Task<IResult> Pr643SavedList(Request r)
    {
        var ctx = EfChatReads.Context(r.Services);
        if (string.Equals(r.Query("bookmark_ids"), "true", StringComparison.OrdinalIgnoreCase))
        {
            var reminders = (await EfChatReads.ReminderRows(ctx, r.Ct, r.User))
                .Select(s => new SavedRow(s.Id, s.ChannelId, s.MessageId, s.UserId, s.RemindAt, s.CreatedAt)).ToList();
            var bookmarks = await EfChatReads.BookmarkIds(ctx, r.Ct, r.User);
            return Results.Json(new
            {
                reminders = Pr643CleanSaved(await SavedResults(r, reminders)),
                bookmark_ids = bookmarks.Select(Id).ToArray()
            });
        }
        var saved = (await EfChatReads.SavedRows(ctx, r.Ct, r.User))
            .Select(s => new SavedRow(s.Id, s.ChannelId, s.MessageId, s.UserId, s.RemindAt, s.CreatedAt)).ToList();
        return Results.Json(new { results = Pr643CleanSaved(await SavedResults(r, saved)) });
    }

    // ---- GET /users/@me/saved-messages/bookmarks -------------------------------------------------
    private static async Task<IResult> Pr643BookmarkPage(Request r)
    {
        int limit = r.IntegerNumber("limit", 25, 1, 100);
        DateTime? before = r.Query("before") is not { Length: > 0 } raw ? null
            : DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.UtcDateTime : throw new ChatError(400, 50035, "before must be a valid timestamp");
        var rows = (await EfChatReads.BookmarkPage(EfChatReads.Context(r.Services), r.Ct, r.User, limit + 1, before))
            .Select(s => new SavedRow(s.Id, s.ChannelId, s.MessageId, s.UserId, s.RemindAt, s.CreatedAt)).ToList();
        return Results.Json(new { results = Pr643CleanSaved(await SavedResults(r, rows.Take(limit).ToList())), has_more = rows.Count > limit });
    }

    private static List<JsonObject> Pr643CleanSaved(List<JsonObject> results)
    {
        // user.mdx marks save_data.guild_id optional; SavedResults writes Id(guild ?? 0).
        foreach (var result in results)
            if (result["save_data"] is JsonObject save && save["guild_id"]?.ToString() == "0") save.Remove("guild_id");
        return results;
    }

    // ---- scheduled message structure ------------------------------------------------------------
    // user.mdx#scheduled-message-structure. dbo.scheduled_messages already carries payload/state
    // (Sql/0073_schema_gap_closure.sql, ScheduledMessage.Payload/State), so the documented create
    // data and state round-trip without a migration.
    private sealed record Pr643Message(long Id, long Channel, long User, string Content, DateTime SendAt);
    private sealed record Pr643Scheduled(Pr643Message Message, JsonObject Payload, short State);

    private static async Task<List<Pr643Scheduled>> Pr643ScheduledRows(Request r, long? id)
    {
        await using var ctx = EfChatReads.Bound(r.Db);
        var query = ctx.ScheduledMessages.AsNoTracking().Where(s => s.UserId == r.User);
        if (id is long only) query = query.Where(s => s.Id == only);
        var rows = await query.OrderBy(s => s.SendAt)
            .Select(s => new { s.Id, s.ChannelId, s.UserId, s.Content, s.SendAt, s.Payload, s.State })
            .ToListAsync(r.Ct);
        return rows.Select(s => new Pr643Scheduled(
            new Pr643Message(s.Id, s.ChannelId, s.UserId, s.Content, s.SendAt), Pr643ParsePayload(s.Payload), s.State)).ToList();
    }

    private static JsonObject Pr643ParsePayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return new JsonObject();
        try { return JsonNode.Parse(payload) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static JsonObject Pr643CreateArgs(Pr643Message message, JsonObject payload) => new()
    {
        ["channel_id"] = Id(message.Channel),
        ["content"] = message.Content,
        ["type"] = payload["type"]?.DeepClone() ?? JsonValue.Create(0),
        ["flags"] = payload["flags"]?.DeepClone() ?? JsonValue.Create(0),
        ["message_reference"] = payload["message_reference"]?.DeepClone(),
        ["allowed_mentions"] = payload["allowed_mentions"]?.DeepClone(),
        ["poll"] = payload["poll"]?.DeepClone(),
        ["sticker_ids"] = payload["sticker_ids"]?.DeepClone() ?? new JsonArray(),
        ["forward_only"] = payload["forward_only"]?.DeepClone()
    };

    private static async Task<JsonObject> Pr643ScheduledDoc(Request r, Pr643Scheduled entry)
    {
        var message = entry.Message;
        var args = Pr643CreateArgs(message, entry.Payload);
        return new JsonObject
        {
            ["id"] = Id(message.Id),
            ["user_id"] = Id(message.User),
            ["scheduled_message_id"] = Id(message.Id),
            ["send_at_timestamp"] = UtcIso(message.SendAt),
            ["create_args"] = args.DeepClone(),
            // ScheduledMessageState.STATE_SCHEDULED (the client's module 551640) is 0.
            ["state"] = (int)entry.State,
            ["attachment_uploads"] = Pr643Uploads(entry.Payload["attachments"]),
            ["message_preview"] = await Pr643MessagePreview(r, message, args),
            ["scheduled_message"] = args
        };
    }

    // attachment_uploads (user.mdx): filename/uploaded_filename/description/title per uploaded file.
    private static JsonArray Pr643Uploads(JsonNode? attachments) => new(
        ((attachments as JsonArray) ?? new JsonArray()).OfType<JsonObject>().Select(a => (JsonNode)new JsonObject
        {
            ["filename"] = a["filename"]?.DeepClone(),
            ["uploaded_filename"] = a["uploaded_filename"]?.DeepClone(),
            ["description"] = a["description"]?.DeepClone(),
            ["title"] = a["title"]?.DeepClone()
        }).ToArray());

    private static async Task<JsonObject> Pr643MessagePreview(Request r, Pr643Message message, JsonObject args) => new()
    {
        ["id"] = Id(message.Id),
        ["channel_id"] = Id(message.Channel),
        ["author"] = await r.Pr643Author(),
        ["content"] = message.Content,
        ["timestamp"] = UtcIso(message.SendAt),
        ["edited_timestamp"] = null,
        ["tts"] = false,
        ["mention_everyone"] = false,
        ["mentions"] = new JsonArray(),
        ["mention_roles"] = new JsonArray(),
        ["attachments"] = new JsonArray(),
        ["embeds"] = new JsonArray(),
        ["pinned"] = false,
        ["type"] = args["type"]?.DeepClone() ?? JsonValue.Create(0),
        ["flags"] = args["flags"]?.DeepClone() ?? JsonValue.Create(0)
    };

    // ---- GET /users/@me/scheduled-messages -------------------------------------------------------
    private static async Task<IResult> Pr643ScheduledList(Request r)
    {
        var entries = await Pr643ScheduledRows(r, null);
        var list = new List<JsonObject>(entries.Count);
        foreach (var entry in entries) list.Add(await Pr643ScheduledDoc(r, entry));
        return Results.Json(list);
    }

    // ---- POST /users/@me/scheduled-messages ------------------------------------------------------
    // Same validation and limits as ScheduledMessages.ScheduleMessage; additionally records the
    // documented create data in payload so GET/PATCH can return it.
    private static async Task<IResult> Pr643ScheduleMessage(Request r)
    {
        var body = await r.Body();
        string rawChannel = Text(body, "channel_id") ?? throw new ChatError(400, 50035, "channel_id is required");
        var channel = await r.FindChannel(Snowflake(rawChannel, "channel_id")) ?? throw new ChatError(404, 10003, "Unknown channel");
        await r.Require(channel, View);
        await r.Require(channel, channel.IsThread ? ThreadSend : Send);
        string content = (Text(body, "content") ?? "").Trim();
        if (content.Length > r.Policy.Number("limits_message_maxCharacters", 1048576)) throw Invalid("Content length exceeds the message limit");
        if (content.Length == 0) throw new ChatError(400, 50006, "Cannot send an empty message");
        var raw = Text(body, "scheduled_timestamp") ?? Text(body, "send_at") ?? throw new ChatError(400, 50035, "send_at is required");
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var due))
            throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
        long delayMs = (long)(due.UtcDateTime - DateTime.UtcNow).TotalMilliseconds;
        if (delayMs is < 540000 or > 697200000)
            throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
        long scheduled;
        await using (var jobs = EfChatReads.Bound(r.Db))
            scheduled = await EfChatReads.ScheduledCount(jobs, r.Ct, r.User);
        if (scheduled >= ScheduledMessageLimit)
            throw new ChatError(400, 0, $"Maximum number of scheduled messages reached ({ScheduledMessageLimit})");
        var payload = Pr643PayloadFromBody(body);
        long id = r.Next();
        await using (var ef = EfChatReads.Bound(r.Db))
        {
            ef.ScheduledMessages.Add(new ScheduledMessage
            {
                Id = id, UserId = r.User, ChannelId = channel.Id, Content = content,
                SendAt = due.UtcDateTime, CreatedAt = DateTime.UtcNow,
                Payload = payload.Count == 0 ? null : payload.ToJsonString(),
                State = (short)ScheduledMessageState.Scheduled
            });
            await ef.SaveChangesAsync(r.Ct);
        }
        return Results.Json(await Pr643ScheduledDoc(r, new Pr643Scheduled(
            new Pr643Message(id, channel.Id, r.User, content, due.UtcDateTime), payload, (short)ScheduledMessageState.Scheduled)), statusCode: 201);
    }

    // user.mdx#json-params-13: channel_id, scheduled_timestamp, content?, flags?, message_reference?,
    // allowed_mentions?, sticker_ids?, poll?, attachments? (plus forward_only in the data structure).
    private static JsonObject Pr643PayloadFromBody(JsonObject body)
    {
        var payload = new JsonObject();
        if (body.ContainsKey("flags")) payload["flags"] = Integer(body, "flags");
        if (body.ContainsKey("message_reference")) payload["message_reference"] = Pr643Object(body["message_reference"], "message_reference");
        if (body.ContainsKey("allowed_mentions")) payload["allowed_mentions"] = Pr643Object(body["allowed_mentions"], "allowed_mentions");
        if (body.ContainsKey("poll")) payload["poll"] = Pr643Object(body["poll"], "poll");
        if (body.ContainsKey("sticker_ids")) payload["sticker_ids"] = Pr643StickerIds(body["sticker_ids"]);
        if (body.ContainsKey("attachments")) payload["attachments"] = Pr643Array(body["attachments"], "attachments");
        if (body.ContainsKey("forward_only")) payload["forward_only"] = Pr643Object(body["forward_only"], "forward_only");
        return payload;
    }

    private static JsonNode? Pr643Object(JsonNode? value, string name)
    {
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return null;
        if (value is JsonObject obj) return obj.DeepClone();
        throw Invalid($"{name} must be an object");
    }

    private static JsonArray Pr643Array(JsonNode? value, string name)
    {
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return new JsonArray();
        if (value is JsonArray array) return array.DeepClone().AsArray();
        throw Invalid($"{name} must be an array");
    }

    private static JsonArray Pr643StickerIds(JsonNode? value)
    {
        var array = Pr643Array(value, "sticker_ids");
        foreach (var item in array)
            if (item is not JsonValue sticker || !long.TryParse(sticker.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw Invalid("sticker_ids must be snowflakes");
        return array;
    }

    // ---- PATCH /users/@me/scheduled-messages/{scheduled_message.id} -------------------------------
    private static async Task<IResult> Pr643EditScheduled(Request r)
    {
        long id = r.RouteId("jobId");
        var entry = (await Pr643ScheduledRows(r, id)).SingleOrDefault()
            ?? throw new ChatError(404, 0, "Unknown scheduled message");
        var message = entry.Message;
        var body = await r.Body();
        var payload = entry.Payload;
        string content = message.Content;
        DateTime due = message.SendAt;
        if (body.ContainsKey("content"))
        {
            content = (Text(body, "content") ?? "").Trim();
            if (content.Length > r.Policy.Number("limits_message_maxCharacters", 1048576)) throw Invalid("Content length exceeds the message limit");
            if (content.Length == 0) throw new ChatError(400, 50006, "Cannot send an empty message");
        }
        if (body.ContainsKey("scheduled_timestamp") || body.ContainsKey("send_at"))
        {
            var raw = Text(body, "scheduled_timestamp") ?? Text(body, "send_at")
                ?? throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
            long delayMs = (long)(parsed.UtcDateTime - DateTime.UtcNow).TotalMilliseconds;
            if (delayMs is < 540000 or > 697200000)
                throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
            due = parsed.UtcDateTime;
        }
        if (body.ContainsKey("flags")) payload["flags"] = Integer(body, "flags");
        await using (var ef = EfChatReads.Bound(r.Db))
            await ef.ScheduledMessages.Where(j => j.Id == id && j.UserId == r.User)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Content, content)
                    .SetProperty(j => j.SendAt, due)
                    .SetProperty(j => j.Payload, payload.Count == 0 ? null : payload.ToJsonString()), r.Ct);
        return Results.Json(await Pr643ScheduledDoc(r, new Pr643Scheduled(
            new Pr643Message(id, message.Channel, r.User, content, due), payload, entry.State)));
    }

    // ---- POST /users/@me/scheduled-messages/{scheduled_message.id}/send --------------------------
    // user.mdx: "Sends a scheduled message immediately. Returns the sent message object."
    // SendScheduledNow delivers through DeliverScheduled, which queues MESSAGE_CREATE; return that
    // queued message instead of the 204.
    private static async Task<IResult> Pr643SendScheduledNow(Request r)
    {
        var result = await SendScheduledNow(r);
        var message = r.Pr643LastEvent("MESSAGE_CREATE");
        return message is null ? result : Results.Json(message);
    }

    // Same partial type as ChatEndpoints.cs / ScheduledMessages.cs; the event list and the raw
    // helpers stay private to the type. Member names are Pr643-prefixed so concurrent doc-gap
    // files can add their own partial Request members without colliding.
    private sealed partial class Request
    {
        private JsonObject? pr643Author;

        public JsonObject? Pr643LastEvent(string name)
        {
            for (int i = events.Count - 1; i >= 0; i--)
                if (events[i].Name == name && events[i].Data is JsonObject data) return data;
            return null;
        }

        public async Task<JsonObject> Pr643Author()
        {
            if (pr643Author is not null) return pr643Author;
            var raw = await Scalar("""
                SELECT u.id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.public_flags,u.avatar_decoration_data
                FROM dbo.users u WHERE u.id=@u FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER
                """, ("@u", User)) as string;
            var author = raw is null ? new JsonObject() : JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
            author["id"] = Id(User);
            return pr643Author = author;
        }
    }
}
