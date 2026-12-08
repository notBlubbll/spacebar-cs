// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;
using static Spacebar.Server.ScheduledEventsValidation;

namespace Spacebar.Server;

public static partial class ScheduledEventsEndpoints
{
    private static void RequireException(GuildScheduledEvent item, long? exception)
    {
        if (exception is long id && !Exceptions(item).Any(e => e.EventExceptionId == Snow(id) && e.EventId == Snow(item.Id) && e.GuildId == Snow(item.GuildId)))
            throw Unknown();
    }

    private static long? Cursor(Request r, string key) => r.Query(key) is string value ? GuildInput.Id(value, key) : null;

    private static JsonElement? JsonColumn(string? value) =>
        string.IsNullOrEmpty(value) ? null : JsonSerializer.Deserialize<JsonElement>(value);

    // Upstream: Number(body.response ?? 1) === 0 ? 0 : 1 -- any other value coerces to interested.
    private static int RsvpResponse(JsonElement body)
    {
        if (!body.TryGetProperty("response", out var value) || value.ValueKind == JsonValueKind.Null) return 1;
        double number;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number)) return number == 0 ? 0 : 1;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return number == 0 ? 0 : 1;
        return 1;
    }

    private static async Task<IResult> Users(Request r)
    {
        var item = await Visible(r);
        long? exception = r.ExceptionId;
        RequireException(item, exception);
        int limit = r.Query("limit") is string raw && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed == 0 ? 100 : parsed, 1, 100) : 100;
        long? before = Cursor(r, "before"), after = Cursor(r, "after");
        var query = r.Db.GuildScheduledEventUsers.Where(u => u.GuildScheduledEventId == item.Id && u.GuildId == item.GuildId && u.GuildScheduledEventExceptionId == exception && u.Response == 1);
        if (before is long b) query = query.Where(u => u.UserId < b);
        else if (after is long a) query = query.Where(u => u.UserId > a);
        query = before.HasValue ? query.OrderByDescending(u => u.UserId) : query.OrderBy(u => u.UserId);
        var users = await query.Take(limit).ToListAsync(r.Ct);
        var publicUsers = (await EfCommunityReads.PublicUsers(r.Db, users.Select(u => u.UserId), r.Ct)).ToDictionary(u => (string)u["id"]!);
        var result = new List<object>();
        foreach (var user in users)
        {
            var data = UserJson(user);
            if (publicUsers.TryGetValue(Snow(user.UserId), out var publicUser)) data["user"] = publicUser;
            if (r.Query("with_member") == "true")
            {
                var member = await r.Db.Members.SingleOrDefaultAsync(m => m.GuildId == item.GuildId && m.Id == user.UserId, r.Ct);
                if (member != null)
                {
                    var roles = await r.Db.MemberRoles.Where(m => m.Index == member.Index).Select(m => m.RoleId).ToListAsync(r.Ct);
                    data["member"] = new Dictionary<string, object?>
                    {
                        ["id"] = Snow(member.Id), ["guild_id"] = Snow(member.GuildId),
                        ["nick"] = member.Nick, ["roles"] = roles.Select(Snow).ToArray(),
                        ["joined_at"] = Utc(member.JoinedAt), ["premium_since"] = member.PremiumSince,
                        ["deaf"] = member.Deaf, ["mute"] = member.Mute, ["pending"] = member.Pending,
                        ["avatar"] = member.Avatar, ["banner"] = member.Banner, ["bio"] = member.Bio,
                        ["theme_colors"] = JsonColumn(member.ThemeColors), ["pronouns"] = member.Pronouns,
                        ["communication_disabled_until"] = member.CommunicationDisabledUntil is DateTime until ? Utc(until) : (DateTime?)null,
                        ["flags"] = member.Flags, ["avatar_decoration_data"] = JsonColumn(member.AvatarDecorationData),
                        ["display_name_styles"] = JsonColumn(member.DisplayNameStyles), ["collectibles"] = JsonColumn(member.Collectibles),
                        ["user"] = publicUsers.TryGetValue(Snow(member.Id), out var memberUser) ? memberUser : null
                    };
                }
            }
            result.Add(data);
        }
        return Results.Json(result);
    }

    private static async Task<IResult> PutMe(Request r)
    {
        var item = await Visible(r);
        if (item.Status is 3 or 4) throw Unknown();
        long? exception = r.ExceptionId;
        RequireException(item, exception);
        var body = await r.Body(true);
        int response = RsvpResponse(body);
        var user = await r.Db.GuildScheduledEventUsers.SingleOrDefaultAsync(u => u.GuildId == item.GuildId && u.GuildScheduledEventId == item.Id && u.UserId == r.User && u.GuildScheduledEventExceptionId == exception, r.Ct);
        if (user == null)
        {
            user = new GuildScheduledEventUser
            {
                Id = r.Guild.Next(), GuildId = item.GuildId, GuildScheduledEventId = item.Id,
                UserId = r.User, GuildScheduledEventExceptionId = exception
            };
            r.Db.GuildScheduledEventUsers.Add(user);
        }
        user.Response = response;
        await r.Db.SaveChangesAsync(r.Ct);
        await r.Queue(item, "GUILD_SCHEDULED_EVENT_USER_ADD", UserJson(user, true));
        return Results.Json(UserJson(user));
    }

    private static async Task<IResult> DeleteMe(Request r)
    {
        var item = await Visible(r);
        long? exception = r.ExceptionId;
        RequireException(item, exception);
        var user = await r.Db.GuildScheduledEventUsers.SingleOrDefaultAsync(u => u.GuildId == item.GuildId && u.GuildScheduledEventId == item.Id && u.UserId == r.User && u.GuildScheduledEventExceptionId == exception, r.Ct);
        if (user != null)
        {
            r.Db.GuildScheduledEventUsers.Remove(user);
            await r.Db.SaveChangesAsync(r.Ct);
            await r.Queue(item, "GUILD_SCHEDULED_EVENT_USER_REMOVE", UserJson(user, true));
        }
        return Results.NoContent();
    }

    private static IEnumerable<string> QueryIds(Request r, string name, int max) =>
        r.Http.Request.Query.Where(q => q.Key == name || q.Key == name + "[]").SelectMany(q => q.Value)
            .Where(v => v != null).SelectMany(v => v!.Split(',', StringSplitOptions.RemoveEmptyEntries)).Take(max);

    private static Task<IResult> Counts(Request r) => Counts(r, r.EventId);

    private static async Task<IResult> Counts(Request r, long eventId)
    {
        var item = await Visible(r, eventId);
        var ids = QueryIds(r, "guild_scheduled_event_exception_ids", 10).Select(s => GuildInput.Id(s, "guild_scheduled_event_exception_ids")).Distinct().ToArray();
        foreach (long id in ids) RequireException(item, id);
        var baseUsers = await r.Db.GuildScheduledEventUsers.Where(u => u.GuildScheduledEventId == item.Id && u.GuildId == item.GuildId && u.GuildScheduledEventExceptionId == null && u.Response == 1).Select(u => u.UserId).ToListAsync(r.Ct);
        var result = new Dictionary<string, int>();
        if (ids.Length > 0)
        {
            var overrides = await r.Db.GuildScheduledEventUsers.Where(u => u.GuildScheduledEventId == item.Id && u.GuildId == item.GuildId && u.GuildScheduledEventExceptionId.HasValue && ids.Contains(u.GuildScheduledEventExceptionId.Value)).ToListAsync(r.Ct);
            foreach (long id in ids)
            {
                var interested = baseUsers.ToHashSet();
                foreach (var user in overrides.Where(u => u.GuildScheduledEventExceptionId == id))
                    if (user.Response == 1) interested.Add(user.UserId); else interested.Remove(user.UserId);
                result[Snow(id)] = interested.Count;
            }
        }
        return Results.Json(new { guild_scheduled_event_count = baseUsers.Count, guild_scheduled_event_exception_counts = result });
    }

    private static async Task<IResult> Mine(Request r)
    {
        var guilds = QueryIds(r, "guild_ids", 200).Select(text => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : 0).Where(id => id > 0).Distinct().ToArray();
        if (guilds.Length == 0) return Results.Json(Array.Empty<object>());
        // Upstream only filters submitted guild IDs; tighten this to current membership and visibility.
        var rows = await (from attendee in r.Db.GuildScheduledEventUsers
                          join item in r.Db.GuildScheduledEvents on new { Id = attendee.GuildScheduledEventId, attendee.GuildId } equals new { item.Id, item.GuildId }
                          join member in r.Db.Members on new { attendee.GuildId, Id = attendee.UserId } equals new { member.GuildId, member.Id }
                          where attendee.UserId == r.User && guilds.Contains(attendee.GuildId)
                          select new { Attendee = attendee, Event = item }).ToListAsync(r.Ct);
        var result = new List<object>();
        foreach (var row in rows)
            if (await CanSee(r.Db, r.Guild.Db, r.User, row.Event, r.Ct)) result.Add(UserJson(row.Attendee));
        return Results.Json(result);
    }
}
