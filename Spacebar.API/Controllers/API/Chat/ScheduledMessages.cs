// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS scheduled messages: user-queued messages delivered by the background sender.
// Ported from discord-oss src/api/routes/users/@me/scheduled-messages.
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const string ScheduledRoute = "/api/users/@me/scheduled-messages";

    internal static void MapScheduledMessages(this WebApplication app)
    {
        // PR #649: documented Scheduled Message / bookmark shapes are enriched on the way out.
        ScheduledMessageShapes.Map(app);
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
            // Native keys kept for the pinned chat_depth contract; the documented client reads create_args.
            ["send_at"] = UtcIso(job.SendAt),
            ["scheduled_timestamp"] = UtcIso(job.SendAt),
            ["channel_id"] = Id(job.Channel),
            ["content"] = job.Content,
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

internal static class ScheduledMessageShapes
{
    private const string Scheduled = "/api/users/@me/scheduled-messages";
    private const string Saved = "/api/users/@me/saved-messages";

    // Scheduled Message Data Structure fields accepted on create/modify (user.mdx).
    private static readonly string[] CreateFields =
        ["flags", "message_reference", "allowed_mentions", "sticker_ids", "poll", "attachments", "forward_only"];

    internal static void Map(WebApplication app) => app.Use(EnrichDocumentedShapes);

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
