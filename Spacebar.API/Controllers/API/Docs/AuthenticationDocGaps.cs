// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/authentication (pages/authentication.mdx)
//
// Fills documented behaviours the native auth surface did not have yet. Every route here is
// mapped with Order -1 so it runs instead of the earlier registration for the same method+path
// (the CheckpointDocGaps pattern), and every handler delegates to the native one when the
// documented extra behaviour does not apply, so the existing shapes stay untouched.
//
// Covered:
//   POST /auth/login               valid token -> success regardless of the request body
//   POST /auth/register            valid token -> success regardless of the request body
//   POST /auth/passwordless/start  valid token -> the authentication token is returned
//   POST /auth/conditional/start    valid token -> the authentication token is returned
//   POST /auth/handoff/exchange    the documented partial `user` on a successful exchange
//   GET  /auth/sessions            the documented "up to 50" cap
//   POST /auth/register/phone      really creates the phone verification (and sends when SMS exists)
//   POST /auth/authorize-ip        records the address the token authorizes
//   POST /auth/one-time-login      documented unauthenticated {ticket} -> {token} exchange
//
// Deliberately skipped (documented, not silently missing):
//   - Suspended user tokens: a second token type accepted by the safety hub in a body parameter;
//     login and the safety hub are owned by other files.
//   - POST /auth/handoff marked unauthenticated: a handoff token is bound to the account that
//     creates it, so the source client must be authenticated for the flow to mean anything.
//   - POST /auth/revert full semantics: no revert token is ever issued and the previous email is
//     not stored anywhere, so "set the email back" cannot be implemented from here.
//   - POST /auth/sessions/logout `mfa` requirement: would refuse every existing client session
//     revoke; the native route deliberately only needs the session itself.
//   - POST /mfa/finish __Secure-recent_mfa cookie: the JWT is already returned in the body and the
//     route lives in StandingAndAppeals, which this slice does not own.
//   - POST /auth/register phone_token / show_verification_form: the native Register body does not
//     model phone tokens for new accounts.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class AuthenticationDocGapsEndpoints
{
    public static void Map(WebApplication app) => AccountEndpoints.MapAuthenticationDocGaps(app);
}

// Same convention as EmailPhoneVerification.cs / WebPushDevices.cs: a second part of
// AccountEndpoints so the handlers can reuse that class's private helpers, with its own Map
// entry point because the parent MapAccounts is not edited by this slice.
public static partial class AccountEndpoints
{
    internal static void MapAuthenticationDocGaps(WebApplication app)
    {
        Earlier(app.MapPost("/api/auth/login", LoginOrCurrentSession)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/register", RegisterOrCurrentSession)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/passwordless/start", PasswordlessStartOrCurrentSession)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/conditional/start", PasswordlessStartOrCurrentSession)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/handoff/exchange", ExchangeHandoffWithUser)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapGet("/api/auth/sessions", ListSessionsCapped)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/register/phone", RegisterPhoneGap)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/authorize-ip", AuthorizeIpGap)).AddEndpointFilter(DocGapFilter);
        Earlier(app.MapPost("/api/auth/one-time-login", OneTimeLoginGap)).AddEndpointFilter(DocGapFilter);
    }

    private static RouteHandlerBuilder Earlier(RouteHandlerBuilder builder)
    {
        builder.Add(b => { if (b is Microsoft.AspNetCore.Routing.RouteEndpointBuilder endpoint) endpoint.Order = -1; });
        return builder;
    }

    // The same error translation the auth groups install (Cache-Control, AccountError, deadlock).
    private static async ValueTask<object?> DocGapFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try { return await next(context); }
        catch (AccountError e) { return e.Result; }
        catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
    }

    // ---- documented "already authenticated" bootstrap responses -------------------------------

    // The token the caller presented, as the client sent it.
    private static string? PresentedToken(HttpContext http)
    {
        var value = http.Request.Headers.Authorization.ToString().Trim();
        if (value.Length == 0) return null;
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : value;
    }

    // The login-completed body the docs link to from the passwordless/conditional notes.
    private static async Task<IResult> Bootstrap(HttpContext http, long userId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var settings = await ReadSettings(db, userId, null, ct);
        return Results.Json(new
        {
            user_id = AccountSql.Id(userId),
            token = PresentedToken(http),
            user_settings = new { locale = settings["locale"], theme = settings["theme"] }
        });
    }

    // Optional authentication: an unusable token is anonymous instead of an error.
    private static Task<long?> CurrentUser(HttpContext http, SpacebarSessions sessions, CancellationToken ct) =>
        sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);

    // authentication.mdx /auth/login: "If this endpoint is requested with a valid authentication
    // token, a success response will be returned irrespective of the request body."
    private static async Task<IResult> LoginOrCurrentSession(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long current) return await Bootstrap(http, current, database, ct);
        return await Login(body, http, database, sessions, configuration, ct);
    }

    // authentication.mdx /auth/register: same short circuit (response is {token, show_verification_form?}).
    private static async Task<IResult> RegisterOrCurrentSession(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long)
            return Results.Json(new { token = PresentedToken(http) });
        return await Register(body, http, database, sessions, snowflakes, configuration, ct);
    }

    // authentication.mdx /auth/{passwordless,conditional}/start: with a valid token the login is
    // already complete, so generating a WebAuthn challenge would be pointless.
    private static async Task<IResult> PasswordlessStartOrCurrentSession(HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        if (await CurrentUser(http, sessions, ct) is long current) return await Bootstrap(http, current, database, ct);
        return await PasswordlessStart(http, database, ct);
    }

    // ---- POST /auth/handoff/exchange: add the documented partial `user` -----------------------

    private static async Task<IResult> ExchangeHandoffWithUser(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var result = await ExchangeHandoff(body, http, database, sessions, ct);
        // Invalid, replayed and wrong-key exchanges keep their documented error body.
        if (result is not IValueHttpResult { Value: { } value }) return result;
        if (JsonSerializer.SerializeToNode(value, value.GetType()) is not JsonObject json || json["token"] is null) return result;
        var token = Text(body, "handoff_token", 256);
        if (token is null || !long.TryParse(token.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out long user) || user <= 0)
            return result;
        await using var db = await database.OpenAsync(ct);
        json["user"] = JsonSerializer.SerializeToNode(await ReadUser(db, user, false, null, ct));
        return Results.Json(json, statusCode: (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK);
    }

    // ---- GET /auth/sessions: the documented cap ------------------------------------------------

    private static async Task<IResult> ListSessionsCapped(HttpContext http, CancellationToken ct)
    {
        var result = await ListSessions(http, ct);
        if (result is not IValueHttpResult { Value: { } value }) return result;
        if (JsonSerializer.SerializeToNode(value, value.GetType()) is not JsonObject json) return result;
        // authentication.mdx: "Returns up to 50 of the user's active authentication sessions."
        // The native list is oldest-first, so dropping from the front keeps the newest 50.
        if (json["user_sessions"] is JsonArray sessions)
            while (sessions.Count > 50) sessions.RemoveAt(0);
        return Results.Json(json);
    }

    // ---- POST /auth/register/phone: actually start the phone verification ---------------------
    // The response shape stays the native one pinned by missing_misc_contract.py
    // ({phone, verification_required, registered, token}); the documented part that was missing is
    // that a verification code is really created (and sent when an SMS transport is configured).

    private static async Task<IResult> RegisterPhoneGap(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var raw = Text(body, "phone", 32);
        if (raw is null) throw Field("phone", "BASE_TYPE_REQUIRED", "This field is required.");
        var phone = NormalizePhone(raw);
        await using var db = await database.OpenAsync(ct);
        // No account exists yet, so the verification row is keyed by the number alone.
        await SendPhoneCode(db, phone, null, config, ct);
        return Results.Json(new
        {
            phone = "+" + new string('*', Math.Max(phone.Length - 5, 0)) + phone[^4..],
            verification_required = true,
            registered = false,
            token = (string?)null
        });
    }

    // ---- POST /auth/authorize-ip: record the address ------------------------------------------
    // There is no new-location login gate here, so no login is waiting on this call; when the
    // token resolves to an account the address is still recorded on it. The response keeps the
    // native {authorized, ip} shape (missing_misc_contract.py) instead of the documented 204.

    private static async Task<IResult> AuthorizeIpGap(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var token = Text(body, "token", 4096);
        if (token is null) throw Field("token", "BASE_TYPE_REQUIRED", "This field is required.");
        await using var db = await database.OpenAsync(ct);
        if (await ResolveVerificationToken(db, token, ct) is long user)
        {
            var record = JsonSerializer.Serialize(new { ip = Ip(http), at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            await using var save = AccountSql.Command(db,
                "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.authorized_ip',JSON_QUERY(@record)) WHERE id=@id;",
                null, ("id", user), ("record", record));
            await save.ExecuteNonQueryAsync(ct);
        }
        return Results.Json(new { authorized = true, ip = Ip(http) });
    }

    // A verification token is either the mailed "<user id>.<64 hex>" action token or the signed
    // phone_verify ticket.
    private static async Task<long?> ResolveVerificationToken(SqlConnection db, string token, CancellationToken ct)
    {
        var pieces = token.Split('.');
        if (pieces.Length == 2 && pieces[1].Length == 64 && pieces[1].All(char.IsAsciiHexDigit)
            && long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0)
        {
            await using var find = AccountSql.Command(db, """
                SELECT id FROM dbo.users
                WHERE id=@id AND (JSON_VALUE(data,'$.verify_mail.hash')=@hash OR JSON_VALUE(data,'$.reset_mail.hash')=@hash);
                """, null, ("id", id), ("hash", TicketHash(token)));
            if (await find.ExecuteScalarAsync(ct) is long found) return found;
        }
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "phone_verify", token);
        if (claims is not null && claims.TryGetValue("uid", out var uid)
            && long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out long user) && user > 0)
            return user;
        return null;
    }

    // ---- POST /auth/one-time-login: documented unauthenticated ticket exchange ----------------
    // The existing authenticated route rotates the caller's session; that branch is unchanged
    // (missing_misc_contract.py pins it). Without a session the `ticket` is exchanged instead:
    // the password-reset link token is a one-time proof of email ownership, so consuming it
    // issues a session instead of a password change (the documented one_time_login method).

    private static async Task<IResult> OneTimeLoginGap(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct)
    {
        var token = Text(body, "ticket", 4096) ?? Text(body, "token", 4096);
        if (token is null) throw Field("ticket", "BASE_TYPE_REQUIRED", "This field is required.");
        await using var db = await database.OpenAsync(ct);
        if (await CurrentUser(http, sessions, ct) is long caller)
        {
            await using var rotate = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var issued = await sessions.IssueAsync(db, rotate, caller, Ip(http), ct);
            await rotate.CommitAsync(ct);
            return Results.Json(new { token = issued, user_id = AccountSql.Id(caller), mfa = false });
        }
        var pieces = token.Split('.');
        if (pieces.Length != 2 || pieces[1].Length != 64 || !pieces[1].All(char.IsAsciiHexDigit)
            || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw Field("ticket", "INVALID_TOKEN", "The link is invalid or expired.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long? user;
        await using (var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint);
            UPDATE u SET data=JSON_MODIFY(data,'$.reset_mail',NULL)
            OUTPUT inserted.id INTO @out
            FROM dbo.users u
            WHERE u.id=@id AND JSON_VALUE(u.data,'$.reset_mail.hash') COLLATE Latin1_General_100_BIN2=@hash
              AND JSON_VALUE(u.data,'$.reset_mail.email')=u.email
              AND TRY_CONVERT(bigint,JSON_VALUE(u.data,'$.reset_mail.expires'))>@now
              AND u.disabled=0 AND u.deleted=0
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0
                AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT id FROM @out;
            """, tx, ("id", id), ("hash", TicketHash(token)), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
            user = await consume.ExecuteScalarAsync(ct) as long?;
        if (user is not long account)
        {
            await tx.CommitAsync(ct);
            throw Field("ticket", "INVALID_TOKEN", "The link is invalid or expired.");
        }
        var sessionToken = await sessions.IssueAsync(db, tx, account, Ip(http), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token = sessionToken });
    }
}
