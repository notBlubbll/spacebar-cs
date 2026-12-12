// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 stage-instances routes and database/voice/StageInstances.ts.
// Doc coverage for pages/resources/stage-instance.mdx
// (https://docs.discord.food/resources/stage-instance, discord-userdoccers master): every
// RouteHeader on that page is served here, mapped from Program.cs via MapMedia -> StageVoice.Map
// -> MapStageInstances:
//   POST   /stage-instances
//   GET    /stage-instances/{channel_id}
//   PATCH  /stage-instances/{channel_id}
//   DELETE /stage-instances/{channel_id}
// The group is mounted at /api/stage-instances; ApiVersionPath normalizes the /api/v6..v10
// aliases to /api, so the documented paths resolve for every client version. Behaviour checked
// against the page:
// - Stage Instance Object: id/guild_id/channel_id/guild_scheduled_event_id are snowflakes
//   serialized as strings, topic and privacy_level are echoed, invite_code is the documented
//   nullable field (null until a stage invite is stored), and the deprecated
//   discoverable_disabled flag is emitted.
// - POST requires a moderator (MANAGE_CHANNELS|MUTE_MEMBERS|MOVE_MEMBERS), validates topic 1-120
//   and privacy_level 1|2 (default GUILD_ONLY), optionally activates the guild scheduled event,
//   sends the start notification only with MENTION_EVERYONE, and dispatches STAGE_INSTANCE_CREATE.
// - GET returns the stage instance for the channel or 10067 Unknown Stage Instance.
// - PATCH updates topic/privacy_level and dispatches STAGE_INSTANCE_UPDATE.
// - DELETE returns 204, clears the channel's voice states, completes the associated scheduled
//   event and dispatches STAGE_INSTANCE_DELETE.
// Documented errors: 10003 Unknown Channel, 50013 Missing Permissions, 10067 Unknown Stage
// Instance, 150006 The Stage is already open, 60003 MFA.
// The 5-minute no-speaker auto-close is the StageInstanceSweep hosted service.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class StageInstanceEndpoints
{
    private const ulong Moderator = GuildPerm.Channels | (1UL << 22) | (1UL << 24);

    internal static void AddStageInstances(this IServiceCollection services) => services.AddHostedService<StageInstanceSweep>();

    internal static void MapStageInstances(this WebApplication app)
    {
        var routes = app.MapGroup("/api/stage-instances");
        routes.AddEndpointFilter(InstanceEndpoints.RequireSession);
        routes.AddEndpointFilter(async (call, next) =>
        {
            try { return await next(call); }
            catch (GuildError e) { return e.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
            { return Error(400, 150006, "The Stage is already open"); }
            catch (SqlException e) when (e.Number == 1205)
            { return Error(409, 0, "Concurrent stage update. Retry the request."); }
        });
        // Upstream's collection endpoint is intentionally empty; individual lookups carry access checks.
        routes.MapGet("", () => Results.Json(Array.Empty<object>()));
        routes.MapPost("", (Func<HttpContext, Task<IResult>>)Create);
        routes.MapGet("/{channelId:long}", (Func<HttpContext, long, Task<IResult>>)Get);
        routes.MapPatch("/{channelId:long}", (Func<HttpContext, long, Task<IResult>>)Patch);
        routes.MapDelete("/{channelId:long}", (Func<HttpContext, long, Task<IResult>>)Delete);
    }

    internal static object Json(StageInstance stage) => new
    {
        id = GuildInput.Snow(stage.Id), guild_id = GuildInput.Snow(stage.GuildId),
        channel_id = GuildInput.Snow(stage.ChannelId), topic = stage.Topic, privacy_level = stage.PrivacyLevel,
        discoverable_disabled = true,
        guild_scheduled_event_id = stage.GuildScheduledEventId is long id ? GuildInput.Snow(id) : null,
        invite_code = (string?)null
    };

    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static GuildError Unknown() => new(404, 10067, "Unknown Stage Instance");

    private static SpacebarDbContext Bound(SqlConnection connection, SqlTransaction? transaction = null)
    {
        var db = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction != null) db.Database.UseTransaction(transaction);
        return db;
    }

    private static async Task<JsonElement> Body(HttpContext http)
    {
        MediaStore.Limit(http.Request, 16384);
        using var doc = JsonDocument.Parse(await MediaStore.ReadBounded(http.Request.Body, 16384, http.RequestAborted));
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
        return doc.RootElement.Clone();
    }

    internal static string Topic(JsonElement body, bool required, string previous = "")
    {
        if (!body.TryGetProperty("topic", out var value)) return required ? throw GuildError.Invalid("topic") : previous;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string topic || topic.Length > 120)
            throw GuildError.Invalid("topic");
        if (string.IsNullOrWhiteSpace(topic)) return required ? throw GuildError.Invalid("topic") : previous;
        return topic.Trim();
    }

    internal static int Privacy(JsonElement body, int previous = 2)
    {
        if (!body.TryGetProperty("privacy_level", out var value) || value.ValueKind == JsonValueKind.Null) return previous;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var privacy) || privacy is not (1 or 2))
            throw GuildError.Invalid("privacy_level");
        return privacy;
    }

    private static async Task<(long Guild, ulong Bits)> Authorize(HttpContext http, SpacebarDbContext db,
        GuildStore store, long channelId, bool mutation)
    {
        long user = ClientCompatibility.UserId(http);
        var channel = await db.Channels.AsNoTracking().Where(c => c.Id == channelId)
            .Select(c => new { c.GuildId, c.Type }).SingleOrDefaultAsync(http.RequestAborted);
        if (channel?.GuildId is not long guild || channel.Type != 13) throw GuildError.Channel();
        var bits = await ChannelAccess.BitsAsync(store, user, channelId);
        if ((bits & GuildPerm.View) == 0) throw GuildError.Channel();
        if (mutation && (bits & Moderator) != Moderator) throw GuildError.Denied();
        if ((bits & Moderator) == Moderator)
        {
            var mfaRequired = await db.Guilds.Where(g => g.Id == guild).Select(g => g.MfaLevel).SingleAsync(http.RequestAborted);
            if (mfaRequired != 0 && !await db.Users.AnyAsync(u => u.Id == user && (u.MfaEnabled || u.WebauthnEnabled), http.RequestAborted))
                throw new GuildError(403, 60003, "Two factor is required for this operation");
        }
        return (guild, bits);
    }

    private static async Task LockChannel(GuildStore store, long channel) =>
        // Range/row lock serializes create/delete/sweep on the same channel, including an absent stage.
        _ = await store.Scalar("SELECT id FROM dbo.channels WITH (UPDLOCK,HOLDLOCK) WHERE id=@c", ("c", channel));

    private static async Task<IResult> Get(HttpContext http, long channelId)
    {
        var ct = http.RequestAborted;
        await using var conn = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var db = Bound(conn);
        await Authorize(http, db, new GuildStore(conn, null, ct), channelId, false);
        return Results.Json(Json(await db.StageInstances.AsNoTracking().SingleOrDefaultAsync(s => s.ChannelId == channelId, ct) ?? throw Unknown()));
    }

    private static async Task<IResult> Create(HttpContext http)
    {
        var body = await Body(http);
        long channel = body.TryGetProperty("channel_id", out var channelValue) ? GuildInput.Id(channelValue, "channel_id") : throw GuildError.Invalid("channel_id");
        string topic = Topic(body, true);
        int privacy = Privacy(body);
        long? eventId = body.TryGetProperty("guild_scheduled_event_id", out var eventValue) && eventValue.ValueKind != JsonValueKind.Null
            ? GuildInput.Id(eventValue, "guild_scheduled_event_id") : null;
        bool notify = body.TryGetProperty("send_start_notification", out var flag) && flag.ValueKind == JsonValueKind.True;
        var ct = http.RequestAborted;
        await using var conn = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var db = Bound(conn, tx);
        var store = new GuildStore(conn, tx, ct);
        await LockChannel(store, channel);
        var (guild, bits) = await Authorize(http, db, store, channel, true);
        if (await db.StageInstances.AnyAsync(s => s.ChannelId == channel, ct)) return Error(400, 150006, "The Stage is already open");
        var instance = new StageInstance
        {
            Id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next(), GuildId = guild, ChannelId = channel,
            Topic = topic, PrivacyLevel = privacy, GuildScheduledEventId = eventId,
            EmptySince = await HasSpeakers(db, channel, ct) ? null : DateTime.UtcNow
        };
        db.StageInstances.Add(instance);
        await db.SaveChangesAsync(ct);
        var audience = await Audience(db, store, instance, ct);
        // Silent no-op on a mismatched/absent/wrong-status event, matching upstream's stageStarted exactly.
        var scheduledEventDispatch = await ScheduledEventsLifecycle.StageStartedAsync(db, eventId, guild, instance.Id, ct);
        await tx.CommitAsync(ct);
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        ScheduledEventsLifecycle.Publish(events, scheduledEventDispatch);
        Publish(events, audience, "STAGE_INSTANCE_CREATE", Json(instance));
        if (notify && (bits & (1UL << 17)) != 0)
        {
            var packet = JsonSerializer.SerializeToNode(Json(instance))!.AsObject();
            packet["host_id"] = GuildInput.Snow(ClientCompatibility.UserId(http));
            packet["send_start_notification"] = true;
            Publish(events, audience, "STAGE_INSTANCE_UPDATE", packet);
        }
        return Results.Json(Json(instance));
    }

    private static async Task<IResult> Patch(HttpContext http, long channelId)
    {
        var body = await Body(http);
        var ct = http.RequestAborted;
        await using var conn = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var db = Bound(conn, tx);
        var store = new GuildStore(conn, tx, ct);
        await LockChannel(store, channelId);
        await Authorize(http, db, store, channelId, true);
        var stage = await db.StageInstances.SingleOrDefaultAsync(s => s.ChannelId == channelId, ct) ?? throw Unknown();
        stage.Topic = Topic(body, false, stage.Topic);
        stage.PrivacyLevel = Privacy(body, stage.PrivacyLevel);
        await db.SaveChangesAsync(ct);
        var audience = await Audience(db, store, stage, ct);
        await tx.CommitAsync(ct);
        Publish(http.RequestServices.GetRequiredService<SpacebarEvents>(), audience, "STAGE_INSTANCE_UPDATE", Json(stage));
        return Results.Json(Json(stage));
    }

    private static async Task<IResult> Delete(HttpContext http, long channelId)
    {
        var ct = http.RequestAborted;
        await using var conn = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var db = Bound(conn, tx);
        var store = new GuildStore(conn, tx, ct);
        await LockChannel(store, channelId);
        await Authorize(http, db, store, channelId, true);
        var stage = await db.StageInstances.SingleOrDefaultAsync(s => s.ChannelId == channelId, ct) ?? throw Unknown();
        var audience = await Audience(db, store, stage, ct);
        var voices = await db.VoiceStates.AsNoTracking().Where(v => v.ChannelId == channelId && v.GuildId == stage.GuildId).ToListAsync(ct);
        await db.VoiceStates.Where(v => v.ChannelId == channelId && v.GuildId == stage.GuildId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ChannelId, (long?)null).SetProperty(v => v.GuildId, (long?)null)
                .SetProperty(v => v.Token, (string?)null).SetProperty(v => v.SelfStream, (bool?)false).SetProperty(v => v.SelfVideo, false), ct);
        await db.VoiceStreams.Where(s => s.ChannelId == channelId).ExecuteDeleteAsync(ct);
        db.StageInstances.Remove(stage);
        await db.SaveChangesAsync(ct);
        // Completes every still-ACTIVE, non-EXTERNAL scheduled event on this channel (recurring ones roll forward).
        var scheduledEventDispatches = await ScheduledEventsLifecycle.ChannelEndedAsync(db, stage.GuildId, channelId, ct);
        await tx.CommitAsync(ct);
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        ScheduledEventsLifecycle.Publish(events, scheduledEventDispatches);
        Publish(events, audience, "STAGE_INSTANCE_DELETE", Json(stage));
        foreach (var voice in voices)
            Publish(events, audience, "VOICE_STATE_UPDATE", new
            {
                guild_id = GuildInput.Snow(stage.GuildId), channel_id = (string?)null,
                user_id = voice.UserId is long user ? GuildInput.Snow(user) : null,
                session_id = voice.SessionId, deaf = voice.Deaf, mute = voice.Mute,
                self_deaf = voice.SelfDeaf, self_mute = voice.SelfMute, self_stream = false, self_video = false,
                suppress = voice.Suppress, request_to_speak_timestamp = voice.RequestToSpeakTimestamp
            });
        return Results.NoContent();
    }

    private static Task<bool> HasSpeakers(SpacebarDbContext db, long channel, CancellationToken ct) =>
        db.VoiceStates.AnyAsync(v => v.ChannelId == channel && !v.Suppress && v.RequestToSpeakTimestamp == null, ct);

    private static async Task<long[]> Audience(SpacebarDbContext db, GuildStore store, StageInstance stage, CancellationToken ct)
    {
        var candidates = await db.Members.Where(m => m.GuildId == stage.GuildId).Select(m => m.Id).ToArrayAsync(ct);
        var allowed = new List<long>(candidates.Length);
        var memo = new ChannelAccess.LoopCache();
        foreach (long user in candidates)
            if ((await ChannelAccess.BitsAsync(store, user, stage.ChannelId, memo) & GuildPerm.View) != 0) allowed.Add(user);
        return allowed.ToArray();
    }

    private static void Publish(SpacebarEvents events, long[] audience, string name, object data)
    {
        foreach (long user in audience) events.PublishToUser(user, name, data);
    }

    internal static async Task Sweep(IServiceProvider services, CancellationToken ct)
    {
        await using var conn = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var probe = Bound(conn);
        var channels = await probe.StageInstances.AsNoTracking().Select(s => s.ChannelId).ToArrayAsync(ct);
        foreach (long channel in channels)
        {
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await using var db = Bound(conn, tx);
            var store = new GuildStore(conn, tx, ct);
            await LockChannel(store, channel);
            var stage = await db.StageInstances.SingleOrDefaultAsync(s => s.ChannelId == channel, ct);
            if (stage == null) { await tx.CommitAsync(ct); continue; }
            bool speakers = await HasSpeakers(db, channel, ct);
            long[] audience = [];
            bool ended = !speakers && stage.EmptySince is DateTime empty && empty <= DateTime.UtcNow.AddMinutes(-5);
            if (ended) { audience = await Audience(db, store, stage, ct); db.StageInstances.Remove(stage); }
            else stage.EmptySince = speakers ? null : stage.EmptySince ?? DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (ended) Publish(services.GetRequiredService<SpacebarEvents>(), audience, "STAGE_INSTANCE_DELETE", Json(stage));
        }
    }
}

internal sealed class StageInstanceSweep(IServiceProvider services, ILogger<StageInstanceSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await StageInstanceEndpoints.Sweep(services, stoppingToken); }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(e, "Stage instance sweep failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
