// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild Boost slots. discord-oss still answers [] for the slot routes; the shapes below are the ones
// the official client parses (USER_GUILD_BOOST_SLOTS / boost_apply):
//   slot = { id, subscription_id, premium_guild_subscription: null|{id,guild_id,user_id,ended},
//            canceled, cooldown_ends_at }
// Slots are granted by premium tier (1 for Nitro Basic, 2 for Nitro) and are created lazily the
// first time the account asks for them. Applying a slot stores a subscription id and recomputes the
// guild's premium count/tier/features with the oldcord thresholds.
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class GuildBoosts
{
    internal static void Map(WebApplication app)
    {
        var me = app.MapGroup("/api/users/@me/guilds/premium").AddEndpointFilter(InstanceEndpoints.RequireSession);
        me.MapGet("/subscription-slots", (Delegate)UserSlots);
        me.MapGet("/subscriptions", (Delegate)UserSubscriptions);

        // The guild collection pair is already mapped: GET by GuildExtras, PUT by OldcordCompat.
        // Both delegate into this class, so registering them here again would be ambiguous. The
        // subscription item route is mapped by MissingClientRoutes for GET; DELETE is ours.
        app.MapDelete("/api/guilds/{guildId:long}/premium/subscriptions/{subscriptionId:long}",
            (Delegate)(async (long guildId, long subscriptionId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
            {
                if (await MissingClientRoutes.User(http) is not long user) return Results.Json(new { code = 40001, message = "401: Unauthorized" }, statusCode: 401);
                await using var db = await database.OpenAsync(ct);
                if (!await Member(db, guildId, user, ct)) return Error(403, 50001, "Missing Access");
                return await Remove(db, null, guildId, subscriptionId, ct);
            })).AddEndpointFilter(InstanceEndpoints.RequireSession);
    }

    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static async Task<bool> Member(SqlConnection db, long guildId, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u;", null, ("g", guildId), ("u", userId));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<int> PremiumType(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT premium_type FROM dbo.users WHERE id=@u;", null, ("u", userId));
        return await cmd.ExecuteScalarAsync(ct) is int type ? type : 0;
    }

    /// <summary>Creates the slots the account's premium tier entitles it to, then returns them.</summary>
    private static async Task<List<Slot>> Slots(SqlConnection db, SpacebarSnowflake snowflakes, long userId, CancellationToken ct)
    {
        int desired = await PremiumType(db, userId, ct) is var type and > 0 ? (type >= 2 ? 2 : 1) : 0;
        if (desired > 0)
        {
            var existing = new HashSet<int>();
            await using (var read = AccountSql.Command(db, "SELECT slot_index FROM dbo.guild_boost_slots WHERE user_id=@u;", null, ("u", userId)))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) existing.Add(reader.GetInt32(0));
            for (int index = 1; index <= desired; index++)
            {
                if (existing.Contains(index)) continue;
                await using var insert = AccountSql.Command(db,
                    "INSERT dbo.guild_boost_slots (id,user_id,slot_index) VALUES (@id,@u,@i);", null,
                    ("id", snowflakes.Next()), ("u", userId), ("i", index));
                await insert.ExecuteNonQueryAsync(ct);
            }
        }

        var slots = new List<Slot>();
        await using var cmd = AccountSql.Command(db, """
            SELECT id,subscription_id,guild_id,canceled,cooldown_ends_at FROM dbo.guild_boost_slots
            WHERE user_id=@u ORDER BY slot_index, id;
            """, null, ("u", userId));
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            slots.Add(new Slot(rows.GetInt64(0), rows.IsDBNull(1) ? null : rows.GetInt64(1), rows.IsDBNull(2) ? null : rows.GetInt64(2),
                rows.GetBoolean(3), rows.IsDBNull(4) ? null : rows.GetDateTime(4)));
        return slots;
    }

    private sealed record Slot(long Id, long? SubscriptionId, long? GuildId, bool Canceled, DateTime? CooldownEndsAt)
    {
        internal object Dto(long userId) => new
        {
            id = AccountSql.Id(Id),
            subscription_id = SubscriptionId is long sub ? AccountSql.Id(sub) : null,
            premium_guild_subscription = SubscriptionId is long applied && GuildId is long guild
                ? new { id = AccountSql.Id(applied), guild_id = AccountSql.Id(guild), user_id = AccountSql.Id(userId), ended = false }
                : null,
            canceled = Canceled,
            cooldown_ends_at = CooldownEndsAt is DateTime until ? until : (DateTime?)null,
        };
    }

    private static async Task<IResult> UserSlots(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        long userId = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var slots = await Slots(db, snowflakes, userId, ct);
        return Results.Json(slots.Select(slot => slot.Dto(userId)));
    }

    private static async Task<IResult> UserSubscriptions(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long userId = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await Applied(db, "user_id=@id", ("id", userId), ct));
    }

    internal static async Task<IResult> GuildSubscriptions(long guildId, long userId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.guilds WHERE id=@g;", null, ("g", guildId)))
            if (await exists.ExecuteScalarAsync(ct) is null) return Error(404, 10004, "Unknown Guild");
        if (!await Member(db, guildId, userId, ct)) return Error(403, 50001, "Missing Access");
        return Results.Json(await Applied(db, "guild_id=@id", ("id", guildId), ct));
    }

    private static async Task<List<object>> Applied(SqlConnection db, string where, (string, object) arg, CancellationToken ct)
    {
        var rows = new List<object>();
        await using var cmd = AccountSql.Command(db,
            $"SELECT subscription_id,user_id,guild_id FROM dbo.guild_boost_slots WHERE {where} AND subscription_id IS NOT NULL ORDER BY id;", null, arg);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new
            {
                id = AccountSql.Id(reader.GetInt64(0)),
                user_id = AccountSql.Id(reader.GetInt64(1)),
                guild_id = AccountSql.Id(reader.GetInt64(2)),
                ended = false,
            });
        return rows;
    }

    /// <summary>PUT /guilds/{id}/premium/subscriptions: applies the caller's free slots to the guild.</summary>
    internal static async Task<IResult> Apply(HttpContext http, long guildId, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        long userId = ClientCompatibility.UserId(http);
        JsonElement body;
        try { using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct); body = doc.RootElement.Clone(); }
        catch (JsonException) { return Error(400, 50109, "The request body contains invalid JSON."); }
        if (body.ValueKind != JsonValueKind.Object) return Error(400, 50035, "Invalid Form Body");
        // The 2015-2018 endpoint took an empty body and answered one subscription object; the modern
        // client sends slot ids and expects the applied list. Both shapes share this route.
        bool legacy = !body.TryGetProperty("user_premium_guild_subscription_slot_ids", out var ids);
        if (!legacy && ids.ValueKind != JsonValueKind.Array) return Error(400, 50035, "Invalid Form Body");

        await using var db = await database.OpenAsync(ct);
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.guilds WHERE id=@g;", null, ("g", guildId)))
            if (await exists.ExecuteScalarAsync(ct) is null) return Error(404, 10004, "Unknown Guild");
        if (!await Member(db, guildId, userId, ct)) return Error(403, 50001, "Missing Access");
        var wanted = new List<long>();
        if (legacy)
        {
            // Slots() runs its own commands; resolve them before the transaction is open.
            wanted.AddRange((await Slots(db, snowflakes, userId, ct)).Where(s => s.SubscriptionId is null).Select(s => s.Id).Take(1));
        }
        else
        {
            foreach (var item in ids.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && long.TryParse(item.GetString(), out var id) && !wanted.Contains(id)) wanted.Add(id);
        }
        if (wanted.Count == 0) return Error(400, 50035, "Invalid Form Body");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        int baseline = await CountBaseline(db, tx, guildId, ct);

        var applied = new List<object>();
        foreach (long slotId in wanted)
        {
            long? subscription;
            await using (var read = AccountSql.Command(db,
                "SELECT subscription_id FROM dbo.guild_boost_slots WITH (UPDLOCK,HOLDLOCK) WHERE id=@s AND user_id=@u;", tx, ("s", slotId), ("u", userId)))
            {
                var value = await read.ExecuteScalarAsync(ct);
                if (value is null) return Error(400, 50035, "Unknown Boost slot");
                if (value is not DBNull) return Error(400, 50035, "Boost slot is already in use");
            }
            subscription = snowflakes.Next();
            await using var update = AccountSql.Command(db,
                "UPDATE dbo.guild_boost_slots SET guild_id=@g,subscription_id=@s WHERE id=@slot;", tx,
                ("g", guildId), ("s", subscription), ("slot", slotId));
            await update.ExecuteNonQueryAsync(ct);
            applied.Add(new { id = AccountSql.Id(subscription.Value), guild_id = AccountSql.Id(guildId), user_id = AccountSql.Id(userId), ended = false });
        }
        await Recompute(db, tx, guildId, ct, baseline);
        await tx.CommitAsync(ct);
        return legacy ? Results.Json(applied[0]) : Results.Json(applied);
    }

    /// <summary>DELETE /guilds/{id}/premium/subscriptions/{id}: removes one applied boost.</summary>
    internal static async Task<IResult> Remove(SqlConnection db, SqlTransaction? tx, long guildId, long subscriptionId, CancellationToken ct)
    {
        bool own = tx is null;
        tx ??= (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
        int baseline = await CountBaseline(db, tx, guildId, ct);
        await using (var cmd = AccountSql.Command(db,
            "UPDATE dbo.guild_boost_slots SET guild_id=NULL,subscription_id=NULL WHERE guild_id=@g AND subscription_id=@s;", tx,
            ("g", guildId), ("s", subscriptionId)))
            if (await cmd.ExecuteNonQueryAsync(ct) == 0) return Error(404, 10013, "Unknown Subscription");
        await Recompute(db, tx, guildId, ct, baseline);
        if (own) await tx.CommitAsync(ct);
        return Results.NoContent();
        }
        finally { if (own) await tx.DisposeAsync(); }
    }

    /// <summary>POST .../subscription-slots/{id}/cancel and /uncancel (mapped by UsersMissing).</summary>
    internal static async Task<IResult> SetCanceled(HttpContext http, bool canceled)
    {
        if (await MissingClientRoutes.User(http) is not long userId) return Results.Json(new { code = 40001, message = "401: Unauthorized" }, statusCode: 401);
        if (!long.TryParse(http.Request.RouteValues["id"]?.ToString(), out long slotId)) return Error(404, 10013, "Unknown Boost slot");
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ct = http.RequestAborted;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.guild_boost_slots
            SET canceled=@c, cooldown_ends_at=CASE WHEN @c=1 THEN DATEADD(DAY,7,SYSUTCDATETIME()) ELSE NULL END
            WHERE id=@s AND user_id=@u;
            """, null, ("c", canceled), ("s", slotId), ("u", userId));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return Error(404, 10013, "Unknown Boost slot");
        return Results.NoContent();
    }

    /// <summary>Recomputes premium_subscription_count/tier/features from the applied slots (oldcord thresholds).</summary>
    /// <summary>Preserved pre-existing boost count that no slot row represents (guilds start with 33).</summary>
    private static async Task<int> CountBaseline(SqlConnection db, SqlTransaction? tx, long guildId, CancellationToken ct)
    {
        int current, rows;
        await using (var read = AccountSql.Command(db, "SELECT COALESCE(premium_subscription_count,0) FROM dbo.guilds WHERE id=@g;", tx, ("g", guildId)))
            current = Convert.ToInt32(await read.ExecuteScalarAsync(ct) ?? 0);
        await using (var read = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.guild_boost_slots WHERE guild_id=@g;", tx, ("g", guildId)))
            rows = Convert.ToInt32(await read.ExecuteScalarAsync(ct));
        return Math.Max(0, current - rows);
    }

    internal static async Task Recompute(SqlConnection db, SqlTransaction? tx, long guildId, CancellationToken ct, int baseline = 0)
    {
        int count;
        await using (var read = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.guild_boost_slots WHERE guild_id=@g;", tx, ("g", guildId)))
            count = baseline + Convert.ToInt32(await read.ExecuteScalarAsync(ct));
        int tier = count >= 20 ? 3 : count >= 10 ? 2 : count >= 2 ? 1 : 0;
        string[] grants = count >= 20 ? ["ANIMATED_ICON", "INVITE_SPLASH", "BANNER", "NEWS", "VANITY_URL"]
            : count >= 10 ? ["ANIMATED_ICON", "INVITE_SPLASH", "BANNER", "NEWS"]
            : count >= 2 ? ["ANIMATED_ICON", "INVITE_SPLASH"] : [];
        var features = new HashSet<string>();
        await using (var read = AccountSql.Command(db, "SELECT features FROM dbo.guilds WHERE id=@g;", tx, ("g", guildId)))
        {
            if (await read.ExecuteScalarAsync(ct) is string json)
                try { foreach (var feature in JsonSerializer.Deserialize<string[]>(json) ?? []) features.Add(feature); } catch (JsonException) { }
        }
        foreach (var feature in grants) features.Add(feature);
        await using var update = AccountSql.Command(db,
            "UPDATE dbo.guilds SET premium_subscription_count=@c,premium_tier=@t,features=@f WHERE id=@g;", tx,
            ("c", count), ("t", tier), ("f", JsonSerializer.Serialize(features)), ("g", guildId));
        await update.ExecuteNonQueryAsync(ct);
    }
}
