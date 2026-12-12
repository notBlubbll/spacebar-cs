// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild analytics reports, ported from discord-oss 5ca66ac3 src/api/routes/guilds/#guild_id/analytics.ts
// and src/database/insights/GuildInsights.ts (daily()/computeRange()/membership()/buildReport()/bucketOf()).
//
// Data: dbo.guild_insights_daily (0026) is an EAV store keyed (guild_id, day, metric, key), exactly
// like upstream's guild_insights_daily. Metrics: joins(''), joins_source(<type>), joins_invite(<code>),
// leaves(<tenure index>), members(''), retained(''), messages(<channel>), visitors(<channel>),
// communicators(<channel>), voice_users(<channel>), voice_seconds(<channel>), new_communicators('').
// Days with no row in dbo.guild_insights_rollups yet (at most the latest two) are computed live from
// dbo.messages / dbo.members / dbo.guild_insights_activity, like upstream daily().
//
// Deliberate limits of this port (also in .opencode-findings/guild-depth-implementation.md):
//  * visitors: upstream records a (channel,user,day) row whenever a client *reads* a channel
//    (GuildInsights.visit, called from the gateway lazy-request path). No native code calls that hook
//    yet, so visitors/communicators are derived from voice joins and message authors only.
//  * joins_source / joins_invite: dbo.members has no source_invite_code or join_source_type column,
//    so RecordInsightJoin is only attributed when the caller knows the invite code.
//  * leaves by tenure: callers that remove a member pass joined_at; the legacy dbo.guild_insights_rollup
//    journal (kicks/bans only, no joined_at) is not re-read here.
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    // discord-oss src/util/util/Permissions.ts: VIEW_GUILD_INSIGHTS is BitFlag(19).
    private const ulong ViewGuildInsights = 1UL << 19;
    private const long DiscordEpochMs = 1420070400000L;

    private static readonly string[] LeaverTenureLabels = ["Under 1 day", "1 to 7 days", "7 to 30 days", "30 to 90 days", "Over 90 days"];
    private static readonly int[] TenureLimitDays = [1, 7, 30, 90];
    private static readonly int[] VoiceTypes = [2, 13];
    private static readonly Dictionary<string, string> JoinSources = new(StringComparer.Ordinal) {
        ["1"] = "bot_joins", ["2"] = "integration_joins", ["3"] = "discovery_joins", ["4"] = "hubs_joins", ["5"] = "invites", ["6"] = "vanity_joins"
    };

    /// <summary>One upstream InsightsBucket: a UTC day range plus metric → key → number maps.</summary>
    private sealed class InsightBucket(string start)
    {
        public readonly string Start = start;
        public string End = start;
        public readonly Dictionary<string, Dictionary<string, double>> Metrics = new(StringComparer.Ordinal);
        public double RetainedJoins;

        public double Get(string metric, string key = "") => Metrics.TryGetValue(metric, out var keys) && keys.TryGetValue(key, out var value) ? value : 0;
    }

    private static void Put(Dictionary<string, Dictionary<string, double>> metrics, string metric, string key, double value, bool set)
    {
        if (!metrics.TryGetValue(metric, out var keys)) metrics[metric] = keys = new(StringComparer.Ordinal);
        // Distinct counts are "set"; additive metrics take the max of live and stored values (upstream put()).
        if (set || !keys.TryGetValue(key, out var previous)) keys[key] = value; else keys[key] = Math.Max(previous, value);
    }

    private static void MapInsightReports(WebApplication app)
    {
        const string analytics = GuildPath + "/analytics";
        foreach (var (path, _) in InsightReports) Map(app, "GET", analytics + path, InsightReport);
        GuildAnalyticsDocGaps.Map(app);
    }

    private static JsonObject Stamp(InsightBucket bucket, JsonObject row)
    {
        string iso = bucket.Start + "T00:00:00.000Z";
        row["day_pt"] = iso;
        row["interval_start_timestamp"] = iso;
        return row;
    }

    private static double? Pct(double part, double whole) => whole > 0 ? Math.Round(part / whole * 10_000) / 100 : null;

    private static IResult Rows(IEnumerable<InsightBucket> buckets, Func<InsightBucket, JsonNode?> build)
    {
        var rows = new JsonArray();
        foreach (var bucket in buckets) if (build(bucket) is { } row) rows.Add(row);
        return Results.Json(rows);
    }

    private static IResult Engagement(IEnumerable<InsightBucket> buckets) => Rows(buckets, b =>
    {
        double communicators = b.Get("communicators"), messages = b.Get("messages");
        return Stamp(b, new JsonObject {
            ["visitors"] = b.Get("visitors"), ["communicators"] = communicators,
            ["pct_communicators"] = Pct(communicators, b.Get("visitors")), ["messages"] = messages,
            ["messages_per_communicator"] = communicators > 0 ? Math.Round(messages / communicators * 100) / 100 : 0,
            ["speaking_minutes"] = Math.Round(b.Get("voice_seconds") / 60), ["voice_users"] = b.Get("voice_users"),
        });
    });

    private static IResult ChannelRows(IEnumerable<InsightBucket> buckets, List<(string Id, string Name, int Type)> channels, bool voice)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
            foreach (var metric in new[] { "messages", "visitors", "voice_seconds" })
                if (bucket.Metrics.TryGetValue(metric, out var keys)) foreach (var key in keys.Keys) if (key.Length > 0) ids.Add(key);
        var visible = channels.Where(c => ids.Contains(c.Id) && VoiceTypes.Contains(c.Type) == voice).ToList();
        return Rows(buckets, b =>
        {
            var rows = new JsonArray();
            foreach (var channel in visible)
            {
                double participators = b.Get(voice ? "voice_users" : "visitors", channel.Id);
                double communicators = b.Get("communicators", channel.Id);
                double speaking = Math.Round(b.Get("voice_seconds", channel.Id) / 60);
                double messages = b.Get("messages", channel.Id);
                if (participators == 0 && messages == 0 && speaking == 0) continue;
                rows.Add(Stamp(b, new JsonObject {
                    ["channel_id"] = channel.Id, ["channel_name"] = channel.Name, ["participators"] = participators, ["communicators"] = communicators,
                    ["messages_sent"] = messages, ["speaking_minutes"] = speaking,
                    ["pct_participated_in_channel"] = Pct(participators, b.Get("visitors")),
                    ["pct_communicated_in_channel"] = Pct(communicators, b.Get("communicators")),
                }));
            }
            return rows;
        });
    }

    // Upstream `reports` table: path → row builder over the bucket list. Channel reports receive the
    // guild's channels (resolved once by InsightReport) instead of a store handle.
    private static readonly (string Path, Func<IEnumerable<InsightBucket>, List<(string Id, string Name, int Type)>, IResult> Build)[] InsightReports =
    [
        ("/overview", (b, _) => Engagement(b)), ("/engagement/overview", (b, _) => Engagement(b)), ("/engagement/base", (b, _) => Engagement(b)),
        ("/engagement/text-channels", (b, channels) => ChannelRows(b, channels, false)),
        ("/engagement/voice-channels", (b, channels) => ChannelRows(b, channels, true)),
        ("/growth-activation/overview", (b, _) => Rows(b, x => Stamp(x, new JsonObject { ["new_members"] = x.Get("joins"), ["new_communicators"] = x.Get("new_communicators") }))),
        ("/growth-activation/joins", (b, _) => Rows(b, x => Stamp(x, new JsonObject { ["joins"] = x.Get("joins") }))),
        ("/growth-activation/leavers", (b, _) => Rows(b, x =>
        {
            var rows = new JsonArray();
            for (int index = 0; index < LeaverTenureLabels.Length; index++)
            {
                double leavers = x.Get("leaves", index.ToString(CultureInfo.InvariantCulture));
                if (leavers > 0) rows.Add(Stamp(x, new JsonObject { ["days_in_guild"] = LeaverTenureLabels[index], ["leavers"] = leavers }));
            }
            return rows;
        })),
        ("/growth-activation/joins-by-source", (b, _) => Rows(b, x =>
        {
            var row = Stamp(x, new JsonObject { ["discovery_joins"] = 0d, ["invites"] = 0d, ["vanity_joins"] = 0d, ["hubs_joins"] = 0d, ["bot_joins"] = 0d, ["integration_joins"] = 0d, ["other_joins"] = 0d });
            double counted = 0;
            if (x.Metrics.TryGetValue("joins_source", out var sources))
                foreach (var (source, count) in sources)
                {
                    string field = JoinSources.GetValueOrDefault(source, "other_joins");
                    row[field] = row[field]!.GetValue<double>() + count;
                    counted += count;
                }
            double total = Math.Max(x.Get("joins"), counted);
            row["other_joins"] = row["other_joins"]!.GetValue<double>() + total - counted;
            row["total_joins"] = total;
            return row;
        })),
        ("/growth-activation/joins-by-invite-link", (b, _) => Rows(b, x =>
        {
            var rows = new JsonArray();
            if (x.Metrics.TryGetValue("joins_invite", out var invites))
                foreach (var (link, joins) in invites.OrderByDescending(v => v.Value).Where(v => v.Value > 0))
                    rows.Add(Stamp(x, new JsonObject { ["invite_link"] = link, ["joins"] = joins }));
            return rows;
        })),
        ("/growth-activation/activation", (b, _) => Rows(b, x => Stamp(x, new JsonObject {
            ["new_members"] = x.Get("joins"), ["pct_communicated"] = Pct(x.Get("new_communicators"), x.Get("joins")) }))),
        ("/growth-activation/retention", (b, _) => Rows(b, x =>
        {
            var row = Stamp(x, new JsonObject { ["new_members"] = x.Get("joins") });
            if (x.Metrics.ContainsKey("retained") && x.RetainedJoins > 0) row["pct_retained"] = Pct(x.Get("retained"), x.RetainedJoins);
            return row;
        })),
        ("/growth-activation/membership", (b, _) => Rows(b.Where(x => x.Metrics.ContainsKey("members")), x => Stamp(x, new JsonObject { ["total_membership"] = x.Get("members") }))),
    ];

    private static async Task<IResult> InsightReport(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, ViewGuildInsights);
        var query = r.Http.Request.Query;
        DateTime? end = query.TryGetValue("end", out var rawEnd) && DateTime.TryParse(rawEnd, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedEnd) ? parsedEnd : null;
        DateTime? start = query.TryGetValue("start", out var rawStart) && DateTime.TryParse(rawStart, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedStart) ? parsedStart : null;
        int interval = query.TryGetValue("interval", out var rawInterval) && int.TryParse(rawInterval, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedInterval) ? parsedInterval : 1;
        string path = r.Http.Request.Path.Value!;
        int at = path.IndexOf("/analytics", StringComparison.Ordinal);
        var report = Array.Find(InsightReports, x => x.Path == path[(at + "/analytics".Length)..]);
        if (report.Build == null) throw new GuildError(404, 0, "Unknown analytics report");
        var buckets = await BuildInsightReport(r.Db, gid, start, end, interval);
        var channels = (await r.Db.Rows("SELECT id,name,type FROM dbo.channels WHERE guild_id=@g", ("g", gid)))
            .Select(x => ((string)x["id"]!, x["name"] as string ?? "", x.Int("type"))).ToList();
        return report.Build(buckets, channels);
    }

    // Upstream GuildInsights.report(): end defaults to now, start to 30 days back, clamped to 120 days.
    private static async Task<List<InsightBucket>> BuildInsightReport(GuildStore db, long gid, DateTime? start, DateTime? end, int interval)
    {
        DateTime now = DateTime.UtcNow;
        DateTime endMs = end ?? now, startMs = start ?? endMs.AddDays(-30);
        if (startMs > endMs) (startMs, endMs) = (endMs, startMs);
        if (endMs - startMs > TimeSpan.FromDays(120)) startMs = endMs.AddDays(-120);
        string startDay = Day(startMs), endDay = Day(now < endMs ? now : endMs);
        var buckets = new Dictionary<string, InsightBucket>(StringComparer.Ordinal);
        foreach (var (day, metrics) in await InsightDays(db, gid, startDay, endDay))
        {
            string bucketStart = BucketOf(day, interval);
            if (!buckets.TryGetValue(bucketStart, out var bucket)) buckets[bucketStart] = bucket = new InsightBucket(bucketStart);
            bucket.End = day;
            foreach (var (metric, keys) in metrics)
            {
                if (metric is "members" or "retained") continue;
                foreach (var (key, value) in keys) Put(bucket.Metrics, metric, key, value, false);
            }
            if (metrics.TryGetValue("members", out var members) && members.TryGetValue("", out var memberCount)) Put(bucket.Metrics, "members", "", memberCount, true);
            if (metrics.TryGetValue("retained", out var retained) && retained.TryGetValue("", out _))
                bucket.RetainedJoins += metrics.TryGetValue("joins", out var joins) && joins.TryGetValue("", out var joinCount) ? joinCount : 0;
        }
        foreach (var bucket in buckets.Values)
            if (bucket.Metrics.ContainsKey("retained")) Put(bucket.Metrics, "retained_joins", "", bucket.RetainedJoins, true);
        // Upstream: weekly/monthly buckets recompute the distinct metrics over the whole bucket range
        // instead of maxing the per-day values.
        if (interval is 2 or 3)
            foreach (var bucket in buckets.Values)
            {
                string from = string.CompareOrdinal(bucket.Start, startDay) < 0 ? startDay : bucket.Start;
                var distinct = await ComputeRange(db, gid, from, NextDay(bucket.End));
                foreach (var metric in new[] { "visitors", "communicators", "voice_users", "new_communicators" })
                    bucket.Metrics[metric] = distinct.TryGetValue(metric, out var keys) ? new Dictionary<string, double>(keys) : [];
            }
        // Upstream orders newest first (`.sort((a, b) => (a.start < b.start ? 1 : -1))`).
        return buckets.Values.OrderByDescending(b => b.Start, StringComparer.Ordinal).ToList();
    }

    private static string Day(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTime DayStart(string day) => DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string NextDay(string day) => Day(DayStart(day).AddDays(1));

    private static string BucketOf(string day, int interval) => interval == 2 ? Day(DayStart(day).AddDays(-(int)DayStart(day).DayOfWeek))
        : interval == 3 ? day[..8] + "01" : day;

    // Upstream GuildInsights.daily(): stored metrics for each day in range, live computation for days no
    // rollup covers (never older than two days back), plus time already spent in open voice sessions.
    private static async Task<List<(string Day, Dictionary<string, Dictionary<string, double>> Metrics)>> InsightDays(GuildStore db, long gid, string startDay, string endDay)
    {
        var days = new List<(string Day, Dictionary<string, Dictionary<string, double>> Metrics)>();
        for (string day = startDay; string.CompareOrdinal(day, endDay) <= 0; day = NextDay(day))
            days.Add((day, new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal)));
        foreach (var row in await db.Rows("""
            SELECT CONVERT(varchar(10),[day],23) day,metric,[key],CAST(value AS float) value FROM dbo.guild_insights_daily
            WHERE guild_id=@g AND [day]>=@start AND [day]<=@end ORDER BY [day],metric,[key]
            """, ("g", gid), ("start", DayStart(startDay)), ("end", DayStart(endDay))))
        {
            var metrics = days.First(d => d.Day == (string)row["day"]!).Metrics;
            Put(metrics, (string)row["metric"]!, (string)row["key"]!, Convert.ToDouble(row["value"]!, CultureInfo.InvariantCulture), true);
        }
        var rolled = (await db.Rows("SELECT [day] FROM dbo.guild_insights_rollups WHERE [day]>=@start AND [day]<=@end", ("start", DayStart(startDay)), ("end", DayStart(endDay))))
            .Select(x => ((DateTime)x["day"]!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        string today = Day(DateTime.UtcNow);
        string liveFloor = Day(DayStart(today).AddDays(-2));
        // Open voice sessions (upstream adds time already spent in dbo.voice_states with connected_at) cannot
        // be reproduced: the native voice_states table has no connected_at column, so voice_seconds only
        // reflects what a day's rollup recorded.
        var retentionDays = new List<string>();
        string retentionCeiling = Day(DayStart(today).AddDays(-8));
        foreach (var (day, metrics) in days)
        {
            if (string.CompareOrdinal(day, today) > 0) continue;
            if (!rolled.Contains(day) && string.CompareOrdinal(day, liveFloor) >= 0)
            {
                foreach (var (metric, keys) in await ComputeRange(db, gid, day, NextDay(day)))
                    foreach (var (key, value) in keys) Put(metrics, metric, key, value, metric is not ("joins" or "joins_source" or "joins_invite"));
                double members = await Membership(db, gid, day);
                if (members > 0) Put(metrics, "members", "", members, true);
            }
            if (!metrics.ContainsKey("retained") && string.CompareOrdinal(day, retentionCeiling) <= 0 &&
                metrics.TryGetValue("joins", out var dayJoins) && dayJoins.TryGetValue("", out var dayJoinCount) && dayJoinCount > 0) retentionDays.Add(day);
        }
        if (retentionDays.Count > 0)
        {
            var byDay = (await db.Rows("""
                SELECT CONVERT(varchar(10),CONVERT(date,joined_at),23) day,COUNT_BIG(*) count FROM dbo.members
                WHERE guild_id=@g AND joined_at>=@start AND joined_at<@end GROUP BY CONVERT(date,joined_at)
                """, ("g", gid), ("start", DayStart(retentionDays[0])), ("end", DayStart(retentionDays[^1]).AddDays(1))))
                .ToDictionary(x => (string)x["day"]!, x => Convert.ToDouble(x["count"]!, CultureInfo.InvariantCulture));
            foreach (var day in retentionDays) Put(days.First(d => d.Day == day).Metrics, "retained", "", byDay.GetValueOrDefault(day, 0), true);
        }
        return days;
    }

    private static long SnowflakeAt(DateTime ms) => Math.Max(0, (new DateTimeOffset(ms, TimeSpan.Zero).ToUnixTimeMilliseconds() - DiscordEpochMs)) << 22;

    // Upstream computeRange() for one day: per-channel and total message / voice usage, new communicators,
    // and joins split by source and invite code. Reads only tables the native schema has.
    private static async Task<Dictionary<string, Dictionary<string, double>>> ComputeRange(GuildStore db, long gid, string startDay, string endDay)
    {
        var metrics = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        DateTime start = DayStart(startDay), end = DayStart(endDay);
        var usage = await db.Rows("""
            SELECT channel_id,messages,visitors,communicators,voice_users FROM (
              SELECT u.channel_id,SUM(CASE WHEN u.sent=1 THEN 1 ELSE 0 END) messages,COUNT(DISTINCT u.user_id) visitors,
                COUNT(DISTINCT CASE WHEN u.sent=1 OR u.voice=1 THEN u.user_id END) communicators,
                COUNT(DISTINCT CASE WHEN u.voice=1 THEN u.user_id END) voice_users,
                GROUPING(u.channel_id) total
              FROM (
                SELECT a.channel_id,a.user_id,0 sent,1 voice FROM dbo.guild_insights_activity a
                WHERE a.[day]>=@start AND a.[day]<@end AND a.guild_id=@g AND (a.kinds&2)<>0
                UNION ALL
                SELECT m.channel_id,m.author_id,1,0 FROM dbo.messages m WHERE m.id>=@startId AND m.id<@endId AND m.guild_id=@g AND m.channel_id IS NOT NULL
              ) u GROUP BY GROUPING SETS ((u.channel_id),())
            ) s WHERE total=1 OR channel_id IS NOT NULL
            """, ("g", gid), ("start", start), ("end", end), ("startId", SnowflakeAt(start)), ("endId", SnowflakeAt(end)));
        foreach (var row in usage)
        {
            string key = row["channel_id"] == null ? "" : Convert.ToString(row["channel_id"], CultureInfo.InvariantCulture);
            Put(metrics, "messages", key, Convert.ToDouble(row["messages"]!, CultureInfo.InvariantCulture), true);
            Put(metrics, "visitors", key, Convert.ToDouble(row["visitors"]!, CultureInfo.InvariantCulture), true);
            Put(metrics, "communicators", key, Convert.ToDouble(row["communicators"]!, CultureInfo.InvariantCulture), true);
            Put(metrics, "voice_users", key, Convert.ToDouble(row["voice_users"]!, CultureInfo.InvariantCulture), true);
        }
        var fresh = await db.Rows("""
            SELECT COUNT(DISTINCT u.user_id) count FROM (
              SELECT a.user_id FROM dbo.guild_insights_activity a WHERE a.[day]>=@start AND a.[day]<@end AND a.guild_id=@g AND (a.kinds&2)<>0
              UNION SELECT m.author_id FROM dbo.messages m WHERE m.id>=@startId AND m.id<@endId AND m.guild_id=@g
            ) u JOIN dbo.members mb ON mb.guild_id=@g AND mb.id=u.user_id WHERE mb.joined_at>=@start AND mb.joined_at<@end
            """, ("g", gid), ("start", start), ("end", end), ("startId", SnowflakeAt(start)), ("endId", SnowflakeAt(end)));
        Put(metrics, "new_communicators", "", Convert.ToDouble(fresh[0]["count"]!, CultureInfo.InvariantCulture), true);
        var joins = await db.Rows("SELECT COUNT_BIG(*) count FROM dbo.members WHERE guild_id=@g AND joined_at>=@start AND joined_at<@end", ("g", gid), ("start", start), ("end", end));
        Put(metrics, "joins", "", Convert.ToDouble(joins[0]["count"]!, CultureInfo.InvariantCulture), true);
        return metrics;
    }

    // Upstream membership(): members who joined before the day ended, plus leaves journaled after that day.
    private static async Task<double> Membership(GuildStore db, long gid, string day)
    {
        var row = (await db.Rows("""
            SELECT (SELECT COUNT_BIG(*) FROM dbo.members WHERE guild_id=@g AND joined_at<@until)
              + (SELECT COALESCE(SUM(value),0) FROM dbo.guild_insights_daily WHERE guild_id=@g AND metric='leaves' AND [day]>@day) count
            """, ("g", gid), ("until", DayStart(NextDay(day))), ("day", DayStart(day)))).Single();
        return Convert.ToDouble(row["count"]!, CultureInfo.InvariantCulture);
    }

    private const string UpsertDaily = """
        MERGE dbo.guild_insights_daily AS t USING (SELECT CAST(@g AS bigint) guild_id,CONVERT(date,SYSUTCDATETIME()) day,@m metric,@k [key]) s
        ON t.guild_id=s.guild_id AND t.day=s.day AND t.metric=s.metric AND t.[key]=s.[key]
        WHEN MATCHED THEN UPDATE SET value=t.value+@n
        WHEN NOT MATCHED THEN INSERT(guild_id,day,metric,[key],value) VALUES(s.guild_id,s.day,s.metric,s.[key],@n);
        """;

    /// <summary>Upstream GuildInsights.recordJoin: joins + joins_source (+ joins_invite when the code is known).</summary>
    internal static async Task RecordInsightJoin(GuildStore db, long gid, string? inviteCode = null, int? joinSource = null)
    {
        await db.Write(UpsertDaily, ("g", gid), ("m", "joins"), ("k", ""), ("n", 1));
        await db.Write(UpsertDaily, ("g", gid), ("m", "joins_source"), ("k", (joinSource ?? 0).ToString(CultureInfo.InvariantCulture)), ("n", 1));
        if (!string.IsNullOrEmpty(inviteCode)) await db.Write(UpsertDaily, ("g", gid), ("m", "joins_invite"), ("k", inviteCode), ("n", 1));
    }

    /// <summary>Upstream GuildInsights.recordLeave: leaves bucketed by how long each leaver had been a member.</summary>
    internal static async Task RecordInsightLeave(GuildStore db, long gid, params DateTime?[] joinedAt)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var joined in joinedAt)
        {
            double daysInGuild = joined is DateTime date ? (DateTime.UtcNow - date).TotalDays : double.PositiveInfinity;
            int bucket = Array.FindIndex(TenureLimitDays, limit => daysInGuild < limit);
            string key = (bucket == -1 ? TenureLimitDays.Length : bucket).ToString(CultureInfo.InvariantCulture);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        foreach (var (key, amount) in counts) await db.Write(UpsertDaily, ("g", gid), ("m", "leaves"), ("k", key), ("n", amount));
    }

    /// <summary>Upstream markActivity: fold a (guild, day, channel, user) activity bit into guild_insights_activity.</summary>
    internal static Task MarkInsightActivity(GuildStore db, long channel, long user, int kinds) => db.Write("""
        MERGE dbo.guild_insights_activity AS t
        USING (SELECT guild_id,CONVERT(date,SYSUTCDATETIME()) day,id channel_id FROM dbo.channels WHERE id=@c AND guild_id IS NOT NULL) s
        ON t.guild_id=s.guild_id AND t.day=s.day AND t.channel_id=s.channel_id AND t.user_id=@u
        WHEN MATCHED THEN UPDATE SET kinds=t.kinds|@kinds
        WHEN NOT MATCHED THEN INSERT(guild_id,day,channel_id,user_id,kinds) VALUES(s.guild_id,s.day,s.channel_id,@u,@kinds);
        """, ("c", channel), ("u", user), ("kinds", kinds));

    /// <summary>
    /// Folds one finished UTC day into guild_insights_daily and records it in dbo.guild_insights_rollups.
    /// Runs from GuildInsightsRollupService after the legacy rollup, on its own connection and
    /// transaction; a day already in the ledger is skipped (upstream rollup()'s guard).
    /// </summary>
    internal static async Task RollupInsightDay(SpacebarDatabase database, string day, CancellationToken ct)
    {
        DateTime start = DayStart(day), end = DayStart(NextDay(day));
        await using var connection = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var db = new GuildStore(connection, tx, ct);
        if (await db.Scalar("SELECT 1 FROM dbo.guild_insights_rollups WHERE [day]=@day", ("day", start)) != null) return;
        var guilds = await db.Rows("""
            SELECT DISTINCT guild_id FROM (
              SELECT guild_id FROM dbo.members WHERE joined_at>=@start AND joined_at<@end
              UNION SELECT guild_id FROM dbo.messages WHERE id>=@startId AND id<@endId AND guild_id IS NOT NULL
              UNION SELECT guild_id FROM dbo.guild_insights_activity WHERE [day]>=@start AND [day]<@end
              UNION SELECT TRY_CONVERT(bigint,guild_id) FROM dbo.audit_logs WHERE action_type IN (20,22) AND id>=@startId AND id<@endId AND TRY_CONVERT(bigint,guild_id) IS NOT NULL
            ) g WHERE guild_id IS NOT NULL
            """, ("start", start), ("end", end), ("startId", SnowflakeAt(start)), ("endId", SnowflakeAt(end)));
        string cohort = Day(start.AddDays(-7));
        foreach (var guild in guilds)
        {
            long gid = guild.Id("guild_id");
            var rows = new List<(string metric, string key, double value)>();
            foreach (var (metric, keys) in await ComputeRange(db, gid, day, NextDay(day)))
                foreach (var (key, value) in keys) if (value > 0) rows.Add((metric, key, value));
            double members = await Membership(db, gid, day);
            if (members > 0) rows.Add(("members", "", members));
            // Leaves for this day come from the kick/ban journal of the legacy rollup (dbo.guild_insights_rollup.leaves).
            var leaves = await db.Rows("SELECT leaves FROM dbo.guild_insights_rollup WHERE guild_id=@g AND [day]=@day", ("g", gid), ("day", start));
            if (leaves.Count > 0 && leaves[0].Int("leaves") > 0) rows.Add(("leaves", TenureLimitDays.Length.ToString(CultureInfo.InvariantCulture), leaves[0].Int("leaves")));
            foreach (var (metric, key, value) in rows)
                await db.Write("""
                    MERGE dbo.guild_insights_daily AS t USING (SELECT CAST(@g AS bigint) guild_id,@day day,@m metric,@k [key]) s
                    ON t.guild_id=s.guild_id AND t.day=s.day AND t.metric=s.metric AND t.[key]=s.[key]
                    WHEN MATCHED THEN UPDATE SET value=CASE WHEN @m IN ('joins','joins_source','joins_invite') THEN CASE WHEN t.value>@v THEN t.value ELSE @v END ELSE @v END
                    WHEN NOT MATCHED THEN INSERT(guild_id,day,metric,[key],value) VALUES(s.guild_id,s.day,s.metric,s.[key],@v);
                    """, ("g", gid), ("day", start), ("m", metric), ("k", key), ("v", Math.Round(value)));
        }
        // Retention of the cohort that joined seven days before the rolled-up day (upstream retained()).
        var retained = await db.Rows("""
            SELECT guild_id,COUNT_BIG(*) count FROM dbo.members WHERE joined_at>=@start AND joined_at<@end AND guild_id IN
              (SELECT guild_id FROM dbo.guild_insights_daily WHERE [day]=@cohort AND metric='joins' AND [key]='' AND value>0)
            GROUP BY guild_id
            """, ("start", DayStart(cohort)), ("end", DayStart(NextDay(cohort))), ("cohort", DayStart(cohort)));
        foreach (var row in retained)
            await db.Write("""
                MERGE dbo.guild_insights_daily AS t USING (SELECT guild_id,@cohort day) s ON t.guild_id=s.guild_id AND t.day=s.day AND t.metric='retained' AND t.[key]=''
                WHEN MATCHED THEN UPDATE SET value=@n
                WHEN NOT MATCHED THEN INSERT(guild_id,day,metric,[key],value) VALUES(guild_id,@cohort,'retained','',@n);
                """, ("cohort", DayStart(cohort)), ("n", row["count"]));
        await db.Write("IF NOT EXISTS(SELECT 1 FROM dbo.guild_insights_rollups WITH (UPDLOCK,HOLDLOCK) WHERE [day]=@day) INSERT dbo.guild_insights_rollups([day]) VALUES(@day)", ("day", start));
        await tx.CommitAsync(ct);
    }
}
