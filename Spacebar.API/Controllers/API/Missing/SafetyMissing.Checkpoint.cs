// SPDX-License-Identifier: AGPL-3.0-or-later
// Checkpoint documentation gaps for https://docs.discord.food/resources/checkpoint
// (pages/resources/checkpoint.mdx), consolidated from Docs/CheckpointDocGaps.cs into
// Missing/SafetyMissing.cs's partial.
//   GET  /api/checkpoint       Get Checkpoint (yearly recap)
//   POST /api/checkpoint/loot  Claim Checkpoint Avatar Decoration -> 204, empty body
//
// The canary safety-checkpoint flow owns /api/checkpoint for every method; the GET branch now
// answers the documented recap while POST /checkpoint, POST /checkpoint/complete and
// DELETE /checkpoint/reset keep the safety-flow behavior. The recap's message/emoji/guild/DM
// counters are real local data; voice minutes and per-game sessions are not persisted in this
// schema, so those sections are honest zeros/nulls with the documented field names.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // checkpoint.mdx example decoration: a snail avatar decoration (type 0 = avatar decoration).
    // Media lives under the collectibles-shop CDN path, like Community/StoreCatalog.cs.
    private const string CheckpointDecorationSku = "1440174638930853954";
    private const string CheckpointDecorationAsset = "a_523d7733d1b88cfbad5b082d062defc4";
    private const string CheckpointDecorationLabel = "A snail avatar decoration.";

    // <:name:id> and <a:name:id> custom emoji tokens.
    private static readonly Regex CheckpointCustomEmoji = new("<(a?):([A-Za-z0-9_~]+):(\\d+)>", RegexOptions.CultureInvariant);

    // ------------------------------------------------------------------ GET /checkpoint

    private static async Task<IResult> SafetyCheckpointRecap(HttpContext http, SqlConnection db, long user, CancellationToken ct)
    {
        var userId = AccountSql.Id(user);

        // Calendar year of the recap, in UTC.
        var now = DateTime.UtcNow;
        var from = new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddYears(1);

        var (messageTotal, topMonth) = await CheckpointMessageStats(db, user, from, to, ct);
        var percentile = await CheckpointMessagePercentile(db, messageTotal, from, to, ct);
        var (emojiTotal, topEmojis) = await CheckpointEmojiStats(db, user, userId, from, to, ct);
        var (guildsJoined, topGuilds) = await CheckpointGuildStats(db, user, from, to, ct);
        var (sidekick, topUsers) = await CheckpointDmStats(db, user, from, to, ct);
        var games = await CheckpointGameTotal(db, user, ct);

        // Deterministic activity score; the percentile is the message percentile because
        // cross-user emoji/voice/game history is not available.
        var powerLevel = messageTotal + emojiTotal * 2 + guildsJoined * 10 + games * 5;

        var response = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["card_id"] = (int)(user % 10),
            ["avatar_decoration"] = CheckpointDecorationItem(),
            ["power_level"] = powerLevel,
            ["power_level_percentile"] = percentile,
            ["messages"] = new Dictionary<string, object?>
            {
                ["num_messages_sent"] = messageTotal,
                ["num_messages_sent_percentile"] = percentile,
                ["top_month"] = topMonth,
            },
            ["emojis"] = new Dictionary<string, object?>
            {
                ["num_emojis_sent"] = emojiTotal,
                ["emojis"] = topEmojis,
            },
            ["voice"] = new Dictionary<string, object?>
            {
                ["total_voice_minutes"] = 0.0,
                ["total_voice_minutes_percentile"] = (double?)null,
                ["top_month"] = null,
            },
            ["guilds"] = new Dictionary<string, object?>
            {
                ["num_guilds_joined"] = guildsJoined,
                ["guilds"] = topGuilds,
            },
            ["users"] = topUsers,
            ["applications"] = new Dictionary<string, object?>
            {
                ["total_games_played"] = games,
                ["applications"] = Array.Empty<object>(),
            },
            ["quests"] = new Dictionary<string, object?>
            {
                ["num_completed"] = 0,
                ["num_orbs"] = 0,
            },
        };
        if (sidekick is not null) response["sidekick"] = sidekick;

        // The canary safety-checkpoint flow shares this path; keep its documented fields.
        var flow = await CheckpointFlowState(db, user, ct);
        response["required"] = CheckpointFlag(flow["required"]);
        response["state"] = CheckpointText(flow["state"]) ?? "none";
        response["step"] = flow["step"]?.DeepClone();
        response["steps"] = flow["steps"]?.DeepClone() ?? new JsonArray();
        response["token"] = flow["token"]?.DeepClone();
        response["traits"] = flow["traits"]?.DeepClone() ?? new JsonObject();
        response["updated_at"] = flow["updated_at"]?.DeepClone();
        response["completed_at"] = flow["completed_at"]?.DeepClone();

        return Results.Json(response);
    }

    // The free checkpoint decoration: the documented example's snail, served like any other
    // collectible-shop avatar decoration (media endpoint, upstream fallback when not stored).
    private static Dictionary<string, object?> CheckpointDecorationItem()
    {
        var hash = CheckpointDecorationAsset.StartsWith("a_", StringComparison.Ordinal) ? CheckpointDecorationAsset[2..] : CheckpointDecorationAsset;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = 0,
            ["id"] = CheckpointDecorationSku,
            ["sku_id"] = CheckpointDecorationSku,
            ["asset"] = CheckpointDecorationAsset,
            ["assets"] = new Dictionary<string, object?>
            {
                ["static_image_url"] = $"/media/v1/collectibles-shop/{CheckpointDecorationSku}/static?v={hash}",
                ["animated_image_url"] = $"/media/v1/collectibles-shop/{CheckpointDecorationSku}/animated?v={hash}",
            },
            ["label"] = CheckpointDecorationLabel,
        };
    }

    private static async Task<(long Total, object? TopMonth)> CheckpointMessageStats(SqlConnection db, long user, DateTime from, DateTime to, CancellationToken ct)
    {
        long total;
        await using (var count = AccountSql.Command(db, """
            SELECT COUNT(*) FROM dbo.messages
            WHERE author_id=@user AND [timestamp]>=@from AND [timestamp]<@to;
            """, null, ("user", user), ("from", from), ("to", to)))
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);

        object? topMonth = null;
        await using (var month = AccountSql.Command(db, """
            SELECT TOP (1) MONTH([timestamp]) AS [month], COUNT(*) AS sent
            FROM dbo.messages
            WHERE author_id=@user AND [timestamp]>=@from AND [timestamp]<@to
            GROUP BY MONTH([timestamp])
            ORDER BY sent DESC, [month];
            """, null, ("user", user), ("from", from), ("to", to)))
        await using (var reader = await month.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                topMonth = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["month"] = reader.GetInt32(0),
                    ["num_messages_sent"] = reader.GetInt32(1),
                };
        }
        return (total, topMonth);
    }

    // Percentile rank of the user's message count among everyone who sent a message this year.
    private static async Task<double?> CheckpointMessagePercentile(SqlConnection db, long mine, DateTime from, DateTime to, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            WITH per_user AS (
                SELECT author_id, COUNT(*) AS sent FROM dbo.messages
                WHERE [timestamp]>=@from AND [timestamp]<@to AND author_id IS NOT NULL
                GROUP BY author_id)
            SELECT COUNT(*) AS users, COALESCE(SUM(CASE WHEN sent<@mine THEN 1 ELSE 0 END),0) AS below
            FROM per_user;
            """, null, ("from", from), ("to", to), ("mine", mine));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var users = reader.GetInt32(0);
        var below = reader.GetInt32(1);
        return users < 2 ? null : Math.Round(100.0 * below / users, 3);
    }

    private sealed class CheckpointEmojiTally
    {
        public string? Id;
        public string Name = "";
        public bool Animated;
        public long Count;
    }

    private static async Task<(long Total, object[] Top)> CheckpointEmojiStats(SqlConnection db, long user, string userId, DateTime from, DateTime to, CancellationToken ct)
    {
        var tallies = new Dictionary<string, CheckpointEmojiTally>(StringComparer.Ordinal);

        // Reactions the user added anywhere this year.
        await using (var reactions = AccountSql.Command(db, """
            SELECT reactions FROM dbo.messages
            WHERE [timestamp]>=@from AND [timestamp]<@to AND reactions<>N'[]';
            """, null, ("from", from), ("to", to)))
        await using (var reader = await reactions.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) is not { Length: > 2 } raw) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(raw); }
                catch (JsonException) { continue; }
                if (node is not JsonArray rows) continue;
                foreach (var row in rows.OfType<JsonObject>())
                {
                    if (row["emoji"] is not JsonObject emoji) continue;
                    if (!CheckpointHasUser(row["user_ids"], userId) && !CheckpointHasUser(row["burst_user_ids"], userId)) continue;
                    CheckpointAddEmoji(tallies, CheckpointText(emoji["id"]), CheckpointText(emoji["name"]) ?? "?", CheckpointFlag(emoji["animated"]));
                }
            }
        }

        // Emoji in the user's own messages: custom tokens and unicode pictographs.
        await using (var contents = AccountSql.Command(db, """
            SELECT content FROM dbo.messages
            WHERE author_id=@user AND [timestamp]>=@from AND [timestamp]<@to AND content IS NOT NULL;
            """, null, ("user", user), ("from", from), ("to", to)))
        await using (var reader = await contents.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) is not { Length: > 0 } content) continue;
                foreach (Match match in CheckpointCustomEmoji.Matches(content))
                    CheckpointAddEmoji(tallies, match.Groups[3].Value, match.Groups[2].Value, match.Groups[1].Value == "a");
                foreach (var rune in content.EnumerateRunes())
                    if (CheckpointIsEmoji(rune)) CheckpointAddEmoji(tallies, null, rune.ToString(), false);
            }
        }

        var top = tallies.Values
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).Take(5)
            .Select(x => x.Id is null
                ? (object)new Dictionary<string, object?> { ["name"] = x.Name }
                : new Dictionary<string, object?> { ["id"] = x.Id, ["name"] = x.Name, ["animated"] = x.Animated })
            .ToArray();
        return (tallies.Values.Sum(x => x.Count), top);
    }

    private static void CheckpointAddEmoji(Dictionary<string, CheckpointEmojiTally> tallies, string? id, string name, bool animated)
    {
        var key = id is { Length: > 0 } ? "id:" + id : "name:" + name;
        if (!tallies.TryGetValue(key, out var tally))
            tallies[key] = tally = new CheckpointEmojiTally { Id = id is { Length: > 0 } ? id : null, Name = name, Animated = animated };
        tally.Count++;
    }

    // Heuristic Extended_Pictographic coverage; skin-tone modifiers are not separate emoji.
    private static bool CheckpointIsEmoji(Rune rune) => rune.Value switch
    {
        >= 0x1F3FB and <= 0x1F3FF => false,
        >= 0x1F000 and <= 0x1FAFF => true,
        >= 0x2600 and <= 0x27BF => true,
        >= 0x2B00 and <= 0x2BFF => true,
        0x203C or 0x2049 or 0x2122 or 0x2139 or 0x3030 or 0x303D or 0x3297 or 0x3299 => true,
        _ => false,
    };

    private static async Task<(long Joined, object[] Top)> CheckpointGuildStats(SqlConnection db, long user, DateTime from, DateTime to, CancellationToken ct)
    {
        long joined;
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.members WHERE id=@user;", null, ("user", user)))
            joined = Convert.ToInt64(await count.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);

        var guilds = new List<object>();
        await using (var top = AccountSql.Command(db, """
            SELECT TOP (3) g.id,g.name,g.icon,g.description,g.splash,g.discovery_splash,g.features,
                   sent.num_messages_sent
            FROM (SELECT guild_id, COUNT(*) AS num_messages_sent FROM dbo.messages
                  WHERE author_id=@user AND [timestamp]>=@from AND [timestamp]<@to AND guild_id IS NOT NULL
                  GROUP BY guild_id) sent
            JOIN dbo.guilds g ON g.id=sent.guild_id
            ORDER BY sent.num_messages_sent DESC, g.id;
            """, null, ("user", user), ("from", from), ("to", to)))
        await using (var reader = await top.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var guild = AccountSql.Row(reader, "features");
                var sent = guild["num_messages_sent"];
                guild.Remove("num_messages_sent");
                // Not a column in this schema (guild media routes take an id, not a stored hash).
                guild["home_header"] = null;
                guilds.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["num_messages_sent"] = sent,
                    ["num_voice_minutes"] = 0.0,
                    ["guild"] = guild,
                });
            }
        }
        return (joined, guilds.ToArray());
    }

    private static async Task<(object? Sidekick, object[] Users)> CheckpointDmStats(SqlConnection db, long user, DateTime from, DateTime to, CancellationToken ct)
    {
        var channels = new Dictionary<long, long>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT m.channel_id, COUNT(*) AS sent
            FROM dbo.messages m
            JOIN dbo.recipients r ON r.channel_id=m.channel_id AND r.user_id=@user AND r.closed=0
            JOIN dbo.channels c ON c.id=m.channel_id AND c.guild_id IS NULL AND c.type IN (1,3)
            WHERE m.author_id=@user AND m.[timestamp]>=@from AND m.[timestamp]<@to
            GROUP BY m.channel_id;
            """, null, ("user", user), ("from", from), ("to", to)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                channels[reader.GetInt64(0)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        }
        if (channels.Count == 0) return (null, []);

        var counts = new Dictionary<long, long>();
        var ids = JsonSerializer.Serialize(channels.Keys);
        await using (var cmd = AccountSql.Command(db, """
            SELECT channel_id, user_id FROM dbo.recipients
            WHERE closed=0 AND user_id<>@user AND channel_id IN (SELECT value FROM OPENJSON(@ids));
            """, null, ("user", user), ("ids", ids)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (!channels.TryGetValue(reader.GetInt64(0), out var sent)) continue;
                var partner = reader.GetInt64(1);
                counts[partner] = counts.GetValueOrDefault(partner) + sent;
            }
        }

        var ranked = counts.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(5).ToArray();
        if (ranked.Length == 0) return (null, []);
        var users = await CheckpointPartialUsers(db, ranked.Select(x => x.Key).ToArray(), ct);
        object? Sidekick() => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["user"] = users.GetValueOrDefault(ranked[0].Key),
            ["num_messages_sent"] = ranked[0].Value,
            ["num_voice_minutes"] = 0.0,
        };
        var others = ranked.Skip(1)
            .Select(x => (object)new Dictionary<string, object?> { ["user"] = users.GetValueOrDefault(x.Key) })
            .ToArray();
        return (Sidekick(), others);
    }

    // Partial user object (checkpoint user structure) for the DM partners.
    private static async Task<Dictionary<long, Dictionary<string, object?>>> CheckpointPartialUsers(SqlConnection db, long[] ids, CancellationToken ct)
    {
        var users = new Dictionary<long, Dictionary<string, object?>>();
        if (ids.Length == 0) return users;
        var json = JsonSerializer.Serialize(ids);
        await using var cmd = AccountSql.Command(db, """
            SELECT u.id,u.username,u.discriminator,u.avatar,u.public_flags,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,
                   JSON_QUERY(u.avatar_decoration_data) AS avatar_decoration_data,
                   JSON_QUERY(u.collectibles) AS collectibles,
                   JSON_QUERY(u.display_name_styles) AS display_name_styles,
                   JSON_QUERY(u.primary_guild) AS primary_guild
            FROM dbo.users u WHERE u.id IN (SELECT value FROM OPENJSON(@ids));
            """, null, ("ids", json));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0);
            users[id] = AccountSql.Row(reader, "avatar_decoration_data", "collectibles", "display_name_styles", "primary_guild");
        }
        return users;
    }

    // user_activity_stats keeps only lifetime totals: the unique game count is the total, and
    // there is no per-application session table to project the applications array from.
    private static async Task<long> CheckpointGameTotal(SqlConnection db, long user, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT unique_games FROM dbo.user_activity_stats WHERE user_id=@user;", null, ("user", user));
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    // users.data.checkpoint is the safety flow's state blob (Missing/SafetyMissing.cs).
    private static async Task<JsonObject> CheckpointFlowState(SqlConnection db, long user, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT data FROM dbo.users WHERE id=@user;", null, ("user", user));
        var raw = await cmd.ExecuteScalarAsync(ct) as string;
        JsonObject data;
        try { data = string.IsNullOrWhiteSpace(raw) ? new JsonObject() : JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { data = new JsonObject(); }
        return data["checkpoint"] is JsonObject state ? (JsonObject)state.DeepClone() : new JsonObject();
    }

    // ------------------------------------------------------------------ POST /checkpoint/loot

    private static async Task<IResult> SafetyCheckpointLoot(HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.user_collectibles (user_id, sku_id, item_type)
            SELECT @user, @sku, N'avatar_decoration'
            WHERE NOT EXISTS (SELECT 1 FROM dbo.user_collectibles WITH (UPDLOCK, HOLDLOCK)
                              WHERE user_id=@user AND sku_id=@sku);
            """, tx, ("user", user), ("sku", CheckpointDecorationSku));
        var granted = await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        if (granted > 0)
            events.PublishToUser(user, "USER_COLLECTIBLES_UPDATE", new { sku_id = CheckpointDecorationSku, type = "avatar_decoration" });
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ helpers

    private static string? CheckpointText(JsonNode? node) =>
        node is JsonValue value ? (value.TryGetValue<string>(out var text) ? text : value.ToJsonString()) : null;

    private static bool CheckpointFlag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static bool CheckpointHasUser(JsonNode? node, string userId) =>
        node is JsonArray array && array.Any(value => CheckpointText(value) == userId);
    // /api/checkpoint/loot is not in the hub's generated pattern list, so MapMissingClientRoutes
    // maps it through Extra(), which has no auth gate of its own.
    private static async Task<IResult> SafetyCheckpointLootRoute(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingShape(http, "/api/checkpoint/loot");
        var user = await User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        http.Items[ClientCompatibility.AuthenticatedUser] = user.Value;
        return await SafetyCheckpointLoot(http,
            http.RequestServices.GetRequiredService<SpacebarDatabase>(),
            http.RequestServices.GetRequiredService<SpacebarEvents>(), http.RequestAborted);
    }

}
