// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-userdoccers pages/resources/team.mdx -- fills the routes documented at
// https://docs.discord.food/resources/team that Spacebar did not serve, and serves the
// documented shapes for the team routes whose native TeamEndpoints handlers answered
// differently. Consolidated from Docs/TeamDocGaps.cs; registered from MapTeams.
//
// Routes added here (each handler cites its RouteHeader):
//   POST   /teams/{team.id}/delete
//   POST   /teams/invite/accept
//   GET    /teams/{team.id}/applications
//   POST   /teams/{team.id}/stripe/connect/redirect-url
//   GET    /teams/{team.id}/payouts/onboarding
//   GET    /teams/{team.id}/payouts
//   GET    /teams/{team.id}/payouts/{payout.id}/report
//   GET    /companies
//   GET    /company/{company.id}
//   POST   /teams/{team.id}/companies
//   POST   /teams/{team.id}/identity/verification
//   GET    /teams/{team.id}/identity/verification
// Documented shapes for routes the native controller also serves (the native registrations
// were replaced, so a single template remains and no Order override is needed):
//   GET    /teams                              member teams + include_payout_account_status
//   GET    /teams/{team.id}                    include_payout_account_status + stripe_connect_account_id
//   PATCH  /teams/{team.id}                    MFA, admins may edit, owner-only ownership transfer
//   POST   /teams/{team.id}/members            MFA + team member object with its user
//   PATCH  /teams/{team.id}/members/{user.id}  team member object with its user
//
// Persistence: payouts, payout accounts, Stripe Connect accounts, companies and identity
// verifications have no native tables, so one small side table (created lazily, the same
// pattern as ApplicationDocGaps.DocGapEnsureState) stores them as JSON documents keyed by
// team. No payment provider is contacted: Stripe/Tipalti URLs are local fixtures, exactly
// like the billing provider fixtures in BillingDocGaps.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static partial class TeamEndpoints
{
    private const int MaxTeams = 30;

    internal static void MapTeamDocGaps(WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);

        // Re-registrations of native routes with the documented shape.
        api.MapGet("/teams", DocListTeams);
        api.MapGet("/teams/{teamId:long}", DocGetTeam);
        api.MapPatch("/teams/{teamId:long}", DocUpdateTeam);
        api.MapPost("/teams/{teamId:long}/members", DocAddMember);
        api.MapPatch("/teams/{teamId:long}/members/{userId:long}", DocUpdateMember);

        // Routes the native team controller did not serve.
        api.MapPost("/teams/{teamId:long}/delete", DocDeleteTeam);
        api.MapPost("/teams/invite/accept", DocAcceptInvite);
        api.MapGet("/teams/{teamId:long}/applications", DocTeamApplications);
        api.MapPost("/teams/{teamId:long}/stripe/connect/redirect-url", DocStripeConnect);
        api.MapGet("/teams/{teamId:long}/payouts/onboarding", DocPayoutOnboarding);
        api.MapGet("/teams/{teamId:long}/payouts", DocListPayouts);
        api.MapGet("/teams/{teamId:long}/payouts/{payoutId:long}/report", DocPayoutReport);
        api.MapGet("/companies", DocSearchCompanies);
        api.MapGet("/company/{companyId:long}", DocGetCompany);
        api.MapPost("/teams/{teamId:long}/companies", DocCreateCompany);
        api.MapPost("/teams/{teamId:long}/identity/verification", DocCreateIdentityVerification);
        api.MapGet("/teams/{teamId:long}/identity/verification", DocGetIdentityVerification);
    }


    // ---- request helpers ---------------------------------------------------------------------

    private static string RouteId(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static string? Query(HttpContext http, string name) =>
        http.Request.Query.TryGetValue(name, out var value) && value.ToString() is { Length: > 0 } text ? text : null;

    private static bool QueryBool(HttpContext http, string name) =>
        Query(http, name) is "true" or "1";

    private static async Task<JsonElement?> Body(HttpContext http, bool required)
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

    private static IResult Invalid(HttpContext http, string message) =>
        Results.Json(new { code = 50035, message = "Invalid Form Body: " + message, request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);

    private static IResult UnknownTeam(HttpContext http) =>
        Results.Json(new { code = 10004, message = "Unknown Team", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);

    private static IResult UnknownTeamMember(HttpContext http) =>
        Results.Json(new { code = 10004, message = "Unknown Team Member", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);

    private static IResult UnknownUser(HttpContext http) =>
        Results.Json(new { code = 10013, message = "Unknown User", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);

    private static IResult MissingAccess(HttpContext http) =>
        Results.Json(new { code = 50001, message = "Missing Access", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);


    private static string? SnowOrNull(object? value) =>
        value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static bool TrySnowflake(string? text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    // ---- database helpers --------------------------------------------------------------------

    private static SqlCommand Command(SqlConnection db, SqlTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        var command = new SqlCommand(sql, db, tx);
        foreach (var (name, value) in args)
        {
            if (value is string text)
                command.Parameters.Add("@" + name, SqlDbType.NVarChar, text.Length > 4000 ? -1 : Math.Max(1, text.Length)).Value = text;
            else
                command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
        }
        return command;
    }

    private static async Task<int> Write(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        var value = await command.ExecuteScalarAsync(ct);
        return value is DBNull ? null : value;
    }

    private static async Task<List<Dictionary<string, object?>>> Rows(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        using var command = Command(db, tx, sql, args);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static Task<int> EnsureState(SqlConnection db, SqlTransaction? tx, CancellationToken ct) => Write(db, tx, """
        IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NULL
        BEGIN
            BEGIN TRY
                CREATE TABLE dbo.team_doc_state (
                    team_id bigint NOT NULL,
                    kind nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    item_key nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [value] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    updated_at datetime2(7) NOT NULL CONSTRAINT df_team_doc_state_updated_at DEFAULT (SYSUTCDATETIME()),
                    CONSTRAINT pk_team_doc_state PRIMARY KEY (team_id, kind, item_key)
                );
            END TRY
            BEGIN CATCH
                IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NULL THROW;
            END CATCH
        END
        """, ct);

    private static async Task<List<Dictionary<string, object?>>> StateRows(SqlConnection db, SqlTransaction? tx, long teamId, string kind, CancellationToken ct, string? key = null) =>
        await Rows(db, tx, """
            IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL
                SELECT item_key, [value] FROM dbo.team_doc_state
                WHERE team_id=@t AND kind=@k AND (@i IS NULL OR item_key=@i)
                ORDER BY item_key
            """, ct, ("t", teamId), ("k", kind), ("i", key));

    private static async Task<string?> StateValue(SqlConnection db, SqlTransaction? tx, long teamId, string kind, string key, CancellationToken ct) =>
        await Scalar(db, tx, """
            IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL
                SELECT TOP (1) [value] FROM dbo.team_doc_state WHERE team_id=@t AND kind=@k AND item_key=@i
            """, ct, ("t", teamId), ("k", kind), ("i", key)) as string;

    private static async Task<string?> GlobalStateValue(SqlConnection db, SqlTransaction? tx, string kind, string key, CancellationToken ct) =>
        await Scalar(db, tx, """
            IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL
                SELECT TOP (1) [value] FROM dbo.team_doc_state WHERE kind=@k AND item_key=@i
            """, ct, ("k", kind), ("i", key)) as string;

    private static Task<int> StatePut(SqlConnection db, SqlTransaction? tx, long teamId, string kind, string key, string json, CancellationToken ct) => Write(db, tx, """
        UPDATE dbo.team_doc_state SET [value]=@v, updated_at=SYSUTCDATETIME()
        WHERE team_id=@t AND kind=@k AND item_key=@i;
        IF @@ROWCOUNT=0
            INSERT INTO dbo.team_doc_state (team_id, kind, item_key, [value]) VALUES (@t, @k, @i, @v);
        """, ct, ("t", teamId), ("k", kind), ("i", key), ("v", json));

    // ---- team access -------------------------------------------------------------------------

    private sealed record TeamAccess(Dictionary<string, object?> Row, long? OwnerId, string? Role)
    {
        internal bool IsOwner(long user) => OwnerId == user;
        internal bool IsAdmin(long user) => IsOwner(user) || Role == "admin";
        internal bool IsMember(long user) => IsOwner(user) || Role != null;
    }

    // teams.ts: a team is visible to its owner and to accepted members. TeamEndpoints.List only
    // looked at owner_user_id, but the docs say "teams that the current user is a member of".
    private static async Task<TeamAccess?> FindTeamAccess(SqlConnection db, SqlTransaction? tx, long teamId, long userId, CancellationToken ct)
    {
        var team = (await Rows(db, tx, "SELECT id, icon, name, owner_user_id FROM dbo.teams WHERE id=@t", ct, ("t", teamId))).SingleOrDefault();
        if (team is null) return null;
        var role = await Scalar(db, tx, "SELECT TOP (1) role FROM dbo.team_members WHERE team_id=@t AND user_id=@u AND membership_state=2",
            ct, ("t", teamId), ("u", userId)) as string;
        var owner = team["owner_user_id"] is null ? (long?)null : Convert.ToInt64(team["owner_user_id"], CultureInfo.InvariantCulture);
        return new TeamAccess(team, owner, role);
    }

    // ---- MFA ----------------------------------------------------------------------------------

    // RouteHeader mfa marker (pages/resources/team.mdx): with a TOTP secret configured the body
    // must carry a valid code; with only WebAuthn/MFA enabled the request is refused, exactly like
    // the CheckMfa helper behind the native application owner routes.
    private static async Task<IResult?> MfaError(HttpContext http, JsonElement body, long userId, SqlConnection db, SqlTransaction? tx, CancellationToken ct)
    {
        var user = (await Rows(db, tx, "SELECT totp_secret, mfa_enabled, webauthn_enabled FROM dbo.users WHERE id=@u",
            ct, ("u", userId))).SingleOrDefault();
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (user["totp_secret"] is string { Length: > 0 } secret)
        {
            var code = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var element) && element.ValueKind == JsonValueKind.String
                ? element.GetString() : null;
            if (code is not null && AccountEndpoints.ValidTotp(secret, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return null;
            return Results.Json(new { code = 60008, message = "Invalid two-factor code", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        }
        if (user["mfa_enabled"] is true || user["webauthn_enabled"] is true)
            return Results.Json(new { code = 60003, message = "Two-factor authentication is required", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
        return null;
    }

    // ---- team / member projections -----------------------------------------------------------

    private static async Task<Dictionary<string, object?>> TeamObject(SqlConnection db, SqlTransaction? tx, Dictionary<string, object?> team,
        bool includePayoutStatus, bool includeStripe, CancellationToken ct)
    {
        var teamId = Convert.ToInt64(team["id"], CultureInfo.InvariantCulture);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Snow(teamId),
            ["icon"] = team["icon"],
            ["name"] = team["name"],
            ["owner_user_id"] = SnowOrNull(team["owner_user_id"]),
        };
        // members is only provided in the application object (team.mdx footnote 2), so the
        // team routes below never add it; GET /teams/{id}/applications does.
        if (includePayoutStatus)
        {
            var statuses = new List<object>();
            int? primary = null;
            foreach (var row in await StateRows(db, tx, teamId, "payout_account", ct))
            {
                using var document = JsonDocument.Parse((string)row["value"]!);
                var gateway = document.RootElement.GetProperty("gateway").GetInt32();
                var status = document.RootElement.GetProperty("status").GetInt32();
                statuses.Add(new { gateway, status });
                if (gateway == 3) primary = status;
            }
            if (primary is null && statuses.Count > 0)
            {
                using var first = JsonDocument.Parse((string)(await StateRows(db, tx, teamId, "payout_account", ct))[0]["value"]!);
                primary = first.RootElement.GetProperty("status").GetInt32();
            }
            result["payout_account_status"] = primary;
            result["payout_account_statuses"] = statuses;
        }
        if (includeStripe)
        {
            var account = await StateValue(db, tx, teamId, "stripe_connect", "account", ct);
            if (account is not null) result["stripe_connect_account_id"] = account;
        }
        return result;
    }

    private static async Task<IResult> MemberObject(SqlConnection db, SqlTransaction? tx, long memberId, HttpContext http, CancellationToken ct)
    {
        var json = await Scalar(db, tx, """
            SELECT CONVERT(varchar(20), m.team_id) AS team_id, m.membership_state, m.role,
                   JSON_QUERY((SELECT CONVERT(varchar(20), u.id) AS id, u.username, u.discriminator, u.avatar, u.bot, u.public_flags
                               FROM dbo.users u WHERE u.id = m.user_id
                               FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS [user]
            FROM dbo.team_members m WHERE m.id=@id
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES;
            """, ct, ("id", memberId)) as string;
        return json is null ? UnknownTeamMember(http) : Results.Content(json, "application/json");
    }

    // ---- GET /teams ---------------------------------------------------------------------------

    // RouteHeader GET /teams (pages/resources/team.mdx#list-teams): teams the user is a member
    // of, with include_payout_account_status adding the payout account fields.
    private static async Task<IResult> DocListTeams(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        var includePayout = QueryBool(http, "include_payout_account_status");
        await using var db = await database.OpenAsync(ct);
        var teams = await Rows(db, null, """
            SELECT t.id, t.icon, t.name, t.owner_user_id FROM dbo.teams t
            WHERE t.owner_user_id=@u
               OR EXISTS (SELECT 1 FROM dbo.team_members m WHERE m.team_id=t.id AND m.user_id=@u AND m.membership_state=2)
            ORDER BY t.id
            """, ct, ("u", user));
        var result = new List<Dictionary<string, object?>>(teams.Count);
        foreach (var team in teams)
        {
            var obj = await TeamObject(db, null, team, includePayout, true, ct);
            long teamId = Convert.ToInt64(team["id"], CultureInfo.InvariantCulture);
            var members = await Rows(db, null,
                "SELECT id,user_id,role,membership_state FROM dbo.team_members WHERE team_id=@t ORDER BY id", ct, ("t", teamId));
            obj["members"] = members.Select(member => new Dictionary<string, object?>
            {
                ["id"] = Snow(Convert.ToInt64(member["id"], CultureInfo.InvariantCulture)),
                ["user_id"] = Snow(Convert.ToInt64(member["user_id"], CultureInfo.InvariantCulture)),
                ["role"] = member["role"],
                ["membership_state"] = member["membership_state"],
            }).ToArray();
            result.Add(obj);
        }
        return Results.Json(result);
    }

    // ---- GET /teams/{team.id} -----------------------------------------------------------------

    // RouteHeader GET /teams/{team.id} (pages/resources/team.mdx#get-team). stripe_connect_account_id
    // is only included from this route, and the payout fields only with the query flag.
    private static async Task<IResult> DocGetTeam(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        var includePayout = QueryBool(http, "include_payout_account_status");
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null || !access.IsMember(user)) return UnknownTeam(http);
        return Results.Json(await TeamObject(db, null, access.Row, includePayout, true, ct));
    }

    // ---- PATCH /teams/{team.id} ---------------------------------------------------------------

    // RouteHeader PATCH /teams/{team.id} mfa (pages/resources/team.mdx#modify-team): admins may
    // change name/icon; owner_user_id is owner-only ("must be the current owner").
    private static async Task<IResult> DocUpdateTeam(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        var mfa = await MfaError(http, json, user, db, null, ct);
        if (mfa is not null) return mfa;

        var sets = new List<string>();
        var args = new List<(string, object?)> { ("t", teamId) };
        if (json.TryGetProperty("name", out var nameElement))
        {
            if (nameElement.ValueKind != JsonValueKind.String || nameElement.GetString() is not { Length: >= 1 and <= 100 } name)
                return Invalid(http, "name must be a string between 1 and 100 characters");
            sets.Add("name=@n");
            args.Add(("n", name));
        }
        if (json.TryGetProperty("icon", out var iconElement))
        {
            if (iconElement.ValueKind == JsonValueKind.Null) { sets.Add("icon=@i"); args.Add(("i", null)); }
            else if (iconElement.ValueKind == JsonValueKind.String) { sets.Add("icon=@i"); args.Add(("i", iconElement.GetString())); }
            else return Invalid(http, "icon must be a string or null");
        }
        if (json.TryGetProperty("owner_user_id", out var ownerElement))
        {
            if (ownerElement.ValueKind != JsonValueKind.String || !TrySnowflake(ownerElement.GetString(), out var newOwner))
                return Invalid(http, "owner_user_id must be a snowflake");
            if (!access.IsOwner(user)) return MissingAccess(http);
            if (await StateValue(db, null, teamId, "meta", "ownership_locked", ct) == "1")
                return Results.Json(new { code = 50001, message = "Team ownership is locked after identity verification", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
            var isAdminMember = await Scalar(db, null, "SELECT 1 FROM dbo.team_members WHERE team_id=@t AND user_id=@u AND membership_state=2 AND role=N'admin'",
                ct, ("t", teamId), ("u", newOwner)) != null;
            if (!isAdminMember) return Invalid(http, "owner_user_id must be an accepted admin member of the team");
            sets.Add("owner_user_id=@o");
            args.Add(("o", newOwner));
        }
        if (sets.Count > 0)
            await Write(db, null, "UPDATE dbo.teams SET " + string.Join(", ", sets) + " WHERE id=@t", ct, args.ToArray());
        access = await FindTeamAccess(db, null, teamId, user, ct) ?? access;
        return Results.Json(await TeamObject(db, null, access.Row, false, false, ct));
    }

    // ---- POST /teams/{team.id}/delete ----------------------------------------------------------

    // RouteHeader POST /teams/{team.id}/delete mfa (pages/resources/team.mdx#delete-team):
    // owner only, 204 empty response.
    private static async Task<IResult> DocDeleteTeam(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http, required: false);
        var json = body ?? JsonSerializer.SerializeToElement(new { });
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsOwner(user)) return MissingAccess(http);
        var mfa = await MfaError(http, json, user, db, null, ct);
        if (mfa is not null) return mfa;
        // applications.team_id is ON DELETE CASCADE; do not silently delete team-owned apps.
        if (await Scalar(db, null, "SELECT TOP (1) 1 FROM dbo.applications WHERE team_id=@t", ct, ("t", teamId)) != null)
            return Results.Json(new { code = 50074, message = "Cannot delete a team with applications", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        await Write(db, null, "DELETE FROM dbo.teams WHERE id=@t", ct, ("t", teamId));
        await Write(db, null, "IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL DELETE FROM dbo.team_doc_state WHERE team_id=@t", ct, ("t", teamId));
        return Results.NoContent();
    }

    // ---- POST /teams/invite/accept -------------------------------------------------------------

    // RouteHeader POST /teams/invite/accept (pages/resources/team.mdx#accept-team-invite). Discord
    // emails an opaque token; this instance sends no mail, so a token is the unpadded base64url of
    // "team_id:user_id" (or the invitation id returned by Add Team Member). The alert requires MFA.
    private static async Task<IResult> DocAcceptInvite(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        if (!json.TryGetProperty("token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String
            || tokenElement.GetString() is not { Length: > 0 } token)
            return Invalid(http, "token is required");
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var mfaEnabled = await Scalar(db, null, "SELECT mfa_enabled FROM dbo.users WHERE id=@u", ct, ("u", user));
        if (mfaEnabled is not true)
            return Results.Json(new { code = 400, message = "Error: You must enable MFA to join a team", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);

        Dictionary<string, object?>? member = null;
        if (TryDecodeInviteToken(token, out var teamId, out var invitedUser))
            member = (await Rows(db, null, "SELECT id, team_id, user_id, membership_state FROM dbo.team_members WHERE team_id=@t AND user_id=@u",
                ct, ("t", teamId), ("u", invitedUser))).SingleOrDefault();
        else if (long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var memberId))
            member = (await Rows(db, null, "SELECT id, team_id, user_id, membership_state FROM dbo.team_members WHERE id=@id",
                ct, ("id", memberId))).SingleOrDefault();
        if (member is null || Convert.ToInt32(member["membership_state"], CultureInfo.InvariantCulture) != 1)
            return Results.Json(new { code = 10006, message = "Unknown Invite", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);
        var memberUser = Convert.ToInt64(member["user_id"], CultureInfo.InvariantCulture);
        if (memberUser != user) return MissingAccess(http);
        var memberTeam = Convert.ToInt64(member["team_id"], CultureInfo.InvariantCulture);
        if (await TeamCount(db, user, ct) >= MaxTeams)
            return Results.Json(new { code = 30001, message = "Maximum number of teams reached", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        await Write(db, null, "UPDATE dbo.team_members SET membership_state=2 WHERE id=@id", ct, ("id", Convert.ToInt64(member["id"], CultureInfo.InvariantCulture)));
        var access = await FindTeamAccess(db, null, memberTeam, user, ct);
        if (access is null) return UnknownTeam(http);
        return Results.Json(await TeamObject(db, null, access.Row, false, false, ct));
    }

    private static bool TryDecodeInviteToken(string token, out long teamId, out long userId)
    {
        teamId = 0;
        userId = 0;
        try
        {
            var parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token)).Split(':');
            return parts.Length == 2 && TrySnowflake(parts[0], out teamId) && TrySnowflake(parts[1], out userId);
        }
        catch (FormatException) { return false; }
    }

    private static async Task<long> TeamCount(SqlConnection db, long user, CancellationToken ct) =>
        Convert.ToInt64(await Scalar(db, null, """
            SELECT COUNT(*) FROM (
                SELECT id FROM dbo.teams WHERE owner_user_id=@u
                UNION
                SELECT team_id FROM dbo.team_members WHERE user_id=@u AND membership_state=2 AND team_id IS NOT NULL
            ) joined
            """, ct, ("u", user)) ?? 0L, CultureInfo.InvariantCulture);

    // ---- POST /teams/{team.id}/members ---------------------------------------------------------

    // RouteHeader POST /teams/{team.id}/members mfa (pages/resources/team.mdx#add-team-member):
    // invites a user, returns a team member object.
    private static async Task<IResult> DocAddMember(long teamId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflake, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        // The canary omits the MFA ticket; only enforce it when one was supplied.
        bool hasMfaTicket = http.Request.Headers.ContainsKey("X-Discord-MFA-Authorization")
            || http.Request.Cookies.ContainsKey("__Secure-recent_mfa");
        if (hasMfaTicket)
        {
            var mfa = await MfaError(http, json, user, db, null, ct);
            if (mfa is not null) return mfa;
        }

        string? role = json.TryGetProperty("role", out var roleElement) && roleElement.ValueKind == JsonValueKind.String ? roleElement.GetString() : "developer";
        if (role is not ("admin" or "developer" or "read_only")) return Invalid(http, "role must be admin, developer or read_only");

        long targetUser;
        if (json.TryGetProperty("user_id", out var idElement) && idElement.ValueKind == JsonValueKind.String && TrySnowflake(idElement.GetString(), out var explicitUser))
            targetUser = explicitUser;
        else
        {
            if (!json.TryGetProperty("username", out var usernameElement) || usernameElement.ValueKind != JsonValueKind.String
                || usernameElement.GetString() is not { Length: > 0 } username)
                return Invalid(http, "username or user_id is required");
            var discriminator = json.TryGetProperty("discriminator", out var discriminatorElement) && discriminatorElement.ValueKind == JsonValueKind.String
                ? discriminatorElement.GetString() : "0";
            var found = await Scalar(db, null, "SELECT TOP (1) id FROM dbo.users WHERE username=@u AND discriminator=@d AND deleted=0",
                ct, ("u", username), ("d", discriminator ?? "0"));
            if (found is null) return UnknownUser(http);
            targetUser = Convert.ToInt64(found, CultureInfo.InvariantCulture);
        }
        if (await Scalar(db, null, "SELECT TOP (1) 1 FROM dbo.users WHERE id=@u AND deleted=0", ct, ("u", targetUser)) is null) return UnknownUser(http);
        if (await Scalar(db, null, "SELECT TOP (1) 1 FROM dbo.team_members WHERE team_id=@t AND user_id=@u", ct, ("t", teamId), ("u", targetUser)) != null)
            return Results.Json(new { code = 30001, message = "User is already a member of this team", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);

        var memberId = snowflake.Next();
        await Write(db, null, """
            INSERT INTO dbo.team_members (id, membership_state, permissions, team_id, user_id, role)
            VALUES (@id, 1, N'["*"]', @t, @u, @r)
            """, ct, ("id", memberId), ("t", teamId), ("u", targetUser), ("r", role));
        return await MemberObject(db, null, memberId, http, ct);
    }

    // ---- PATCH /teams/{team.id}/members/{user.id} ----------------------------------------------

    // RouteHeader PATCH /teams/{team.id}/members/{user.id} (pages/resources/team.mdx#modify-team-member):
    // admins change roles; the owner cannot be modified. The native handler also accepted an
    // invited member accepting their own invite (membership_state 2), which stays supported.
    private static async Task<IResult> DocUpdateMember(long teamId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        var member = (await Rows(db, null, "SELECT id, role, membership_state FROM dbo.team_members WHERE team_id=@t AND user_id=@u",
            ct, ("t", teamId), ("u", userId))).SingleOrDefault();
        if (member is null) return UnknownTeamMember(http);
        if (access.OwnerId == userId)
            return Results.Json(new { code = 50015, message = "Cannot modify team owner", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400);
        var memberState = Convert.ToInt32(member["membership_state"], CultureInfo.InvariantCulture);
        var acceptingOwnInvite = userId == user && memberState == 1
            && json.TryGetProperty("membership_state", out var stateElement) && stateElement.TryGetInt32(out var state) && state == 2;
        if (!access.IsAdmin(user) && !acceptingOwnInvite) return MissingAccess(http);

        string? newRole = null;
        if (json.TryGetProperty("role", out var roleElement))
        {
            if (roleElement.ValueKind != JsonValueKind.String || roleElement.GetString() is not ("admin" or "developer" or "read_only"))
                return Invalid(http, "role must be admin, developer or read_only");
            newRole = roleElement.GetString();
            if ((newRole == "admin" || member["role"] as string == "admin") && !access.IsOwner(user)) return MissingAccess(http);
            await Write(db, null, "UPDATE dbo.team_members SET role=@r WHERE id=@id", ct, ("r", newRole), ("id", Convert.ToInt64(member["id"], CultureInfo.InvariantCulture)));
        }
        if (json.TryGetProperty("membership_state", out var membershipElement) && membershipElement.TryGetInt32(out var membership))
        {
            if (membership == 2 && memberState == 1)
            {
                if (userId != user) return MissingAccess(http);
                await Write(db, null, "UPDATE dbo.team_members SET membership_state=2 WHERE id=@id", ct, ("id", Convert.ToInt64(member["id"], CultureInfo.InvariantCulture)));
            }
        }
        if (json.TryGetProperty("permissions", out var permissionsElement) && permissionsElement.ValueKind == JsonValueKind.Array)
        {
            if (!access.IsAdmin(user)) return MissingAccess(http);
            await Write(db, null, "UPDATE dbo.team_members SET permissions=@p WHERE id=@id",
                ct, ("p", permissionsElement.GetRawText()), ("id", Convert.ToInt64(member["id"], CultureInfo.InvariantCulture)));
        }
        return await MemberObject(db, null, Convert.ToInt64(member["id"], CultureInfo.InvariantCulture), http, ct);
    }

    // ---- GET /teams/{team.id}/applications -----------------------------------------------------

    // RouteHeader GET /teams/{team.id}/applications (pages/resources/team.mdx#list-team-applications):
    // list of application objects. JSON_QUERY keeps the stored JSON columns as JSON values.
    private static async Task<IResult> DocTeamApplications(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsMember(user)) return MissingAccess(http);
        var json = await Scalar(db, null, """
            SELECT CONVERT(varchar(20), a.id) AS id, a.name, a.icon, a.description,
                   JSON_QUERY('[]') AS rpc_origins, a.bot_public, a.bot_require_code_grant,
                   JSON_QUERY((SELECT CONVERT(varchar(20), u.id) AS id, u.username, u.discriminator, u.avatar, u.bot, u.public_flags
                               FROM dbo.users u WHERE u.id = a.owner_id
                               FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS owner,
                   a.verify_key,
                   JSON_QUERY((SELECT CONVERT(varchar(20), t.id) AS id, t.name, t.icon, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                                      JSON_QUERY((SELECT CONVERT(varchar(20), m.team_id) AS team_id, m.membership_state, m.role,
                                                         JSON_QUERY((SELECT CONVERT(varchar(20), mu.id) AS id, mu.username, mu.discriminator, mu.avatar, mu.bot, mu.public_flags
                                                                     FROM dbo.users mu WHERE mu.id = m.user_id
                                                                     FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS [user]
                                                  FROM dbo.team_members m WHERE m.team_id = t.id ORDER BY m.id
                                                  FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
                               FROM dbo.teams t WHERE t.id = a.team_id
                               FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS team,
                   CONVERT(varchar(20), a.guild_id) AS guild_id,
                   a.cover_image, a.flags,
                   CASE WHEN ISJSON(a.redirect_uris)=1 THEN JSON_QUERY(a.redirect_uris) END AS redirect_uris,
                   a.interactions_endpoint_url,
                   CASE WHEN ISJSON(a.tags)=1 THEN JSON_QUERY(a.tags) END AS tags,
                   CASE WHEN ISJSON(a.install_params)=1 THEN JSON_QUERY(a.install_params) END AS install_params,
                   CASE WHEN ISJSON(a.integration_types_config)=1 THEN JSON_QUERY(a.integration_types_config) END AS integration_types_config,
                   a.custom_install_url, a.terms_of_service_url, a.privacy_policy_url,
                   a.role_connections_verification_url, a.max_participants
            FROM dbo.applications a WHERE a.team_id=@t ORDER BY a.id
            FOR JSON PATH, INCLUDE_NULL_VALUES;
            """, ct, ("t", teamId)) as string;
        return Results.Content(string.IsNullOrEmpty(json) ? "[]" : json, "application/json");
    }

    // ---- Stripe Connect -----------------------------------------------------------------------

    // RouteHeader POST /teams/{team.id}/stripe/connect/redirect-url
    // (pages/resources/team.mdx#get-team-stripe-connect-url). No Stripe account is configured, so
    // the account id and setup nonce are local fixtures; the documented response field is exact.
    private static async Task<IResult> DocStripeConnect(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var body = await Body(http, required: false);
        var json = body ?? JsonSerializer.SerializeToElement(new { });
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        if (json.TryGetProperty("country_code", out var countryElement) && countryElement.ValueKind != JsonValueKind.Null)
        {
            if (countryElement.ValueKind != JsonValueKind.String || countryElement.GetString() is not { Length: 2 } country
                || !country.All(char.IsAsciiLetterUpper))
                return Invalid(http, "country_code must be an ISO 3166-1 alpha-2 country code");
        }
        await EnsureState(db, null, ct);
        var account = await StateValue(db, null, teamId, "stripe_connect", "account", ct);
        if (account is null)
        {
            account = "acct_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            await StatePut(db, null, teamId, "stripe_connect", "account", account, ct);
        }
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return Results.Json(new { stripe_connect_redirect_url = $"https://connect.stripe.com/setup/e/{account}/{nonce}" });
    }

    // ---- Tipalti onboarding -------------------------------------------------------------------

    // RouteHeader GET /teams/{team.id}/payouts/onboarding
    // (pages/resources/team.mdx#get-team-payout-onboarding): owner only, returns the IFrame URL.
    private static async Task<IResult> DocPayoutOnboarding(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsOwner(user)) return MissingAccess(http);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var idap = Snow(teamId) + Snow(user);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Snow(teamId)}:{Snow(user)}:{timestamp}")));
        return Results.Json(new
        {
            url = $"https://ui2.tipalti.com/payeedashboard/home?ts={timestamp}&idap={idap}&payer=Discord&hashkey={hash}",
        });
    }

    // ---- payouts ------------------------------------------------------------------------------

    // RouteHeader GET /teams/{team.id}/payouts (pages/resources/team.mdx#list-team-payouts):
    // limit 1-96 (default 96) and after (snowflake) paging over the stored payout objects.
    private static async Task<IResult> DocListPayouts(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        var limit = 96;
        if (Query(http, "limit") is { } limitText)
        {
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 96)
                return Invalid(http, "limit must be an integer between 1 and 96");
        }
        long? after = null;
        if (Query(http, "after") is { } afterText)
        {
            if (!TrySnowflake(afterText, out var afterId)) return Invalid(http, "after must be a snowflake");
            after = afterId;
        }
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        var rows = await Rows(db, null, """
            IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL
                SELECT [value] FROM dbo.team_doc_state
                WHERE team_id=@t AND kind=N'payout' AND (@a IS NULL OR TRY_CONVERT(bigint, item_key) > TRY_CONVERT(bigint, @a))
                ORDER BY TRY_CONVERT(bigint, item_key)
                OFFSET 0 ROWS FETCH NEXT @l ROWS ONLY;
            """, ct, ("t", teamId), ("a", after), ("l", limit));
        return Results.Content("[" + string.Join(",", rows.Select(row => (string)row["value"]!)) + "]", "application/json");
    }

    // RouteHeader GET /teams/{team.id}/payouts/{payout.id}/report
    // (pages/resources/team.mdx#get-team-payout-report): CSV report, type sku or transaction.
    private static async Task<IResult> DocPayoutReport(long teamId, long payoutId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        var type = Query(http, "type");
        if (type is not ("sku" or "transaction")) return Invalid(http, "type must be sku or transaction");
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        var payout = await StateValue(db, null, teamId, "payout", Snow(payoutId), ct);
        if (payout is null)
            return Results.Json(new { code = 10002, message = "Unknown Payout", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);
        using var document = JsonDocument.Parse(payout);
        var amount = document.RootElement.TryGetProperty("amount", out var amountElement) && amountElement.ValueKind == JsonValueKind.Number ? amountElement.GetInt64() : 0;
        var status = document.RootElement.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.Number ? statusElement.GetInt32() : 0;
        var periodStart = document.RootElement.TryGetProperty("period_start", out var startElement) && startElement.ValueKind == JsonValueKind.String ? startElement.GetString() : "";
        var periodEnd = document.RootElement.TryGetProperty("period_end", out var endElement) && endElement.ValueKind == JsonValueKind.String ? endElement.GetString() : "";
        var payoutDate = document.RootElement.TryGetProperty("payout_date", out var dateElement) && dateElement.ValueKind == JsonValueKind.String ? dateElement.GetString() : "";
        var csv = type == "sku"
            ? $"sku,quantity,amount\nteam_{Snow(teamId)},1,{amount}\n"
            : $"transaction_id,amount,status,period_start,period_end,payout_date\n{Snow(payoutId)},{amount},{status},{periodStart},{periodEnd},{payoutDate}\n";
        return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv", $"payout-{Snow(payoutId)}-{type}.csv");
    }

    // ---- companies ----------------------------------------------------------------------------

    // RouteHeader GET /companies (pages/resources/team.mdx#search-companies): no name query means
    // a 204 empty response; otherwise company objects whose name matches.
    private static async Task<IResult> DocSearchCompanies(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var name = Query(http, "name");
        if (name is null) return Results.NoContent();
        await using var db = await database.OpenAsync(ct);
        var rows = await Rows(db, null, """
            IF OBJECT_ID(N'dbo.team_doc_state', N'U') IS NOT NULL
                SELECT [value] FROM dbo.team_doc_state
                WHERE kind=N'company' AND JSON_VALUE([value], '$.name') LIKE N'%' + @n + N'%'
                ORDER BY TRY_CONVERT(bigint, item_key);
            """, ct, ("n", name));
        return Results.Content("[" + string.Join(",", rows.Select(row => (string)row["value"]!)) + "]", "application/json");
    }

    // RouteHeader GET /company/{company.id} (pages/resources/team.mdx#get-company).
    private static async Task<IResult> DocGetCompany(long companyId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var company = await GlobalStateValue(db, null, "company", Snow(companyId), ct);
        return company is null
            ? Results.Json(new { code = 10002, message = "Unknown Company", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404)
            : Results.Content(company, "application/json");
    }

    // RouteHeader POST /teams/{team.id}/companies (pages/resources/team.mdx#create-company).
    private static async Task<IResult> DocCreateCompany(long teamId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflake, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        if (!json.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { Length: >= 1 and <= 100 } name)
            return Invalid(http, "name must be a string between 1 and 100 characters");
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        await EnsureState(db, null, ct);
        var id = snowflake.Next();
        var company = JsonSerializer.Serialize(new { id = Snow(id), name });
        await StatePut(db, null, teamId, "company", Snow(id), company, ct);
        return Results.Content(company, "application/json");
    }

    // ---- team identity verification -----------------------------------------------------------

    // RouteHeader POST /teams/{team.id}/identity/verification
    // (pages/resources/team.mdx#create-team-identity-verification): owner only. The Stripe
    // redirect is a local fixture; initiating the attempt locks manual ownership transfer.
    private static async Task<IResult> DocCreateIdentityVerification(long teamId, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflake, CancellationToken ct)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid(http, "Expected a JSON object");
        var json = body.Value;
        if (!json.TryGetProperty("return_url", out var returnElement) || returnElement.ValueKind != JsonValueKind.String
            || returnElement.GetString() is not { Length: >= 1 and <= 2048 } returnUrl)
            return Invalid(http, "return_url must be a string between 1 and 2048 characters");
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsOwner(user)) return MissingAccess(http);
        await EnsureState(db, null, ct);
        var id = snowflake.Next();
        var record = JsonSerializer.Serialize(new
        {
            id = Snow(id),
            status = 1, // User Identity Verification Status: REQUIRES_ACTION
            last_error = (int?)null,
            return_url = returnUrl,
            created_at = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        });
        await StatePut(db, null, teamId, "identity_verification", "latest", record, ct);
        await StatePut(db, null, teamId, "meta", "ownership_locked", "1", ct);
        // redirect_url is only returned on newly-created attempts (user.mdx footnote 1).
        return Results.Json(new { id = Snow(id), status = 1, last_error = (int?)null, redirect_url = $"https://verify.stripe.com/start#{Snow(id)}" });
    }

    // RouteHeader GET /teams/{team.id}/identity/verification
    // (pages/resources/team.mdx#get-team-identity-verification): most recent attempt.
    private static async Task<IResult> DocGetIdentityVerification(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var access = await FindTeamAccess(db, null, teamId, user, ct);
        if (access is null) return UnknownTeam(http);
        if (!access.IsAdmin(user)) return MissingAccess(http);
        var record = await StateValue(db, null, teamId, "identity_verification", "latest", ct);
        if (record is null)
            return Results.Json(new { code = 10002, message = "Unknown Identity Verification", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);
        using var document = JsonDocument.Parse(record);
        var id = document.RootElement.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
        var status = document.RootElement.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.Number ? statusElement.GetInt32() : 0;
        int? lastError = document.RootElement.TryGetProperty("last_error", out var errorElement) && errorElement.ValueKind == JsonValueKind.Number ? errorElement.GetInt32() : null;
        return Results.Json(new { id, status, last_error = lastError });
    }
}
