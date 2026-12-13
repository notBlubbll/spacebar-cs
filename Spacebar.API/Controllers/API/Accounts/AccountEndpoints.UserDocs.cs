// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/resources/user (discord-userdoccers pages/resources/user.mdx)
//
// RouteHeader blocks on that page and where they are served:
//   GET    /users/@me                                          Accounts/UserEndpoints.cs
//   PATCH  /users/@me                                          Accounts/UserEndpoints.cs
//   PATCH  /users/@me/account                                  this file
//   POST   /users/@me/meaningfully-online                      StubCosmetics.cs (204)
//   GET    /users/@me/avatars                                  Accounts/AvatarGallery.cs
//   DELETE /users/@me/avatars/{avatar.id}                      Accounts/AvatarGallery.cs
//   GET    /users/{user.id}                                    Accounts/UserEndpoints.cs
//   GET    /users/{user.id}/profile                            Accounts/UserEndpoints.cs
//   PATCH  /users/@me/profile                                  Accounts/UserEndpoints.cs
//   GET    /users/{user.id}/relationships                      Accounts/RelationshipEndpoints.cs
//   POST   /users/@me/mfa/totp/enable                          Accounts/UserEndpoints.cs
//   POST   /users/@me/mfa/totp/disable                         Accounts/UserEndpoints.cs
//   POST   /users/@me/mfa/sms/enable                           Accounts/AuthHardening.cs
//   POST   /users/@me/mfa/sms/disable                          Accounts/AuthHardening.cs
//   GET    /users/@me/mfa/webauthn/credentials                 Accounts/WebAuthn/WebAuthnEndpoints.cs
//   POST   /users/@me/mfa/webauthn/credentials                 Accounts/WebAuthn/WebAuthnEndpoints.cs
//   PATCH  /users/@me/mfa/webauthn/credentials/{id}            Accounts/AuthHardening.cs
//   DELETE /users/@me/mfa/webauthn/credentials/{id}            Accounts/WebAuthn/WebAuthnEndpoints.cs
//   POST   /auth/verify/view-backup-codes-challenge            Accounts/AccountEndpoints.cs
//   POST   /users/@me/mfa/codes-verification                   Accounts/AccountEndpoints.cs
//   POST   /users/@me/disable                                  Accounts/UserEndpoints.cs
//   POST   /users/@me/delete                                   Accounts/Lifecycle/AccountLifecycle.cs
//   POST   /users/@me/captcha/verify                           this file (deprecated; hub shape)
//   PATCH  /users/@me/agreements                               this file (hub shape)
//   GET    /users/@me/pomelo-suggestions                       Accounts/UsernameAvailability.cs
//   POST   /users/@me/pomelo-attempt                           Accounts/UsernameAvailability.cs
//   POST   /users/@me/pomelo                                 Accounts/UsernameAvailability.cs
//   PUT    /users/@me/clan                                    GuildClientRemainder.cs
//   GET    /users/@me/mentions                                 Chat/ChatEndpoints.cs
//   DELETE /users/@me/mentions/{message.id}                    Accounts/MentionsInbox.cs
//   GET    /users/@me/harvest                                  Accounts/DataHarvest.cs
//   POST   /users/@me/harvest                                  Accounts/DataHarvest.cs
//   GET    /users/@me/survey                                   StubCosmetics.cs ({survey:null})
//   POST   /users/@me/survey/{survey.id}/seen                  Missing/UsersMissing.cs (204)
//   GET    /users/@me/notes                                    this file
//   GET    /users/@me/notes/{user.id}                          Accounts/UserEndpoints.cs
//   PUT    /users/@me/notes/{user.id}                          Accounts/UserEndpoints.cs
//   GET    /users/@me/affinities/users                         Accounts/UserClientEndpoints.cs
//   GET    /users/@me/affinities/v2/users                      this file (hub shape)
//   GET    /users/@me/affinities/guilds                        Accounts/UserClientEndpoints.cs
//   GET    /users/@me/affinities/channels                      this file (hub shape)
//   GET    /tutorial                                          Missing/OldcordCompat.cs
//   PUT    /tutorial/indicators/{indicator}                    Missing/ConjureMissing.cs
//   POST   /tutorial/indicators/suppress                       Missing/ConjureMissing.cs
//   POST   /hypesquad/online                                  Missing/OldcordCompat.cs
//   DELETE /hypesquad/online                                  Missing/OldcordCompat.cs
//   POST   /dev-portal-csat-survey-response                    this file
//   GET    /users/@me/premium-usage                            this file (hub shape)
//   GET    /users/@me/saved-messages                           Chat/SavedMessages.cs
//   PUT    /users/@me/saved-messages/{channel.id}/{message.id} Chat/SavedMessages.cs
//   DELETE /users/@me/saved-messages/{channel.id}/{message.id} Chat/SavedMessages.cs
//   POST   /age-verification/verify                            this file (hub shape)
//   POST   /users/@me/identity/verification                    this file (deprecated)
//   GET    /users/@me/identity/verification                    this file (deprecated)
//
// The routes marked "hub shape" are registered by Extras/MissingClientRoutes.cs (directly or via
// an area partial) with a generic answer that does not match the documented body. Handle() is the
// hub's own override registry; MapAccounts registers these handlers after MapMissingClientRoutes,
// so they replace the generic ones while the other methods keep their previous answers.
//
// Provider-backed surfaces never call a third party here. Age verification and identity
// verification record a local pending request (dbo.config, like the other local Missing/ ports) and
// answer in the documented shape with local placeholder URLs; the developer-portal CSAT response is
// stored locally and never sent anywhere.

using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static class UserDocs
    {

        private const string IdentityVerificationPrefix = "user_doc.identity_verification.";
        private const string AgeVerificationPrefix = "user_doc.age_verification.";
        private const string DevPortalCsatPrefix = "user_doc.dev_portal_csat.";

        private static async Task<IResult> ListOwnedApplications(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            long user = ClientCompatibility.UserId(http);
            await using var db = await database.OpenAsync(ct);
            var apps = new List<Dictionary<string, object?>>();
            await using (var cmd = AccountSql.Command(db, """
                SELECT id,name,icon,description,bot_public,bot_require_code_grant,flags,bot_user_id
                FROM dbo.applications WHERE owner_id=@u ORDER BY id;
                """, null, ("u", user)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    apps.Add(new Dictionary<string, object?>
                    {
                        ["id"] = AccountSql.Id(reader.GetInt64(0)),
                        ["name"] = reader.GetString(1),
                        ["icon"] = reader.IsDBNull(2) ? null : reader.GetString(2),
                        ["description"] = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        ["bot_public"] = !reader.IsDBNull(4) && reader.GetBoolean(4),
                        ["bot_require_code_grant"] = !reader.IsDBNull(5) && reader.GetBoolean(5),
                        ["flags"] = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                        ["bot_user_id"] = reader.IsDBNull(7) ? null : AccountSql.Id(reader.GetInt64(7)),
                    });
            return Results.Json(apps);
        }

        private static async Task<IResult> ResolveFavoriteGifs(HttpContext http)
        {
            JsonElement body;
            try { using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted); body = doc.RootElement.Clone(); }
            catch (JsonException) { return Results.Json(new { entries = Array.Empty<object>() }); }
            var entries = new List<object>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
                foreach (var url in urls.EnumerateArray().Take(50))
                    if (url.ValueKind == JsonValueKind.String)
                        entries.Add(new
                        {
                            url = url.GetString(),
                            proxy_url = url.GetString(),
                            width = 0,
                            height = 0,
                            media = new Dictionary<string, object>(),
                            content_type = "",
                            placeholder = (string?)null,
                        });
            return Results.Json(new { entries });
        }

        private static async Task<IResult> SudoMfaMethods(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            long user = ClientCompatibility.UserId(http);
            await using var db = await database.OpenAsync(ct);
            bool totp = false, backup = false, webauthn = false, hasMfa = false;
            await using (var cmd = AccountSql.Command(db, "SELECT mfa_enabled,totp_secret,webauthn_enabled FROM dbo.users WHERE id=@id;", null, ("id", user)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                if (await reader.ReadAsync(ct))
                {
                    hasMfa = reader.GetBoolean(0);
                    totp = !reader.IsDBNull(1) && reader.GetString(1).Length > 0;
                    webauthn = !reader.IsDBNull(2) && reader.GetBoolean(2);
                }
            await using (var cmd = AccountSql.Command(db, "SELECT TOP 1 1 FROM dbo.backup_codes WHERE user_id=@id;", null, ("id", user)))
                backup = await cmd.ExecuteScalarAsync(ct) is not null;

            return Results.Json(new { totp, webauthn, backup_codes = backup, has_mfa = hasMfa, email_code = false, password = true });
        }

        internal static void Map(WebApplication app)
        {
            var api = app.MapGroup("/api");

            // rigel me.rs extras: owned applications, favorite GIF URL resolution, sudo MFA methods.
            api.MapGet("/users/@me/applications", ListOwnedApplications).AddEndpointFilter(InstanceEndpoints.RequireSession);
            // Explicit delegate cast: a bare method group binds to RequestDelegate, which
            // discards the Task<IResult> and answers 200 with an empty body (ASP0016).
            api.MapPost("/users/@me/favorite-gifs/resolve", (Func<HttpContext, Task<IResult>>)ResolveFavoriteGifs).AddEndpointFilter(InstanceEndpoints.RequireSession);
            api.MapGet("/users/@me/sudo/mfa-methods", SudoMfaMethods).AddEndpointFilter(InstanceEndpoints.RequireSession);

            // user.mdx Modify Current User Account (OAuth2 account.global_name.update upstream; the
            // native session cookie or bearer token carries the same authority here).
            api.MapPatch("/users/@me/account", ModifyAccount)
                .AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(Guard);

            // user.mdx Get User Notes (the singular /notes/{user.id} pair lives in UserEndpoints.cs).
            api.MapGet("/users/@me/notes", ListNotes)
                .AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(Guard);

            // user.mdx Submit Developer Portal CSAT Survey.
            api.MapPost("/dev-portal-csat-survey-response", SubmitDevPortalCsat)
                .AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(Guard);

            // user.mdx Create/Get User Identity Verification (deprecated; replaced upstream by the
            // team verification routes).
            var identity = api.MapGroup("/users/@me/identity/verification")
                .AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(Guard);
            identity.MapPost("", CreateIdentityVerification);
            identity.MapGet("", GetIdentityVerification);

            MissingClientRoutes.Handle("/api/users/@me/agreements", Agreements);
            MissingClientRoutes.Handle("/api/users/@me/captcha/verify", VerifyCaptcha);
            MissingClientRoutes.Handle("/api/users/@me/premium-usage", PremiumUsage);
            MissingClientRoutes.Handle("/api/users/@me/affinities/channels", ChannelAffinities);
            MissingClientRoutes.Handle("/api/users/@me/affinities/v2/users", UserAffinitiesV2);
            MissingClientRoutes.Handle("/api/age-verification/verify", VerifyAge);
        }

        private static readonly Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Guard = async (context, next) =>
        {
            try { return await next(context); }
            catch (GuildError error) { return error.Result; }
            catch (JsonException) { return Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400); }
            catch (SqlException error) when (error.Number is 1205 or 2601 or 2627)
            {
                return Results.Json(new { code = 0, message = "Conflicting change; retry" }, statusCode: 409);
            }
        };

        // ---- PATCH /users/@me/account -------------------------------------------------------------

        // JSON Params: global_name? (?string, 1-32 characters). Returns the partial user object and
        // fires User Update, like users/@me/index.ts does for the same field.
        private static async Task<IResult> ModifyAccount(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            var body = await Body(http, ct);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");

            bool touched = false, clear = false;
            string? name = null;
            foreach (var property in json.EnumerateObject())
            {
                if (property.Name != "global_name")
                    return Field(property.Name, "BASE_TYPE_UNKNOWN", "Unknown field.");
                touched = true;
                if (property.Value.ValueKind == JsonValueKind.Null) { clear = true; continue; }
                if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not string text ||
                    text.Trim().Length is < 1 or > 32)
                    return Field("global_name", "BASE_TYPE_BAD_LENGTH", "Display name must be between 1 and 32 characters.");
                name = text.Trim();
            }

            long caller = ClientCompatibility.UserId(http);
            if (touched)
            {
                await using var db = await database.OpenAsync(ct);
                // users/@me/account.ts only edits global_name (stored in the data JSON document).
                await using var update = AccountSql.Command(db, """
                    UPDATE dbo.users
                    SET data = CASE WHEN @clear = 1 THEN JSON_MODIFY(data, '$.global_name', NULL)
                                    WHEN @name IS NULL THEN data
                                    ELSE JSON_MODIFY(data, '$.global_name', @name) END
                    WHERE id = @id;
                    """, null, ("clear", clear), ("name", name), ("id", caller));
                await update.ExecuteNonQueryAsync(ct);
            }

            var user = await EfAccountReads.User(http, caller, false, ct);
            if (user is null) return Error(404, 10013, "Unknown User");
            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(caller, "USER_UPDATE", user);
            return Results.Json(user);
        }

        // ---- GET /users/@me/notes ----------------------------------------------------------------

        // notes.ts: the whole note book as a mapping of target user ID to note content.
        private static async Task<IResult> ListNotes(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            await using var db = await database.OpenAsync(ct);
            await using var command = AccountSql.Command(db,
                "SELECT target_id, content FROM dbo.notes WHERE owner_id = @me ORDER BY target_id;", null,
                ("me", ClientCompatibility.UserId(http)));
            await using var reader = await command.ExecuteReaderAsync(ct);
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(ct))
                notes[AccountSql.Id(reader.GetInt64(0))] = reader.IsDBNull(1) ? "" : reader.GetString(1);
            return Results.Json(notes);
        }

        // ---- PATCH /users/@me/agreements ----------------------------------------------------------

        // PATCH accepts {terms?, privacy?} booleans and returns 204 after clearing the AGREEMENTS
        // required action; GET keeps the hub's empty agreement list and DELETE stays a 204.
        private static Task<IResult> Agreements(HttpContext http)
        {
            if (HttpMethods.IsPatch(http.Request.Method)) return AcceptAgreements(http);
            if (HttpMethods.IsGet(http.Request.Method)) return Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));
            if (HttpMethods.IsDelete(http.Request.Method)) return Task.FromResult<IResult>(Results.NoContent());
            return Task.FromResult<IResult>(Results.Json(new { }));
        }

        private static async Task<IResult> AcceptAgreements(HttpContext http)
        {
            var body = await Body(http, http.RequestAborted);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
            foreach (var property in json.EnumerateObject())
            {
                if (property.Name is not ("terms" or "privacy"))
                    return Field(property.Name, "BASE_TYPE_UNKNOWN", "Unknown field.");
                if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Field(property.Name, "BASE_TYPE_INVALID", "Expected a boolean.");
            }
            if (await MissingClientRoutes.User(http) is not long caller)
                return SpacebarHttp.Unauthenticated(http.Request);
            ClearRequiredAction(http, caller);
            return Results.NoContent();
        }

        // ---- POST /users/@me/captcha/verify (deprecated) -----------------------------------------

        // REQUIRE_CAPTCHA is retired upstream; a solution string is accepted and the required action is
        // cleared, matching the documented 204 + User Required Action Update. No captcha provider is
        // configured, so nothing is validated against reCAPTCHA.
        private static async Task<IResult> VerifyCaptcha(HttpContext http)
        {
            if (!HttpMethods.IsPost(http.Request.Method)) return Results.Json(new { });
            var body = await Body(http, http.RequestAborted);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
            if (!json.TryGetProperty("captcha_key", out var key) || key.ValueKind != JsonValueKind.String ||
                key.GetString() is not { Length: > 0 and <= 4096 })
                return Field("captcha_key", "BASE_TYPE_REQUIRED", "This field is required.");
            if (await MissingClientRoutes.User(http) is not long caller)
                return SpacebarHttp.Unauthenticated(http.Request);
            ClearRequiredAction(http, caller);
            return Results.NoContent();
        }

        private static void ClearRequiredAction(HttpContext http, long userId)
        {
            if (http.RequestServices.GetService<SpacebarEvents>() is { } events)
                GatewayEventProducers.UserRequiredActionUpdate(events, userId, null);
        }

        // ---- GET /users/@me/premium-usage ---------------------------------------------------------

        // premium-usage.ts: per-perk counters for Nitro. This instance keeps no usage ledger (every
        // account projects free Nitro), so each documented counter is present with a zero value.
        private static Task<IResult> PremiumUsage(HttpContext http) =>
            Task.FromResult<IResult>(HttpMethods.IsGet(http.Request.Method)
                ? Results.Json(new
                {
                    nitro_sticker_sends = new { value = 0 },
                    total_animated_emojis = new { value = 0 },
                    total_global_emojis = new { value = 0 },
                    total_large_uploads = new { value = 0 },
                    total_hd_streams = new { value = 0 },
                    hd_hours_streamed = new { value = 0 },
                })
                : Results.Json(new { }));

        // ---- GET /users/@me/affinities/channels ---------------------------------------------------

        // implicit_relationships.ts: affinity scores are an ML ranking this instance does not compute.
        // The documented wrapper (not a bare array, which is what the hub answered) is kept.
        private static Task<IResult> ChannelAffinities(HttpContext http) =>
            Task.FromResult<IResult>(HttpMethods.IsGet(http.Request.Method)
                ? Results.Json(new { channel_affinities = Array.Empty<object>() })
                : Results.Json(new { }));

        // ---- GET /users/@me/affinities/v2/users ---------------------------------------------------

        // User Affinity v2 Structure: one entry per scored user. No scoring model exists locally.
        private static Task<IResult> UserAffinitiesV2(HttpContext http) =>
            Task.FromResult<IResult>(HttpMethods.IsGet(http.Request.Method)
                ? Results.Json(new { user_affinities = Array.Empty<object>() })
                : Results.Json(new { }));

        // ---- POST /age-verification/verify --------------------------------------------------------

        // Age Verification request: the provider (K_ID) is not integrated. A request row is recorded
        // locally and the documented response is filled with the local request id, the documented
        // vendor name and a configurable webview URL (Spacebar:AgeVerification:WebviewUrl) that
        // defaults to this instance's own origin.
        private static async Task<IResult> VerifyAge(HttpContext http)
        {
            var ct = http.RequestAborted;
            if (await MissingClientRoutes.User(http) is not long caller)
                return SpacebarHttp.Unauthenticated(http.Request);
            var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
            var settings = http.RequestServices.GetRequiredService<InstanceSettings>();
            string requestId = Guid.NewGuid().ToString();
            string webview = configuration["Spacebar:AgeVerification:WebviewUrl"] ??
                settings.PublicOrigin.TrimEnd('/') + "/age-verification?request_id=" + Uri.EscapeDataString(requestId);
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            await WriteConfig(db, null, AgeVerificationPrefix + requestId, new Dictionary<string, object?>
            {
                ["request_id"] = requestId,
                ["user_id"] = AccountSql.Id(caller),
                ["status"] = "pending",
                ["verification_vendor_name"] = "K_ID",
                ["created_at"] = Iso(DateTime.UtcNow),
            }, ct);
            return Results.Json(new
            {
                verification_request_id = requestId,
                verification_vendor_name = "K_ID",
                verification_webview_url = webview,
                // Provider result is never checked locally; the contract records the marker.
                unverified = "age_verification",
            });
        }

        // ---- POST /users/@me/identity/verification (deprecated) -----------------------------------

        // JSON Params: return_url (string). No Stripe Identity provider is configured, so the attempt is
        // recorded locally as REQUIRES_ACTION and the redirect target is the caller's own return_url.
        private static async Task<IResult> CreateIdentityVerification(HttpContext http, SpacebarDatabase database,
            SpacebarSnowflake snowflakes, CancellationToken ct)
        {
            var body = await Body(http, ct);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
            string? returnUrl = null;
            foreach (var property in json.EnumerateObject())
            {
                if (property.Name != "return_url")
                    return Field(property.Name, "BASE_TYPE_UNKNOWN", "Unknown field.");
                if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not string url ||
                    url.Length is < 1 or > 2048)
                    return Field("return_url", "BASE_TYPE_INVALID", "Expected a URL string of at most 2048 characters.");
                returnUrl = url;
            }
            if (returnUrl is null) return Field("return_url", "BASE_TYPE_REQUIRED", "This field is required.");

            long caller = ClientCompatibility.UserId(http);
            long id = snowflakes.Next();
            var record = new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(id),
                ["status"] = 1, // REQUIRES_ACTION
                ["last_error"] = null,
                ["redirect_url"] = returnUrl,
            };
            await using var db = await database.OpenAsync(ct);
            await WriteConfig(db, null, IdentityVerificationPrefix + AccountSql.Id(caller), record, ct);
            return Results.Json(record);
        }

        // Get User Identity Verification: the most recent attempt. redirect_url is only part of a
        // newly-created attempt, so it is omitted here.
        private static async Task<IResult> GetIdentityVerification(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            await using var db = await database.OpenAsync(ct);
            await using var command = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key] = @key;", null,
                ("key", IdentityVerificationPrefix + AccountSql.Id(ClientCompatibility.UserId(http))));
            if (await command.ExecuteScalarAsync(ct) is not string raw)
                return Error(404, 0, "No identity verification found");
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            return Results.Json(new
            {
                id = root.TryGetProperty("id", out var id) ? id.GetString() : null,
                status = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number ? status.GetInt32() : 1,
                last_error = root.TryGetProperty("last_error", out var lastError) && lastError.ValueKind == JsonValueKind.Number
                    ? lastError.GetInt32() : (int?)null,
            });
        }

        // ---- POST /dev-portal-csat-survey-response ------------------------------------------------

        // JSON Params: user_id (snowflake, the client user) and csat_response (integer 1-5). The answer
        // is stored on this instance only and answered with 204. A user_id other than the caller is a
        // 403 so one account cannot file feedback as another.
        private static async Task<IResult> SubmitDevPortalCsat(HttpContext http, SpacebarDatabase database, CancellationToken ct)
        {
            var body = await Body(http, ct);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object)
                return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
            long? userId = null;
            int? rating = null;
            foreach (var property in json.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "user_id":
                        if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                            !long.TryParse(property.Value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                            parsed <= 0)
                            return Field("user_id", "BASE_TYPE_INVALID", "Expected a snowflake.");
                        userId = parsed;
                        break;
                    case "csat_response":
                        if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var score) ||
                            score is < 1 or > 5)
                            return Field("csat_response", "BASE_TYPE_BAD_LENGTH", "Rating must be between 1 and 5.");
                        rating = score;
                        break;
                    default:
                        return Field(property.Name, "BASE_TYPE_UNKNOWN", "Unknown field.");
                }
            }
            if (userId is null) return Field("user_id", "BASE_TYPE_REQUIRED", "This field is required.");
            if (rating is null) return Field("csat_response", "BASE_TYPE_REQUIRED", "This field is required.");
            long caller = ClientCompatibility.UserId(http);
            if (userId != caller) return Error(403, 50001, "Missing Access");
            await using var db = await database.OpenAsync(ct);
            await WriteConfig(db, null, DevPortalCsatPrefix + AccountSql.Id(caller), new Dictionary<string, object?>
            {
                ["user_id"] = AccountSql.Id(caller),
                ["csat_response"] = rating,
                ["submitted_at"] = Iso(DateTime.UtcNow),
            }, ct);
            return Results.NoContent();
        }

        // ---- shared helpers ----------------------------------------------------------------------

        private static IResult Error(int status, int code, string message) =>
            Results.Json(new { code, message }, statusCode: status);

        private static IResult Field(string name, string code, string message) => Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

        // An absent body reads as {}, a malformed one as null (the caller answers BASE_TYPE_INVALID).
        private static async Task<JsonElement?> Body(HttpContext http, CancellationToken ct)
        {
            if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                return JsonSerializer.SerializeToElement(new { });
            try { return await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
            catch (JsonException) { return null; }
        }

        private static string Iso(DateTime value) =>
            value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static async Task WriteConfig(SqlConnection db, SqlTransaction? tx, string key, object value, CancellationToken ct)
        {
            await using var command = AccountSql.Command(db, """
                MERGE dbo.config WITH (HOLDLOCK) AS target
                USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
                WHEN MATCHED THEN UPDATE SET [value] = @value
                WHEN NOT MATCHED THEN INSERT ([key], [value]) VALUES (@key, @value);
                """, tx, ("key", key), ("value", JsonSerializer.Serialize(value)));
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
