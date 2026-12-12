// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord docs parity: documentation PR #595, "Guild subscriptions"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/595), covering
// pages/resources/billing.mdx and pages/resources/subscription.mdx. Consolidated from
// Docs/Pr595DocGaps.cs into Missing/UsersMissing.cs's partial:
//   GET    /users/@me/premium-group/membership
//   GET    /users/@me/premium-group/invites
//   GET    /users/@me/premium-group/invites/{user.id}
//   GET    /users/@me/billing/subscriptions/{subscription.id}/eligible-users
//   POST   /users/@me/billing/subscriptions/{subscription.id}/invites
//   GET    /users/@me/billing/subscriptions/{subscription.id}/members
//   PATCH  /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}/invite
//   DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}/invite
//   DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}
//
// There is no subscription or premium-group table in this tree and no payment provider:
// every account keeps the free local Nitro subscription whose id is user.id * 2 + 1 (see
// UserClientEndpoints.FakeNitro). A premium group is therefore the primary user's
// subscription plus invited members, stored in dbo.config under
// missing.premium_group.<subscription_id> (the same store Family Center and game claims
// use). An invite is a member row with accepted_at null: PATCH .../invite accepts it,
// DELETE .../invite rejects it, and DELETE .../members/{user.id} removes an accepted member.
// The provider-backed membership fields are projected from the fake Nitro subscription:
// status ACTIVE (1) and the same 23-day current period.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private const string Pr595GroupPrefix = "missing.premium_group.";
    private const int Pr595MemberTypePrimary = 1;
    private const int Pr595MemberTypeMember = 2;
    private const int Pr595SubscriptionStatusActive = 1;
    private const int Pr595MaxInvites = 5;


    // ------------------------------------------------------------------ premium group

    // docs: { subscription_id, member_type, subscription_status, current_period_end }.
    // A user is PRIMARY of their own fake subscription unless they accepted an invite to
    // someone else's group, in which case they are a MEMBER of that subscription.
    private static async Task<IResult> Pr595Membership(HttpContext http)
    {
        const string pattern = "/api/users/@me/premium-group/membership";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        var group = await Pr595FindGroup(db, user, includePending: false, ct);
        int memberType = group is null || group.PrimaryUser == user ? Pr595MemberTypePrimary : Pr595MemberTypeMember;
        group ??= new Pr595GroupState { Subscription = Pr595SubscriptionId(user), PrimaryUser = user };
        return Results.Json(new Dictionary<string, object?>
        {
            ["subscription_id"] = AccountSql.Id(group.Subscription),
            ["member_type"] = memberType,
            ["subscription_status"] = Pr595SubscriptionStatusActive,
            ["current_period_end"] = Pr595Iso(DateTime.UtcNow.AddDays(23)),
        });
    }

    // docs: array[premium group invite]. The group's pending invites are visible to the
    // primary user; an invited user only sees their own.
    private static async Task<IResult> Pr595GroupInvites(HttpContext http)
    {
        const string pattern = "/api/users/@me/premium-group/invites";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        var group = await Pr595FindGroup(db, user, includePending: true, ct);
        if (group is null) return Results.Json(Array.Empty<object>());
        IEnumerable<Pr595GroupMember> pending = group.Members.Where(m => m.AcceptedAt is null && m.InviteId != 0);
        if (group.PrimaryUser != user) pending = pending.Where(m => m.User == user);
        return Results.Json(pending.Select(m => Pr595InviteJson(group, m)).ToArray());
    }

    // docs: premium group invite for the given user ID.
    private static async Task<IResult> Pr595GroupInvite(HttpContext http)
    {
        const string pattern = "/api/users/@me/premium-group/invites/{id}";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!long.TryParse(Pr595RouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long target))
            return Pr595UnknownUser();

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        var group = await Pr595FindGroup(db, user, includePending: true, ct);
        var member = group?.Members.FirstOrDefault(m => m.User == target && m.AcceptedAt is null && m.InviteId != 0);
        if (group is null || member is null) return Pr595UnknownInvite();
        if (group.PrimaryUser != user && member.User != user) return Pr595MissingAccess();
        return Results.Json(Pr595InviteJson(group, member));
    }

    // docs query: index (0-2000), limit (max 50, default 10), search_query (max 32),
    // include_ineligible. Users already in a premium group are ineligible.
    private static async Task<IResult> Pr595EligibleUsers(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/eligible-users";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!Pr595TrySubscription(http, out long subscription)) return Pr595UnknownSubscription();
        if (!Pr595TryQueryInt(http, "index", 0, 0, 2000, out int index)) return Pr595Field("index", "BASE_TYPE_INVALID", "Value must be between 0 and 2000");
        if (!Pr595TryQueryInt(http, "limit", 10, 1, 50, out int limit)) return Pr595Field("limit", "BASE_TYPE_INVALID", "Value must be between 1 and 50");
        if (!Pr595TryQueryBool(http, "include_ineligible", out bool includeIneligible)) return Pr595Field("include_ineligible", "BASE_TYPE_INVALID", "Value must be a boolean");
        string? search = Pr595QuerySearch(http);
        if (search is { Length: > 32 }) return Pr595Field("search_query", "BASE_TYPE_MAX_LENGTH", "Must be 32 or fewer in length");

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        var group = await Pr595ResolveGroup(db, null, user, subscription, ct);
        if (group is null) return Pr595UnknownSubscription();
        if (!Pr595Belongs(group, user, includePending: true)) return Pr595MissingAccess();

        var excluded = group.Members.Select(m => m.User).Append(group.PrimaryUser).ToHashSet();
        var unavailable = await Pr595GroupMembers(db, null, subscription, ct);
        var eligible = new List<Dictionary<string, object?>>();
        var ineligible = new List<Dictionary<string, object?>>();
        foreach (var (id, json) in await Pr595SearchUsers(db, user, search, ct))
        {
            if (excluded.Contains(id)) continue;
            if (unavailable.Contains(id)) ineligible.Add(json);
            else eligible.Add(json);
        }
        var page = eligible.Skip(index).Take(limit).ToArray();
        var result = new Dictionary<string, object?> { ["users"] = page };
        if (includeIneligible) result["ineligible_users"] = ineligible.ToArray();
        if (eligible.Count > index + page.Length) result["next_index"] = index + page.Length;
        return Results.Json(result);
    }

    // docs JSON: user_ids (1-5). Response: { invited_users, ineligible_users }.
    private static async Task<IResult> Pr595CreateInvites(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/invites";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!Pr595TrySubscription(http, out long subscription)) return Pr595UnknownSubscription();
        var ct = http.RequestAborted;
        if (await Pr595Body(http, ct) is not JsonElement json || json.ValueKind != JsonValueKind.Object) return Pr595InvalidBody();
        if (!json.TryGetProperty("user_ids", out var idsValue) || idsValue.ValueKind != JsonValueKind.Array)
            return Pr595Field("user_ids", "BASE_TYPE_REQUIRED", "This field is required");
        var requested = new List<long>();
        foreach (var entry in idsValue.EnumerateArray())
        {
            if (!Pr595Snowflake(entry, out long id)) return Pr595Field("user_ids", "BASE_TYPE_INVALID", "Value must be a snowflake");
            requested.Add(id);
        }
        if (requested.Count is < 1 or > Pr595MaxInvites)
            return Pr595Field("user_ids", "BASE_TYPE_INVALID", "Must contain between 1 and 5 users");

        await using var db = await Pr595Database(http).OpenAsync(ct);
        // Read other groups before locking ours so two concurrent invite creations on
        // different subscriptions cannot deadlock on dbo.config.
        var unavailable = await Pr595GroupMembers(db, null, subscription, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var group = await Pr595LockGroup(db, tx, user, subscription, ct);
        if (group is null) return Pr595UnknownSubscription();
        if (!Pr595Belongs(group, user, includePending: true)) return Pr595MissingAccess();
        var members = group.Members.Select(m => m.User).ToHashSet();
        var invited = new List<string>();
        var ineligible = new List<string>();
        var now = DateTime.UtcNow;
        foreach (long target in requested.Distinct())
        {
            if (!await Pr595UserExists(db, tx, target, ct)) return Pr595UnknownUser();
            if (target == user || members.Contains(target) || unavailable.Contains(target))
            {
                ineligible.Add(AccountSql.Id(target));
                continue;
            }
            group.Members.Add(new Pr595GroupMember
            {
                User = target,
                MemberType = Pr595MemberTypeMember,
                InviteId = Pr595NextId(http),
                InvitedAt = now,
            });
            members.Add(target);
            invited.Add(AccountSql.Id(target));
        }
        await Pr595SetRow(db, Pr595GroupPrefix + AccountSql.Id(group.Subscription), Pr595GroupRow(group), tx, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { invited_users = invited.ToArray(), ineligible_users = ineligible.ToArray() });
    }

    // docs: array[subscription member] = { user, member_type, accepted_at }.
    private static async Task<IResult> Pr595Members(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!Pr595TrySubscription(http, out long subscription)) return Pr595UnknownSubscription();

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        var group = await Pr595ResolveGroup(db, null, user, subscription, ct);
        if (group is null) return Pr595UnknownSubscription();
        if (!Pr595Belongs(group, user, includePending: true)) return Pr595MissingAccess();

        var ids = group.Members.Select(m => m.User).Append(group.PrimaryUser).ToArray();
        var users = await Pr595PartialUsers(db, ids, ct);
        var list = new List<Dictionary<string, object?>>();
        if (users.TryGetValue(group.PrimaryUser, out var primary))
            list.Add(new Dictionary<string, object?>
            {
                ["user"] = primary,
                ["member_type"] = Pr595MemberTypePrimary,
                ["accepted_at"] = null,
            });
        foreach (var member in group.Members.OrderBy(m => m.InvitedAt).ThenBy(m => m.User))
            if (users.TryGetValue(member.User, out var memberUser))
                list.Add(new Dictionary<string, object?>
                {
                    ["user"] = memberUser,
                    ["member_type"] = member.MemberType,
                    ["accepted_at"] = member.AcceptedAt is DateTime accepted ? Pr595Iso(accepted) : null,
                });
        return Results.Json(list);
    }

    // PATCH accepts an invite, DELETE rejects it. Both answer 204; the current user must be
    // the invited member.
    private static async Task<IResult> Pr595InviteAction(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite";
        bool accept = HttpMethods.IsPatch(http.Request.Method);
        if (!accept && !HttpMethods.IsDelete(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!Pr595TrySubscription(http, out long subscription)) return Pr595UnknownSubscription();
        if (!long.TryParse(Pr595RouteValue(http, "id2"), NumberStyles.None, CultureInfo.InvariantCulture, out long target))
            return Pr595UnknownUser();

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var group = await Pr595LockGroup(db, tx, user, subscription, ct);
        if (group is null) return Pr595UnknownSubscription();
        if (target != user) return Pr595MissingAccess();
        var member = group.Members.FirstOrDefault(m => m.User == target && m.AcceptedAt is null);
        if (member is null) return Pr595UnknownInvite();
        if (accept) member.AcceptedAt = DateTime.UtcNow;
        else group.Members.Remove(member);
        await Pr595SetRow(db, Pr595GroupPrefix + AccountSql.Id(group.Subscription), Pr595GroupRow(group), tx, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // DELETE removes a member. The primary user may remove anyone; a member may only leave.
    private static async Task<IResult> Pr595RemoveMember(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members/{id2}";
        if (!HttpMethods.IsDelete(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Pr595Caller(http) is not long user) return SpacebarHttp.Unauthenticated(http.Request);
        if (!Pr595TrySubscription(http, out long subscription)) return Pr595UnknownSubscription();
        if (!long.TryParse(Pr595RouteValue(http, "id2"), NumberStyles.None, CultureInfo.InvariantCulture, out long target))
            return Pr595UnknownUser();

        var ct = http.RequestAborted;
        await using var db = await Pr595Database(http).OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var group = await Pr595LockGroup(db, tx, user, subscription, ct);
        if (group is null) return Pr595UnknownSubscription();
        if (!Pr595Belongs(group, user, includePending: true)) return Pr595MissingAccess();
        if (target == group.PrimaryUser) return Pr595Field("user_id", "INVALID_USER", "Cannot remove the primary user");
        if (user != group.PrimaryUser && user != target) return Pr595MissingAccess();
        var member = group.Members.FirstOrDefault(m => m.User == target);
        if (member is null) return Pr595UnknownUser();
        group.Members.Remove(member);
        await Pr595SetRow(db, Pr595GroupPrefix + AccountSql.Id(group.Subscription), Pr595GroupRow(group), tx, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ group storage

    private sealed class Pr595GroupState
    {
        public required long Subscription { get; init; }
        public required long PrimaryUser { get; init; }
        public List<Pr595GroupMember> Members { get; } = [];
    }

    private sealed class Pr595GroupMember
    {
        public required long User { get; init; }
        public int MemberType { get; init; } = Pr595MemberTypeMember;
        public DateTime? AcceptedAt { get; set; }
        public long InviteId { get; init; }
        public DateTime InvitedAt { get; init; }
    }

    // The local Nitro subscription id convention from UserClientEndpoints.FakeNitro.
    private static long Pr595SubscriptionId(long user) => user * 2 + 1;

    private static bool Pr595Belongs(Pr595GroupState group, long user, bool includePending) =>
        group.PrimaryUser == user || group.Members.Any(m => m.User == user && (includePending || m.AcceptedAt is not null));

    private static Dictionary<string, object?> Pr595InviteJson(Pr595GroupState group, Pr595GroupMember member) => new()
    {
        ["id"] = AccountSql.Id(member.InviteId),
        ["subscription"] = AccountSql.Id(group.Subscription),
        ["primary_user"] = AccountSql.Id(group.PrimaryUser),
        ["user_id"] = AccountSql.Id(member.User),
    };

    private static async Task<Pr595GroupState?> Pr595FindGroup(SqlConnection db, long user, bool includePending, CancellationToken ct)
    {
        Pr595GroupState? memberGroup = null;
        foreach (var (_, value) in await Pr595Rows(db, Pr595GroupPrefix, null, ct))
        {
            if (Pr595ParseGroup(value) is not { } group) continue;
            if (group.PrimaryUser == user) return group;
            if (memberGroup is null && group.Members.Any(m => m.User == user && (includePending || m.AcceptedAt is not null)))
                memberGroup = group;
        }
        return memberGroup;
    }

    private static async Task<Pr595GroupState?> Pr595ResolveGroup(SqlConnection db, SqlTransaction? tx, long user, long subscription, CancellationToken ct)
    {
        if (await Pr595StoredGroup(db, tx, subscription, ct) is { } stored) return stored;
        return subscription == Pr595SubscriptionId(user)
            ? new Pr595GroupState { Subscription = subscription, PrimaryUser = user }
            : null;
    }

    private static async Task<Pr595GroupState?> Pr595LockGroup(SqlConnection db, SqlTransaction tx, long user, long subscription, CancellationToken ct)
    {
        if (await Pr595GetRow(db, Pr595GroupPrefix + AccountSql.Id(subscription), tx, ct) is JsonElement value)
            return Pr595ParseGroup(value);
        return subscription == Pr595SubscriptionId(user)
            ? new Pr595GroupState { Subscription = subscription, PrimaryUser = user }
            : null;
    }

    private static async Task<Pr595GroupState?> Pr595StoredGroup(SqlConnection db, SqlTransaction? tx, long subscription, CancellationToken ct) =>
        await Pr595GetRow(db, Pr595GroupPrefix + AccountSql.Id(subscription), tx, ct) is JsonElement value ? Pr595ParseGroup(value) : null;

    // Everyone who already belongs to another premium group (primary or invited member).
    private static async Task<HashSet<long>> Pr595GroupMembers(SqlConnection db, SqlTransaction? tx, long except, CancellationToken ct)
    {
        var ids = new HashSet<long>();
        foreach (var (_, value) in await Pr595Rows(db, Pr595GroupPrefix, tx, ct))
        {
            if (Pr595ParseGroup(value) is not { } group || group.Subscription == except) continue;
            ids.Add(group.PrimaryUser);
            foreach (var member in group.Members) ids.Add(member.User);
        }
        return ids;
    }

    private static Pr595GroupState? Pr595ParseGroup(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        long? Id(string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        var subscription = Id("subscription_id");
        var primary = Id("primary_user_id");
        if (subscription is null || primary is null) return null;
        var group = new Pr595GroupState { Subscription = subscription.Value, PrimaryUser = primary.Value };
        if (!row.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array) return group;
        foreach (var member in members.EnumerateArray())
        {
            if (member.ValueKind != JsonValueKind.Object) continue;
            long? MemberId(string name) => member.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
            DateTime? MemberTime(string name) => member.TryGetProperty(name, out var value) ? Pr595Time(value) : null;
            if (MemberId("user_id") is not long memberUser) continue;
            group.Members.Add(new Pr595GroupMember
            {
                User = memberUser,
                MemberType = member.TryGetProperty("member_type", out var type) && type.TryGetInt32(out int memberType) ? memberType : Pr595MemberTypeMember,
                AcceptedAt = MemberTime("accepted_at"),
                InviteId = MemberId("invite_id") ?? 0,
                InvitedAt = MemberTime("invited_at") ?? DateTime.UtcNow,
            });
        }
        return group;
    }

    private static DateTime? Pr595Time(JsonElement value) =>
        value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.UtcDateTime : null;

    private static Dictionary<string, object?> Pr595GroupRow(Pr595GroupState group) => new()
    {
        ["subscription_id"] = AccountSql.Id(group.Subscription),
        ["primary_user_id"] = AccountSql.Id(group.PrimaryUser),
        ["members"] = group.Members.Select(member => new Dictionary<string, object?>
        {
            ["user_id"] = AccountSql.Id(member.User),
            ["member_type"] = member.MemberType,
            ["accepted_at"] = member.AcceptedAt is DateTime accepted ? Pr595Iso(accepted) : null,
            ["invite_id"] = AccountSql.Id(member.InviteId),
            ["invited_at"] = Pr595Iso(member.InvitedAt),
        }).ToArray(),
    };

    private static string Pr595Iso(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static async Task Pr595SetRow(SqlConnection db, string key, object value, SqlTransaction? tx, CancellationToken ct)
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

    private static async Task<JsonElement?> Pr595GetRow(SqlConnection db, string key, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WITH (UPDLOCK, HOLDLOCK) WHERE [key]=@key;", tx, ("key", key));
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return null;
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static async Task<List<(string Key, JsonElement Value)>> Pr595Rows(SqlConnection db, string prefix, SqlTransaction? tx, CancellationToken ct)
    {
        var rows = new List<(string, JsonElement)>();
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @prefix ORDER BY [key];", tx, ("prefix", prefix + "%"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(1)) continue;
            using var document = JsonDocument.Parse(reader.GetString(1));
            rows.Add((reader.GetString(0), document.RootElement.Clone()));
        }
        return rows;
    }

    // ------------------------------------------------------------------ users

    private static async Task<bool> Pr595UserExists(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id=@id AND deleted=0) THEN 1 ELSE 0 END;", tx, ("id", id));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<List<(long Id, Dictionary<string, object?> Json)>> Pr595SearchUsers(SqlConnection db, long me, string? query, CancellationToken ct)
    {
        string sql = """
            SELECT u.id,u.username,u.discriminator,u.avatar,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,
                   u.avatar_decoration_data,u.primary_guild
            FROM dbo.users u
            WHERE u.id<>@me AND u.bot=0 AND u.deleted=0 AND u.disabled=0
            """;
        var parameters = new List<(string Name, object? Value)> { ("me", me) };
        if (query is not null)
        {
            sql += " AND (u.username LIKE @like OR JSON_VALUE(u.data,'$.global_name') LIKE @like)";
            parameters.Add(("like", "%" + query.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%"));
        }
        sql += " ORDER BY u.id;";
        var users = new List<(long, Dictionary<string, object?>)>();
        await using var cmd = AccountSql.Command(db, sql, null, parameters.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) users.Add((reader.GetInt64(0), Pr595PartialUser(reader)));
        return users;
    }

    private static async Task<Dictionary<long, Dictionary<string, object?>>> Pr595PartialUsers(SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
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
            users[id] = Pr595PartialUser(reader);
        }
        return users;
    }

    private static Dictionary<string, object?> Pr595PartialUser(SqlDataReader reader)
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
            ["avatar_decoration_data"] = reader.IsDBNull(6) ? null : Pr595JsonColumn(reader.GetString(6)),
            ["primary_guild"] = reader.IsDBNull(7) ? null : Pr595JsonColumn(reader.GetString(7)),
        };
    }

    private static JsonElement? Pr595JsonColumn(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    // ------------------------------------------------------------------ request helpers

    private static SpacebarDatabase Pr595Database(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarDatabase>();
    private static async Task<long?> Pr595Caller(HttpContext http) => await MissingClientRoutes.User(http);
    private static long Pr595NextId(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
    private static string? Pr595RouteValue(HttpContext http, string name) => http.Request.RouteValues[name]?.ToString();

    private static bool Pr595TrySubscription(HttpContext http, out long subscription) =>
        long.TryParse(Pr595RouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out subscription) && subscription > 0;

    private static bool Pr595Snowflake(JsonElement value, out long id)
    {
        id = 0;
        return value.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0,
            JsonValueKind.Number => value.TryGetInt64(out id) && id > 0,
            _ => false,
        };
    }

    private static bool Pr595TryQueryInt(HttpContext http, string name, int fallback, int min, int max, out int value)
    {
        value = fallback;
        if (!http.Request.Query.TryGetValue(name, out var values) || string.IsNullOrEmpty(values)) return true;
        return int.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static bool Pr595TryQueryBool(HttpContext http, string name, out bool value)
    {
        value = false;
        if (!http.Request.Query.TryGetValue(name, out var values) || string.IsNullOrEmpty(values)) return true;
        return bool.TryParse(values.ToString(), out value);
    }

    private static string? Pr595QuerySearch(HttpContext http) =>
        http.Request.Query.TryGetValue("search_query", out var values) && !string.IsNullOrEmpty(values) ? values.ToString() : null;

    private static async Task<JsonElement?> Pr595Body(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding")) return null;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static IResult Pr595Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult Pr595MissingAccess() => Pr595Error(403, 50001, "Missing Access");
    private static IResult Pr595UnknownUser() => Pr595Error(404, 10013, "Unknown User");
    // No subscription-specific error code is documented; 0 is the general error code.
    private static IResult Pr595UnknownSubscription() => Pr595Error(404, 0, "Unknown Subscription");
    private static IResult Pr595UnknownInvite() => Pr595Error(404, 0, "Unknown Premium Group Invite");
    private static IResult Pr595InvalidBody() => Pr595Error(400, 50035, "Invalid Form Pr595Body");
    private static IResult Pr595Field(string name, string code, string message) =>
        Results.Json(new { code = 50035, message = $"Invalid Form Pr595Body: {name}: {message}" }, statusCode: 400);

    // Registration entry point called from RegisterUsersMissing; the hub already maps these
    // patterns.
    private static void RegisterPr595Docs()
    {
        Handle("/api/users/@me/premium-group/membership", Pr595Membership);
        Handle("/api/users/@me/premium-group/invites", Pr595GroupInvites);
        Handle("/api/users/@me/premium-group/invites/{id}", Pr595GroupInvite);
        Handle("/api/users/@me/billing/subscriptions/{id}/eligible-users", Pr595EligibleUsers);
        Handle("/api/users/@me/billing/subscriptions/{id}/invites", Pr595CreateInvites);
        Handle("/api/users/@me/billing/subscriptions/{id}/members", Pr595Members);
        Handle("/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite", Pr595InviteAction);
        Handle("/api/users/@me/billing/subscriptions/{id}/members/{id2}", Pr595RemoveMember);
    }
}
