// SPDX-License-Identifier: AGPL-3.0-or-later
// Premium Referral API, documented at https://docs.discord.food/resources/premium-referral
// (discord-userdoccers master, pages/resources/premium-referral.mdx), consolidated from
// Docs/PremiumReferralDocGaps.cs into Missing/UsersMissing.cs's partial:
//   GET  /referrals/{referral.id}
//   GET  /users/@me/referrals/eligibility
//   GET  /users/@me/referrals/incentive-eligibility
//   POST /users/@me/referrals/eligible-users
//   POST /users/@me/referrals/{user.id}
//
// There is no referral or subscription-trial table in this tree. Referral rows live in
// dbo.config under missing.referral.<id> (the same store Family Center uses), and the
// subscription trial is projected from the row: interval 3 (DAY) x 14 with a Nitro SKU from
// dbo.store_skus when the catalog has one, else the documented example SKU. There is no
// payment provider or Nitro subscription history, so recipient eligibility is modeled
// locally as "not the caller, not a bot, and no referral from the caller within the last 12
// months"; the incentive fields stay at their NOT_ELIGIBLE values. Referrals expire after 48
// hours. Creating one opens the DM and emits the documented Message Create gateway event
// through the normal chat path as message type 35 (PREMIUM_REFERRAL).
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private const string ReferralDocReferralPrefix = "missing.referral.";
    private const int ReferralDocMaxReferrals = 3;
    private const string ReferralDocFallbackNitroSku = "521847234246082599";
    private static readonly TimeSpan ReferralDocReferralLifetime = TimeSpan.FromHours(48);
    private static readonly TimeSpan ReferralDocReferralWindow = TimeSpan.FromDays(365);


    // ------------------------------------------------------------------ routes

    private static async Task<IResult> ReferralDocGetReferral(HttpContext http)
    {
        const string pattern = "/api/referrals/{id}";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await ReferralDocCaller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(ReferralDocRouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            return ReferralDocUnknownReferral();

        var ct = http.RequestAborted;
        await using var db = await ReferralDocDatabase(http).OpenAsync(ct);
        if (await ReferralDocFindReferral(db, id, ct) is not { } referral) return ReferralDocUnknownReferral();
        // Only the referrer and referred user can retrieve a premium referral.
        if (referral.Referrer != user && referral.User != user) return ReferralDocMissingAccess();
        if (referral.RedeemedAt is null && referral.ExpiresAt <= DateTime.UtcNow) return ReferralDocUnknownReferral();
        return Results.Json(await ReferralDocReferralJson(db, referral, ct));
    }

    private static async Task<IResult> ReferralDocEligibility(HttpContext http, CancellationToken ct)
    {
        if (await ReferralDocCaller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await ReferralDocDatabase(http).OpenAsync(ct);
        var recent = ReferralDocRecent(await ReferralDocSentReferrals(db, user, ct));
        bool premium = await ReferralDocHasPremium(db, user, ct);
        bool friends = await ReferralDocHasEligibleFriends(db, user, recent.Select(r => r.User).ToHashSet(), ct);
        return Results.Json(ReferralDocEligibilityJson(recent, premium, friends));
    }

    private static async Task<IResult> ReferralDocIncentiveEligibility(HttpContext http, CancellationToken ct)
    {
        if (await ReferralDocCaller(http) is not long) return SpacebarHttp.Unauthenticated(http.Request);
        // No discount backend exists on this instance, so the incentive subset is the
        // NOT_ELIGIBLE projection of the eligibility object.
        return Results.Json(new { is_eligible_for_incentive = false });
    }

    private static async Task<IResult> ReferralDocEligibleUsers(HttpContext http)
    {
        const string pattern = "/api/users/@me/referrals/eligible-users";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await ReferralDocCaller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;

        if (await ReferralDocBody(http, ct) is not JsonElement json || json.ValueKind != JsonValueKind.Object) return ReferralDocInvalidBody();
        if (!json.TryGetProperty("index", out var indexValue)) return ReferralDocField("index", "BASE_TYPE_REQUIRED", "This field is required");
        if (indexValue.ValueKind != JsonValueKind.Number || !indexValue.TryGetInt32(out int index) || index is < 0 or > 1000)
            return ReferralDocField("index", "BASE_TYPE_INVALID", "Value must be between 0 and 1000");
        int limit = 30;
        if (json.TryGetProperty("limit", out var limitValue) && limitValue.ValueKind != JsonValueKind.Null)
        {
            if (limitValue.ValueKind != JsonValueKind.Number || !limitValue.TryGetInt32(out limit) || limit is < 1 or > 50)
                return ReferralDocField("limit", "BASE_TYPE_INVALID", "Value must be between 1 and 50");
        }
        string? query = null;
        if (json.TryGetProperty("search_query", out var queryValue) && queryValue.ValueKind != JsonValueKind.Null)
        {
            if (queryValue.ValueKind != JsonValueKind.String) return ReferralDocField("search_query", "BASE_TYPE_INVALID", "Value must be a string");
            query = queryValue.GetString();
            if (query is { Length: > 1024 }) return ReferralDocField("search_query", "BASE_TYPE_MAX_LENGTH", "Must be 1024 or fewer in length");
            if (string.IsNullOrWhiteSpace(query)) query = null;
        }

        await using var db = await ReferralDocDatabase(http).OpenAsync(ct);
        var excluded = ReferralDocRecent(await ReferralDocSentReferrals(db, user, ct)).Select(r => r.User).Distinct().ToArray();

        var parameters = new List<(string Name, object? Value)> { ("me", user), ("offset", index), ("take", limit + 1) };
        string extra = string.Empty;
        if (excluded.Length > 0)
        {
            extra += " AND u.id NOT IN (" + string.Join(",", excluded.Select((_, i) => "@r" + i)) + ")";
            parameters.AddRange(excluded.Select((id, i) => ("r" + i, (object?)id)));
        }
        if (query is not null)
        {
            extra += " AND (u.username LIKE @like OR JSON_VALUE(u.data,'$.global_name') LIKE @like)";
            parameters.Add(("like", "%" + query.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%"));
        }

        await using var cmd = AccountSql.Command(db, $"""
            SELECT u.id,u.username,u.discriminator,u.avatar,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,
                   u.avatar_decoration_data,u.primary_guild
            FROM dbo.users u
            WHERE u.id<>@me AND u.bot=0 AND u.deleted=0 AND u.disabled=0{extra}
            ORDER BY u.id
            OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY;
            """, null, parameters.ToArray());
        var users = new List<Dictionary<string, object?>>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) users.Add(ReferralDocPartialUser(reader));
        bool more = users.Count > limit;
        if (more) users.RemoveAt(users.Count - 1);
        var result = new Dictionary<string, object?> { ["users"] = users.ToArray() };
        if (more) result["next_index"] = index + users.Count;
        return Results.Json(result);
    }

    private static async Task<IResult> ReferralDocCreateReferral(HttpContext http, CancellationToken ct)
    {
        if (await ReferralDocCaller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(ReferralDocRouteValue(http, "userId"), NumberStyles.None, CultureInfo.InvariantCulture, out long target))
            return ReferralDocUnknownUser();
        if (target == user) return ReferralDocField("user_id", "INVALID_USER", "You cannot refer yourself");

        await using var db = await ReferralDocDatabase(http).OpenAsync(ct);
        if (!await ReferralDocReferableUser(db, target, ct)) return ReferralDocUnknownUser();
        // "Only users with an applicable premium (Nitro) plan can create referrals."
        if (!await ReferralDocHasPremium(db, user, ct)) return ReferralDocMissingAccess();

        var now = DateTime.UtcNow;
        ReferralDocReferral referral;
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            await using (var applock = AccountSql.Command(db,
                "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
                tx, ("key", (object)("spacebar:referral:" + AccountSql.Id(user)))))
                if (Convert.ToInt32(await applock.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) < 0)
                    return ReferralDocError(503, 0, "Could not acquire the referral lock; retry");

            var recent = ReferralDocRecent(await ReferralDocSentReferrals(db, user, tx, ct));
            if (recent.Any(r => r.User == target && r.RedeemedAt is null))
                return ReferralDocField("user_id", "REFERRAL_ALREADY_SENT", "A referral to this user is already pending");
            if (recent.Select(r => r.User).Distinct().Count() >= ReferralDocMaxReferrals)
                return ReferralDocField("user_id", "MAX_REFERRALS", "You have no referrals remaining");

            referral = new ReferralDocReferral(ReferralDocNextId(http), user, target, ReferralDocNextId(http), await ReferralDocNitroSku(db, tx, ct),
                now, now + ReferralDocReferralLifetime, null);
            await ReferralDocSetRow(db, ReferralDocReferralPrefix + AccountSql.Id(referral.Id), ReferralDocReferralRow(referral), tx, ct);
            await tx.CommitAsync(ct);
        }

        // "The referral is sent to the user specified. Fires a Message Create Gateway event."
        // Message type 35 is PREMIUM_REFERRAL; the DM is opened first and the normal chat
        // projection dispatches MESSAGE_CREATE to both recipients.
        long channel = await ReferralDocOpenDm(http, db, user, target, ct);
        await ChatEndpoints.DmSystemMessageForUser(http, db, user, channel, 35,
            $"You've been gifted 2 weeks of Nitro! Claim it at https://discord.com/referrals/{AccountSql.Id(referral.Id)}", ct);

        return Results.Json(await ReferralDocReferralJson(db, referral, ct));
    }

    // ------------------------------------------------------------------ projections

    private static Dictionary<string, object?> ReferralDocEligibilityJson(IReadOnlyList<ReferralDocReferral> recent, bool premium, bool hasEligibleFriends)
    {
        var sent = recent.Select(r => r.User).Distinct().ToArray();
        return new Dictionary<string, object?>
        {
            ["referrals_remaining"] = premium ? Math.Max(0, ReferralDocMaxReferrals - sent.Length) : 0,
            ["sent_user_ids"] = sent.Select(AccountSql.Id).ToArray(),
            // refresh_at tracks the subscription renewal window upstream; there is no
            // subscription billing here, so the field is always null.
            ["refresh_at"] = (string?)null,
            ["has_eligible_friends"] = hasEligibleFriends,
            ["recipient_status"] = recent.GroupBy(r => r.User)
                .ToDictionary(g => AccountSql.Id(g.Key), g => g.Any(r => r.RedeemedAt is not null) ? 1 : 2),
            ["is_eligible_for_incentive"] = false,
            ["is_qualified_for_incentive"] = false,
            ["referral_incentive_status"] = 0,
        };
    }

    private static async Task<Dictionary<string, object?>> ReferralDocReferralJson(SqlConnection db, ReferralDocReferral referral, CancellationToken ct)
    {
        var users = await ReferralDocPartialUsers(db, [referral.Referrer], ct);
        var json = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(referral.Id),
            ["user_id"] = AccountSql.Id(referral.User),
            ["trial_id"] = AccountSql.Id(referral.TrialId),
            ["subscription_trial"] = new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(referral.TrialId),
                ["interval"] = 3, // DAY
                ["interval_count"] = 14,
                ["sku_id"] = referral.SkuId,
            },
            ["expires_at"] = ReferralDocIso(referral.ExpiresAt),
            ["referrer_id"] = AccountSql.Id(referral.Referrer),
            ["referrer"] = users.TryGetValue(referral.Referrer, out var referrer)
                ? referrer
                : new Dictionary<string, object?> { ["id"] = AccountSql.Id(referral.Referrer) },
        };
        if (referral.RedeemedAt is DateTime redeemed) json["redeemed_at"] = ReferralDocIso(redeemed);
        return json;
    }

    private static Dictionary<string, object?> ReferralDocPartialUser(SqlDataReader reader)
    {
        long id = reader.GetInt64(0);
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id),
            ["username"] = reader.GetString(1),
            ["discriminator"] = reader.IsDBNull(2) ? "0" : reader.GetString(2),
            ["avatar"] = reader.IsDBNull(3) ? null : reader.GetString(3),
            ["global_name"] = reader.IsDBNull(4) ? null : reader.GetString(4),
            ["public_flags"] = reader.IsDBNull(5) ? 0L : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
            ["avatar_decoration_data"] = reader.IsDBNull(6) ? null : ReferralDocJsonColumn(reader.GetString(6)),
            ["primary_guild"] = reader.IsDBNull(7) ? null : ReferralDocJsonColumn(reader.GetString(7)),
        };
    }

    private static async Task<Dictionary<long, Dictionary<string, object?>>> ReferralDocPartialUsers(SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var users = new Dictionary<long, Dictionary<string, object?>>();
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return users;
        var names = string.Join(",", list.Select((_, i) => "@u" + i));
        await using var cmd = AccountSql.Command(db, $"""
            SELECT u.id,u.username,u.discriminator,u.avatar,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,
                   u.avatar_decoration_data,u.primary_guild
            FROM dbo.users u WHERE u.id IN ({names});
            """, null, list.Select((id, i) => ("u" + i, (object?)id)).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            long id = reader.GetInt64(0);
            users[id] = ReferralDocPartialUser(reader);
        }
        return users;
    }

    // ------------------------------------------------------------------ eligibility helpers

    private static List<ReferralDocReferral> ReferralDocRecent(IEnumerable<ReferralDocReferral> sent)
    {
        var cutoff = DateTime.UtcNow - ReferralDocReferralWindow;
        return sent.Where(r => r.CreatedAt > cutoff).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToList();
    }

    private static async Task<bool> ReferralDocHasPremium(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id=@u AND premium=1 AND premium_type>0) THEN 1 ELSE 0 END;",
            null, ("u", userId));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<bool> ReferralDocReferableUser(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id=@id AND bot=0 AND deleted=0 AND disabled=0) THEN 1 ELSE 0 END;",
            null, ("id", id));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<bool> ReferralDocHasEligibleFriends(SqlConnection db, long userId, HashSet<long> excluded, CancellationToken ct)
    {
        var friends = new List<long>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT DISTINCT CASE WHEN r.from_id=@u THEN r.to_id ELSE r.from_id END
            FROM dbo.relationships r
            WHERE (r.from_id=@u OR r.to_id=@u) AND r.type=1;
            """, null, ("u", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) friends.Add(reader.GetInt64(0));
        var candidates = friends.Where(f => !excluded.Contains(f)).Distinct().ToArray();
        if (candidates.Length == 0) return false;
        var names = string.Join(",", candidates.Select((_, i) => "@u" + i));
        await using var check = AccountSql.Command(db,
            $"SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id IN ({names}) AND bot=0 AND deleted=0 AND disabled=0) THEN 1 ELSE 0 END;",
            null, candidates.Select((id, i) => ("u" + i, (object?)id)).ToArray());
        return Convert.ToInt32(await check.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<string> ReferralDocNitroSku(SqlConnection db, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT TOP (1) id FROM dbo.store_skus WHERE premium=1 ORDER BY created_at, id;", tx);
        return await cmd.ExecuteScalarAsync(ct) as string ?? ReferralDocFallbackNitroSku;
    }

    // ------------------------------------------------------------------ direct message side effect

    private static async Task<long> ReferralDocOpenDm(HttpContext http, SqlConnection db, long first, long second, CancellationToken ct)
    {
        var ids = JsonSerializer.Serialize(new[] { first, second }.OrderBy(x => x).Select(AccountSql.Id));
        var key = "spacebar:dm:" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ids)));
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var applock = AccountSql.Command(db,
            "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            tx, ("key", (object)key)))
            if (Convert.ToInt32(await applock.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) < 0)
                throw new InvalidOperationException("Could not acquire the DM creation lock");

        long channel;
        await using (var find = AccountSql.Command(db, """
            SELECT TOP (1) c.id FROM dbo.channels c
            JOIN dbo.recipients mine ON mine.channel_id=c.id AND mine.user_id=@a
            JOIN dbo.recipients theirs ON theirs.channel_id=c.id AND theirs.user_id=@b
            WHERE c.guild_id IS NULL AND c.type=1
              AND (SELECT COUNT_BIG(*) FROM dbo.recipients x WHERE x.channel_id=c.id)=2
            ORDER BY c.id;
            """, tx, ("a", first), ("b", second)))
        {
            if (await find.ExecuteScalarAsync(ct) is long existing) channel = existing;
            else
            {
                channel = ReferralDocNextId(http);
                await using (var create = AccountSql.Command(db,
                    "INSERT dbo.channels (id,created_at,type,name,owner_id,flags,nsfw) VALUES (@c,SYSUTCDATETIME(),1,NULL,NULL,0,0);",
                    tx, ("c", channel)))
                    await create.ExecuteNonQueryAsync(ct);
                await using var recipients = AccountSql.Command(db,
                    "INSERT dbo.recipients (id,channel_id,user_id,closed) VALUES (@r1,@c,@a,0),(@r2,@c,@b,0);",
                    tx, ("r1", ReferralDocNextId(http)), ("r2", ReferralDocNextId(http)), ("c", channel), ("a", first), ("b", second));
                await recipients.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
        return channel;
    }

    // ------------------------------------------------------------------ storage

    private sealed record ReferralDocReferral(long Id, long Referrer, long User, long TrialId, string SkuId,
        DateTime CreatedAt, DateTime ExpiresAt, DateTime? RedeemedAt);

    private static async Task<ReferralDocReferral?> ReferralDocFindReferral(SqlConnection db, long id, CancellationToken ct)
    {
        var row = await ReferralDocGetRow(db, ReferralDocReferralPrefix + AccountSql.Id(id), null, ct);
        return row is JsonElement value ? ReferralDocParseReferral(value) : null;
    }

    private static async Task<List<ReferralDocReferral>> ReferralDocSentReferrals(SqlConnection db, long referrer, CancellationToken ct) =>
        await ReferralDocSentReferrals(db, referrer, null, ct);

    private static async Task<List<ReferralDocReferral>> ReferralDocSentReferrals(SqlConnection db, long referrer, SqlTransaction? tx, CancellationToken ct)
    {
        var referrals = new List<ReferralDocReferral>();
        foreach (var (_, value) in await ReferralDocRows(db, ReferralDocReferralPrefix, tx, ct))
            if (ReferralDocParseReferral(value) is { } referral && referral.Referrer == referrer) referrals.Add(referral);
        return referrals.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToList();
    }

    private static ReferralDocReferral? ReferralDocParseReferral(JsonElement row)
    {
        long? Id(string name) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        DateTime? Time(string name) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed.UtcDateTime : null;

        var id = Id("id");
        var referrer = Id("referrer_id");
        var user = Id("user_id");
        var trial = Id("trial_id");
        if (id is null || referrer is null || user is null || trial is null ||
            !row.TryGetProperty("sku_id", out var sku) || sku.ValueKind != JsonValueKind.String ||
            Time("created_at") is not DateTime created || Time("expires_at") is not DateTime expires) return null;
        return new ReferralDocReferral(id.Value, referrer.Value, user.Value, trial.Value, sku.GetString()!, created, expires, Time("redeemed_at"));
    }

    private static Dictionary<string, object?> ReferralDocReferralRow(ReferralDocReferral referral)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(referral.Id),
            ["referrer_id"] = AccountSql.Id(referral.Referrer),
            ["user_id"] = AccountSql.Id(referral.User),
            ["trial_id"] = AccountSql.Id(referral.TrialId),
            ["sku_id"] = referral.SkuId,
            ["created_at"] = ReferralDocIso(referral.CreatedAt),
            ["expires_at"] = ReferralDocIso(referral.ExpiresAt),
        };
        if (referral.RedeemedAt is DateTime redeemed) row["redeemed_at"] = ReferralDocIso(redeemed);
        return row;
    }

    private static async Task ReferralDocSetRow(SqlConnection db, string key, object value, SqlTransaction? tx, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value);
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.config WITH (HOLDLOCK) AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN UPDATE SET [value] = @value
            WHEN NOT MATCHED THEN INSERT ([key], [value]) VALUES (@key, @value);
            """, tx, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<JsonElement?> ReferralDocGetRow(SqlConnection db, string key, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WITH (UPDLOCK, HOLDLOCK) WHERE [key]=@key;", tx, ("key", key));
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return null;
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static async Task<List<(string Key, JsonElement Value)>> ReferralDocRows(SqlConnection db, string prefix, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @prefix + '%';", tx, ("prefix", prefix));
        var rows = new List<(string, JsonElement)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            using var document = JsonDocument.Parse(reader.GetString(1));
            rows.Add((reader.GetString(0), document.RootElement.Clone()));
        }
        return rows;
    }

    // ------------------------------------------------------------------ helpers



    private static SpacebarDatabase ReferralDocDatabase(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDatabase>();

    private static async Task<long?> ReferralDocCaller(HttpContext http) => await MissingClientRoutes.User(http);

    private static long ReferralDocNextId(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();

    private static string? ReferralDocRouteValue(HttpContext http, string name) =>
        http.Request.RouteValues[name]?.ToString();

    private static async Task<JsonElement?> ReferralDocBody(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try { return await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return null; }
    }

    private static JsonElement? ReferralDocJsonColumn(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static string ReferralDocIso(DateTime when) => when.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static IResult ReferralDocError(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult ReferralDocMissingAccess() => ReferralDocError(403, 50001, "Missing Access");
    // No referral-specific JSON error code is documented; 10038 is the gift-code family.
    private static IResult ReferralDocUnknownReferral() => ReferralDocError(404, 10038, "Unknown Gift Code");
    private static IResult ReferralDocUnknownUser() => ReferralDocError(404, 10013, "Unknown User");
    private static IResult ReferralDocInvalidBody() => ReferralDocError(400, 50035, "Invalid Form Body");
    private static IResult ReferralDocField(string name, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form ReferralDocBody",
            errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

    // Registration entry point called from RegisterUsersMissing.
    private static void RegisterReferralDocs()
    {
        Handle("/api/referrals/{id}", ReferralDocGetReferral);
        Handle("/api/users/@me/referrals/eligible-users", ReferralDocEligibleUsers);
        // Routes the hub does not know; Extra() maps them and the wrappers gate methods/auth.
        Extra("/api/users/@me/referrals/eligibility", ReferralDocEligibilityRoute);
        Extra("/api/users/@me/referrals/incentive-eligibility", ReferralDocIncentiveEligibilityRoute);
        Extra("/api/users/@me/referrals/{userId:long}", ReferralDocCreateReferralRoute);
    }

    private static Task<IResult> ReferralDocEligibilityRoute(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method)
            ? ReferralDocEligibility(http, http.RequestAborted)
            : Task.FromResult(MissingShape(http, "/api/users/@me/referrals/eligibility"));

    private static Task<IResult> ReferralDocIncentiveEligibilityRoute(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method)
            ? ReferralDocIncentiveEligibility(http, http.RequestAborted)
            : Task.FromResult(MissingShape(http, "/api/users/@me/referrals/incentive-eligibility"));

    private static Task<IResult> ReferralDocCreateReferralRoute(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method)
            ? ReferralDocCreateReferral(http, http.RequestAborted)
            : Task.FromResult(MissingShape(http, "/api/users/@me/referrals/{userId:long}"));
}
