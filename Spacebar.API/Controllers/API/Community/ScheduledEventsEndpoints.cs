// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 scheduled-events routes.
// Doc coverage for pages/resources/guild-scheduled-event.mdx
// (https://docs.discord.food/resources/guild-scheduled-event, discord-userdoccers master): every
// RouteHeader on that page is served by this controller (mapped from Program.cs via
// MapScheduledEvents):
//   GET    /users/@me/scheduled-events
//   GET    /guilds/{guild.id}/scheduled-events
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   POST   /guilds/{guild.id}/scheduled-events
//   PATCH  /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   POST   /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions
//   PATCH  /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions/{guild_scheduled_event_exception.id}
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions/{guild_scheduled_event_exception.id}
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/counts
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users
//   PUT    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/@me
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/@me
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users
//   PUT    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users/@me
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users/@me
// Exception CRUD lives in ScheduledEventsExceptions.cs, the subscription routes in
// ScheduledEventsUsers.cs, the sweep/recurrence lifecycle in ScheduledEventsLifecycle.cs, and
// creation limits, status transitions and serializers in ScheduledEventsEndpoints.cs /
// ScheduledEventsValidation.cs.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;
using static Spacebar.Server.ScheduledEventsValidation;

namespace Spacebar.Server;

public static partial class ScheduledEventsEndpoints
{
    private const ulong ManageEvents = 1UL << 33, CreateEvents = 1UL << 44;
    private const string EventPath = "/api/guilds/{guildId:long}/scheduled-events";

    public static IServiceCollection AddScheduledEvents(this IServiceCollection services)
    {
        services.AddHostedService<ScheduledEventsSweep>();
        return services;
    }

    public static void MapScheduledEvents(this WebApplication app)
    {
        Map(app, "GET", EventPath, List);
        Map(app, "POST", EventPath, Create);
        Map(app, "GET", EventPath + "/{eventId:long}", Get);
        Map(app, "PATCH", EventPath + "/{eventId:long}", Patch);
        Map(app, "DELETE", EventPath + "/{eventId:long}", Delete);
        Map(app, "GET", EventPath + "/{eventId:long}/users/counts", Counts);
        // Upstream answers a non-numeric event id with zero counts instead of a route miss.
        Map(app, "GET", EventPath + "/{eventId}/users/counts", CountsRaw);
        Map(app, "POST", EventPath + "/{eventId:long}/images", UploadImage);
        Map(app, "GET", EventPath + "/{eventId:long}/users", Users);
        Map(app, "PUT", EventPath + "/{eventId:long}/users/@me", PutMe);
        Map(app, "DELETE", EventPath + "/{eventId:long}/users/@me", DeleteMe);
        Map(app, "GET", EventPath + "/{eventId:long}/{exceptionId:long}/users", Users);
        Map(app, "PUT", EventPath + "/{eventId:long}/{exceptionId:long}/users/@me", PutMe);
        Map(app, "DELETE", EventPath + "/{eventId:long}/{exceptionId:long}/users/@me", DeleteMe);
        Map(app, "POST", EventPath + "/{eventId:long}/exceptions", PutException);
        Map(app, "PATCH", EventPath + "/{eventId:long}/exceptions/{exceptionId:long}", PutException);
        Map(app, "DELETE", EventPath + "/{eventId:long}/exceptions/{exceptionId:long}", DeleteException);
        Map(app, "GET", "/api/users/@me/scheduled-events", Mine);
    }

    private sealed class Request(HttpContext http, SpacebarDbContext db, GuildRequest guild)
    {
        internal HttpContext Http => http;
        internal SpacebarDbContext Db => db;
        internal GuildRequest Guild => guild;
        internal CancellationToken Ct => http.RequestAborted;
        internal long User => guild.User;
        internal long GuildId => guild.Guild;
        internal long EventId => guild.Id("eventId");
        internal long? ExceptionId => http.Request.RouteValues.ContainsKey("exceptionId") ? guild.Id("exceptionId") : null;
        internal string? Query(string name) => http.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
        internal async Task<JsonElement> Body(bool optional = false)
        {
            if (optional && http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                return JsonSerializer.SerializeToElement(new { });
            MediaStore.Limit(http.Request, 32768);
            using var document = JsonDocument.Parse(await MediaStore.ReadBounded(http.Request.Body, 32768, Ct));
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
            return document.RootElement.Clone();
        }
        internal Task Queue(GuildScheduledEvent item, string name, object data) => QueueEvent(guild, item, name, data);
    }

    private static void Map(WebApplication app, string method, string path, Func<Request, Task<IResult>> handler)
    {
        app.MapMethods(path, [method], (Func<HttpContext, Task<IResult>>)(async http =>
        {
            var ct = http.RequestAborted;
            var services = http.RequestServices;
            long? user = await services.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization, ct);
            if (user == null) return SpacebarHttp.Unauthenticated(http.Request);
            try
            {
                await using var connection = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
                await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await using var db = EfCommunityReads.Bound(connection, tx);
                var guild = new GuildRequest(http, new GuildStore(connection, tx, ct), user.Value, services.GetRequiredService<SpacebarSnowflake>());
                var request = new Request(http, db, guild);
                if (http.Request.RouteValues.ContainsKey("guildId"))
                {
                    // discord-oss scheduled-events.ts calls Member.IsInGuildOrFail, which surfaces
                    // UNKNOWN_MEMBER (404 10007) for a non-member, same as GuildRequest.Authority.
                    await guild.Authority(request.GuildId);
                    if (method != "GET")
                        // Serialize limits, exception JSON edits and RSVP upserts, across host processes.
                        _ = await guild.Db.Scalar("SELECT id FROM dbo.guilds WITH (UPDLOCK,HOLDLOCK) WHERE id=@g", ("g", request.GuildId));
                }
                var result = await handler(request);
                await tx.CommitAsync(ct);
                var events = services.GetRequiredService<SpacebarEvents>();
                foreach (var (recipient, name, data) in guild.Events) events.PublishToUser(recipient, name, data);
                return result;
            }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return GuildError.Invalid("JSON").Result; }
            catch (BadHttpRequestException error) { return Results.Json(new { code = 50035, message = error.Message }, statusCode: error.StatusCode); }
            catch (SqlException error) when (error.Number is 1205 or 2601 or 2627 or 547) { return Conflict(); }
            catch (DbUpdateException error) when (error.InnerException is SqlException { Number: 1205 or 2601 or 2627 or 547 }) { return Conflict(); }
        }));
    }

    private static IResult Conflict() => Results.Json(new { code = 0, message = "Conflicting scheduled event operation; retry." }, statusCode: 409);

    private static Task<GuildScheduledEvent> Visible(Request r) => Visible(r, r.EventId);

    private static async Task<GuildScheduledEvent> Visible(Request r, long eventId)
    {
        var item = await r.Db.GuildScheduledEvents.SingleOrDefaultAsync(e => e.Id == eventId && e.GuildId == r.GuildId, r.Ct) ?? throw Unknown();
        if (!await CanSee(r.Db, r.Guild.Db, r.User, item, r.Ct)) throw Unknown();
        return item;
    }

    internal static async Task<bool> CanSee(SpacebarDbContext db, GuildStore store, long user, GuildScheduledEvent item, CancellationToken ct)
    {
        if (item.ChannelId is not long channel) return true;
        return await db.Channels.AnyAsync(c => c.Id == channel && c.GuildId == item.GuildId, ct) &&
            (await ChannelAccess.BitsAsync(store, user, channel) & GuildPerm.View) != 0;
    }

    private static async Task Manage(Request r, GuildScheduledEvent? item = null)
    {
        ulong bits = (await r.Guild.Authority(r.GuildId)).Bits;
        if ((bits & ManageEvents) != 0 || (bits & CreateEvents) != 0 && (item == null || item.CreatorId == r.User)) return;
        throw GuildError.Denied();
    }

    private static async Task ValidateChannel(Request r, GuildScheduledEvent item)
    {
        if (item.ChannelId is not long channel) return;
        int expected = item.EntityType == 1 ? 13 : 2;
        if (!await r.Db.Channels.AnyAsync(c => c.Id == channel && c.GuildId == item.GuildId && c.Type == expected, r.Ct))
            throw Invalid("channel_id", "Invalid channel for this guild/event type.");
        if ((await ChannelAccess.BitsAsync(r.Guild.Db, r.User, channel) & GuildPerm.View) == 0) throw GuildError.Channel();
    }

    internal static async Task QueueEvent(GuildRequest request, GuildScheduledEvent item, string name, object data)
    {
        // Never use PublishToGuild: event/RSVP/exception payloads must not leak private channel IDs.
        request.Emit(await request.Audience(item.GuildId, item.ChannelId), name, data);
    }

    internal static async Task<Dictionary<string, object?>> Serialize(SpacebarDbContext db, GuildScheduledEvent item, CancellationToken ct, bool count = true, int? knownCount = null)
    {
        var result = new Dictionary<string, object?>
        {
            ["id"] = Snow(item.Id), ["guild_id"] = Snow(item.GuildId),
            ["channel_id"] = item.ChannelId is long channel ? Snow(channel) : null,
            ["creator_id"] = item.CreatorId is long creator ? Snow(creator) : null,
            ["name"] = item.Name, ["description"] = item.Description,
            ["scheduled_start_time"] = Utc(item.ScheduledStartTime),
            ["scheduled_end_time"] = item.ScheduledEndTime is DateTime end ? Utc(end) : null,
            ["auto_start"] = item.AutoStart, ["privacy_level"] = item.PrivacyLevel, ["status"] = item.Status,
            ["entity_type"] = item.EntityType, ["entity_id"] = item.EntityId is long entity ? Snow(entity) : null,
            ["entity_metadata"] = item.EntityMetadata == null ? null : JsonSerializer.Deserialize<JsonElement>(item.EntityMetadata),
            ["sku_ids"] = Array.Empty<string>(), ["image"] = item.Image,
            ["recurrence_rule"] = item.RecurrenceRule == null ? null : JsonSerializer.Deserialize<JsonElement>(item.RecurrenceRule),
            ["guild_scheduled_event_exceptions"] = JsonSerializer.SerializeToElement(Exceptions(item), JsonOptions)
        };
        if (item.CreatorId is long user && await EfCommunityReads.PublicUser(db, user, ct) is { } publicUser) result["creator"] = publicUser;
        if (knownCount is int known) result["user_count"] = known;
        else if (count) result["user_count"] = await db.GuildScheduledEventUsers.CountAsync(u => u.GuildScheduledEventId == item.Id && u.GuildId == item.GuildId && u.GuildScheduledEventExceptionId == null && u.Response == 1, ct);
        return result;
    }

    internal static Dictionary<string, object?> UserJson(GuildScheduledEventUser user, bool guild = false)
    {
        var result = new Dictionary<string, object?>
        {
            ["guild_scheduled_event_id"] = Snow(user.GuildScheduledEventId),
            ["guild_scheduled_event_exception_id"] = user.GuildScheduledEventExceptionId is long id ? Snow(id) : null,
            ["user_id"] = Snow(user.UserId), ["response"] = user.Response
        };
        if (guild) result["guild_id"] = Snow(user.GuildId);
        return result;
    }

    private static async Task<IResult> List(Request r)
    {
        var items = await r.Db.GuildScheduledEvents.Where(e => e.GuildId == r.GuildId && (e.Status == 1 || e.Status == 2)).OrderBy(e => e.ScheduledStartTime).ThenBy(e => e.Id).ToListAsync(r.Ct);
        bool withCount = r.Query("with_user_count") == "true";
        // Matches upstream's ScheduledEvents.userCounts: one grouped query for the whole page
        // instead of a COUNT per event (the list can hold up to the 100-active-event cap).
        Dictionary<long, int>? counts = null;
        if (withCount && items.Count > 0)
        {
            var ids = items.Select(i => i.Id).ToArray();
            counts = await r.Db.GuildScheduledEventUsers
                .Where(u => ids.Contains(u.GuildScheduledEventId) && u.GuildScheduledEventExceptionId == null && u.Response == 1)
                .GroupBy(u => u.GuildScheduledEventId)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Id, g => g.Count, r.Ct);
        }
        var result = new List<object>();
        foreach (var item in items)
            if (await CanSee(r.Db, r.Guild.Db, r.User, item, r.Ct))
                result.Add(await Serialize(r.Db, item, r.Ct, withCount, withCount ? counts!.GetValueOrDefault(item.Id) : null));
        return Results.Json(result);
    }

    private static async Task<IResult> Get(Request r) => Results.Json(await Serialize(r.Db, await Visible(r), r.Ct, r.Query("with_user_count") == "true"));

    private static async Task<IResult> Create(Request r)
    {
        await Manage(r);
        if (await r.Db.GuildScheduledEvents.CountAsync(e => e.GuildId == r.GuildId && (e.Status == 1 || e.Status == 2), r.Ct) >= 100)
            throw Invalid("guild_id", "Maximum number of scheduled events reached (100).");
        var item = new GuildScheduledEvent { Id = r.Guild.Next(), GuildId = r.GuildId, CreatorId = r.User };
        var body = await r.Body();
        Apply(item, body, true, DateTime.UtcNow);
        var previousImage = await ApplyImage(r, item, body);
        await ValidateChannel(r, item);
        r.Db.GuildScheduledEvents.Add(item);
        await r.Db.SaveChangesAsync(r.Ct);
        await DeleteImage(r, item, previousImage);
        // Upstream emits CREATE before the creator's implicit interested RSVP.
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_CREATE", await Serialize(r.Db, item, r.Ct));
        var attendee = new GuildScheduledEventUser { Id = r.Guild.Next(), GuildId = item.GuildId, GuildScheduledEventId = item.Id, UserId = r.User };
        r.Db.GuildScheduledEventUsers.Add(attendee);
        await r.Db.SaveChangesAsync(r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_USER_ADD", UserJson(attendee, true));
        await Audit(r, item, 100);
        return Results.Json(await Serialize(r.Db, item, r.Ct));
    }

    private static async Task<IResult> Patch(Request r)
    {
        var item = await Visible(r);
        await Manage(r, item);
        var before = await Serialize(r.Db, item, r.Ct, false);
        var body = await r.Body();
        int status = Status(item.Status, body);
        Apply(item, body, false, DateTime.UtcNow);
        var previousImage = await ApplyImage(r, item, body);
        await ValidateChannel(r, item);
        if (status != item.Status && item.EntityType == 1 && item.ChannelId is long stageChannel)
        {
            const ulong moderator = GuildPerm.Channels | (1UL << 22) | (1UL << 24);
            if ((await ChannelAccess.BitsAsync(r.Guild.Db, r.User, stageChannel) & moderator) != moderator) throw GuildError.Denied();
            await StageTransition(r, item, status);
        }
        ScheduledEventsLifecycle.SetStatus(item, status, DateTime.UtcNow);
        await r.Db.SaveChangesAsync(r.Ct);
        await DeleteImage(r, item, previousImage);
        var result = await Serialize(r.Db, item, r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_UPDATE", result);
        // Existing viewers of an event moved into a private channel get no private target data.
        // A later refresh removes it; do not broadcast the new channel ID to the old audience.
        await Audit(r, item, 101, before);
        return Results.Json(result);
    }

    private static async Task StageTransition(Request r, GuildScheduledEvent item, int status)
    {
        long channel = item.ChannelId!.Value;
        var stage = await r.Db.StageInstances.SingleOrDefaultAsync(s => s.GuildId == item.GuildId && s.ChannelId == channel, r.Ct);
        if (stage?.GuildScheduledEventId is long linked && linked != item.Id)
            throw Invalid("channel_id", "Stage is linked to another scheduled event.");
        if (status == 2 && stage == null)
        {
            stage = new StageInstance
            {
                Id = r.Guild.Next(), GuildId = item.GuildId, ChannelId = channel, Topic = item.Name,
                PrivacyLevel = item.PrivacyLevel, GuildScheduledEventId = item.Id,
                EmptySince = await r.Db.VoiceStates.AnyAsync(v => v.GuildId == item.GuildId && v.ChannelId == channel && !v.Suppress && v.RequestToSpeakTimestamp == null, r.Ct) ? null : DateTime.UtcNow
            };
            r.Db.StageInstances.Add(stage);
            await r.Db.SaveChangesAsync(r.Ct);
            item.EntityId = stage.Id;
            await r.Queue(item, "STAGE_INSTANCE_CREATE", StageInstanceEndpoints.Json(stage));
        }
        else if (status == 2 && stage != null)
        {
            stage.GuildScheduledEventId = item.Id;
            item.EntityId = stage.Id;
            await r.Db.SaveChangesAsync(r.Ct);
            await r.Queue(item, "STAGE_INSTANCE_UPDATE", StageInstanceEndpoints.Json(stage));
        }
        else if (status == 3 && stage != null)
        {
            var voices = await r.Db.VoiceStates.AsNoTracking().Where(v => v.ChannelId == channel && v.GuildId == item.GuildId).ToListAsync(r.Ct);
            await r.Db.VoiceStates.Where(v => v.ChannelId == channel && v.GuildId == item.GuildId)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.ChannelId, (long?)null).SetProperty(v => v.GuildId, (long?)null)
                    .SetProperty(v => v.Token, (string?)null).SetProperty(v => v.SelfStream, (bool?)false).SetProperty(v => v.SelfVideo, false), r.Ct);
            await r.Db.VoiceStreams.Where(s => s.ChannelId == channel).ExecuteDeleteAsync(r.Ct);
            r.Db.StageInstances.Remove(stage);
            await r.Db.SaveChangesAsync(r.Ct);
            await r.Queue(item, "STAGE_INSTANCE_DELETE", StageInstanceEndpoints.Json(stage));
            foreach (var voice in voices)
                await r.Queue(item, "VOICE_STATE_UPDATE", new
                {
                    guild_id = Snow(item.GuildId), channel_id = (string?)null,
                    user_id = voice.UserId is long user ? Snow(user) : null, session_id = voice.SessionId,
                    deaf = voice.Deaf, mute = voice.Mute, self_deaf = voice.SelfDeaf, self_mute = voice.SelfMute,
                    self_stream = false, self_video = false, suppress = voice.Suppress,
                    request_to_speak_timestamp = voice.RequestToSpeakTimestamp
                });
        }
    }

    private static async Task<IResult> Delete(Request r)
    {
        var item = await Visible(r);
        await Manage(r, item);
        var result = await Serialize(r.Db, item, r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_DELETE", result);
        // Stage rows are parent-owned, with no scheduled FK; release their link explicitly.
        await r.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.stage_instances SET guild_scheduled_event_id=NULL WHERE guild_id={item.GuildId} AND guild_scheduled_event_id={item.Id}", r.Ct);
        r.Db.GuildScheduledEvents.Remove(item);
        await r.Db.SaveChangesAsync(r.Ct);
        await Audit(r, item, 102, result);
        return Results.NoContent();
    }

    // JSON data-URI counterpart of the images endpoint (upstream handleFile('/guild-events/:id')).
    // Returns the replaced hash so the caller can delete it after the row is saved.
    private static async Task<string?> ApplyImage(Request r, GuildScheduledEvent item, JsonElement body)
    {
        if (!body.TryGetProperty("image", out var image)) return null;
        string? previous = item.Image;
        item.Image = image.ValueKind == JsonValueKind.Null
            ? null : await AccountEndpoints.SaveGuildImage(r.Http, "guild-events", item.Id, image, r.Ct);
        return previous == item.Image ? null : previous;
    }

    private static async Task DeleteImage(Request r, GuildScheduledEvent item, string? hash)
    {
        if (hash == null) return;
        var services = r.Http.RequestServices;
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.DeleteAsync($"guild-events/{item.Id}/{hash}", r.Ct);
    }

    // POST /guilds/:id/scheduled-events/:event_id/images: store the upload under the upstream
    // guild-events CDN key, keep the content hash on the event and return the CDN upload shape.
    private static async Task<IResult> UploadImage(Request r)
    {
        var item = await Visible(r);
        await Manage(r, item);
        var services = r.Http.RequestServices;
        var policy = await CdnPolicy.Load(r.Http);
        var (_, data) = await MediaStore.Multipart(r.Http.Request, policy.Max, r.Ct);
        var info = MediaContent.Detect(data);
        if (!info.Mime.StartsWith("image/", StringComparison.Ordinal)) throw Invalid("image", "Invalid image format.");
        var before = await Serialize(r.Db, item, r.Ct, false);
        string hash = Convert.ToHexStringLower(MD5.HashData(data));
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(), services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        await store.Write($"guild-events/{item.Id}/{hash}", data, r.Ct);
        string? previous = item.Image;
        item.Image = hash;
        await r.Db.SaveChangesAsync(r.Ct);
        await DeleteImage(r, item, previous == hash ? null : previous);
        var result = await Serialize(r.Db, item, r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_UPDATE", result);
        await Audit(r, item, 101, before);
        return Results.Json(new { id = hash, content_type = info.Mime, size = data.Length, url = policy.Endpoint(r.Http) + "/guild-events/" + Snow(item.Id) + "/" + hash });
    }

    private static async Task<IResult> CountsRaw(Request r)
    {
        string raw = r.Http.Request.RouteValues["eventId"] as string ?? "";
        if (raw.Length == 0 || !raw.All(char.IsAsciiDigit))
            return Results.Json(new { guild_scheduled_event_count = 0, guild_scheduled_event_exception_counts = new Dictionary<string, int>() });
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long eventId)) throw Unknown();
        return await Counts(r, eventId);
    }

    private static async Task Audit(Request r, GuildScheduledEvent item, int action, Dictionary<string, object?>? before = null)
    {
        var after = action == 102 ? new Dictionary<string, object?>() : await Serialize(r.Db, item, r.Ct, false);
        // Upstream audits "location" (entity_metadata.location), not the raw entity_metadata blob.
        static object? Field(Dictionary<string, object?>? source, string key) =>
            key == "location"
                ? source?.GetValueOrDefault("entity_metadata") is JsonElement { ValueKind: JsonValueKind.Object } metadata &&
                  metadata.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.String
                    ? location.GetString() : null
                : source?.GetValueOrDefault(key);
        string[] fields = ["name", "description", "channel_id", "privacy_level", "status", "entity_type", "location", "image", "recurrence_rule", "scheduled_start_time", "scheduled_end_time"];
        var changes = fields.Where(key => JsonSerializer.Serialize(Field(before, key)) != JsonSerializer.Serialize(Field(after, key)))
            .Select(key => new { key, old_value = Field(before, key), new_value = Field(after, key) }).ToArray();
        string? reason = r.Http.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var header) ? Uri.UnescapeDataString(header.ToString()) : null;
        if (reason?.Length > 512) throw Invalid("X-Audit-Log-Reason", "Must be 512 or fewer characters.");
        // Existing schema constrains target_id to users/guilds; preserve resource ID in options.
        await r.Guild.Db.Write("""
            INSERT dbo.audit_logs (id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES (@id,@g,@u,NULL,@action,@changes,@options,@reason)
            """, ("id", r.Guild.Next()), ("g", item.GuildId), ("u", r.User), ("action", action),
            ("changes", JsonSerializer.Serialize(changes)), ("options", JsonSerializer.Serialize(new { _target = Snow(item.Id) })), ("reason", reason));
    }
}
