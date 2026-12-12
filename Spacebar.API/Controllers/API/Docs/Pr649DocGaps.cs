// SPDX-License-Identifier: AGPL-3.0-or-later
using Spacebar.Server.Data;
// Discord API docs PR #649 "Document saved and scheduled message endpoints"
// (discord-userdoccers pages/resources/user.mdx, lib/endpoints.ts scheduled_message var).
//
// RouteHeader blocks on that page and where they are served:
//   GET    /api/users/@me/saved-messages                            Chat/SavedMessages.cs (bookmark_ids split)
//   GET    /api/users/@me/saved-messages/bookmarks                  Chat/SavedMessages.cs (before/limit paging)
//   PUT    /api/users/@me/saved-messages/{channel.id}/{message.id}  Chat/SavedMessages.cs (source is ignored)
//   DELETE /api/users/@me/saved-messages/{channel.id}/{message.id}  Chat/SavedMessages.cs
//   GET    /api/users/@me/scheduled-messages                        Chat/ScheduledMessages.cs + this file
//   POST   /api/users/@me/scheduled-messages                        Chat/ScheduledMessages.cs + this file
//   PATCH  /api/users/@me/scheduled-messages/{scheduled_message.id} Chat/ScheduledMessages.cs + this file
//   DELETE /api/users/@me/scheduled-messages/{scheduled_message.id} Chat/ScheduledMessages.cs
//   POST   /api/users/@me/scheduled-messages/{scheduled_message.id}/send Chat/ScheduledMessages.cs
//
// Every route is already registered, so this file fills the documented SHAPE gaps instead of
// mapping duplicates (a second registration of the same template is an ambiguous match):
//   * GET/POST/PATCH scheduled messages now also carry the documented Scheduled Message
//     Structure fields (send_at_timestamp, state, create_args, attachment_uploads,
//     message_preview, scheduled_message). The native fields (id, channel_id, content, send_at,
//     scheduled_timestamp) are kept because saved_scheduled_contract.py asserts them.
//   * Extra create fields from the POST/PATCH bodies (flags, message_reference,
//     allowed_mentions, sticker_ids, poll, attachments, forward_only) are persisted in
//     dbo.scheduled_messages.payload so later GETs project them into create_args.
//   * GET saved-messages?bookmark_ids=true returns bookmark_ids as string snowflakes, the
//     documented snowflake representation (the native list projects raw bigints).
// Skipped: the docs say POST /send returns the sent message object, but the native route
// answers 204 and saved_scheduled_contract.py pins that code, so it is left unchanged.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class Pr649DocGapsEndpoints
{
    private const string Scheduled = "/api/users/@me/scheduled-messages";
    private const string Saved = "/api/users/@me/saved-messages";

    // Scheduled Message Data Structure fields accepted on create/modify (user.mdx).
    private static readonly string[] CreateFields =
        ["flags", "message_reference", "allowed_mentions", "sticker_ids", "poll", "attachments", "forward_only"];

    public static void Map(WebApplication app) => app.Use(EnrichDocumentedShapes);

    private static bool Applies(HttpContext http)
    {
        var path = (http.Request.Path.Value ?? string.Empty).TrimEnd('/');
        if (path.Equals(Saved, StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(http.Request.Method)
                   && http.Request.Query.TryGetValue("bookmark_ids", out var ids)
                   && string.Equals(ids.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        if (path.Equals(Scheduled, StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsPost(http.Request.Method);
        if (path.StartsWith(Scheduled + "/", StringComparison.OrdinalIgnoreCase))
        {
            var segment = path[(Scheduled.Length + 1)..];
            return HttpMethods.IsPatch(http.Request.Method) && segment.Length > 0 && !segment.Contains('/');
        }
        return false;
    }

    private static async Task EnrichDocumentedShapes(HttpContext http, Func<Task> next)
    {
        if (!Applies(http))
        {
            await next();
            return;
        }

        // Snapshot the documented create fields before the handler consumes the body.
        var requestBody = HttpMethods.IsGet(http.Request.Method) ? null : await Peek(http);

        var response = http.Response.Body;
        await using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try { await next(); }
        finally { http.Response.Body = response; }

        var original = buffer.ToArray();
        var body = original;
        if (http.Response.StatusCode is 200 or 201 && original.Length > 0)
        {
            try
            {
                if (JsonNode.Parse(original) is { } node)
                {
                    await Enrich(http, node, requestBody);
                    body = JsonSerializer.SerializeToUtf8Bytes(node);
                }
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                // Enrichment is additive: any failure keeps the handler's own bytes.
                body = original;
            }
        }

        if (body.Length == 0) return;
        http.Response.ContentLength = body.Length;
        await response.WriteAsync(body, http.RequestAborted);
    }

    private static async Task<JsonObject?> Peek(HttpContext http)
    {
        http.Request.EnableBuffering();
        try
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8, false, leaveOpen: true);
            var text = await reader.ReadToEndAsync(http.RequestAborted);
            http.Request.Body.Position = 0;
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            http.Request.Body.Position = 0;
            return null;
        }
    }

    private static async Task Enrich(HttpContext http, JsonNode node, JsonObject? request)
    {
        var ctx = EfChatReads.Context(http.RequestServices);
        var ct = http.RequestAborted;
        if (node is JsonArray array)
        {
            foreach (var job in array.OfType<JsonObject>())
                await EnrichScheduled(ctx, ct, job, request: null);
            return;
        }
        if (node is not JsonObject obj) return;
        if (obj.ContainsKey("bookmark_ids")) StringifySnowflakes(obj["bookmark_ids"]);
        else if (obj.ContainsKey("scheduled_message_id")) await EnrichScheduled(ctx, ct, obj, request);
    }

    // The documented snowflake type is a JSON string; the native bookmark list projects bigints.
    private static void StringifySnowflakes(JsonNode? node)
    {
        if (node is not JsonArray array) return;
        for (var i = 0; i < array.Count; i++)
            if (array[i] is JsonValue value && value.TryGetValue<long>(out var id))
                array[i] = id.ToString(CultureInfo.InvariantCulture);
    }

    private static async Task EnrichScheduled(SpacebarDbContext ctx, CancellationToken ct, JsonObject job, JsonObject? request)
    {
        if (Snowflake(job["id"]) is not { } id) return;
        var row = await ctx.ScheduledMessages.AsNoTracking()
            .Where(j => j.Id == id)
            .Select(j => new { j.UserId, j.ChannelId, j.Content, j.SendAt, j.Payload, j.State })
            .SingleOrDefaultAsync(ct);
        if (row is null) return;

        var payload = ParsePayload(row.Payload)?.DeepClone().AsObject() ?? new JsonObject();
        if (request is not null)
        {
            var changed = false;
            foreach (var field in CreateFields)
                if (request[field] is { } value)
                {
                    payload[field] = value.DeepClone();
                    changed = true;
                }
            if (request["content"] is { } content)
            {
                payload["content"] = content.DeepClone();
                changed = true;
            }
            if (changed)
                await ctx.ScheduledMessages.Where(j => j.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Payload, payload.ToJsonString()), ct);
        }

        var channelId = job["channel_id"]?.GetValue<string>() ?? row.ChannelId.ToString(CultureInfo.InvariantCulture);
        var sendAt = job["send_at"]?.GetValue<string>() ?? Iso(row.SendAt);
        var payloadContent = payload["content"] is JsonValue contentNode && contentNode.TryGetValue<string>(out var text) ? text : "";
        var messageContent = row.Content.Length > 0 ? row.Content : payloadContent;
        var reference = payload["message_reference"];
        var type = reference?["message_id"] is not null ? 19 : 0; // MessageType.REPLY : DEFAULT
        var flags = Int(payload["flags"]);

        // Scheduled Message Data Structure (user.mdx): both create_args and scheduled_message.
        var createArgs = new JsonObject
        {
            ["channel_id"] = channelId,
            ["content"] = messageContent,
            ["type"] = type,
            ["flags"] = flags,
            ["message_reference"] = reference?.DeepClone(),
            ["allowed_mentions"] = payload["allowed_mentions"]?.DeepClone(),
            ["poll"] = payload["poll"]?.DeepClone(),
            ["sticker_ids"] = payload["sticker_ids"]?.DeepClone() ?? new JsonArray(),
            ["forward_only"] = payload["forward_only"]?.DeepClone(),
        };

        job["send_at_timestamp"] = sendAt;
        job["state"] = (int)row.State;
        job["create_args"] = createArgs;
        job["scheduled_message"] = createArgs.DeepClone();
        job["attachment_uploads"] = Uploads(payload["attachments"]);
        job["message_preview"] = await Preview(ctx, ct, id, channelId, row.UserId, row.ChannelId,
            messageContent, type, flags, sendAt, reference, payload["poll"], payload["attachments"]);
    }

    // Mirrors discord-oss ScheduledMessages.ts scheduledMessageJSON's message_preview.
    private static async Task<JsonObject> Preview(SpacebarDbContext ctx, CancellationToken ct, long id, string channelId,
        long userId, long channel, string content, int type, int flags, string sendAt, JsonNode? reference, JsonNode? poll, JsonNode? attachments)
    {
        var author = await EfCommunityReads.PublicUser(ctx, userId, ct);
        var guild = await ctx.Channels.Where(c => c.Id == channel).Select(c => c.GuildId).FirstOrDefaultAsync(ct);
        var preview = new JsonObject
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["channel_id"] = channelId,
            ["author"] = author is null ? null : JsonSerializer.SerializeToNode(author),
            ["content"] = content,
            ["type"] = type,
            ["flags"] = flags,
            ["timestamp"] = sendAt,
            ["edited_timestamp"] = null,
            ["tts"] = false,
            ["pinned"] = false,
            ["mention_everyone"] = false,
            ["mentions"] = new JsonArray(),
            ["mention_roles"] = new JsonArray(),
            ["attachments"] = PreviewAttachments(attachments),
            ["embeds"] = new JsonArray(),
            ["components"] = new JsonArray(),
            ["sticker_items"] = new JsonArray(),
            ["message_reference"] = reference?.DeepClone(),
            ["poll"] = poll?.DeepClone(),
        };
        if (guild is long guildId) preview["guild_id"] = guildId.ToString(CultureInfo.InvariantCulture);
        return preview;
    }

    private static JsonArray Uploads(JsonNode? attachments) => new(
        (attachments as JsonArray ?? []).OfType<JsonObject>().Select(a => (JsonNode)new JsonObject
        {
            ["filename"] = a["filename"]?.DeepClone(),
            ["uploaded_filename"] = a["uploaded_filename"]?.DeepClone(),
            ["description"] = a["description"]?.DeepClone(),
            ["title"] = a["title"]?.DeepClone(),
        }).ToArray());

    private static JsonArray PreviewAttachments(JsonNode? attachments) => new(
        (attachments as JsonArray ?? []).Select((a, index) => (JsonNode)new JsonObject
        {
            ["id"] = index.ToString(CultureInfo.InvariantCulture),
            ["filename"] = a?["filename"]?.DeepClone(),
            ["size"] = 0,
            ["url"] = "",
            ["proxy_url"] = "",
            ["description"] = a?["description"]?.DeepClone(),
        }).ToArray());

    private static long? Snowflake(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<long>(out var id) => id,
        JsonValue value when value.TryGetValue<string>(out var text)
                           && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) => id,
        _ => null,
    };

    private static int Int(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static JsonObject? ParsePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string Iso(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
}
