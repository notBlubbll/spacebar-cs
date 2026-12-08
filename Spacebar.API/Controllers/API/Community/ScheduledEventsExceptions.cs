// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;
using static Spacebar.Server.ScheduledEventsValidation;

namespace Spacebar.Server;

public static partial class ScheduledEventsEndpoints
{
    private static async Task<IResult> PutException(Request r)
    {
        var item = await Visible(r);
        await Manage(r, item);
        if (item.RecurrenceRule == null) throw Invalid("recurrence_rule", "Event is not recurring.");
        var body = await r.Body();
        var exceptions = Exceptions(item);
        GuildScheduledEventException? exception;
        bool existing;
        if (r.ExceptionId is long id)
        {
            exception = exceptions.SingleOrDefault(e => e.EventExceptionId == Snow(id)) ?? throw Unknown();
            existing = true;
        }
        else
        {
            if (!body.TryGetProperty("original_scheduled_start_time", out var originalValue)) throw Invalid("original_scheduled_start_time", "This field is required.");
            DateTime original = Time(originalValue, "original_scheduled_start_time");
            exception = exceptions.SingleOrDefault(e => e.OriginalScheduledStartTime == original);
            existing = exception != null;
            if (exception == null)
            {
                if (exceptions.Count >= 100) throw Invalid("original_scheduled_start_time", "An event can have at most 100 exceptions.");
                exception = new GuildScheduledEventException
                {
                    EventExceptionId = Snow(r.Guild.Next()), EventId = Snow(item.Id), GuildId = Snow(item.GuildId),
                    OriginalScheduledStartTime = original
                };
                exceptions.Add(exception);
            }
            // POST is an upsert with full override replacement, matching the source.
            exception.ScheduledStartTime = null;
            exception.ScheduledEndTime = null;
            exception.IsCanceled = false;
        }
        if (body.TryGetProperty("scheduled_start_time", out var start)) exception.ScheduledStartTime = start.ValueKind == JsonValueKind.Null ? null : Time(start, "scheduled_start_time");
        if (body.TryGetProperty("scheduled_end_time", out var end)) exception.ScheduledEndTime = end.ValueKind == JsonValueKind.Null ? null : Time(end, "scheduled_end_time");
        if (body.TryGetProperty("is_canceled", out var canceled)) exception.IsCanceled = GuildInput.Bool(canceled, "is_canceled");
        DateTime effectiveStart = exception.ScheduledStartTime ?? exception.OriginalScheduledStartTime;
        DateTime? effectiveEnd = exception.ScheduledEndTime ?? (item.ScheduledEndTime is DateTime seriesEnd ? effectiveStart.Add(seriesEnd - item.ScheduledStartTime) : null);
        if (effectiveEnd.HasValue && effectiveEnd.Value <= effectiveStart) throw Invalid("scheduled_end_time", "End time must be after start time.");
        item.Exceptions = JsonSerializer.Serialize(exceptions, JsonOptions);
        await r.Db.SaveChangesAsync(r.Ct);
        var data = JsonSerializer.SerializeToElement(exception, JsonOptions);
        await r.Queue(item, existing ? "GUILD_SCHEDULED_EVENT_EXCEPTION_UPDATE" : "GUILD_SCHEDULED_EVENT_EXCEPTION_CREATE", data);
        return Results.Json(data);
    }

    private static async Task<IResult> DeleteException(Request r)
    {
        var item = await Visible(r);
        await Manage(r, item);
        long id = r.ExceptionId ?? throw Unknown();
        var exceptions = Exceptions(item);
        var exception = exceptions.SingleOrDefault(e => e.EventExceptionId == Snow(id)) ?? throw Unknown();
        exceptions.Remove(exception);
        item.Exceptions = JsonSerializer.Serialize(exceptions, JsonOptions);
        // Do not leave occurrence responses pointing to a removed exception.
        await r.Db.GuildScheduledEventUsers.Where(u => u.GuildId == item.GuildId && u.GuildScheduledEventId == item.Id && u.GuildScheduledEventExceptionId == id).ExecuteDeleteAsync(r.Ct);
        await r.Db.SaveChangesAsync(r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_EXCEPTION_DELETE", JsonSerializer.SerializeToElement(exception, JsonOptions));
        return Results.NoContent();
    }
}
