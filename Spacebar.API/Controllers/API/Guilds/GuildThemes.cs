// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord-OSS server themes and guild insight rollups.
// Ported from discord-oss guild theme storage and src/database/insights/GuildInsights.ts.
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapTheme(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/theme", GuildTheme);
        Map(app, "PATCH", GuildPath + "/theme", GuildTheme);
    }

    // Reads dbo.guilds.theme (discord-oss GuildTheme JSON) and projects the upstream response shape
    // ({theme, preset_id, custom_user_theme_settings, enabled}) plus the fork's legacy fields, which
    // 0026 keeps in lockstep. The EF twin in EfGuildReads cannot see the new column, so both the GET
    // and the PATCH read-back use this raw read on the request's own connection.
    private static async Task<JsonObject> LoadTheme(GuildRequest r, long gid)
    {
        var row = (await r.Db.Rows("SELECT id,theme,theme_colors,theme_gradient_angle,theme_base_mix FROM dbo.guilds WHERE id=@g", ("g", gid))).FirstOrDefault()
            ?? throw GuildError.Guild();
        var theme = row["theme"] is JsonElement stored && stored.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(stored.GetRawText())!.AsObject() : null;
        // GuildStore.Rows hands numeric columns through as CLR doubles, not JsonNodes.
        // discord-oss theme.ts returns exactly these four keys; the fork's legacy
        // theme_colors/theme_gradient_angle/theme_base_mix columns stay storage-only.
        return new JsonObject
        {
            ["theme"] = theme?.DeepClone(),
            ["preset_id"] = theme?["preset_id"]?.DeepClone(),
            ["custom_user_theme_settings"] = theme?["custom_user_theme_settings"]?.DeepClone(),
            ["enabled"] = theme?["enabled"]?.DeepClone() ?? false,
        };
    }

    private static async Task<IResult> GuildTheme(GuildRequest r)
    {
        long gid = r.Guild;
        bool patch = HttpMethods.IsPatch(r.Http.Request.Method);
        if (!patch)
        {
            // discord-oss theme.ts GET loads the guild first (UNKNOWN_GUILD) and only then checks
            // the caller's membership (MISSING_ACCESS).
            if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@g", ("g", gid)) == null) throw GuildError.Guild();
            await r.AuthorityOrMissingAccess(gid);
            return Results.Json(await LoadTheme(r, gid));
        }
        await r.Authority(gid, GuildPerm.Guild);
        var body = await r.Body();
        var fields = new Dictionary<string, object?>();
        // discord-oss theme.ts (GuildThemeModifySchema): the upstream contract is one JSON object,
        // {preset_id, custom_user_theme_settings:{colors,gradient_color_stops,gradient_angle,base_mix}, enabled}.
        // It is stored in dbo.guilds.theme (0026) and keeps the previously handled fork fields
        // (theme_colors / theme_gradient_angle / theme_base_mix) as aliases of the same settings.
        var currentRaw = await r.Db.Scalar("SELECT theme FROM dbo.guilds WHERE id=@g", ("g", gid)) as string;
        var current = currentRaw == null ? null : JsonNode.Parse(currentRaw)?.AsObject();
        var theme = current == null ? null : (JsonObject)current.DeepClone();
        theme ??= new JsonObject();
        var custom = theme["custom_user_theme_settings"] as JsonObject;
        if (body.TryGetProperty("preset_id", out var preset))
        {
            if (preset.ValueKind == JsonValueKind.Null) theme["preset_id"] = null;
            else theme["preset_id"] = Number(preset, "preset_id", 0, int.MaxValue);
        }
        if (body.TryGetProperty("enabled", out var enabled)) theme["enabled"] = Bool(enabled, "enabled");
        bool customSupplied = body.TryGetProperty("custom_user_theme_settings", out var customSettings);
        if (customSupplied && customSettings.ValueKind != JsonValueKind.Null)
        {
            if (customSettings.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("custom_user_theme_settings");
            Only(customSettings, "colors", "gradient_color_stops", "gradient_angle", "base_mix");
            custom = new JsonObject();
            if (customSettings.TryGetProperty("colors", out var colors) && colors.ValueKind != JsonValueKind.Null)
            {
                if (colors.ValueKind != JsonValueKind.Array || colors.GetArrayLength() > 10) throw GuildError.Invalid("colors");
                var entries = new JsonArray();
                foreach (var entry in colors.EnumerateArray()) entries.Add(HexColor(entry, "colors"));
                custom["colors"] = entries;
            }
            else custom["colors"] = new JsonArray();
            if (customSettings.TryGetProperty("gradient_color_stops", out var stops) && stops.ValueKind != JsonValueKind.Null)
            {
                if (stops.ValueKind != JsonValueKind.Array || stops.GetArrayLength() > 10) throw GuildError.Invalid("gradient_color_stops");
                var entries = new JsonArray();
                foreach (var stop in stops.EnumerateArray()) entries.Add(Number(stop, "gradient_color_stops", 0, 100));
                custom["gradient_color_stops"] = entries;
            }
            else custom["gradient_color_stops"] = new JsonArray();
            custom["gradient_angle"] = customSettings.TryGetProperty("gradient_angle", out var angle) && angle.ValueKind != JsonValueKind.Null ? Number(angle, "gradient_angle", 0, 360) : 0;
            custom["base_mix"] = customSettings.TryGetProperty("base_mix", out var mix) && mix.ValueKind != JsonValueKind.Null ? Number(mix, "base_mix", 0, 100) : 0;
            theme["custom_user_theme_settings"] = custom;
        }
        else if (customSupplied) { theme["custom_user_theme_settings"] = null; custom = null; }
        // Fork-style aliases (Spacebar fb69198a GuildThemeModifySchema) merge into the same object.
        if (body.TryGetProperty("theme_colors", out var colorsAlias))
        {
            if (colorsAlias.ValueKind == JsonValueKind.Null) { if (custom != null) custom["colors"] = new JsonArray(); }
            else
            {
                if (colorsAlias.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("theme_colors");
                var entries = new JsonArray();
                foreach (var entry in colorsAlias.EnumerateArray()) entries.Add(HexColor(entry, "theme_colors"));
                custom ??= EnsureCustom(theme);
                custom["colors"] = entries;
            }
        }
        if (body.TryGetProperty("theme_gradient_angle", out var angleAlias))
        {
            custom ??= EnsureCustom(theme);
            if (angleAlias.ValueKind == JsonValueKind.Number && angleAlias.TryGetDouble(out var degrees)) custom["gradient_angle"] = degrees;
            else if (angleAlias.ValueKind == JsonValueKind.Null) custom["gradient_angle"] = 0;
            else throw GuildError.Invalid("theme_gradient_angle");
        }
        if (body.TryGetProperty("theme_base_mix", out var mixAlias))
        {
            custom ??= EnsureCustom(theme);
            if (mixAlias.ValueKind == JsonValueKind.Null) custom["base_mix"] = 0;
            else if (mixAlias.ValueKind == JsonValueKind.String && int.TryParse(mixAlias.GetString(), out var baseMix) && baseMix is >= 0 and <= 100) custom["base_mix"] = baseMix;
            else throw GuildError.Invalid("theme_base_mix");
        }
        // Upstream defaults for a brand-new theme object: no preset, disabled.
        if (theme["preset_id"] == null) theme["preset_id"] = null;
        if (theme["enabled"] == null) theme["enabled"] = false;
        fields["theme"] = theme.ToJsonString();
        // Legacy columns stay in lockstep for the GET reader and the GUILD_UPDATE payload.
        if (custom != null)
        {
            fields["theme_colors"] = JsonSerializer.Serialize(custom["colors"]!.Deserialize<string[]>() ?? []);
            // Number() stores an int; the legacy column is a double. GetValue<double>() throws on Int32.
            fields["theme_gradient_angle"] = custom["gradient_angle"] is JsonValue angleNode
                ? angleNode.TryGetValue<double>(out var degrees) ? degrees : angleNode.GetValue<int>()
                : 0;
            fields["theme_base_mix"] = custom["base_mix"]?.ToString();
        }
        else
        {
            fields["theme_colors"] = null; fields["theme_gradient_angle"] = null; fields["theme_base_mix"] = null;
        }
        await r.Db.Update("guilds", fields, "id=@g", ("g", gid));
        var update = new JsonObject { ["guild_id"] = Snow(gid) };
        foreach (var (key, value) in fields)
            update[key] = key is "theme_colors" or "theme" && value is string parsed ? JsonNode.Parse(parsed)
                : value == null ? null : JsonSerializer.SerializeToNode(value);
        r.Emit(await r.Audience(gid), "GUILD_UPDATE", update);
        return Results.Json(await LoadTheme(r, gid));
    }

    private static JsonObject EnsureCustom(JsonObject theme)
    {
        if (theme["custom_user_theme_settings"] is JsonObject existing) return existing;
        var custom = new JsonObject { ["colors"] = new JsonArray(), ["gradient_color_stops"] = new JsonArray(), ["gradient_angle"] = 0, ["base_mix"] = 0 };
        theme["custom_user_theme_settings"] = custom;
        return custom;
    }

    private static string HexColor(JsonElement entry, string field)
    {
        if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not string hex ||
            hex.Length is < 6 or > 8 || (hex[0] == '#' ? hex[1..] : hex).Any(c => !Uri.IsHexDigit(c)))
            throw GuildError.Invalid(field);
        return hex[0] == '#' ? hex : "#" + hex;
    }
}

public static partial class GuildEndpoints
{
    private const int InsightMaxRangeDays = 120;

    private static void MapInsights(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/analytics/member-insights", MemberInsights);
        Map(app, "GET", GuildPath + "/analytics/growth-activation-retention", GrowthActivationRetention);
        MapInsightReports(app);
    }

    private static (DateTime Start, DateTime End) InsightRange(GuildRequest r)
    {
        var query = r.Http.Request.Query;
        DateTime end = DateTime.UtcNow.Date;
        DateTime start = end.AddDays(-30);
        if (query.TryGetValue("end", out var rawEnd) && !DateTime.TryParse(rawEnd, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out end))
            throw GuildError.Invalid("end");
        if (query.TryGetValue("start", out var rawStart) && !DateTime.TryParse(rawStart, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out start))
            throw GuildError.Invalid("start");
        end = end.Date;
        start = start.Date;
        if (start > end) throw GuildError.Invalid("start");
        if (end - start > TimeSpan.FromDays(InsightMaxRangeDays)) start = end.AddDays(-InsightMaxRangeDays);
        return (start, end);
    }

    private static async Task<IResult> MemberInsights(GuildRequest r)
    {
        await r.Authority(r.Guild, GuildPerm.Guild);
        var (start, end) = InsightRange(r);
var rows = await r.Db.Rows("""
        SELECT day,joins,leaves,messages,voice_minutes FROM dbo.guild_insights_rollup
        WHERE guild_id=@g AND day>=@start AND day<=@end ORDER BY day
        """, ("g", r.Guild), ("start", start), ("end", end));
        var buckets = new JsonArray();
        foreach (var row in rows)
        {
            var day = ((DateTime)row["day"]!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            buckets.Add(new JsonObject
            {
                ["day"] = day,
                ["joins"] = row.Int("joins"), ["leaves"] = row.Int("leaves"),
                ["messages"] = row.Int("messages"), ["voice_minutes"] = row.Int("voice_minutes"),
            });
        }
        return Results.Json(buckets);
    }

    // Activation = share of that day's joiners who went on to send at least one message in the guild.
    private static async Task<IResult> GrowthActivationRetention(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid, GuildPerm.Guild);
        var (start, end) = InsightRange(r);
        var rolls = await r.Db.Rows("""
            SELECT day,joins,leaves,messages FROM dbo.guild_insights_rollup WHERE guild_id=@g AND day>=@start AND day<=@end ORDER BY day
            """, ("g", gid), ("start", start), ("end", end));
        var cohorts = await r.Db.Rows("""
            SELECT CAST(joined_day AS date) day,COUNT_BIG(*) joined FROM (
                SELECT CONVERT(date,joined_at) joined_day FROM dbo.members WHERE guild_id=@g AND joined_at>=@start AND joined_at<@endPlus
            ) c GROUP BY CAST(joined_day AS date) ORDER BY day
            """, ("g", gid), ("@start", start), ("@endPlus", end.AddDays(1)));
        var activation = await r.Db.Rows("""
            SELECT CAST(m.sent_day AS date) day,COUNT(DISTINCT m.author_id) authors FROM (
                SELECT CONVERT(date,[timestamp]) sent_day,author_id FROM dbo.messages
                WHERE guild_id=@g AND author_id IN (SELECT id FROM dbo.members WHERE guild_id=@g AND joined_at>=@start AND joined_at<@endPlus)
                GROUP BY CONVERT(date,[timestamp]),author_id
            ) m GROUP BY CAST(m.sent_day AS date) ORDER BY day
            """, ("g", gid), ("@start", start), ("@endPlus", end.AddDays(1)));
        var activations = activation.ToDictionary(row => ((DateTime)row["day"]!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), row => row.Int("authors"));
        var buckets = new JsonArray();
        foreach (var roll in rolls)
        {
            var day = ((DateTime)roll["day"]!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            int joined = roll.Int("joins");
            int activated = activations.GetValueOrDefault(day);
            var cohort = cohorts.SingleOrDefault(row => string.Equals(((DateTime)row["day"]!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), day, StringComparison.Ordinal));
            int actualJoined = cohort != null ? cohort.Int("joined") : joined;
            buckets.Add(new JsonObject
            {
                ["day"] = day,
                ["joins"] = joined, ["leaves"] = roll.Int("leaves"),
                ["activation_rate"] = actualJoined == 0 ? 0 : Math.Round((double)activated / actualJoined, 4),
                ["retention_delta"] = joined - roll.Int("leaves"),
            });
        }
        return Results.Json(buckets);
    }
}

/// <summary>Rollup of guild insights: every 60 minutes (discord-oss GuildInsights.startRollups,
/// ROLLUP_EVERY), catching up any of the last 120 days that is not yet in the rollup ledger and
/// pruning activity older than 120 days. The first pass runs 15 s after start, like upstream.
/// Spacebar:Insights:RollupIntervalSeconds / RollupInitialSeconds are native test overrides.</summary>
public sealed class GuildInsightsRollupService : BackgroundService
{
    private const long Epoch = 1420070400000;
    private const int MaxRangeDays = 120;
    private const int ActivityKeepDays = 120;
    private readonly SpacebarDatabase database;
    private readonly IConfiguration configuration;
    private readonly JobLease leases;
    private readonly ILogger<GuildInsightsRollupService> logger;
    // One cadence: the lease outlives a run but not the next tick, so exactly one host rolls up.
    private TimeSpan leaseTtl = TimeSpan.FromMinutes(60);

    public GuildInsightsRollupService(SpacebarDatabase database, IConfiguration configuration, JobLease leases, ILogger<GuildInsightsRollupService> logger)
    {
        this.database = database;
        this.configuration = configuration;
        this.leases = leases;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue<double?>("Spacebar:Insights:RollupIntervalSeconds") ?? 3600));
        leaseTtl = interval;
        var initial = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue<double?>("Spacebar:Insights:RollupInitialSeconds") ?? 15));
        using var timer = new PeriodicTimer(interval);
        try
        {
            if (initial > TimeSpan.Zero) await Task.Delay(initial, stoppingToken);
            do
            {
                try { await RollupPendingAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception e) { logger.LogWarning(e, "Guild insights rollup failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>GuildInsights.rollupPending: one run at a time, catch up the 120-day window, then
    /// prune the activity journal. Days already in dbo.guild_insights_rollups are skipped.</summary>
    internal async Task<int> RollupPendingAsync(CancellationToken ct)
    {
        // The jobs host wraps insight-rollups in pg_try_advisory_xact_lock; the row lease is the
        // SQL Server equivalent, so a second host skips instead of rolling the same days again.
        await using var lease = await leases.TryAcquireAsync("insight-rollups", leaseTtl, ct);
        if (lease is null) return 0;
        DateTime today = DateTime.UtcNow.Date;
            DateTime first = today.AddDays(-MaxRangeDays);
            var done = new HashSet<DateTime>();
            await using (var db = await database.OpenAsync(ct))
            {
                await using var days = AccountSql.Command(db, "SELECT DISTINCT [day] FROM dbo.guild_insights_rollups WHERE [day]>=@first", null, ("first", first));
                await using var reader = await days.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) done.Add(reader.GetDateTime(0).Date);
            }
            int rolled = 0;
            for (DateTime day = first; day < today; day = day.AddDays(1))
            {
                if (ct.IsCancellationRequested) break;
                if (done.Contains(day)) continue;
                await RollupAsync(day, ct);
                rolled++;
            }
            await using (var db = await database.OpenAsync(ct))
            {
                await using var prune = AccountSql.Command(db, "DELETE FROM dbo.guild_insights_activity WHERE [day]<@cutoff", null, ("cutoff", today.AddDays(-ActivityKeepDays)));
                await prune.ExecuteNonQueryAsync(ct);
            }
        if (rolled > 0) logger.LogInformation("Rolled up {Count} guild insights day(s)", rolled);
        return rolled;
    }

    internal async Task RollupAsync(DateTime day, CancellationToken ct)
    {
        DateTime start = day, end = day.AddDays(1);
        // Audit ids are snowflakes; the kick/ban moderation journal has no timestamp column.
        long startSnowflake = Math.Max(0, (long)(new DateTimeOffset(start, TimeSpan.Zero).ToUnixTimeMilliseconds() - Epoch) << 22);
        long endSnowflake = Math.Max(0, (long)(new DateTimeOffset(end, TimeSpan.Zero).ToUnixTimeMilliseconds() - Epoch) << 22);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandTimeout = 300;
        // Joins and messages come straight from the persistent tables; leaves from the moderation
        // journal (kicks and bans). Voluntary leaves and voice minutes are not journaled anywhere,
        // so they stay 0 rather than being guessed. One guarded run per day keeps reruns idempotent.
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM dbo.guild_insights_rollup WHERE day=@day)
            BEGIN
                MERGE dbo.guild_insights_rollup AS t
                USING (
                    -- One row per guild: a guild with both joins and messages on the same day appears
                    -- in two union branches, and MERGE rejects (or double-inserts) duplicate source keys.
                    SELECT guild_id, SUM(joins) joins, SUM(leaves) leaves, SUM(messages) messages, SUM(voice_minutes) voice_minutes
                    FROM (
                        SELECT m.guild_id, COUNT_BIG(*) joins, 0 AS leaves, 0 AS messages, 0 AS voice_minutes
                        FROM dbo.members m WHERE m.joined_at>=@start AND m.joined_at<@end GROUP BY m.guild_id
                        UNION ALL
                        SELECT TRY_CONVERT(bigint,a.guild_id), 0, COUNT_BIG(*), 0, 0
                        FROM dbo.audit_logs a
                        WHERE a.action_type IN (20,22) AND a.id>=@startId AND a.id<@endId
                          AND TRY_CONVERT(bigint,a.guild_id) IS NOT NULL
                        GROUP BY TRY_CONVERT(bigint,a.guild_id)
                        UNION ALL
                        SELECT msg.guild_id, 0, 0, COUNT_BIG(*), 0
                        FROM dbo.messages msg
                        WHERE msg.guild_id IS NOT NULL AND msg.[timestamp]>=@start AND msg.[timestamp]<@end
                        GROUP BY msg.guild_id
                    ) parts GROUP BY guild_id
                ) AS s (guild_id, joins, leaves, messages, voice_minutes)
                ON t.guild_id=s.guild_id AND t.day=@day
                WHEN MATCHED THEN UPDATE SET t.joins=t.joins+s.joins, t.leaves=t.leaves+s.leaves,
                    t.messages=t.messages+s.messages, t.voice_minutes=t.voice_minutes+s.voice_minutes
                WHEN NOT MATCHED THEN INSERT (guild_id,day,joins,leaves,messages,voice_minutes)
                    VALUES (s.guild_id,@day,s.joins,s.leaves,s.messages,s.voice_minutes);
            END
            """;
        command.Parameters.Add("@day", SqlDbType.Date).Value = day;
        command.Parameters.Add("@start", SqlDbType.DateTime2).Value = start;
        command.Parameters.Add("@end", SqlDbType.DateTime2).Value = end;
        command.Parameters.Add("@startId", SqlDbType.BigInt).Value = startSnowflake;
        command.Parameters.Add("@endId", SqlDbType.BigInt).Value = endSnowflake;
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        // Fold the same finished day into the per-metric store behind the 13 analytics reports
        // (Guilds/GuildInsightsReports.cs). Its own connection/transaction; failures only log.
        try { await GuildEndpoints.RollupInsightDay(database, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { logger.LogWarning(e, "Guild insights metric rollup failed"); }
    }
}

