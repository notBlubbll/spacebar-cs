// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapAccounts(this WebApplication app)
    {
        TemporarySessionsWorkerRegistration.Register(app);
        // topics/captcha-handling.mdx: solution headers and the documented challenge fields.
        CaptchaChallenge.Map(app);
        // topics/email-verification.mdx: echo the caller's token on an authorized /auth/verify.
        AuthorizedVerifyTokenEcho.Map(app);
        app.Use(SpacebarSessions.CaptureOrigin);
        app.MapGet("/reset-password", PasswordResetForm);
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });
        api.MapPost("/auth/register", RegisterOrCurrentSession);
        api.MapPost("/auth/login", LoginOrCurrentSession);
        // authentication.mdx: these three used to be served by the Missing hub catch-all.
        api.MapPost("/auth/authorize-ip", AuthorizeIpGap);
        api.MapPost("/auth/one-time-login", OneTimeLoginGap);
        api.MapPost("/auth/register/phone", RegisterPhoneGap);
        api.MapPost("/auth/mfa/totp", CompleteTotp);
        api.MapPost("/auth/mfa/backup", CompleteBackup);
        api.MapPost("/auth/forgot", ForgotPassword);
        api.MapPost("/auth/reset", ResetPassword);
        api.MapPost("/auth/verify", VerifyAddress);
        api.MapGet("/auth/location-metadata", LocationMetadata);
        api.MapPost("/auth/fingerprint", (SpacebarSnowflake snowflakes) => {
            var id = AccountSql.Id(snowflakes.Next());
            return new { fingerprint = id + "." + Convert.ToBase64String(SHA512.HashData(Encoding.ASCII.GetBytes(id))) };
        });

        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) => {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });
        auth.MapGet("/auth/whoami", (HttpContext http) => {
            var me = Me(http);
            // whoami.ts: new Date(token.iat * 1000).toISOString() - millisecond precision, UTC Z.
            return Results.Json(new { id = AccountSql.Id(me.UserId), device_id = me.DeviceId, flags = me.Flags, rights = me.Rights,
                logged_in_since = me.IssuedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) });
        });
        auth.MapGet("/auth/sessions", ListSessionsCapped);
        auth.MapPost("/auth/logout", Logout);
        auth.MapPost("/auth/sessions/logout", RevokeSessions);
        auth.MapPost("/auth/verify/resend", ResendVerification);
        auth.MapPost("/auth/verify/view-backup-codes-challenge", BackupChallenge);
        auth.MapPost("/users/@me/mfa/codes-verification", VerifyBackupChallenge);
        auth.MapPost("/users/@me/mfa/codes", PasswordBackupCodes);
        auth.MapGet("/auth/generate-registration-tokens", GenerateRegistrationTokens);
        auth.MapGet("/users/@me/widgets", GetWidgets);
        auth.MapPut("/users/@me/widgets", PutWidgets);
        auth.MapGet("/users/@me/widgets/suggested-games", SuggestedGames);
        MapUsers(auth);
        MapRelationships(auth);
        MapLifecycle(auth);
        MapWebAuthn(api, auth);
        // Documented routes consolidated from Docs/ staging files into their owning partials.
        UserDocs.Map(app);
        UserSettingsDocs.Map(app);
        PresenceDocs.Map(app);
        RelationshipsDocs.Map(app);
    }

    private sealed class AccountError(IResult result) : Exception { internal IResult Result => result; }
    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static AccountError Field(string name, string code, string message) => new(Fields([name],code,message));
    private static IResult Fields(string[] names, string code, string message) => Results.Json(new {
        code = 50035, message = "Invalid Form Body", errors = names.ToDictionary(n => n, _ => new { _errors = new[] { new { code, message } } })
    }, statusCode: 400);
    private static IResult InvalidLogin() => Fields(["login", "password"],"INVALID_LOGIN","Login or password is invalid.");
    private static AccountError Unavailable(string feature) => new(Error(503, 0, feature + " is unavailable on this server."));
    private static SpacebarSessions.Identity Me(HttpContext http) => (SpacebarSessions.Identity)http.Items[typeof(SpacebarSessions.Identity)]!;
    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();
    private static string? Fingerprint(HttpContext http) => SpacebarSessions.RequestFingerprint(http);
    // Nullable on purpose: a bodyless JSON request binds a JsonElement body parameter to null
    // (RequestDelegateFactory), and the non-nullable unboxing was a 500 before the handler ran.
    private static void Object(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object }) throw Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
    }
    private static string? Text(JsonElement? body, string key, int max = 256, bool required = false)
    {
        Object(body);
        if (body is not JsonElement json || !json.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            if (required) throw Field(key, "BASE_TYPE_REQUIRED", "This field is required.");
            return null;
        }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text || text.Length > max)
            throw Field(key, "BASE_TYPE_INVALID", $"Expected a string of at most {max} characters.");
        return text;
    }
    private static bool Flag(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Field(name,"BASE_TYPE_INVALID","Expected a boolean.");
        return value.GetBoolean();
    }
    private static string Username(string text, int maximum)
    {
        var name = text.Trim();
        if (name.Length < 2 || name.Length > maximum || name.Any(char.IsControl) || name.All(char.IsWhiteSpace))
            throw Field("username", "BASE_TYPE_BAD_LENGTH", $"Username must be between 2 and {maximum} characters and contain no control characters.");
        return name;
    }
    private static string Email(string text)
    {
        var email = text.Trim();
        if (!MailAddress.TryCreate(email, out var address) || !string.Equals(address.Address, email, StringComparison.Ordinal) || !email.Contains('@'))
            throw Field("email", "INVALID_EMAIL", "Invalid email address.");
        return email;
    }
    private static void ValidatePassword(string password, int minimum, string field)
    {
        if (password.Length < minimum) throw Field(field,"PASSWORD_REQUIREMENTS_MIN_LENGTH",$"Password must contain at least {minimum} characters.");
        if (Encoding.UTF8.GetByteCount(password) > 72 || password.Contains('\0')) throw Field(field,"BASE_TYPE_BAD_LENGTH","Password must fit in 72 UTF-8 bytes and contain no NUL.");
    }
    private static readonly Lazy<string> DummyHash = new(() => BCrypt.Net.BCrypt.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),12));
    private static bool Matches(string? supplied, string? hash)
    {
        if (string.IsNullOrEmpty(supplied) || supplied.Contains('\0') || Encoding.UTF8.GetByteCount(supplied) > 72) return false;
        return BCrypt.Net.BCrypt.Verify(supplied, hash ?? DummyHash.Value) && hash is not null;
    }

    // users/@me/widgets (discord-oss src/api/routes/users/@me/widgets). profile_widgets is the JSON
    // array from 0017. Suggested names follow DetectableGames.suggested; only dbo.custom_games is
    // readable here (the Discord detectable catalog lives in Applications, which this slice does not own).
    private const int MaxWidgets = 12;
    private const int MaxWidgetBytes = 16 * 1024;
    private const int WidgetText = 256;
    private const int WidgetItems = 50;
    private static readonly string[] SuggestedGameNames =
        ["Minecraft", "Fortnite", "League of Legends", "VALORANT", "Roblox", "Counter-Strike 2", "Genshin Impact", "Overwatch 2", "Apex Legends", "Grand Theft Auto V"];

    private static async Task<IResult> GetWidgets(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit read on the caller's connection. A missing row falls back to the column default.
        string? stored;
        await using (var ef = EfAccountReads.Bound(db))
            stored = await EfAccountReads.ProfileWidgets(ef, Me(http).UserId, ct);
        var raw = stored ?? "[]";
        return Results.Json(new { widgets = JsonSerializer.Deserialize<JsonElement>(raw) });
    }

    private static async Task<IResult> PutWidgets(JsonElement? body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        // A bodyless call binds null/Undefined: answer the same field error as an empty object.
        var payload = body ?? JsonSerializer.SerializeToElement(new { });
        Object(payload);
        if (!payload.TryGetProperty("widgets", out var widgets) || widgets.ValueKind != JsonValueKind.Array || widgets.GetArrayLength() > MaxWidgets)
            throw Field("widgets", "BASE_TYPE_BAD_LENGTH", $"Must be between 0 and {MaxWidgets} in length.");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long userId = Me(http).UserId;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (var read = AccountSql.Command(db, "SELECT profile_widgets FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", userId)))
        {
            if (await read.ExecuteScalarAsync(ct) is string current)
            {
                using var doc = JsonDocument.Parse(current);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var item in doc.RootElement.EnumerateArray())
                        if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } kept)
                            existing.Add(kept);
            }
        }
        var next = new JsonArray();
        var applications = new HashSet<long>();
        int index = 0;
        foreach (var item in widgets.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || data.GetRawText().Length > MaxWidgetBytes)
                throw Field($"widgets.{index}.data", "BASE_TYPE_INVALID", "Invalid widget.");
            var oversized = Oversized(data, "", 0);
            if (oversized is not null)
                throw Field($"widgets.{index}.data{(oversized.Length == 0 ? "" : "." + oversized)}", "BASE_TYPE_MAX_LENGTH",
                    $"Text must be {WidgetText} or fewer in length, and lists {WidgetItems} or fewer items.");
            JsonNode stored = JsonNode.Parse(data.GetRawText())!;
            if (type.GetString() == "application")
            {
                if (!data.TryGetProperty("application_id", out var application) || application.ValueKind != JsonValueKind.String ||
                    !long.TryParse(application.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long applicationId) || applicationId <= 0)
                    throw Field($"widgets.{index}.data", "BASE_TYPE_INVALID", "Invalid widget.");
                if (!applications.Add(applicationId))
                    throw Field("widgets", "BASE_TYPE_INVALID", "Each application widget can only be added once.");
                await using var app = AccountSql.Command(db, """
                    SELECT a.owner_id, c.is_public, c.surfaces,
                      CASE WHEN EXISTS(SELECT 1 FROM dbo.application_widget_data d WHERE d.application_id=a.id AND d.user_id=@user) THEN 1 ELSE 0 END
                    FROM dbo.applications a
                    LEFT JOIN dbo.application_widget_configs c ON c.application_id=a.id
                    WHERE a.id=@app;
                    """, tx, ("app", applicationId), ("user", userId));
                await using var reader = await app.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    // An application the instance never imported cannot have a profile widget.
                    throw Field($"widgets.{index}.data", "BASE_TYPE_INVALID", "This application has no profile widget.");
                }
                else
                {
                    if (reader.IsDBNull(2) || !WidgetComplete(reader.GetString(2)))
                        throw Field($"widgets.{index}.data", "BASE_TYPE_INVALID", "This application has no profile widget.");
                    bool allowed = reader.GetInt64(0) == userId || (!reader.IsDBNull(1) && reader.GetBoolean(1)) || Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture) == 1;
                    if (!allowed) throw Field($"widgets.{index}.data", "BASE_TYPE_INVALID", "Only the application's owner can add this widget.");
                }
                stored = new JsonObject { ["type"] = "application", ["application_id"] = AccountSql.Id(applicationId) };
            }
            string? supplied = item.TryGetProperty("id", out var widgetId) && widgetId.ValueKind == JsonValueKind.String ? widgetId.GetString() : null;
            next.Add(new JsonObject { ["id"] = supplied is not null && existing.Contains(supplied) ? supplied : AccountSql.Id(snowflakes.Next()), ["data"] = stored });
            index++;
        }
        var json = next.ToJsonString();
        // Single-statement column write on the caller's connection and transaction (the row is locked above).
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.SetProfileWidgets(ef, userId, json, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { widgets = JsonSerializer.Deserialize<JsonElement>(json) });
    }

    private static bool WidgetComplete(string surfaces)
    {
        try
        {
            using var doc = JsonDocument.Parse(surfaces);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var name in new[] { "widget_top", "widget_bottom", "add_widget_preview" })
                if (!doc.RootElement.TryGetProperty(name, out var surface) || surface.ValueKind != JsonValueKind.Object) return false;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? Oversized(JsonElement value, string path, int depth)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString() is { Length: > WidgetText } ? path : null;
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return null;
        if (depth > 8) return path;
        int count = value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : value.EnumerateObject().Count();
        if (count > WidgetItems) return path;
        if (value.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var item in value.EnumerateArray())
            {
                var found = Oversized(item, path.Length == 0 ? i.ToString(CultureInfo.InvariantCulture) : path + "." + i.ToString(CultureInfo.InvariantCulture), depth + 1);
                if (found is not null) return found;
                i++;
            }
            return null;
        }
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name.Length > WidgetText) return path;
            var found = Oversized(property.Value, path.Length == 0 ? property.Name : path + "." + property.Name, depth + 1);
            if (found is not null) return found;
        }
        return null;
    }

    private static async Task<IResult> SuggestedGames(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit catalogue read, ordered by id, on the caller's connection.
        List<(long Id, string Name)> games;
        await using (var ef = EfAccountReads.Bound(db))
            games = await EfAccountReads.CustomGames(ef, ct);
        var byName = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (id, name) in games) byName.TryAdd(name, id);
        var ids = new List<string>();
        foreach (var name in SuggestedGameNames)
            if (byName.TryGetValue(name, out long id)) ids.Add(AccountSql.Id(id));
        return Results.Json(new { suggested_games = ids, suggested_wishlist_games = Array.Empty<string>() });
    }

    private sealed class Policy(IConfiguration configuration, Dictionary<string,JsonElement> rows)
    {
        internal T Get<T>(string key, T fallback)
        {
            var native = configuration.GetSection("Spacebar:" + key.Replace('_', ':'));
            if (native.Value is not null) return native.Get<T>()!;
            if (rows.TryGetValue(key, out var row) && row.ValueKind != JsonValueKind.Null) return row.Deserialize<T>()!;
            return fallback;
        }
        internal static async Task<Policy> Read(SqlConnection db, IConfiguration config, CancellationToken ct)
        {
            // The LIKE prefixes are a fixed whitelist, so the predicate is the same closed set of keys
            // evaluated after one plain read of dbo.config on the caller's connection. NULL values are
            // dropped, matching the reader's IsDBNull check.
            List<(string Key, string? Value)> entries;
            await using (var ef = EfAccountReads.Bound(db))
                entries = await ef.ConfigEntries.AsNoTracking().Select(c => new ValueTuple<string, string?>(c.Key, c.Value)).ToListAsync(ct);
            static bool Wanted(string key) =>
                key.StartsWith("register_", StringComparison.Ordinal) || key.StartsWith("login_", StringComparison.Ordinal)
                || key.StartsWith("limits_absoluteRate_register_", StringComparison.Ordinal) || key.StartsWith("limits_user_", StringComparison.Ordinal)
                || key.StartsWith("defaults_user_", StringComparison.Ordinal) || key.StartsWith("security_captcha_", StringComparison.Ordinal)
                || key.StartsWith("automod_login_", StringComparison.Ordinal)
                || key is "security_ipdataApiKey" or "security_abuseIpDbApiKey" or "security_mfaBackupCodeCount" or "security_defaultRegistrationTokenExpiration" or "passwordReset_requireCaptcha";
            var rows = new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in entries)
                if (value is not null && Wanted(key)) rows[key] = JsonSerializer.Deserialize<JsonElement>(value);
            return new(config, rows);
        }    }
}
