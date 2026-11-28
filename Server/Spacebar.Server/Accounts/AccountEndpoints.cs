// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapAccounts(this WebApplication app)
    {
        app.Use(SpacebarSessions.CaptureOrigin);
        app.MapGet("/reset-password", PasswordResetForm);
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });
        api.MapPost("/auth/register", Register);
        api.MapPost("/auth/login", Login);
        api.MapPost("/auth/mfa/totp", CompleteTotp);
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
            return Results.Json(new { id = AccountSql.Id(me.UserId), device_id = me.DeviceId, flags = me.Flags, rights = me.Rights, logged_in_since = me.IssuedAt });
        });
        auth.MapGet("/auth/sessions", ListSessions);
        auth.MapPost("/auth/logout", Logout);
        auth.MapPost("/auth/sessions/logout", RevokeSessions);
        auth.MapPost("/auth/verify/resend", ResendVerification);
        auth.MapPost("/auth/verify/view-backup-codes-challenge", BackupChallenge);
        auth.MapPost("/users/@me/mfa/codes-verification", VerifyBackupChallenge);
        auth.MapPost("/users/@me/mfa/codes", PasswordBackupCodes);
        auth.MapGet("/auth/generate-registration-tokens", GenerateRegistrationTokens);
        MapUsers(auth);
        MapRelationships(auth);
        MapLifecycle(auth);
        MapWebAuthn(api, auth);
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
    private static void Object(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw Field("body", "BASE_TYPE_INVALID", "Expected a JSON object.");
    }
    private static string? Text(JsonElement body, string key, int max = 256, bool required = false)
    {
        Object(body);
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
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
            await using var cmd = AccountSql.Command(db, """
                SELECT [key],[value] FROM dbo.config WHERE [key] LIKE N'register[_]%' OR [key] LIKE N'login[_]%'
                  OR [key] LIKE N'limits[_]absoluteRate[_]register[_]%' OR [key] LIKE N'limits[_]user[_]%'
                  OR [key] LIKE N'defaults[_]user[_]%' OR [key] LIKE N'security[_]captcha[_]%'
                  OR [key] IN (N'security_ipdataApiKey',N'security_mfaBackupCodeCount',N'security_defaultRegistrationTokenExpiration',N'passwordReset_requireCaptcha');
                """);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(1)) rows[reader.GetString(0)] = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
            return new(config, rows);
        }
    }
}
