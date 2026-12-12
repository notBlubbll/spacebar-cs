// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS saved messages (bookmarks/reminders) and scheduled messages.
// Ported from discord-oss src/api/routes/users/@me/saved-messages and scheduled-messages.
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const int SavedMessageLimit = 500, ReminderLimit = 100, ScheduledMessageLimit = 25;
    private const string SavedRoute = "/api/users/@me/saved-messages";

    internal static void MapSavedMessages(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handler)));
        Map("GET", SavedRoute, Pr643SavedList);
        Map("GET", SavedRoute + "/bookmarks", Pr643BookmarkPage);
        Map("PUT", SavedRoute + "/channels/{channelId:long}/messages/{messageId:long}", Upsave);
        Map("POST", SavedRoute + "/channels/{channelId:long}/messages/{messageId:long}", Upsave);
        Map("DELETE", SavedRoute + "/channels/{channelId:long}/messages/{messageId:long}", Unsave);
        // discord-oss saved-messages/#channel_id/#message_id.ts is two segments, not /channels/.../messages/...
        Map("PUT", SavedRoute + "/{channelId:long}/{messageId:long}", Upsave);
        Map("POST", SavedRoute + "/{channelId:long}/{messageId:long}", Upsave);
        Map("DELETE", SavedRoute + "/{channelId:long}/{messageId:long}", Unsave);
        Map("DELETE", SavedRoute + "/{messageId:long}", Unsave);
    }

    private sealed record SavedRow(long Id, long Channel, long Message, long User, DateTime? RemindAt, DateTime CreatedAt);

    private static async Task<List<SavedRow>> SavedRows(Request r, string where, params (string, object?)[] args) =>
        await r.Rows($"SELECT id,channel_id,message_id,user_id,remind_at,created_at FROM dbo.saved_messages WHERE user_id=@u AND {where}",
            row => new SavedRow(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
                row.IsDBNull(4) ? null : row.GetDateTime(4), row.GetDateTime(5)), args.Prepend(("@u", (object?)r.User)).ToArray());

    private static string UtcIso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O");

    private static async Task<IResult> SavedList(Request r)
    {
        var ctx = EfChatReads.Context(r.Services);
        if (string.Equals(r.Query("bookmark_ids"), "true", StringComparison.OrdinalIgnoreCase))
        {
            var reminders = (await EfChatReads.ReminderRows(ctx,r.Ct,r.User))
                .Select(s => new SavedRow(s.Id,s.ChannelId,s.MessageId,s.UserId,s.RemindAt,s.CreatedAt)).ToList();
            var bookmarks = await EfChatReads.BookmarkIds(ctx,r.Ct,r.User);
            return Results.Json(new { reminders = await SavedResults(r, reminders), bookmark_ids = bookmarks });
        }
        var saved = (await EfChatReads.SavedRows(ctx,r.Ct,r.User))
            .Select(s => new SavedRow(s.Id,s.ChannelId,s.MessageId,s.UserId,s.RemindAt,s.CreatedAt)).ToList();
        return Results.Json(new { results = await SavedResults(r, saved) });
    }

    private static async Task<IResult> BookmarkPage(Request r)
    {
        // saved-messages/bookmarks.ts: a non-integer falls back to 25, otherwise clamp 1..100.
        int limit = r.IntegerNumber("limit", 25, 1, 100);
        DateTime? before = r.Query("before") is not { Length: > 0 } raw ? null
            : DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.UtcDateTime : throw new ChatError(400, 50035, "before must be a valid timestamp");
        var rows = (await EfChatReads.BookmarkPage(EfChatReads.Context(r.Services),r.Ct,r.User,limit + 1,before))
            .Select(s => new SavedRow(s.Id,s.ChannelId,s.MessageId,s.UserId,s.RemindAt,s.CreatedAt)).ToList();
        return Results.Json(new { results = await SavedResults(r, rows.Take(limit).ToList()), has_more = rows.Count > limit });
    }

    private sealed record SavedSummary(bool Dm, long? Guild, long? AuthorId, string? AuthorName, string? ChannelName, string MessageSummary, JsonObject? Author);

    private static async Task<List<JsonObject>> SavedResults(Request r, List<SavedRow> rows)
    {
        var results = new List<JsonObject>(rows.Count);
        foreach (var saved in rows)
        {
            JsonObject? message = null;
            try { message = await SavedMessageJson(r, saved); }
            catch (ChatError) { }
            var summary = await SavedSummaries(r, saved);
            results.Add(new JsonObject
            {
                ["message"] = message,
                ["save_data"] = new JsonObject
                {
                    ["channel_id"] = Id(saved.Channel), ["message_id"] = Id(saved.Message),
                    ["saved_at"] = UtcIso(saved.CreatedAt), ["due_at"] = saved.RemindAt == null ? null : UtcIso(saved.RemindAt.Value),
                    ["notes"] = "", ["guild_id"] = Id(summary.Guild ?? 0), ["author_id"] = Id(summary.AuthorId ?? 0),
                    ["author_summary"] = summary.AuthorName ?? "", ["channel_summary"] = summary.ChannelName ?? "",
                    ["message_summary"] = summary.MessageSummary,
                },
            });
        }
        return results;
    }

    private static async Task<SavedSummary> SavedSummaries(Request r, SavedRow saved)
    {
        // Denormalized webhook names fall back to the author account; DMs summarize by other recipients.
        var rows = await r.Rows("""
            SELECT m.guild_id,m.author_id,m.content,COALESCE(NULLIF(m.username,''),u.username),
              c.name,c.type,(SELECT u.id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.public_flags,u.avatar_decoration_data
                FROM dbo.users u WHERE u.id=m.author_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)
            FROM dbo.messages m LEFT JOIN dbo.users u ON u.id=m.author_id JOIN dbo.channels c ON c.id=m.channel_id
            WHERE m.id=@m AND m.channel_id=@c
            """, row => new SavedSummary(row.GetInt32(5) is 1 or 3, Long(row, 0), Long(row, 1), Str(row, 3), Str(row, 4), Str(row, 2) ?? "", Node(row, 6) as JsonObject),
            ("@m", saved.Message), ("@c", saved.Channel));
        var row = rows.SingleOrDefault();
        if (row == null) return new(false, null, null, null, null, "", null);
        string channelName = row.ChannelName ?? "";
        if (row.Dm)
        {
            // Plain recipient projection on the request's own connection. No ORDER BY, so the join order
            // is not significant; the summary joins the names with a comma either way.
            List<(string? Username, string? Discriminator)> people;
            await using (var ef = EfChatReads.Bound(r.Db))
                people = await EfChatReads.OtherRecipients(ef, r.Ct, saved.Channel, r.User);
            var others = people.Select(x => $"{x.Username ?? ""}#{x.Discriminator ?? ""}");
            channelName = string.Join(", ", others);
        }
        string content = row.MessageSummary;
        return new(row.Dm, row.Guild, row.AuthorId, row.AuthorName, channelName,
            content.Length > 200 ? content[..200] : content, row.Author);
    }

    private static async Task<JsonObject> SavedMessageJson(Request r, SavedRow saved)
    {
        // Viewing requires VIEW_CHANNEL plus READ_MESSAGE_HISTORY, unless the saver wrote the message.
        // Plain author probe on the request's own connection.
        long? author;
        await using (var authorCtx = EfChatReads.Bound(r.Db))
            author = await EfChatReads.MessageAuthorId(authorCtx, r.Ct, saved.Message);
        if (!(await r.CanRead(saved.Channel) || author == r.User))
            throw MissingMessage();
        var stored = await OneMessage(r, saved.Channel, saved.Message);
        var projected = await ForViewer(r, stored, r.User);
        projected.Remove("member");
        return projected;
    }

    private static async Task<IResult> Upsave(Request r)
    {
        // GetChannel() repairs DM stubs by adding the caller as a recipient, so capture membership
        // first: an existing DM/group DM the caller is not part of must still deny the save.
        bool wasRecipient = true;
        await using (var probe = EfChatReads.Bound(r.Db))
        {
            var known = await probe.Channels.Where(c => c.Id == r.ChannelId).Select(c => (int?)c.Type).FirstOrDefaultAsync(r.Ct);
            if (known is 1 or 3)
                wasRecipient = await probe.Recipients.AnyAsync(x => x.ChannelId == r.ChannelId && x.UserId == r.User, r.Ct);
        }
        var channel = await r.GetChannel();
        if (!wasRecipient) throw new ChatError(403, 50013, "Missing Access");
        long id = r.MessageId;
        // saved-messages/#channel_id/#message_id.ts reads req.body?.due_at: an absent body is fine.
        var body = r.Http.Request.ContentLength is null or 0 ? new JsonObject() : await r.Body();
        DateTime? remindAt = body["due_at"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var raw) => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var due) ? due.UtcDateTime
                : throw new ChatError(400, 50035, "Reminders must be set in the future."),
            _ => throw new ChatError(400, 50035, "Reminders must be set in the future."),
        };
        if (remindAt != null && remindAt <= DateTime.UtcNow) throw new ChatError(400, 50035, "Reminders must be set in the future.");
        List<SavedRow> existing;
        // Three plain probes on the request's own connection: the message row, then the two caps.
        await using (var ef = EfChatReads.Bound(r.Db))
        {
            if (!await EfChatReads.MessageInChannel(ef, r.Ct, id, channel.Id)) throw MissingMessage();
            // SavedMessages.canReadMessage: the author may read their own message without
            // READ_MESSAGE_HISTORY; everyone else needs it.
            if (await EfChatReads.MessageAuthor(ef, r.Ct, channel.Id, id) != r.User) await r.Require(channel, History);
            existing = await SavedRows(r, "message_id=@m", ("@m", id));
            if (existing.Count == 0 && await EfChatReads.SavedCount(ef, r.Ct, r.User, false) >= SavedMessageLimit)
                throw new ChatError(400, 0, $"Maximum number of saved messages reached ({SavedMessageLimit})");
            // Upstream checks the reminder cap whenever this save turns a bookmark into a
            // reminder (new row or an existing row without due_at), not only on a new row.
            if (remindAt != null && existing.FirstOrDefault()?.RemindAt == null && await EfChatReads.SavedCount(ef, r.Ct, r.User, true) >= ReminderLimit)
                throw new ChatError(400, 0, $"Maximum number of reminders reached ({ReminderLimit})");
        }
        long savedId = existing.Count != 0 ? existing[0].Id : r.Next();
        await r.Execute("""
            UPDATE dbo.saved_messages SET remind_at=@due WHERE id=@id;
            IF @@ROWCOUNT=0 INSERT dbo.saved_messages (id,user_id,channel_id,message_id,remind_at,created_at)
                VALUES (@id,@u,@c,@m,@due,SYSUTCDATETIME());
            """, ("@id", savedId), ("@u", r.User), ("@c", channel.Id), ("@m", id), ("@due", remindAt));
        var saved = new SavedRow(savedId, channel.Id, id, r.User, remindAt, DateTime.UtcNow);
        var result = (await SavedResults(r, [saved]))[0];
        r.NotifyUser(r.User, "SAVED_MESSAGE_CREATE", result);
        return Results.Json(result);
    }

    private static async Task<IResult> Unsave(Request r)
    {
        long id = r.MessageId;
        // Notification row first, then the delete on the SAME Bound connection (one technology,
        // no read-then-delete race between a raw read and a second-connection EF delete).
        await using var ef = EfChatReads.Bound(r.Db);
        var channel = await ef.SavedMessages.Where(s => s.UserId == r.User && s.MessageId == id)
            .Select(s => (long?)s.ChannelId).FirstOrDefaultAsync(r.Ct);
        await ef.SavedMessages.Where(s => s.UserId == r.User && s.MessageId == id).ExecuteDeleteAsync(r.Ct);
        if (channel is not null) r.NotifyUser(r.User, "SAVED_MESSAGE_DELETE", new { channel_id = Id(channel.Value), message_id = Id(id) });
        return Results.NoContent();
    }
}
