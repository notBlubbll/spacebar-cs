// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS scheduled messages: user-queued messages delivered by the background sender.
// Ported from discord-oss src/api/routes/users/@me/scheduled-messages.
using System.Data;
using System.Globalization;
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
        Map("GET", "", ScheduledList);
        Map("POST", "", ScheduleMessage);
        Map("PATCH", "/{jobId:long}", EditScheduled);
        Map("DELETE", "/{jobId:long}", CancelScheduled);
        Map("POST", "/{jobId:long}/send", SendScheduledNow);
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
}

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
