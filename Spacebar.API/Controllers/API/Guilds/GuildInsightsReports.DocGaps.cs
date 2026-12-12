// SPDX-License-Identifier: AGPL-3.0-or-later
// Documentation gaps for https://docs.discord.food/resources/guild-analytics
// (discord-userdoccers master, pages/resources/guild-analytics.mdx RouteHeader blocks).
//
// Already served by Controllers/API/Guilds/GuildInsightsReports.cs (discord-oss
// src/api/routes/guilds/#guild_id/analytics.ts report table) and therefore not repeated here:
//   GET /guilds/{guild.id}/analytics/growth-activation/{overview,joins,joins-by-invite-link,
//       joins-by-source,leavers,activation,retention,membership}
//   GET /guilds/{guild.id}/analytics/engagement/{base,overview,text-channels,voice-channels}
//
// This file maps the remaining documented reports:
//   GET /guilds/{guild.id}/analytics/growth-activation/joins-by-referrer
//   GET /guilds/{guild.id}/analytics/engagement/muters
//   GET /guilds/{guild.id}/analytics/engagement/pruneable-members
//   GET /guilds/{guild.id}/analytics/audience/new-members-by-discord-tenure
//   GET /guilds/{guild.id}/analytics/audience/participators-by-guild-tenure
//   GET /guilds/{guild.id}/analytics/audience/participators-by-platform
//   GET /guilds/{guild.id}/analytics/audience/participators-by-reg-country
//   GET /guilds/{guild.id}/analytics/channel-following/{overview,announcements-by-channel,reach,
//       following-guild-size,following-guild-size-by-channel}
//   GET /guilds/{guild.id}/analytics/welcome-screen/{funnel,users}
//
// All of them require VIEW_GUILD_INSIGHTS (discord-oss Permissions.ts BitFlag(19)) and accept the
// common start/end/interval query parameters, clamped to the same 120-day window as
// GuildInsightsReports. Every route answers the documented list shape; routes whose data this
// server does not record answer an empty list rather than inventing numbers:
//   * joins-by-referrer: no referring domain is stored on a join (dbo.members has no referrer).
//     Stored joins_referrer rows are served if a rollup ever writes them.
//   * channel-following/*: the native schema has no cross-guild channel-follow registry.
//   * welcome-screen/*: welcome screens are configured (dbo.guilds.welcome_screen) but views,
//     option clicks and welcome-channel messages are not recorded.
//   * participators-by-reg-country: dbo.users stores no registration country; CountryLookup only
//     resolves request IPs for screening.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // Doc-gap handlers for the guild-analytics page; registered from MapInsightReports.
    private static class GuildAnalyticsDocGaps
    {
        // discord-oss src/util/util/Permissions.ts: VIEW_GUILD_INSIGHTS is BitFlag(19).
        private const ulong ViewGuildInsights = 1UL << 19;
        // A member counts as pruneable after this many days without activity (the maximum the
        // documented guild prune window allows, 1-30 days; Controllers/API/Community/Moderation.cs).
        private const int PruneInactiveDays = 30;
        private const long DiscordEpochMs = 1420070400000L;
        private const string AnalyticsPath = "/api/guilds/{guildId:long}/analytics";

        // Same tenure buckets as the leaver report (discord-oss LEAVER_TENURE_LABELS).
        private static readonly string[] TenureLabels = ["Under 1 day", "1 to 7 days", "7 to 30 days", "30 to 90 days", "Over 90 days"];
        private static readonly int[] TenureLimitDays = [1, 7, 30, 90];
        // Discord account age at join, for audience new-members-by-discord-tenure.
        private static readonly string[] DiscordTenureLabels = ["Under 1 month", "1 to 3 months", "3 to 6 months", "6 to 12 months", "Over 1 year"];
        private static readonly int[] DiscordTenureLimitDays = [30, 90, 180, 365];

        public static void Map(WebApplication app)
        {
            Map(app, "/growth-activation/joins-by-referrer", JoinsByReferrer);
            Map(app, "/engagement/muters", Muters);
            Map(app, "/engagement/pruneable-members", PruneableMembers);
            Map(app, "/audience/new-members-by-discord-tenure", NewMembersByDiscordTenure);
            Map(app, "/audience/participators-by-guild-tenure", ParticipatorsByGuildTenure);
            Map(app, "/audience/participators-by-platform", ParticipatorsByPlatform);
            Map(app, "/audience/participators-by-reg-country", ParticipatorsByRegCountry);
            Map(app, "/channel-following/overview", NoChannelFollowing);
            Map(app, "/channel-following/announcements-by-channel", NoChannelFollowing);
            Map(app, "/channel-following/reach", NoChannelFollowing);
            Map(app, "/channel-following/following-guild-size", NoChannelFollowing);
            Map(app, "/channel-following/following-guild-size-by-channel", NoChannelFollowing);
            Map(app, "/welcome-screen/funnel", NoWelcomeScreenAnalytics);
            Map(app, "/welcome-screen/users", NoWelcomeScreenAnalytics);
        }

        // Same session/error envelope as GuildEndpoints.Map; these are read-only so no transaction and
        // no post-commit events are involved.
        private static void Map(WebApplication app, string path, Func<GuildRequest, Task<IResult>> handle)
        {
            app.MapMethods(AnalyticsPath + path, ["GET"], async (HttpContext context, SpacebarSessions sessions, SpacebarDatabase database,
                SpacebarSnowflake snowflakes, CancellationToken ct) =>
            {
                long? user = await sessions.FindUserAsync(context.Request.Headers.Authorization.ToString(), ct);
                if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized" }, statusCode: 401);
                try
                {
                    await using var db = await database.OpenAsync(ct);
                    return await handle(new GuildRequest(context, new GuildStore(db, null, ct), user.Value, snowflakes));
                }
                catch (GuildError error) { return error.Result; }
            });
        }

        // ---- shared report helpers (mirrors GuildInsights.report bucketing) -------------------------

        private sealed class Bucket(string start)
        {
            public readonly string Start = start;
            public string End = start;
            public readonly Dictionary<string, Dictionary<string, double>> Metrics = new(StringComparer.Ordinal);
        }

        private static string Day(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        private static DateTime DayStart(string day) => DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        private static string NextDay(string day) => Day(DayStart(day).AddDays(1));
        private static int DayNumber(string day) => (int)(DayStart(day) - DateTime.UnixEpoch).TotalDays;
        private static string DayOf(long dayNumber) => Day(DateTime.UnixEpoch.AddDays(dayNumber));
        private static long SnowflakeAt(DateTime utc) => Math.Max(0, new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds() - DiscordEpochMs) << 22;
        private static string BucketOf(string day, int interval) => interval == 2 ? Day(DayStart(day).AddDays(-(int)DayStart(day).DayOfWeek))
            : interval == 3 ? day[..8] + "01" : day;

        // end defaults to now, start to 30 days back; both clamped to the last 120 days, like
        // GuildInsights.report(). interval 0 (hourly) aggregates per day, like the existing reports.
        private static (string StartDay, string EndDay, int Interval) Range(GuildRequest r)
        {
            var query = r.Http.Request.Query;
            DateTime now = DateTime.UtcNow, end = now, start = now.AddDays(-30);
            if (query.TryGetValue("end", out var rawEnd) && DateTime.TryParse(rawEnd, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedEnd)) end = parsedEnd;
            if (query.TryGetValue("start", out var rawStart) && DateTime.TryParse(rawStart, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedStart)) start = parsedStart;
            int interval = query.TryGetValue("interval", out var rawInterval) && int.TryParse(rawInterval, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInterval) && parsedInterval is >= 0 and <= 3
                ? parsedInterval : 1;
            if (end > now) end = now;
            if (start > end) (start, end) = (end, start);
            if (end - start > TimeSpan.FromDays(120)) start = end.AddDays(-120);
            return (Day(start), Day(end), interval);
        }

        private static List<Bucket> Buckets(string startDay, string endDay, int interval)
        {
            var buckets = new List<Bucket>();
            var byStart = new Dictionary<string, Bucket>(StringComparer.Ordinal);
            for (string day = startDay; string.CompareOrdinal(day, endDay) <= 0; day = NextDay(day))
            {
                string start = BucketOf(day, interval);
                if (!byStart.TryGetValue(start, out var bucket)) byStart[start] = bucket = new Bucket(start);
                bucket.End = day;
                if (buckets.Count == 0 || buckets[^1] != bucket) buckets.Add(bucket);
            }
            return buckets;
        }

        private static JsonObject Row(Bucket bucket, JsonObject row)
        {
            row["day_pt"] = bucket.Start + "T00:00:00.000Z";
            return row;
        }

        private static IEnumerable<Bucket> NewestFirst(List<Bucket> buckets) => buckets.OrderByDescending(b => b.Start, StringComparer.Ordinal);

        // Stored guild_insights_daily rows for one metric, summed per bucket (GuildInsights.daily()).
        private static async Task<List<Bucket>> StoredBuckets(GuildRequest r, long guild, string startDay, string endDay, int interval, string metric)
        {
            var buckets = Buckets(startDay, endDay, interval);
            var byStart = buckets.ToDictionary(b => b.Start, StringComparer.Ordinal);
            foreach (var row in await r.Db.Rows("""
                SELECT CONVERT(varchar(10),[day],23) day,metric,[key],CAST(value AS float) value FROM dbo.guild_insights_daily
                WHERE guild_id=@g AND [day]>=@start AND [day]<=@end AND metric=@m
                """, ("g", guild), ("start", DayStart(startDay)), ("end", DayStart(endDay)), ("m", metric)))
            {
                var bucket = byStart[BucketOf((string)row["day"]!, interval)];
                string name = (string)row["metric"]!, key = (string)row["key"]!;
                if (!bucket.Metrics.TryGetValue(name, out var keys)) bucket.Metrics[name] = keys = new Dictionary<string, double>(StringComparer.Ordinal);
                keys[key] = keys.GetValueOrDefault(key) + Convert.ToDouble(row["value"]!, CultureInfo.InvariantCulture);
            }
            return buckets;
        }

        // A (user, day) pair for every member participation the server journals: channel activity
        // (visits/voice) and message authors, resolved from the message snowflake.
        private static async Task<List<(long User, int DayNumber)>> Participation(GuildRequest r, long guild, string startDay, string endDay)
        {
            var rows = await r.Db.Rows("""
                SELECT user_id,DATEDIFF(day,CAST('1970-01-01' AS date),[day]) day_number FROM dbo.guild_insights_activity
                WHERE guild_id=@g AND [day]>=@start AND [day]<=@end
                UNION
                SELECT m.author_id,(m.id / 4194304 + 1420070400000) / 86400000 FROM dbo.messages m
                WHERE m.guild_id=@g AND m.id>=@startId AND m.id<@endId
                """, ("g", guild), ("start", DayStart(startDay)), ("end", DayStart(endDay)),
                ("startId", SnowflakeAt(DayStart(startDay))), ("endId", SnowflakeAt(DayStart(NextDay(endDay)))));
            return rows.Select(row => (row.Id("user_id"), Convert.ToInt32(row["day_number"]!, CultureInfo.InvariantCulture))).Distinct().ToList();
        }

        // Distinct participants per bucket, keyed by bucket start.
        private static Dictionary<string, HashSet<long>> ParticipantsByBucket(List<Bucket> buckets, List<(long User, int DayNumber)> participation)
        {
            var byDay = new Dictionary<int, Bucket>();
            foreach (var bucket in buckets)
                for (int number = DayNumber(bucket.Start); number <= DayNumber(bucket.End); number++) byDay[number] = bucket;
            var users = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
            foreach (var (user, dayNumber) in participation)
                if (byDay.TryGetValue(dayNumber, out var bucket))
                {
                    if (!users.TryGetValue(bucket.Start, out var set)) users[bucket.Start] = set = [];
                    set.Add(user);
                }
            return users;
        }

        private static int TenureIndex(double days, int[] limits) => Array.FindIndex(limits, limit => days < limit) is int index && index != -1 ? index : limits.Length;

        // ---- growth activation ---------------------------------------------------------------------

        // docs: [{day_pt, invite_link, joins}] -- joins_referrer is written by no rollup yet, so only
        // stored rows are served.
        private static async Task<IResult> JoinsByReferrer(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var buckets = await StoredBuckets(r, guild, startDay, endDay, interval, "joins_referrer");
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(buckets))
                if (bucket.Metrics.TryGetValue("joins_referrer", out var domains))
                    foreach (var (domain, joins) in domains.Where(entry => entry.Value > 0).OrderByDescending(entry => entry.Value))
                        rows.Add(Row(bucket, new JsonObject { ["referring_domain"] = domain, ["joins"] = joins }));
            return Results.Json(rows);
        }

        // ---- engagement ----------------------------------------------------------------------------

        // docs: [{day_pt, days_in_guild, muters}]. A member's guild notification mute lives in
        // dbo.members.settings ($.muted); each interval reports the muted members as of its last day,
        // bucketed by how long they had been in the guild at that point.
        private static async Task<IResult> Muters(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var joinDays = await r.Db.Rows("""
                SELECT CONVERT(varchar(10),CONVERT(date,joined_at),23) day,
                  CASE WHEN LOWER(COALESCE(JSON_VALUE(settings,'$.muted'),'false'))='true' THEN 1 ELSE 0 END muted,
                  COUNT_BIG(*) count
                FROM dbo.members WHERE guild_id=@g
                GROUP BY CONVERT(date,joined_at),CASE WHEN LOWER(COALESCE(JSON_VALUE(settings,'$.muted'),'false'))='true' THEN 1 ELSE 0 END
                """, ("g", guild));
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(Buckets(startDay, endDay, interval)))
            {
                DateTime until = DayStart(bucket.End).AddDays(1);
                var counts = new long[TenureLabels.Length];
                foreach (var day in joinDays.Where(day => day.Int("muted") == 1))
                {
                    double inGuild = (until - DayStart((string)day["day"]!)).TotalDays;
                    if (inGuild <= 0) continue;
                    counts[TenureIndex(inGuild, TenureLimitDays)] += Convert.ToInt64(day["count"], CultureInfo.InvariantCulture);
                }
                for (int index = 0; index < counts.Length; index++)
                    if (counts[index] > 0) rows.Add(Row(bucket, new JsonObject { ["days_in_guild"] = TenureLabels[index], ["muters"] = counts[index] }));
            }
            return Results.Json(rows);
        }

        // docs: [{day_pt, inactive}]. Prune eligibility as in Controllers/API/Community/Moderation.cs:
        // joined before the cutoff and no message since it (dbo.members.last_message_id).
        private static async Task<IResult> PruneableMembers(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var members = await r.Db.Rows("SELECT joined_at,last_message_id FROM dbo.members WHERE guild_id=@g", ("g", guild));
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(Buckets(startDay, endDay, interval)))
            {
                DateTime cutoff = DayStart(bucket.End).AddDays(1 - PruneInactiveDays);
                long cutoffId = SnowflakeAt(cutoff);
                int inactive = 0;
                foreach (var member in members)
                {
                    if ((DateTime)member["joined_at"]! >= cutoff) continue;
                    long? last = member["last_message_id"] is string text && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
                    if (last == null || last < cutoffId) inactive++;
                }
                rows.Add(Row(bucket, new JsonObject { ["inactive"] = inactive }));
            }
            return Results.Json(rows);
        }

        // ---- audience ------------------------------------------------------------------------------

        // docs: [{day_pt, tenure, new_members}]. Tenure is the account age (dbo.users.created_at) at
        // the moment the member joined.
        private static async Task<IResult> NewMembersByDiscordTenure(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var buckets = Buckets(startDay, endDay, interval);
            var byStart = buckets.ToDictionary(b => b.Start, StringComparer.Ordinal);
            var joins = await r.Db.Rows("""
                SELECT CONVERT(varchar(10),CONVERT(date,m.joined_at),23) day,m.joined_at,u.created_at
                FROM dbo.members m JOIN dbo.users u ON u.id=m.id
                WHERE m.guild_id=@g AND m.joined_at>=@start AND m.joined_at<@end
                """, ("g", guild), ("start", DayStart(startDay)), ("end", DayStart(NextDay(endDay))));
            var counts = new Dictionary<(string Bucket, int Index), long>();
            foreach (var join in joins)
            {
                var bucket = byStart[BucketOf((string)join["day"]!, interval)];
                int index = TenureIndex(((DateTime)join["joined_at"]! - (DateTime)join["created_at"]!).TotalDays, DiscordTenureLimitDays);
                counts[(bucket.Start, index)] = counts.GetValueOrDefault((bucket.Start, index)) + 1;
            }
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(buckets))
                for (int index = 0; index < DiscordTenureLabels.Length; index++)
                    if (counts.GetValueOrDefault((bucket.Start, index)) is long count && count > 0)
                        rows.Add(Row(bucket, new JsonObject { ["tenure"] = DiscordTenureLabels[index], ["new_members"] = count }));
            return Results.Json(rows);
        }

        // docs: [{day_pt, tenure, participators}]. Participants are journaled activity/message authors;
        // tenure is time in the guild at the interval's last day. Departed members have no row to
        // measure tenure from and are skipped.
        private static async Task<IResult> ParticipatorsByGuildTenure(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var buckets = Buckets(startDay, endDay, interval);
            var members = (await r.Db.Rows("SELECT id,joined_at FROM dbo.members WHERE guild_id=@g", ("g", guild)))
                .ToDictionary(row => row.Id("id"), row => (DateTime)row["joined_at"]!);
            var participants = ParticipantsByBucket(buckets, await Participation(r, guild, startDay, endDay));
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(buckets))
            {
                DateTime until = DayStart(bucket.End).AddDays(1);
                var counts = new long[TenureLabels.Length];
                if (participants.TryGetValue(bucket.Start, out var users))
                    foreach (long user in users)
                    {
                        if (!members.TryGetValue(user, out var joined)) continue;
                        counts[TenureIndex((until - joined).TotalDays, TenureLimitDays)]++;
                    }
                for (int index = 0; index < counts.Length; index++)
                    if (counts[index] > 0) rows.Add(Row(bucket, new JsonObject { ["tenure"] = TenureLabels[index], ["participators"] = counts[index] }));
            }
            return Results.Json(rows);
        }

        // docs: [{day_pt, platform, participators}]. The native schema stores client flags
        // (dbo.users.desktop/mobile) rather than a per-session platform, so participants are grouped by
        // those flags; a user with neither is treated as web.
        private static async Task<IResult> ParticipatorsByPlatform(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            var (startDay, endDay, interval) = Range(r);
            var buckets = Buckets(startDay, endDay, interval);
            var clients = (await r.Db.Rows("SELECT id,desktop,mobile FROM dbo.users"))
                .ToDictionary(row => row.Id("id"), row => (Desktop: row.Int("desktop"), Mobile: row.Int("mobile")));
            var participants = ParticipantsByBucket(buckets, await Participation(r, guild, startDay, endDay));
            var rows = new JsonArray();
            foreach (var bucket in NewestFirst(buckets))
            {
                var counts = new Dictionary<string, long>(StringComparer.Ordinal);
                if (participants.TryGetValue(bucket.Start, out var users))
                    foreach (long user in users)
                    {
                        var (desktop, mobile) = clients.GetValueOrDefault(user);
                        string platform = desktop == 1 && mobile == 1 ? "Desktop and Mobile" : desktop == 1 ? "Desktop" : mobile == 1 ? "Mobile" : "Web";
                        counts[platform] = counts.GetValueOrDefault(platform) + 1;
                    }
                foreach (var (platform, count) in counts.OrderByDescending(entry => entry.Value))
                    rows.Add(Row(bucket, new JsonObject { ["platform"] = platform, ["participators"] = count }));
            }
            return Results.Json(rows);
        }

        // docs: [{day_pt, country_code, participators}]. No registration country is stored on users.
        private static async Task<IResult> ParticipatorsByRegCountry(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            _ = Range(r);
            return Results.Json(new JsonArray());
        }

        // ---- channel following ---------------------------------------------------------------------

        // docs: channel-following overview/by-channel/reach/guild-size structures. The native schema
        // has no registry of guilds following announcement channels, so there is nothing to report.
        private static async Task<IResult> NoChannelFollowing(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            _ = Range(r);
            return Results.Json(new JsonArray());
        }

        // ---- welcome screen ------------------------------------------------------------------------

        // docs: welcome-screen funnel/users structures. The welcome screen is configured on
        // dbo.guilds.welcome_screen, but views, option clicks and sent messages are not recorded.
        private static async Task<IResult> NoWelcomeScreenAnalytics(GuildRequest r)
        {
            long guild = r.Guild;
            await r.Authority(guild, ViewGuildInsights);
            _ = Range(r);
            return Results.Json(new JsonArray());
        }
    }
}
