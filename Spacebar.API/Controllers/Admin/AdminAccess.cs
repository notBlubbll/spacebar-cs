// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin authority, shared by the /api/admin surfaces in Admin/AdminSystem.cs,
// Admin/AdminUserDirectory.cs, Admin/AdminGuilds.cs, Admin/AdminGuildResources.cs and by
// the older Admin/StaffEndpoints.cs, Protocol/BadgeEndpoints.cs and
// Admin/StatusEndpoints.cs gates.
//
// Rights are the instance-wide `users.rights` bitfield. Bit numbers follow
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/util/util/Rights.ts
// (OPERATOR=0, MANAGE_GUILDS=2, MANAGE_MESSAGES=3, MANAGE_USERS=7, BYPASS_RATE_LIMITS=9,
// SEND_BACKDATED_EVENTS=42, CREATE_REGISTRATION_TOKENS=50, VIEW_USERS=51,
// MODERATE_USERS=52, VIEW_MODERATION=53, SUPPORT_USERS=54, MANAGE_STAFF=55,
// VIEW_AUDIT_LOG=56). That is the numbering Database/0005_discord_oss_features.sql
// seeds the default staff roles with (Admin = bits 2,3,7,49,51-56; Moderator = 3,51-53;
// Support = 49,51,53,54; Read-only audit = 53,56), so a role granted MANAGE_STAFF
// actually opens the MANAGE_STAFF routes.
//
// "Effective rights" (src/util/util/StaffRoles.ts effectiveRights) are the user's raw
// rights OR the rights of every staff role assigned to them. A role's rights never
// include OPERATOR (loadStaffRoles masks it off); only the raw bit can make an operator,
// and OPERATOR implies every right.
//
// Admin/StaffEndpoints.cs (bit 46), Protocol/BadgeEndpoints.cs (bit 23) and
// Admin/StatusEndpoints.cs (bit 46) had picked bit numbers that match nothing upstream
// and nothing the seed data grants; they now use these constants.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class AdminAccess
{
    internal const long Operator = 1L << 0;
    internal const long ManageGuilds = 1L << 2;
    internal const long ManageMessages = 1L << 3;
    internal const long ManageUsers = 1L << 7;
    internal const long BypassRateLimits = 1L << 9;
    internal const long SendBackdatedEvents = 1L << 42;
    internal const long CreateRegistrationTokens = 1L << 50;
    internal const long ViewUsers = 1L << 51;
    internal const long ModerateUsers = 1L << 52;
    internal const long ViewModeration = 1L << 53;
    internal const long SupportUsers = 1L << 54;
    internal const long ManageStaff = 1L << 55;
    internal const long ViewAuditLog = 1L << 56;

    /// <summary>ADMIN_PANEL_RIGHTS (src/api/util/utility/staffBadge.ts): any one opens the dashboard.</summary>
    internal const long AdminPanel = Operator | ManageUsers | ManageGuilds | ViewUsers | ModerateUsers | ViewModeration | SupportUsers | ManageStaff | ViewAuditLog;

    /// <summary>STAFF_RIGHTS (src/util/util/StaffRoles.ts): raw rights that make an account count as staff.</summary>
    internal const long StaffRights = Operator | ManageUsers | ManageGuilds | ManageMessages | BypassRateLimits | SendBackdatedEvents | CreateRegistrationTokens
        | ViewUsers | ModerateUsers | ViewModeration | SupportUsers | ManageStaff | ViewAuditLog;

    /// <summary>adminTargets.ts assertCanActOnUser's refusal message.</summary>
    internal const string ProtectedMessage = "You can't act on staff at or above your own role";

    /// <summary>Rights.ts ALL_RIGHTS: the OR of every defined flag, which an operator's bitfield is set to.</summary>
    internal const long AllRights = Operator | (1L << 1) | ManageGuilds | ManageMessages | (1L << 4) | (1L << 5) | (1L << 6) | ManageUsers | (1L << 8) | BypassRateLimits
        | (1L << 10) | (1L << 11) | (1L << 12) | (1L << 13) | (1L << 14) | (1L << 15) | (1L << 16) | (1L << 17) | (1L << 18) | (1L << 19) | (1L << 20) | (1L << 21)
        | (1L << 22) | (1L << 23) | (1L << 24) | (1L << 25) | (1L << 26) | (1L << 27) | (1L << 28) | (1L << 29) | (1L << 30) | (1L << 31) | (1L << 32) | (1L << 33)
        | (1L << 34) | (1L << 35) | (1L << 36) | (1L << 37) | (1L << 38) | (1L << 39) | (1L << 40) | (1L << 41) | SendBackdatedEvents | (1L << 43)
        | (1L << 44) | (1L << 45) | (1L << 46) | (1L << 47) | (1L << 48) | (1L << 49) | CreateRegistrationTokens | ViewUsers | ModerateUsers
        | ViewModeration | SupportUsers | ManageStaff | ViewAuditLog | (1L << 57);

    /// <summary>Raw rights, effective rights and the account's staff level, as StaffRoles.ts computes them.</summary>
    /// <remarks>
    /// Level is `actorLevel()`: OPERATOR is int.MaxValue, otherwise the highest assigned role position or 0.
    /// `Effective` is raw | granted role rights; for an operator it is AllRights (every defined flag).
    /// </remarks>
    internal sealed record Access(long Raw, long Effective, int Level, bool IsOperator, bool HasRole = false)
    {
        internal int StaffLevel => IsOperator ? int.MaxValue : (Raw & StaffRights) != 0 ? int.MaxValue - 1 : HasRole ? Level : -1;
    }

    /// <summary>
    /// One query over dbo.users + dbo.staff_role_members + dbo.staff_roles. This is the
    /// same computation Community/AdminUsersAndConfig.cs's Access performs; that file keeps
    /// its own private copy because it is outside this batch's file list.
    /// </summary>
    internal static async Task<Access> Of(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT u.rights,r.rights,r.position FROM dbo.users u
            LEFT JOIN dbo.staff_role_members m ON m.user_id=u.id
            LEFT JOIN dbo.staff_roles r ON r.id=m.role_id WHERE u.id=@id;
            """, null, ("id", id));
        long raw = 0, granted = 0;
        int? position = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            raw = reader.GetInt64(0);
            if (reader.IsDBNull(1)) continue;
            granted |= reader.GetInt64(1) & ~Operator;
            position = Math.Max(position ?? int.MinValue, reader.GetInt32(2));
        }
        return Build(raw, granted, position);
    }

    /// <summary>The same arithmetic as Of(), for callers that already hold the pieces.</summary>
    internal static Access Build(long raw, long granted, int? position)
    {
        bool isOperator = (raw & Operator) != 0;
        // Rights constructor: OPERATOR expands to ALL_RIGHTS; IMPLIED flags added for everyone.
        return new Access(raw, isOperator ? AllRights : Imply(raw | granted), isOperator ? int.MaxValue : position ?? 0, isOperator, position.HasValue);
    }

    internal static long Imply(long bits)
    {
        if ((bits & ManageUsers) != 0) bits |= ViewUsers | ModerateUsers | ViewModeration | SupportUsers;
        if ((bits & ModerateUsers) != 0) bits |= ViewModeration;
        return bits;
    }

    /// <summary>canActOn(): the actor may always act on themselves, otherwise needs a strictly higher level.</summary>
    internal static bool CanActOn(Access actor, Access target, bool sameAccount = false) =>
        sameAccount || actor.IsOperator || actor.Level > target.StaffLevel;

    /// <summary>canAssignRole(): a role is assignable only below the actor's own level.</summary>
    internal static bool CanAssignRole(Access actor, int rolePosition) => actor.IsOperator || rolePosition < actor.Level;

    // --- the endpoint gate -----------------------------------------------------------------

    /// <summary>The access record a Gate filter stored on the request.</summary>
    private static readonly object Key = new();

    /// <summary>
    /// The gate every admin endpoint filter runs after RequireSession: effective rights. A
    /// caller with OPERATOR passes anything; otherwise at least one of `rights` must be set.
    /// The actor's access record is kept on the request for handlers that need the level.
    /// </summary>
    internal static async ValueTask<object?> Require(EndpointFilterInvocationContext context, EndpointFilterDelegate next, long rights)
    {
        var http = context.HttpContext;
        var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await using (db.ConfigureAwait(false))
        {
            var access = await Of(db, ClientCompatibility.UserId(http), http.RequestAborted);
            if (!access.IsOperator && (access.Effective & rights) == 0)
                return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
            http.Items[Key] = access;
        }
        return await next(context);
    }

    /// <summary>A filter requiring any one of the given rights.</summary>
    internal static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Gate(params long[] rights) =>
        (context, next) => Require(context, next, rights.Aggregate(0L, (all, right) => all | right));

    /// <summary>
    /// Wrap a handler so the guild/user hierarchy check in it and the filter's staff gate
    /// share one connection: the gate's record is reused when present, otherwise loaded once.
    /// </summary>
    internal static Access Actor(HttpContext http) => http.Items.TryGetValue(Key, out var value) && value is Access access ? access : new Access(0, 0, 0, false);

    internal static async Task<Access> ActorAsync(SqlConnection db, long actorId, CancellationToken ct) => await Of(db, actorId, ct);

    // --- request validation and errors (upstream lambert-server HTTPError -> code 400) ------

    /// <summary>
    /// The error type these handlers throw; every admin mapper catches it and answers
    /// `{code:50035, message}` with its Status, the same body the manual checks return.
    /// </summary>
    internal sealed class Invalid(string message, int status = 400) : Exception(message)
    {
        internal int Status { get; } = status;
    }

    /// <summary>Missing Permissions (50013), distinct from the 50035 validation body.</summary>
    internal sealed class Denied(string message) : Exception(message);

    /// <summary>`throw new AdminAccess.NotFound(code, message)` -> `{code, message}` with status 404.</summary>
    internal sealed class NotFound(int code, string message) : Exception(message)
    {
        internal int Code { get; } = code;
        internal int Status => 404;
    }

    internal static IResult NotFoundResult(int code, string message) => Results.Json(new { code, message }, statusCode: 404);
    internal static IResult BadRequest(string message) => Results.Json(new { code = 50035, message }, statusCode: 400);
    internal static IResult Forbidden(string message) => Results.Json(new { code = 50013, message }, statusCode: 403);

    /// <summary>audit-log.ts text(): supplied once, as a string, at most 100 characters, trimmed; null when absent.</summary>
    internal static string? QueryText(string? value, string name)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var text = value.Trim();
        return text.Length > 100 ? throw new Invalid($"{name} must be 100 or fewer characters") : text;
    }

    /// <summary>audit-log.ts snowflake(): a 1..20 digit id, or null when absent.</summary>
    internal static long? QuerySnowflake(string? value, string name)
    {
        var text = QueryText(value, name);
        if (text is null) return null;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : throw new Invalid($"{name} must be an id");
    }

    /// <summary>adminCursor.ts listOffset(): a non-negative integer up to 10,000.</summary>
    internal static int ListOffset(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) || offset < 0)
            throw new Invalid("offset must be a non-negative integer");
        return offset > 10000 ? throw new Invalid("offset can't pass 10000. Page further with the next value of each page as after") : offset;
    }

    /// <summary>adminCursor.ts cursorLimit(): 1..max with the given fallback.</summary>
    internal static int CursorLimit(string? value, int fallback, int max)
    {
        if (string.IsNullOrEmpty(value)) return fallback;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit < 1 || limit > max)
            throw new Invalid($"limit must be between 1 and {max}");
        return limit;
    }

    /// <summary>users/index.ts paginationQuery(): a non-negative safe integer with the given fallback.</summary>
    internal static long PaginationQuery(string? value, string name, long fallback)
    {
        if (string.IsNullOrEmpty(value)) return fallback;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new Invalid($"{name} must be a non-negative safe integer");
        return number;
    }

    internal static string Id(long id) => AccountSql.Id(id);

    /// <summary>
    /// Read the request body as a JSON object; an absent body is an empty object (upstream's
    /// `req.body ?? {}`), and a non-object or malformed body is a 400 like its schema.
    /// </summary>
    internal static async Task<JsonElement> Body(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected an object");
            return document.RootElement.Clone();
        }
        catch (JsonException error) { throw new Invalid(error.Message); }
    }

    /// <summary>adminCursor.ts encodeCursor(): base64url of the JSON array of key values.</summary>
    internal static string EncodeCursor(params object[] values) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>adminCursor.ts decodeCursor(): null when absent or malformed (callers answer 400).</summary>
    internal static List<object>? DecodeCursor(string? text, int length)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > 512 || text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))) return null;
        try
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(checked(padded.Length + (4 - padded.Length % 4) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(padded));
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() != length) return null;
            var values = new List<object>(length);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) values.Add(item.GetString()!);
                else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number)) values.Add(number);
                else return null;
            }
            return values;
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException or OverflowException) { return null; }
    }

    /// <summary>adminCursor.ts keysetClause(): `(a <@k0 OR (a=@k0 AND b<@k1))`, direction per column.</summary>
    internal static string Keyset(params (string Column, bool Descending)[] order)
    {
        string Build(int index)
        {
            var (column, descending) = order[index];
            var compare = $"{column} {(descending ? "<" : ">")} @k{index}";
            return index == order.Length - 1 ? compare : $"({compare} OR ({column} = @k{index} AND {Build(index + 1)}))";
        }
        return Build(0);
    }

    /// <summary>likePattern(): a LIKE pattern with the input's own wildcards escaped. SQL Server's
    /// LIKE escape character is a clause (ESCAPE '\\'), so the caller supplies it.</summary>
    internal static string LikePattern(string text) => "%" + string.Concat(text.SelectMany(c => c is '\\' or '%' or '_' or '[' ? new[] { '\\', c } : new[] { c })) + "%";

    /// <summary>
    /// The error mapping every handler in these files applies around its work: Invalid,
    /// malformed JSON and SQL conflicts answer the same bodies the manual checks return.
    /// Handlers call this so their bodies stay plain `await using var db = ...` code.
    /// </summary>
    internal static async Task<IResult> Guard(Func<Task<IResult>> handler)
    {
        try { return await handler(); }
        catch (Denied error) { return Results.Json(new { code = 50013, message = error.Message }, statusCode: 403); }
        catch (Invalid error) { return Results.Json(new { code = 50035, message = error.Message }, statusCode: error.Status); }
        catch (NotFound error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.Status); }
        catch (JsonException error) { return BadRequest(error.Message); }
        catch (BadHttpRequestException error) { return BadRequest(error.Message); }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627 or 547)
        {
            return Results.Json(new { code = 0, message = "Conflicting operation; retry" }, statusCode: 409);
        }
    }

    internal static Task<IResult> Open(HttpContext http, CancellationToken ct, Func<SqlConnection, Task<IResult>> handler) => Guard(async () =>
    {
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        return await handler(db);
    });

    /// <summary>audit-log.ts summary(): the public shape of a user reference.</summary>
    internal static object? UserSummary(long id, string? username, string? discriminator, string? globalName, string? avatar) =>
        new { id = Id(id), username, discriminator, global_name = globalName, avatar };
}
