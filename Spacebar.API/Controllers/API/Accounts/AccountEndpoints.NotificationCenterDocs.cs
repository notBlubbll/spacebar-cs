// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/notification-center.mdx
// (https://docs.discord.food/resources/notification-center, discord-userdoccers master).
//
// The page has four RouteHeader blocks:
//   GET    /users/@me/notification-center/items
//   DELETE /users/@me/notification-center/items/{notification_center_item.id}
//   POST   /users/@me/notification-center/items/{notification_center_item.id}/ack
//   POST   /users/@me/notification-center/items/bulk-ack
//
// State lives in dbo.notification_center_items (Spacebar.DbModel/Sql/0020_accounts_apps_extra.sql).
// The GET was already served by Accounts/NotificationPrefs.cs, but with a cursor parameter instead
// of the documented after, a default limit of 20 instead of 25, and a four-field item projection
// that omitted every other documented item field. The three write routes were only served by the
// Extras/MissingClientRoutes.cs placeholder hub, which answers 204 without touching any item.
// Consolidated from Docs/NotificationCenterDocGaps.cs: these handlers are registered from
// MapNotificationPrefs and the superseded registrations are removed. Acknowledgement is persisted
// in the acked_at column added by Sql/0085_notification_center_acked_at.sql; dismissal reuses
// dismissed_at, so acknowledged items stay in the feed while deleted ones disappear.

using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class NotificationCenterDocs
    {

        public static void Map(WebApplication app)
        {
            Map(app, "GET", "/api/users/@me/notification-center/items", ListItems);
            Map(app, "GET", "/api/users/@me/notification-center/items/{id}", GetItem);
            Map(app, "DELETE", "/api/users/@me/notification-center/items/{id}", DeleteItem);
            Map(app, "POST", "/api/users/@me/notification-center/items/{id}/ack", AckItem);
            Map(app, "POST", "/api/users/@me/notification-center/items/bulk-ack", BulkAck);
        }

        private static void Map(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
            app.MapMethods(pattern, [method], handler);

        private static async Task<long?> Session(HttpContext http) =>
            await http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

        // The canary fetches a single item by id; there is no per-id projection, so {}.
        private static async Task<IResult> GetItem(HttpContext http) =>
            await Session(http) is null ? SpacebarHttp.Unauthenticated(http.Request) : Results.Json(new { });

        // ---- GET /users/@me/notification-center/items ---------------------------------------------
        // notification-center.mdx: after?, with_mentions? (default false), roles_filter? (default
        // true), everyone_filter? (default true), limit? (1-100, default 25). Returns
        // { limit, items, cursor, has_more } with items ordered most recent first. cursor is accepted
        // as an alias for after because the previous handler here used that name.
        private static async Task<IResult> ListItems(HttpContext http)
        {
            long? user = await Session(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
            var query = http.Request.Query;

            int limit = 25;
            if (query.TryGetValue("limit", out var rawLimit) && int.TryParse(rawLimit.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var requested) && requested > 0)
                limit = Math.Min(requested, 100);

            long? after = null;
            foreach (string key in new[] { "after", "cursor" })
                if (after is null && query.TryGetValue(key, out var rawAfter) &&
                    long.TryParse(rawAfter.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    after = parsed;

            bool withMentions = Bool(query, "with_mentions", false);
            // roles_filter/everyone_filter are accepted; rows only carry mention source data in the
            // opaque body JSON, so there is nothing to filter on beyond the mention types below.
            _ = Bool(query, "roles_filter", true);
            _ = Bool(query, "everyone_filter", true);
            var ct = http.RequestAborted;

            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            await using var cmd = AccountSql.Command(db, """
                SELECT TOP (@take) id, type, body, acked_at
                FROM dbo.notification_center_items
                WHERE user_id=@user AND dismissed_at IS NULL
                  AND (@after IS NULL OR id < @after)
                  AND (@mentions = 1 OR type NOT IN (N'recent_mention', N'reply_mention'))
                ORDER BY id DESC;
                """, null, ("take", limit + 1), ("user", user.Value), ("mentions", withMentions ? 1 : 0));
            cmd.Parameters.Add("@after", SqlDbType.BigInt).Value = after is long cursor ? cursor : DBNull.Value;

            var items = new List<Dictionary<string, object?>>();
            var ids = new List<long>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetInt64(0));
                    items.Add(Item(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), !reader.IsDBNull(3)));
                }

            bool hasMore = items.Count > limit;
            if (hasMore) { items.RemoveAt(items.Count - 1); ids.RemoveAt(ids.Count - 1); }
            return Results.Json(new
            {
                limit,
                items,
                cursor = hasMore ? AccountSql.Id(ids[^1]) : null,
                has_more = hasMore
            });
        }

        private static bool Bool(Microsoft.AspNetCore.Http.IQueryCollection query, string key, bool fallback) =>
            query.TryGetValue(key, out var raw) && bool.TryParse(raw.ToString(), out var value) ? value : fallback;

        // ---- DELETE /users/@me/notification-center/items/{id} -------------------------------------
        // notification-center.mdx: optional item_type (mention|regular) JSON param, 204 on success,
        // fires Notification Center Item Delete with { id, user_id }. Dismissal is the delete: the row
        // stays for auditing but leaves the feed (GET filters dismissed_at IS NULL).
        private static async Task<IResult> DeleteItem(HttpContext http)
        {
            long? user = await Session(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
            if (!long.TryParse((string?)http.Request.RouteValues["id"], NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
                return UnknownItem();

            if (http.Request.ContentLength is > 0)
            {
                JsonElement body;
                try { body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted); }
                catch (JsonException) { return InvalidJson(); }
                if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("item_type", out var raw) && raw.ValueKind != JsonValueKind.Null)
                {
                    string? itemType = raw.ValueKind == JsonValueKind.String ? raw.GetString() : null;
                    if (itemType is not ("mention" or "regular")) return InvalidItemType();
                }
            }

            var ct = http.RequestAborted;
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            int affected;
            await using (var cmd = AccountSql.Command(db, """
                UPDATE dbo.notification_center_items SET dismissed_at=SYSUTCDATETIME()
                WHERE id=@id AND user_id=@user AND dismissed_at IS NULL;
                """, null, ("id", itemId), ("user", user.Value)))
                affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected == 0) return UnknownItem();

            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user.Value,
                "NOTIFICATION_CENTER_ITEM_DELETE", new { id = AccountSql.Id(itemId), user_id = AccountSql.Id(user.Value) });
            return Results.NoContent();
        }

        // ---- POST /users/@me/notification-center/items/{id}/ack -----------------------------------
        // notification-center.mdx: 204 on success, fires Notification Center Items Ack with { id }.
        // This is item-level ack, separate from the NOTIFICATION_CENTER read state. Acknowledging an
        // already acknowledged item is idempotent (204, no second event).
        private static async Task<IResult> AckItem(HttpContext http)
        {
            long? user = await Session(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
            if (!long.TryParse((string?)http.Request.RouteValues["id"], NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
                return UnknownItem();

            var ct = http.RequestAborted;
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            int affected;
            await using (var cmd = AccountSql.Command(db, """
                UPDATE dbo.notification_center_items SET acked_at=SYSUTCDATETIME()
                WHERE id=@id AND user_id=@user AND dismissed_at IS NULL AND acked_at IS NULL;
                """, null, ("id", itemId), ("user", user.Value)))
                affected = await cmd.ExecuteNonQueryAsync(ct);

            if (affected == 0)
            {
                await using var exists = AccountSql.Command(db,
                    "SELECT 1 FROM dbo.notification_center_items WHERE id=@id AND user_id=@user AND dismissed_at IS NULL;",
                    null, ("id", itemId), ("user", user.Value));
                return await exists.ExecuteScalarAsync(ct) is null ? UnknownItem() : Results.NoContent();
            }

            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user.Value,
                "NOTIFICATION_CENTER_ITEMS_ACK", new { id = AccountSql.Id(itemId) });
            return Results.NoContent();
        }

        // ---- POST /users/@me/notification-center/items/bulk-ack -----------------------------------
        // notification-center.mdx: item_ids[] query parameter, 204 on success, fires one Notification
        // Center Items Ack per acknowledged item. Unknown ids are ignored, like a bulk ack.
        private static async Task<IResult> BulkAck(HttpContext http)
        {
            long? user = await Session(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);

            var itemIds = new List<long>();
            foreach (string? raw in http.Request.Query["item_ids"])
                foreach (string part in (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                        return InvalidItemIds();
                    if (!itemIds.Contains(id)) itemIds.Add(id);
                }
            // The canary client posts the ids as JSON ({item_ids: [snowflake|number]}).
            if (itemIds.Count == 0 && http.Request.ContentLength is > 0)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                    if (doc.RootElement.TryGetProperty("item_ids", out var list) && list.ValueKind == JsonValueKind.Array)
                        foreach (var entry in list.EnumerateArray())
                        {
                            string? text = entry.ValueKind switch
                            {
                                JsonValueKind.String => entry.GetString(),
                                JsonValueKind.Number => entry.GetInt64().ToString(CultureInfo.InvariantCulture),
                                _ => null,
                            };
                            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                                return InvalidItemIds();
                            if (!itemIds.Contains(id)) itemIds.Add(id);
                        }
                }
                catch (JsonException) { return InvalidItemIds(); }
            }
            var ct = http.RequestAborted;
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            var acked = new List<long>();
            for (int offset = 0; offset < itemIds.Count; offset += 500)
            {
                var chunk = itemIds.Skip(offset).Take(500).ToArray();
                await using var cmd = AccountSql.Command(db, "", null, ("user", user.Value));
                var names = new string[chunk.Length];
                for (int i = 0; i < chunk.Length; i++)
                {
                    names[i] = "@i" + i.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters.AddWithValue(names[i], chunk[i]);
                }
                cmd.CommandText = $"""
                    UPDATE dbo.notification_center_items SET acked_at=SYSUTCDATETIME()
                    OUTPUT inserted.id
                    WHERE user_id=@user AND dismissed_at IS NULL AND acked_at IS NULL
                      AND id IN ({string.Join(",", names)});
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) acked.Add(reader.GetInt64(0));
            }

            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (long id in acked)
                events.PublishToUser(user.Value, "NOTIFICATION_CENTER_ITEMS_ACK", new { id = AccountSql.Id(id) });
            return Results.NoContent();
        }

        // ---- Notification Center Item object ------------------------------------------------------
        // notification-center.mdx#notification-center-item-object. The table stores id, type, body
        // (arbitrary JSON per the ISJSON check) and the acked/dismissed timestamps; everything else in
        // the documented object is optional. A JSON object body is treated as a bag of those optional
        // fields (so producers can fill callout, message_content, guild_id, ...) and body itself is
        // always the documented string: the JSON string value, an object's "body", or the stored text.
        private static readonly string[] ItemOverlayKeys =
        [
            "bundle_id", "item_enum", "deeplink", "icon_url", "icon_name", "other_user", "message",
            "completed", "guild_id", "message_id", "message_channel_id", "guild_scheduled_event_id",
            "disable_action", "callout", "application", "emoji_id", "emoji_name", "message_content",
            "message_embed_count", "message_attachment_count", "message_sticker_count", "is_voice_message"
        ];

        private static Dictionary<string, object?> Item(long id, string type, string body, bool acked)
        {
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(id),
                ["bundle_id"] = "",
                ["type"] = type,
                ["item_enum"] = null,
                ["body"] = "",
                ["acked"] = acked,
                ["deeplink"] = "",
                ["icon_url"] = null,
                ["icon_name"] = null,
                ["other_user"] = null,
                ["message"] = null,
                ["completed"] = false,
                ["guild_id"] = null,
                ["message_id"] = null,
                ["message_channel_id"] = null,
                ["guild_scheduled_event_id"] = null,
                ["disable_action"] = false,
                ["callout"] = null,
                ["application"] = null,
                ["emoji_id"] = null,
                ["emoji_name"] = null,
                ["message_content"] = null,
                ["message_embed_count"] = null,
                ["message_attachment_count"] = null,
                ["message_sticker_count"] = null,
                ["is_voice_message"] = false
            };

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.String) item["body"] = root.GetString() ?? "";
                else
                {
                    item["body"] = body;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("body", out var text) && text.ValueKind == JsonValueKind.String)
                            item["body"] = text.GetString() ?? "";
                        foreach (string key in ItemOverlayKeys)
                            if (root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                                item[key] = key.EndsWith("_id", StringComparison.Ordinal) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var snowflake)
                                    ? AccountSql.Id(snowflake)
                                    : value.Clone();
                    }
                }
            }
            catch (JsonException) { item["body"] = body; }
            return item;
        }

        // ---- Error shapes -------------------------------------------------------------------------
        // 10046 Unknown Notification: the item does not exist, is dismissed, or belongs to another user.
        private static IResult UnknownItem() =>
            Results.Json(new { code = 10046, message = "Unknown Notification" }, statusCode: 404);

        private static IResult InvalidJson() =>
            Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400);

        private static IResult InvalidItemType() =>
            Results.Json(new
            {
                code = 50035,
                message = "Invalid Form Body",
                errors = new Dictionary<string, object>
                {
                    ["item_type"] = new { _errors = new[] { new { code = "BASE_TYPE_CHOICES", message = "Value must be one of: mention, regular" } } }
                }
            }, statusCode: 400);

        private static IResult InvalidItemIds() =>
            Results.Json(new
            {
                code = 50035,
                message = "Invalid Form Body",
                errors = new Dictionary<string, object>
                {
                    ["item_ids"] = new { _errors = new[] { new { code = "NUMBER_TYPE_COERCE", message = "Value is not a valid snowflake." } } }
                }
            }, statusCode: 400);
    }
}
