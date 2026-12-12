// SPDX-License-Identifier: AGPL-3.0-or-later
// Documentation gaps from discord-userdoccers PR #577 ("Update Billing Docs"), covering the
// RouteHeader blocks it adds to https://docs.discord.food/resources/billing, /payment and
// /subscription:
//   POST   /users/@me/billing/stripe/payment-elements/setup-intents          (billing.mdx)
//   POST   /users/@me/billing/invoice                                        (payment.mdx)
//   GET    /users/@me/billing/subscriptions/{subscription.id}/eligible-users (subscription.mdx)
//   POST   /users/@me/billing/subscriptions/{subscription.id}/invites        (subscription.mdx)
//   GET    /users/@me/billing/subscriptions/{subscription.id}/members        (subscription.mdx)
//   PATCH  /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}/invite
//   DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}/invite
//   DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}
//
// The PR also touches shapes whose only additions are optional, so the existing fixtures stay
// valid without editing another controller: billing address email?, payment source type 20
// (PIX), the FAILED_ADDRESS payment source flag, the location?/default? params on Create
// Payment Source (served by UserClientEndpoints), and the subscription object's pause_ends_at?,
// pause_reason?, eligible_payment_gateways? and price_change? (Docs/SubscriptionDocGaps.cs owns
// that object). The documented enums/structures with no local producer (subscription pause
// reason, price change mode, Stripe custom payment method) are represented only where a route
// below returns them.
//
// The canary hub (Extras/MissingClientRoutes.cs + Missing/UsersMissing.cs) already registers
// every pattern for every method behind auth; Handle() replaces those empty stubs with the
// documented shape without duplicating a route or editing the hub. There is no Stripe account
// and no payment provider on this instance: the client secret is a local fixture, nothing is
// charged, invoices are generated locally and the premium subscription group is process-local
// state seeded with the caller as its PRIMARY member.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class Pr577DocGapsEndpoints
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 50;

    internal static void Map(WebApplication app)
    {
        // POST /users/@me/billing/stripe/payment-elements/setup-intents
        MissingClientRoutes.Handle("/api/users/@me/billing/stripe/payment-elements/setup-intents", PaymentElementsSetupIntent);
        // POST /users/@me/billing/invoice
        MissingClientRoutes.Handle("/api/users/@me/billing/invoice", InvoicePdf);
        // GET /users/@me/billing/subscriptions/{subscription.id}/eligible-users
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/eligible-users", EligibleUsers);
        // POST /users/@me/billing/subscriptions/{subscription.id}/invites
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/invites", InviteUsers);
        // GET /users/@me/billing/subscriptions/{subscription.id}/members
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/members", Members);
        // PATCH and DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}/invite
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite", InviteAction);
        // DELETE /users/@me/billing/subscriptions/{subscription.id}/members/{user.id}
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/members/{id2}", MemberAction);
    }

    // ---- stripe payment elements ---------------------------------------------------------------

    // docs: POST -> {client_secret, custom_payment_methods: array[stripe custom payment method
    // {custom_payment_method_id, payment_source_type}]}. No Stripe account is configured, so the
    // secret is a local fixture and no custom payment method can be materialised.
    private static async Task<IResult> PaymentElementsSetupIntent(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/stripe/payment-elements/setup-intents";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Body(http) is null) return Invalid("Expected a JSON object");
        return Results.Json(new
        {
            client_secret = "seti_" + Guid.NewGuid().ToString("N") + "_secret_" + Guid.NewGuid().ToString("N"),
            custom_payment_methods = Array.Empty<object>(),
        });
    }

    // ---- invoice PDF ---------------------------------------------------------------------------

    // docs: POST {payment_id: snowflake, billing_address_override?: billing address object} ->
    // "a base64-encoded PDF string". The body is the JSON string so a client can read it with
    // response.json() and feed the value to a data: URL. Every snowflake names a synthetic payment
    // (payment.mdx has no payment table either), so the PDF only echoes the id and the override.
    private static async Task<IResult> InvoicePdf(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/invoice";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (SnowflakeField(body, "payment_id") is not { } paymentId)
            return Invalid("payment_id: Value must be a snowflake");
        if (!AddressLines(body.Value, out var address, out var error)) return Invalid(error!);
        return Results.Json(Convert.ToBase64String(InvoicePdfBytes(paymentId, address)));
    }

    // A billing address (billing.mdx Billing Address Structure) only needs to be renderable:
    // line_1, name, city and country are required, line_2/postal_code/state/email are optional.
    private static bool AddressLines(JsonElement body, out List<string> lines, out string? error)
    {
        lines = [];
        error = null;
        if (!body.TryGetProperty("billing_address_override", out var address) || address.ValueKind == JsonValueKind.Null)
            return true;
        if (address.ValueKind != JsonValueKind.Object)
        {
            error = "billing_address_override: Expected an object";
            return false;
        }
        foreach (var required in new[] { "line_1", "name", "city", "country" })
            if (!address.TryGetProperty(required, out var value) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
            {
                error = $"billing_address_override.{required}: This field is required";
                return false;
            }
        foreach (var optional in new[] { "line_2", "postal_code", "state", "email" })
            if (address.TryGetProperty(optional, out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                error = $"billing_address_override.{optional}: Expected a string";
                return false;
            }
        foreach (var field in new[] { "name", "line_1", "line_2", "city", "state", "postal_code", "country", "email" })
            if (address.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } text)
                lines.Add(text);
        return true;
    }

    private static byte[] InvoicePdfBytes(long paymentId, IReadOnlyList<string> address)
    {
        var lines = new List<string> { "Discord Invoice", "Payment: " + AccountSql.Id(paymentId) };
        lines.AddRange(address);
        var content = new StringBuilder("BT /F1 12 Tf 72 720 Td 16 TL\n");
        foreach (var line in lines) content.Append('(').Append(PdfText(line)).Append(") Tj T*\n");
        content.Append("ET");
        string stream = content.ToString();

        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream",
        };

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    // PDF literal strings escape backslash and parentheses; the content is ASCII text.
    private static string PdfText(string text)
    {
        var ascii = new string(text.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
        return ascii.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    }

    // ---- premium subscription group ------------------------------------------------------------

    private sealed class GroupState
    {
        public object Gate { get; } = new();
        // user id -> accepted_at; null while the invite is pending.
        public Dictionary<long, DateTimeOffset?> Members { get; } = new();
    }

    // Process-local like the other billing fixtures: nothing is charged and the group is not
    // persisted. The caller is always the PRIMARY member; invites live in Members.
    private static readonly ConcurrentDictionary<long, GroupState> Groups = new();

    private static GroupState Group(long subscription) => Groups.GetOrAdd(subscription, _ => new GroupState());

    // docs: GET eligible-users?index?,limit?,search_query?,include_ineligible? ->
    // {users: array[partial user], next_index?, ineligible_users?: array[partial user]}.
    // Eligible users are active human accounts that are not the caller and not already a member
    // or invitee; with include_ineligible the matching members/invitees are returned separately.
    private static async Task<IResult> EligibleUsers(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/eligible-users";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await MissingClientRoutes.User(http) is not long caller) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } subscription) return UnknownSubscription();

        int index = QueryInt(http, "index") ?? 0;
        if (index < 0) return Invalid("index: Value must be a non-negative integer");
        int limit = Math.Clamp(QueryInt(http, "limit") ?? DefaultLimit, 1, MaxLimit);
        string? query = Query(http, "search_query");
        bool includeIneligible = QueryBool(http, "include_ineligible");

        long[] members;
        var state = Group(subscription);
        lock (state.Gate) members = state.Members.Keys.ToArray();

        var ct = http.RequestAborted;
        await using var db = await Database(http).OpenAsync(ct);
        var (users, ineligible, more) = await SearchUsers(db, caller, members, query, index, limit, includeIneligible, ct);
        var result = new Dictionary<string, object?> { ["users"] = users };
        if (more) result["next_index"] = index + users.Length;
        if (includeIneligible) result["ineligible_users"] = ineligible;
        return Results.Json(result);
    }

    // docs: POST {user_ids: array[snowflake]} ->
    // {invited_users: array[snowflake], ineligible_users: array[snowflake]}.
    private static async Task<IResult> InviteUsers(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/invites";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await MissingClientRoutes.User(http) is not long caller) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } subscription) return UnknownSubscription();
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("user_ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
            return Invalid("user_ids: This field is required");

        var targets = new List<long>();
        foreach (var item in ids.EnumerateArray())
        {
            long? id = item.ValueKind switch
            {
                JsonValueKind.String => Snowflake(item.GetString()),
                JsonValueKind.Number when item.TryGetInt64(out long number) && number > 0 => number,
                _ => null,
            };
            if (id is null) return Invalid("user_ids: Each value must be a snowflake");
            targets.Add(id.Value);
        }
        if (targets.Count > MaxLimit) return Invalid($"user_ids: Must contain {MaxLimit} or fewer ids");

        var ct = http.RequestAborted;
        await using var db = await Database(http).OpenAsync(ct);
        var existing = await ExistingUsers(db, targets, ct);
        var invited = new List<string>();
        var ineligible = new List<string>();
        var state = Group(subscription);
        lock (state.Gate)
            foreach (long id in targets.Distinct())
            {
                if (id == caller || !existing.Contains(id) || state.Members.ContainsKey(id))
                {
                    ineligible.Add(AccountSql.Id(id));
                    continue;
                }
                state.Members[id] = null;
                invited.Add(AccountSql.Id(id));
            }
        return Results.Json(new { invited_users = invited, ineligible_users = ineligible });
    }

    // docs: GET members -> array[premium subscription group member
    // {user: partial user, member_type (1 PRIMARY | 2 MEMBER), accepted_at: ?ISO8601 timestamp}].
    private static async Task<IResult> Members(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members";
        if (!HttpMethods.IsGet(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await MissingClientRoutes.User(http) is not long caller) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } subscription) return UnknownSubscription();

        var state = Group(subscription);
        Dictionary<long, DateTimeOffset?> entries;
        lock (state.Gate) entries = new Dictionary<long, DateTimeOffset?>(state.Members);

        var ct = http.RequestAborted;
        await using var db = await Database(http).OpenAsync(ct);
        var users = await PartialUsers(db, entries.Keys.Append(caller).ToArray(), ct);
        var list = new List<Dictionary<string, object?>>();
        if (users.TryGetValue(caller, out var owner))
            list.Add(new Dictionary<string, object?>
            {
                ["user"] = owner,
                ["member_type"] = 1,
                ["accepted_at"] = Iso(DateTimeOffset.UtcNow),
            });
        foreach (var (id, accepted) in entries.OrderBy(x => x.Key))
            if (users.TryGetValue(id, out var member))
                list.Add(new Dictionary<string, object?>
                {
                    ["user"] = member,
                    ["member_type"] = 2,
                    ["accepted_at"] = accepted is { } at ? Iso(at) : null,
                });
        return Results.Json(list);
    }

    // docs: PATCH .../members/{user.id}/invite accepts the invite (the invited user only);
    // DELETE .../invite deletes a pending invite.
    private static async Task<IResult> InviteAction(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite";
        if (!HttpMethods.IsPatch(http.Request.Method) && !HttpMethods.IsDelete(http.Request.Method))
            return MissingClientRoutes.MissingShape(http, pattern);
        if (await MissingClientRoutes.User(http) is not long caller) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } subscription) return UnknownSubscription();
        if (Snowflake(RouteValue(http, "id2")) is not { } target) return UnknownUser();

        var state = Group(subscription);
        if (HttpMethods.IsPatch(http.Request.Method))
        {
            if (target != caller) return MissingAccess();
            lock (state.Gate)
            {
                if (!state.Members.TryGetValue(target, out var accepted) || accepted is not null) return UnknownInvite();
                state.Members[target] = DateTimeOffset.UtcNow;
            }
        }
        else
        {
            lock (state.Gate)
                if (state.Members.TryGetValue(target, out var accepted) && accepted is null) state.Members.Remove(target);
        }
        return Results.NoContent();
    }

    // docs: DELETE .../members/{user.id} removes a member from the group. The PRIMARY member
    // owns the fixture group and cannot be removed.
    private static async Task<IResult> MemberAction(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/subscriptions/{id}/members/{id2}";
        if (!HttpMethods.IsDelete(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await MissingClientRoutes.User(http) is not long caller) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } subscription) return UnknownSubscription();
        if (Snowflake(RouteValue(http, "id2")) is not { } target) return UnknownUser();
        if (target == caller) return Invalid("You cannot remove the subscription group owner");
        var state = Group(subscription);
        lock (state.Gate) state.Members.Remove(target);
        return Results.NoContent();
    }

    // ---- user search ---------------------------------------------------------------------------

    private static async Task<(object[] Users, object[] Ineligible, bool More)> SearchUsers(
        SqlConnection db, long caller, long[] members, string? query, int index, int limit, bool includeIneligible,
        CancellationToken ct)
    {
        var parameters = new List<(string Name, object? Value)> { ("me", caller), ("offset", index), ("take", limit + 1) };
        string filter = string.Empty;
        if (members.Length > 0)
        {
            filter += " AND u.id NOT IN (" + string.Join(",", members.Select((_, i) => "@m" + i)) + ")";
            parameters.AddRange(members.Select((id, i) => ("m" + i, (object?)id)));
        }
        if (query is not null)
        {
            filter += " AND (u.username LIKE @like OR JSON_VALUE(u.data,'$.global_name') LIKE @like)";
            parameters.Add(("like", "%" + EscapeLike(query) + "%"));
        }

        var users = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, $"""
            SELECT u.id,u.username,u.discriminator,u.avatar,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,
                   u.avatar_decoration_data,u.primary_guild
            FROM dbo.users u
            WHERE u.id<>@me AND u.bot=0 AND u.deleted=0 AND u.disabled=0{filter}
            ORDER BY u.id
            OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY;
            """, null, parameters.ToArray()))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) users.Add(PartialUser(reader));
        }
        bool more = users.Count > limit;
        if (more) users.RemoveAt(users.Count - 1);

        var ineligible = new List<Dictionary<string, object?>>();
        if (includeIneligible && members.Length > 0)
        {
            var inParameters = new List<(string Name, object? Value)>();
            string inFilter = " AND u.id IN (" + string.Join(",", members.Select((_, i) => "@i" + i)) + ")";
            inParameters.AddRange(members.Select((id, i) => ("i" + i, (object?)id)));
            if (query is not null)
            {
                inFilter += " AND (u.username LIKE @like OR JSON_VALUE(u.data,'$.global_name') LIKE @like)";
                inParameters.Add(("like", "%" + EscapeLike(query) + "%"));
            }
            await using var cmd = AccountSql.Command(db, $"""
                SELECT u.id,u.username,u.discriminator,u.avatar,
                       JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,
                       u.avatar_decoration_data,u.primary_guild
                FROM dbo.users u WHERE 1=1{inFilter}
                ORDER BY u.id;
                """, null, inParameters.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ineligible.Add(PartialUser(reader));
        }
        return (users.ToArray(), ineligible.ToArray(), more);
    }

    private static async Task<HashSet<long>> ExistingUsers(SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var found = new HashSet<long>();
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return found;
        string names = string.Join(",", list.Select((_, i) => "@u" + i));
        await using var cmd = AccountSql.Command(db,
            $"SELECT id FROM dbo.users WHERE id IN ({names}) AND bot=0 AND deleted=0 AND disabled=0;", null,
            list.Select((id, i) => ("u" + i, (object?)id)).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) found.Add(reader.GetInt64(0));
        return found;
    }

    private static Dictionary<string, object?> PartialUser(SqlDataReader reader)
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
            ["avatar_decoration_data"] = reader.IsDBNull(6) ? null : JsonColumn(reader.GetString(6)),
            ["primary_guild"] = reader.IsDBNull(7) ? null : JsonColumn(reader.GetString(7)),
        };
    }

    private static async Task<Dictionary<long, Dictionary<string, object?>>> PartialUsers(
        SqlConnection db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var users = new Dictionary<long, Dictionary<string, object?>>();
        var list = ids.Distinct().ToArray();
        if (list.Length == 0) return users;
        string names = string.Join(",", list.Select((_, i) => "@u" + i));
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
            users[id] = PartialUser(reader);
        }
        return users;
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static SpacebarDatabase Database(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarDatabase>();

    private static string RouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static long? Snowflake(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;

    private static long? SnowflakeField(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => Snowflake(value.GetString()),
            JsonValueKind.Number when value.TryGetInt64(out long id) && id > 0 => id,
            _ => null,
        };
    }

    private static string? Query(HttpContext http, string name)
    {
        string value = http.Request.Query[name].ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int? QueryInt(HttpContext http, string name) =>
        int.TryParse(Query(http, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

    private static bool QueryBool(HttpContext http, string name) =>
        Query(http, name) is { } value &&
        (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");

    private static string EscapeLike(string value) =>
        value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    private static JsonElement? JsonColumn(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static string Iso(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static async Task<JsonElement?> Body(HttpContext http, bool required = false)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return required ? null : JsonSerializer.SerializeToElement(new { });
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static IResult Invalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    private static IResult MissingAccess() =>
        Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

    private static IResult UnknownSubscription() =>
        Results.Json(new { code = 10013, message = "Unknown Subscription" }, statusCode: 404);

    private static IResult UnknownUser() =>
        Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);

    private static IResult UnknownInvite() =>
        Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);
}
