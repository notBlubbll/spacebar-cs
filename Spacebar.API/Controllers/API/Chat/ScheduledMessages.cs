// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS scheduled messages: user-queued messages delivered by the background sender.
// Ported from discord-oss src/api/routes/users/@me/scheduled-messages.
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const string ScheduledRoute = "/api/users/@me/scheduled-messages";

    internal static void MapScheduledMessages(this WebApplication app)
    {
        void Map(string method, string path, Func<Request, Task<IResult>> handler) =>
            app.MapMethods(ScheduledRoute + path, [method], (Func<HttpContext, Task<IResult>>)(http => Run(http, handler)));
        Map("GET", "", Pr643ScheduledList);
        Map("POST", "", Pr643ScheduleMessage);
        Map("PATCH", "/{jobId:long}", Pr643EditScheduled);
        Map("DELETE", "/{jobId:long}", CancelScheduled);
        Map("POST", "/{jobId:long}/send", Pr643SendScheduledNow);
        Map("POST", "/{jobId:long}/send-now", SendScheduledNow);
    }

    private sealed record Job(long Id, long Channel, long User, string Content, DateTime SendAt, short State = 0);

    private static async Task<IResult> ScheduledList(Request r) =>
        Results.Json((await DueJobs(r.Db, "user_id=@u ORDER BY send_at ASC", ("@u", r.User))).Select(JobJson));

    private static JsonObject JobJson(Job job) => new()
    {
        ["id"] = Id(job.Id), ["scheduled_message_id"] = Id(job.Id), ["user_id"] = Id(job.User), ["channel_id"] = Id(job.Channel),
        ["send_at"] = UtcIso(job.SendAt), ["send_at_timestamp"] = UtcIso(job.SendAt), ["scheduled_timestamp"] = UtcIso(job.SendAt),
        ["content"] = job.Content, ["state"] = job.State,
    };

    private static async Task<IResult> ScheduleMessage(Request r)
    {
        var body = await r.Body();
        // Upstream takes channel_id in the body; the path has no route parameter.
        string rawChannel = Text(body, "channel_id") ?? throw new ChatError(400, 50035, "channel_id is required");
        var channel = await r.FindChannel(Snowflake(rawChannel, "channel_id")) ?? throw new ChatError(404, 10003, "Unknown channel");
        await r.Require(channel, View);
        await r.Require(channel, channel.IsThread ? ThreadSend : Send);
        string content = (Text(body, "content") ?? "").Trim();
        if (content.Length > r.Policy.Number("limits_message_maxCharacters", 1048576)) throw Invalid("Content length exceeds the message limit");
        if (content.Length == 0) throw new ChatError(400, 50006, "Cannot send an empty message");
        var raw = Text(body, "send_at") ?? Text(body, "scheduled_timestamp") ?? throw new ChatError(400, 50035, "send_at is required");
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var due))
            throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
        long delayMs = (long)(due.UtcDateTime - DateTime.UtcNow).TotalMilliseconds;
        // Upstream tolerates a minute of clock skew around the 10 minute / 8 day window.
        if (delayMs is < 540000 or > 697200000)
            throw new ChatError(400, 50035, "Scheduled messages must be sent between 10 minutes and 8 days from now.");
        // Plain count on the request's own connection.
        long scheduled;
        await using (var jobs = EfChatReads.Bound(r.Db))
            scheduled = await EfChatReads.ScheduledCount(jobs, r.Ct, r.User);
        if (scheduled >= ScheduledMessageLimit)
            throw new ChatError(400, 0, $"Maximum number of scheduled messages reached ({ScheduledMessageLimit})");
        long id = r.Next();
        // Single-statement INSERT over the request's own connection (joins the ambient read-committed
        // scope). Pre-generated snowflake id; UTC stamp exactly like the raw SYSUTCDATETIME() path.
        await using var ef = EfChatReads.Bound(r.Db);
        ef.ScheduledMessages.Add(new ScheduledMessage
        {
            Id = id, UserId = r.User, ChannelId = channel.Id, Content = content,
            SendAt = due.UtcDateTime, CreatedAt = DateTime.UtcNow, State = (short)ScheduledMessageState.Scheduled
        });
        await ef.SaveChangesAsync(r.Ct);
        var json = JobJson(new Job(id, channel.Id, r.User, content, due.UtcDateTime, (short)ScheduledMessageState.Scheduled));
        return Results.Json(json, statusCode: 201);
    }

    private static async Task<IResult> EditScheduled(Request r)
    {
        long id = r.RouteId("jobId");
        var job = (await DueJobs(r.Db, "id=@id AND user_id=@u", ("@id", id), ("@u", r.User))).SingleOrDefault()
            ?? throw new ChatError(404, 0, "Unknown scheduled message");
        var body = await r.Body();
        string content = job.Content;
        DateTime due = job.SendAt;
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
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.ScheduledMessages.Where(j => j.Id == id && j.UserId == r.User)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Content, content).SetProperty(j => j.SendAt, due), r.Ct);
        return Results.Json(JobJson(new Job(id, job.Channel, r.User, content, due, job.State)));
    }

    private static async Task<IResult> CancelScheduled(Request r)
    {
        long id = r.RouteId("jobId");
        // Single-statement DELETE over the request's own connection (joins the ambient read-committed scope).
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.ScheduledMessages.Where(j => j.Id == id && j.UserId == r.User).ExecuteDeleteAsync(r.Ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SendScheduledNow(Request r)
    {
        long id = r.RouteId("jobId");
        var job = (await DueJobs(r.Db, "id=@id AND user_id=@u", ("@id", id), ("@u", r.User))).SingleOrDefault()
            ?? throw new ChatError(404, 0, "Unknown scheduled message");
        if (!await DeliverScheduled(r, job)) throw new ChatError(400, 0, "Failed to send the scheduled message");
        await using var ef = EfChatReads.Bound(r.Db);
        await ef.ScheduledMessages.Where(j => j.Id == job.Id && j.UserId == r.User).ExecuteDeleteAsync(r.Ct);
        return Results.NoContent();
    }

    private static async Task<List<Job>> DueJobs(SqlConnection db, string where, params (string, object?)[] args)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT id,channel_id,user_id,content,send_at,state FROM dbo.scheduled_messages WHERE {where}";
        foreach (var (name, value) in args)
        {
            if (value is string text) cmd.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = text;
            else if (value is DateTime date) cmd.Parameters.Add(name, SqlDbType.DateTime2).Value = date;
            else cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await using var reader = await cmd.ExecuteReaderAsync();
        var jobs = new List<Job>();
        while (await reader.ReadAsync())
            jobs.Add(new Job(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetDateTime(4), reader.GetInt16(5)));
        return jobs;
    }

    // Minimum send-path replica of SendMessage for worker deliveries: the creation request was
    // permission-checked, mentions/read states use the shared pipeline, delivery mirrors its write.
    private static async Task<bool> DeliverScheduled(Request r, Job job)
    {
        var ch = await r.FindChannel(job.Channel);
        if (ch == null) return false;
        var date = DateTime.UtcNow;
        long id = r.Next();
        await r.Execute("""
            INSERT dbo.messages (id,channel_id,guild_id,author_id,member_id,content,[timestamp],tts,mention_everyone,embeds,
                reactions,nonce,type,flags,message_reference,message_reference_id,message_snapshots,poll,components)
            VALUES(@m,@c,@g,@u,@member,@content,@date,0,0,N'[]',N'[]',NULL,0,0,NULL,NULL,N'[]',NULL,NULL);
            UPDATE dbo.channels SET last_message_id=CASE WHEN last_message_id>@m THEN last_message_id ELSE @m END,
              message_count=CASE WHEN type IN (10,11,12) THEN ISNULL(message_count,0)+1 ELSE message_count END,
              total_message_sent=CASE WHEN type IN (10,11,12) THEN ISNULL(total_message_sent,0)+1 ELSE total_message_sent END WHERE id=@c;
            """, ("@m", id), ("@c", ch.Id), ("@g", ch.Guild), ("@u", job.User), ("@member", ch.Guild != null ? job.User : (long?)null),
            ("@content", job.Content), ("@date", date));
        if (ch.IsThread) await JoinThread(r, ch);
        if (ch.Dm) await ReopenDms(r, ch);
        await SaveMentions(r, ch, id, job.User, job.Content, null, null, true);
        await SaveReadState(r, ch.Id, job.User, id);
        // Single-statement member stamp on the request's own connection.
        if (ch.Guild != null)
            await using (var stamp = EfChatReads.Bound(r.Db))
                await EfChatReads.SetMemberLastMessage(stamp, r.Ct, ch.Guild.Value, job.User, id);
        var saved = await OneMessage(r, ch.Id, id);
        if (await Member(r, ch, job.User) is { } member) saved["member"] = member;
        r.Notify(ch, "MESSAGE_CREATE", saved, true);
        return true;
    }

    internal static async Task DeliverDueMessages(IServiceProvider services, SqlConnection db, CancellationToken ct)
    {
        var probe = new Request(services, db, ct);
        probe.Policy = await ChatPolicy.Load(probe);
        var due = await DueJobs(db, "state=@state AND send_at<=SYSUTCDATETIME() ORDER BY send_at",
            ("@state", (short)ScheduledMessageState.Scheduled));
        foreach (var job in due)
        {
            if (ct.IsCancellationRequested) return;
            bool delivered;
            try
            {
                var r = new Request(services, db, ct) { Policy = probe.Policy };
                using (var tx = new TransactionScope(TransactionScopeOption.Required, new TransactionOptions
                    { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled))
                {
                    db.EnlistTransaction(Transaction.Current);
                    delivered = await DeliverScheduled(r, job);
                    if (delivered)
                    {
                        await using var ef = EfChatReads.Bound(r.Db);
                        await ef.ScheduledMessages.Where(j => j.Id == job.Id).ExecuteDeleteAsync(r.Ct);
                    }
                    tx.Complete();
                }
                await r.FlushEvents();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.ScheduledMessages").LogWarning(e,
                    "Could not deliver scheduled message {Id}", job.Id);
                await SetJobState(db, job.Id, ScheduledMessageState.ErrorSendFailed, ct);
                continue;
            }
            // discord-oss sendScheduledMessage: a missing channel ends the retry loop with ERROR_CHANNEL_NOT_FOUND.
            if (!delivered) await SetJobState(db, job.Id, ScheduledMessageState.ErrorChannelNotFound, ct);
        }
    }

    /// <summary>Records a terminal delivery state so the sweep stops retrying (discord-oss ScheduledMessageDispatch).</summary>
    private static async Task SetJobState(SqlConnection db, long id, ScheduledMessageState state, CancellationToken ct)
    {
        try
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE dbo.scheduled_messages SET state=@state WHERE id=@id";
            cmd.Parameters.Add("@state", SqlDbType.SmallInt).Value = (short)state;
            cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
    }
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
    private sealed record Pr643Scheduled(Job Job, JsonObject Payload, short State);

    private static async Task<List<Pr643Scheduled>> Pr643ScheduledRows(Request r, long? id)
    {
        await using var ctx = EfChatReads.Bound(r.Db);
        var query = ctx.ScheduledMessages.AsNoTracking().Where(s => s.UserId == r.User);
        if (id is long only) query = query.Where(s => s.Id == only);
        var rows = await query.OrderBy(s => s.SendAt)
            .Select(s => new { s.Id, s.ChannelId, s.UserId, s.Content, s.SendAt, s.Payload, s.State })
            .ToListAsync(r.Ct);
        return rows.Select(s => new Pr643Scheduled(
            new Job(s.Id, s.ChannelId, s.UserId, s.Content, s.SendAt, s.State), Pr643ParsePayload(s.Payload), s.State)).ToList();
    }

    private static JsonObject Pr643ParsePayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return new JsonObject();
        try { return JsonNode.Parse(payload) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static JsonObject Pr643CreateArgs(Job job, JsonObject payload) => new()
    {
        ["channel_id"] = Id(job.Channel),
        ["content"] = job.Content,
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
        var job = entry.Job;
        var args = Pr643CreateArgs(job, entry.Payload);
        return new JsonObject
        {
            ["id"] = Id(job.Id),
            ["user_id"] = Id(job.User),
            ["scheduled_message_id"] = Id(job.Id),
            ["send_at_timestamp"] = UtcIso(job.SendAt),
            ["create_args"] = args.DeepClone(),
            // ScheduledMessageState.STATE_SCHEDULED (the client's module 551640) is 0.
            ["state"] = (int)entry.State,
            ["attachment_uploads"] = Pr643Uploads(entry.Payload["attachments"]),
            ["message_preview"] = await Pr643MessagePreview(r, job, args),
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

    private static async Task<JsonObject> Pr643MessagePreview(Request r, Job job, JsonObject args) => new()
    {
        ["id"] = Id(job.Id),
        ["channel_id"] = Id(job.Channel),
        ["author"] = await r.Pr643Author(),
        ["content"] = job.Content,
        ["timestamp"] = UtcIso(job.SendAt),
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
            new Job(id, channel.Id, r.User, content, due.UtcDateTime, (short)ScheduledMessageState.Scheduled), payload, (short)ScheduledMessageState.Scheduled)), statusCode: 201);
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
        var job = entry.Job;
        var body = await r.Body();
        var payload = entry.Payload;
        string content = job.Content;
        DateTime due = job.SendAt;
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
            new Job(id, job.Channel, r.User, content, due, entry.State), payload, entry.State)));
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

/// <summary>Background sender: delivers due scheduled messages through the normal message-write path.</summary>
/// <summary>Background sender: delivers due scheduled messages through the normal message-write path.</summary>
public sealed class ScheduledMessageSendService : BackgroundService
{
    private readonly IServiceProvider services;
    private readonly SpacebarDatabase database;
    private readonly ILogger<ScheduledMessageSendService> logger;

    public ScheduledMessageSendService(IServiceProvider services, SpacebarDatabase database, ILogger<ScheduledMessageSendService> logger)
    {
        this.services = services;
        this.database = database;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var db = await database.OpenAsync(stoppingToken);
                    await ChatEndpoints.DeliverDueMessages(services, db, stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(e, "Scheduled message sweep failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }


}
