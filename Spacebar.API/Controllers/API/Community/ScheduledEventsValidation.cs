// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577.
using System.Globalization;
using System.Text.Json;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class ScheduledEventsValidation
{
    // Named JsonOptions, not Json: this project also references the JsonSchema.Net package,
    // whose root "Json" namespace always wins simple-name lookup over a using-static member,
    // so any file outside this type that wrote the bare identifier "Json" would hit
    // CS0118 ('Json' is a namespace but is used like a variable).
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static string Snow(long id) => id.ToString(CultureInfo.InvariantCulture);
    internal static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    internal static GuildError Invalid(string field, string message) => new(400, 50035, $"Invalid form body: {field}: {message}");
    internal static GuildError Unknown() => new(404, 10070, "Unknown Guild Scheduled Event");

    internal static DateTime Time(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            throw Invalid(field, "Invalid ISO8601 timestamp.");
        return date.UtcDateTime;
    }

    internal static int Status(int current, JsonElement body)
    {
        int next = body.TryGetProperty("status", out var value) ? GuildInput.Number(value, "status", 1, 4) : current;
        if (current == 1 && next is 1 or 2 or 4 || current == 2 && next is 2 or 3) return next;
        throw Invalid("status", "Invalid status transition; completed/canceled events are immutable.");
    }

    internal static void Apply(GuildScheduledEvent item, JsonElement body, bool creating, DateTime now)
    {
        if (creating)
            foreach (string field in new[] { "name", "entity_type", "scheduled_start_time" })
                if (!body.TryGetProperty(field, out _)) throw Invalid(field, "This field is required.");
        if (body.TryGetProperty("name", out var name))
        {
            string text = GuildInput.String(name, "name", 1, 100).Trim();
            if (text.Length == 0) throw Invalid("name", "Must not be blank.");
            item.Name = text;
        }
        if (body.TryGetProperty("description", out var description))
            item.Description = description.ValueKind == JsonValueKind.Null ? null : GuildInput.String(description, "description", 0, 1000).Trim();
        if (body.TryGetProperty("privacy_level", out var privacy)) item.PrivacyLevel = GuildInput.Number(privacy, "privacy_level", 2, 2);
        if (body.TryGetProperty("entity_type", out var type)) item.EntityType = GuildInput.Number(type, "entity_type", 1, 3);
        if (body.TryGetProperty("scheduled_start_time", out var start))
        {
            DateTime parsed = Time(start, "scheduled_start_time");
            if (item.Status == 1 && (creating || parsed != item.ScheduledStartTime) && parsed < now.AddMinutes(-1))
                throw Invalid("scheduled_start_time", "Cannot schedule event in the past.");
            item.ScheduledStartTime = parsed;
        }
        if (body.TryGetProperty("scheduled_end_time", out var end))
            item.ScheduledEndTime = end.ValueKind == JsonValueKind.Null ? null : Time(end, "scheduled_end_time");
        if (body.TryGetProperty("channel_id", out var channel)) item.ChannelId = channel.ValueKind == JsonValueKind.Null ? null : GuildInput.Id(channel, "channel_id");
        if (body.TryGetProperty("entity_metadata", out var metadata))
        {
            if (metadata.ValueKind == JsonValueKind.Null) item.EntityMetadata = null;
            else
            {
                if (metadata.ValueKind != JsonValueKind.Object) throw Invalid("entity_metadata", "Expected an object.");
                string? location = metadata.TryGetProperty("location", out var loc) && loc.ValueKind != JsonValueKind.Null
                    ? GuildInput.String(loc, "entity_metadata.location", 0, 100).Trim() : null;
                item.EntityMetadata = string.IsNullOrEmpty(location) ? null : JsonSerializer.Serialize(new { location });
            }
        }
        if (body.TryGetProperty("recurrence_rule", out var recurrence))
        {
            if (recurrence.ValueKind == JsonValueKind.Null) item.RecurrenceRule = null;
            else
            {
                if (recurrence.ValueKind != JsonValueKind.Object) throw Invalid("recurrence_rule", "Expected an object.");
                string serialized = JsonSerializer.Serialize(recurrence);
                if (serialized.Length > 2048) throw Invalid("recurrence_rule", "Must be 2048 or fewer serialized characters.");
                ValidateRule(recurrence);
                item.RecurrenceRule = serialized;
            }
        }
        if (body.TryGetProperty("auto_start", out var autoStart)) item.AutoStart = GuildInput.Bool(autoStart, "auto_start");
        if (body.TryGetProperty("image", out var image) && image.ValueKind != JsonValueKind.Null)
            throw new GuildError(501, 0, "Scheduled event image uploads are not implemented; omit image or send null.");
        if (body.TryGetProperty("image", out _)) item.Image = null;
        if (item.ScheduledEndTime is DateTime finish && finish <= item.ScheduledStartTime)
            throw Invalid("scheduled_end_time", "End time must be after start time.");
        if (item.EntityType == 3)
        {
            item.ChannelId = null;
            if (item.EntityMetadata == null) throw Invalid("entity_metadata.location", "This field is required.");
            if (item.ScheduledEndTime == null) throw Invalid("scheduled_end_time", "This field is required.");
        }
        else
        {
            item.EntityMetadata = null;
            if (item.ChannelId == null) throw Invalid("channel_id", "This field is required.");
        }
    }

    private static void ValidateRule(JsonElement rule)
    {
        if (rule.TryGetProperty("frequency", out var frequency)) GuildInput.Number(frequency, "recurrence_rule.frequency", 0, 3);
        if (rule.TryGetProperty("interval", out var interval)) GuildInput.Number(interval, "recurrence_rule.interval", 1, 1000);
        if (rule.TryGetProperty("end", out var end) && end.ValueKind != JsonValueKind.Null) Time(end, "recurrence_rule.end");
        if (rule.TryGetProperty("by_weekday", out var weekdays) && weekdays.ValueKind != JsonValueKind.Null)
        {
            if (weekdays.ValueKind != JsonValueKind.Array || weekdays.GetArrayLength() > 7) throw Invalid("recurrence_rule.by_weekday", "Expected up to seven weekdays.");
            foreach (var day in weekdays.EnumerateArray()) GuildInput.Number(day, "recurrence_rule.by_weekday", 0, 6);
        }
        if (rule.TryGetProperty("by_n_weekday", out var nth) && nth.ValueKind != JsonValueKind.Null)
        {
            if (nth.ValueKind != JsonValueKind.Array || nth.GetArrayLength() > 7) throw Invalid("recurrence_rule.by_n_weekday", "Expected an array.");
            foreach (var entry in nth.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("n", out var n) || !entry.TryGetProperty("day", out var day))
                    throw Invalid("recurrence_rule.by_n_weekday", "Expected n and day.");
                GuildInput.Number(n, "recurrence_rule.by_n_weekday.n", 1, 5);
                GuildInput.Number(day, "recurrence_rule.by_n_weekday.day", 0, 6);
            }
        }
    }

    internal static List<GuildScheduledEventException> Exceptions(GuildScheduledEvent item) =>
        JsonSerializer.Deserialize<List<GuildScheduledEventException>>(item.Exceptions, JsonOptions) ?? [];

    internal static DateTime? Next(GuildScheduledEvent item, DateTime now)
    {
        if (item.RecurrenceRule == null) return null;
        using var document = JsonDocument.Parse(item.RecurrenceRule);
        var rule = document.RootElement;
        DateTime end = rule.TryGetProperty("end", out var until) && until.ValueKind != JsonValueKind.Null ? Time(until, "recurrence_rule.end") : DateTime.MaxValue;
        var canceled = Exceptions(item).Where(e => e.IsCanceled).Select(e => e.OriginalScheduledStartTime).ToHashSet();
        DateTime? next = item.ScheduledStartTime;
        // Like the pinned helper: bounded catch-up, and count is metadata (not an occurrence counter).
        for (int i = 0; i < 1000; i++)
        {
            next = Step(next.Value, rule);
            if (next == null || next > end) return null;
            if (next > now && !canceled.Contains(next.Value)) return next;
        }
        return null;
    }

    private static int Weekday(DateTime date) => ((int)date.DayOfWeek + 6) % 7;
    private static DateTime? Step(DateTime from, JsonElement rule)
    {
        if (!rule.TryGetProperty("frequency", out var frequency)) return null;
        int interval = rule.TryGetProperty("interval", out var value) ? value.GetInt32() : 1;
        try
        {
            switch (frequency.GetInt32())
            {
                case 0:
                    // JS setUTCFullYear rolls Feb 29 to March 1 (DateTime.AddYears clamps).
                    return new DateTime(from.Year + interval, from.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(from.Day - 1).Add(from.TimeOfDay);
                case 1:
                    for (int offset = interval; offset <= interval * 24; offset += interval)
                    {
                        DateTime month = new DateTime(from.Year, from.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(offset);
                        if (rule.TryGetProperty("by_n_weekday", out var nth) && nth.ValueKind == JsonValueKind.Array && nth.GetArrayLength() > 0)
                        {
                            var first = nth[0];
                            int day = first.GetProperty("day").GetInt32(), n = first.GetProperty("n").GetInt32();
                            var next = month.AddDays((day - Weekday(month) + 7) % 7 + (n - 1) * 7).Add(from.TimeOfDay);
                            if (next.Month == month.Month) return next;
                        }
                        else if (from.Day <= DateTime.DaysInMonth(month.Year, month.Month)) return month.AddDays(from.Day - 1).Add(from.TimeOfDay);
                    }
                    return null;
                case 2: return from.AddDays(7 * interval);
                case 3:
                    DateTime start = from.AddDays(interval);
                    if (!rule.TryGetProperty("by_weekday", out var days) || days.ValueKind != JsonValueKind.Array || days.GetArrayLength() == 0) return start;
                    var allowed = days.EnumerateArray().Select(d => d.GetInt32()).ToHashSet();
                    for (int offset = 0; offset < 7; offset++) if (allowed.Contains(Weekday(start.AddDays(offset)))) return start.AddDays(offset);
                    return null;
                default: return null;
            }
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
