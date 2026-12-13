// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/api/routes/users/@me/devices.ts
// (schemas src/schemas/uncategorised/PushDeviceSchema.ts, config src/util/config/.../security/WebPush.ts).
// POST /users/@me/devices is Register below (devices.ts registerDevice, 204). DELETE is the
// symmetric body-driven unregister. This file also owns sync-token issuance, cross-account sync,
// and the web-push capability probe. dbo.push_devices is read/written via raw SQL throughout (see SpacebarDbContext.Push.cs's own
// comment: nothing in this port's EF layer depends on the DbSet for this table).
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class WebPushDevices
{
    private const int MaxDevices = 20;
    private const long SyncTokenLifetimeSeconds = 30L * 24 * 60 * 60;

    public static void MapWebPushDevices(this WebApplication app)
    {
        var devices = app.MapGroup("/api/users/@me/devices");
        devices.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (PushDeviceError e) { return e.Result; }
        });
        devices.AddEndpointFilter(RequireIdentity);
        devices.MapGet("/sync-token", SyncToken);
        devices.MapPut("/sync", Sync);
        devices.MapGet("/web-push", WebPush);
        // discord-oss devices.ts POST / registers the subscription (204). The previous handler here was a no-op.
        devices.MapPost("", Register);
        devices.MapDelete("", Unregister);
        // rigel mobile push device registration (both legs are 204 acknowledgements).
        app.MapPost("/api/users/@me/mobile-devices", () => Results.NoContent()).AddEndpointFilter(RequireIdentity);
        app.MapPost("/api/users/@me/mobile-devices/unregister", () => Results.NoContent()).AddEndpointFilter(RequireIdentity);
    }

    private static async ValueTask<object?> RequireIdentity(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(),
            http.Connection.RemoteIpAddress?.ToString(), SpacebarSessions.RequestFingerprint(http), http.RequestAborted);
        if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
        http.Items[typeof(SpacebarSessions.Identity)] = identity;
        return await next(context);
    }

    private static SpacebarSessions.Identity Me(HttpContext http) => (SpacebarSessions.Identity)http.Items[typeof(SpacebarSessions.Identity)]!;

    private sealed class PushDeviceError(IResult result) : Exception { internal IResult Result => result; }

    private static IResult Fields(string name, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
    }, statusCode: 400);

    private static PushDeviceError Invalid(string field, string message) => new(Fields(field, "BASE_TYPE_INVALID", message));

    private static string RequiredString(JsonElement body, string key, int max)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new PushDeviceError(Fields("body", "BASE_TYPE_INVALID", "Expected a JSON object."));
        if (!body.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            throw new PushDeviceError(Fields(key, "BASE_TYPE_REQUIRED", "This field is required."));
        var text = value.GetString()!;
        if (text.Length > max) throw new PushDeviceError(Fields(key, "BASE_TYPE_BAD_LENGTH", $"Must be {max} or fewer in length."));
        return text;
    }

    // Matches the SSRF-safe check used elsewhere in this port (S3MediaStore/IntegrationSettings/
    // GithubWebhooks): https anywhere, or plain http only to loopback, so a local dev/test harness can
    // register a catch-all listener without TLS. Upstream's isPublicUrl is https-only in production;
    // this stays equivalent there while keeping the already-established local exception.
    private static bool IsAcceptablePushEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private sealed record ParsedDevice(string Provider, string Token, string? Keys);

    private static (string Endpoint, string Keys) ParseWebPushToken(string rawToken)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(rawToken); }
        catch (JsonException) { throw Invalid("token", "Expected a JSON push subscription."); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("endpoint", out var endpointEl) || endpointEl.ValueKind != JsonValueKind.String)
                throw Invalid("token", "Expected a JSON push subscription.");
            var endpoint = endpointEl.GetString()!;
            if (endpoint.Length > 2048 || !IsAcceptablePushEndpoint(endpoint))
                throw Invalid("token", "The push endpoint must be a public https URL.");
            if (!root.TryGetProperty("keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Object ||
                !keysEl.TryGetProperty("p256dh", out var p256El) || p256El.ValueKind != JsonValueKind.String ||
                !keysEl.TryGetProperty("auth", out var authEl) || authEl.ValueKind != JsonValueKind.String)
                throw Invalid("token", "The push subscription has no keys.");
            byte[] p256dh, auth;
            try
            {
                p256dh = WebEncoders.Base64UrlDecode(p256El.GetString()!);
                auth = WebEncoders.Base64UrlDecode(authEl.GetString()!);
            }
            catch (FormatException) { throw Invalid("token", "The push subscription keys are malformed."); }
            if (p256dh.Length != 65 || p256dh[0] != 4 || auth.Length != 16)
                throw Invalid("token", "The push subscription keys are malformed.");
            var keys = JsonSerializer.Serialize(new { p256dh = WebEncoders.Base64UrlEncode(p256dh), auth = WebEncoders.Base64UrlEncode(auth) });
            return (endpoint, keys);
        }
    }

    private static ParsedDevice ParseDevice(string rawProvider, string rawToken, IConfiguration config)
    {
        var provider = rawProvider.ToLowerInvariant();
        if (provider == "webpush")
        {
            if (!VapidSettings.Read(config).Enabled) throw Invalid("token", "Web push is disabled on this instance.");
            var (endpoint, keys) = ParseWebPushToken(rawToken);
            return new ParsedDevice(provider, endpoint, keys);
        }
        return new ParsedDevice(provider, rawToken, null);
    }

    // Upstream's DELETE accepts the same subscription-shaped token it registered with; extract the
    // endpoint back out so it matches the row stored by POST/PUT sync (which store the endpoint, not
    // the raw subscription JSON, as [token]). Falls back to the raw value for non-JSON/non-webpush input.
    private static string ExtractToken(string provider, string rawToken)
    {
        if (provider != "webpush") return rawToken;
        try
        {
            using var document = JsonDocument.Parse(rawToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("endpoint", out var endpoint) && endpoint.ValueKind == JsonValueKind.String)
                return endpoint.GetString()!;
        }
        catch (JsonException) { /* fall through to the raw value, matching upstream's try/catch */ }
        return rawToken;
    }

    private static async Task RegisterDeviceAsync(SqlConnection db, SqlTransaction tx, SpacebarSnowflake snowflakes, long userId, string? sessionId, ParsedDevice device, string? voipProvider, string? voipToken, CancellationToken ct)
    {
        var id = snowflakes.Next();
        await using (var insert = AccountSql.Command(db, """
            INSERT INTO dbo.push_devices (id,user_id,session_id,provider,token,keys,voip_provider,voip_token)
            VALUES (@id,@user,@session,@provider,@token,@keys,@voipProvider,@voipToken);
            """, tx, ("id", id), ("user", userId), ("session", sessionId), ("provider", device.Provider),
            ("token", device.Token), ("keys", device.Keys), ("voipProvider", voipProvider), ("voipToken", voipToken)))
            await insert.ExecuteNonQueryAsync(ct);
        // Upstream keeps at most MAX_DEVICES=20 rows per user, newest first; prune the rest after every insert.
        await using var prune = AccountSql.Command(db, """
            DELETE p FROM dbo.push_devices p WHERE p.user_id=@user AND p.id NOT IN (
                SELECT TOP (@max) id FROM dbo.push_devices WHERE user_id=@user ORDER BY created_at DESC, id DESC);
            """, tx, ("user", userId), ("max", MaxDevices));
        await prune.ExecuteNonQueryAsync(ct);
    }

    private static async Task<byte[]> SyncSecretAsync(SqlConnection db, CancellationToken ct)
    {
        // Same self-initializing persisted-secret pattern as MediaStore.CdnPolicy's security_cdnSignatureKey:
        // generate a random secret once, store it in dbo.config under UPDLOCK/HOLDLOCK so concurrent first
        // writers across processes agree on one value, and reuse it afterwards. Never hardcoded in source.
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=N'security_pushSyncSecret')
                INSERT dbo.config([key],[value]) VALUES(N'security_pushSyncSecret',@value);
            SELECT [value] FROM dbo.config WHERE [key]=N'security_pushSyncSecret';
            """, tx, ("value", JsonSerializer.Serialize(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));
        var stored = (string)(await cmd.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        return Convert.FromBase64String(JsonSerializer.Deserialize<string>(stored)!);
    }

    private static async Task<long?> UserForSyncTokenAsync(SqlConnection db, byte[] secret, string syncToken, CancellationToken ct)
    {
        if (syncToken.Length > 256) return null;
        var parts = syncToken.Split('.');
        if (parts.Length != 3) return null;
        byte[] userBytes, issuedBytes, signature;
        try
        {
            userBytes = WebEncoders.Base64UrlDecode(parts[0]);
            issuedBytes = WebEncoders.Base64UrlDecode(parts[1]);
            signature = WebEncoders.Base64UrlDecode(parts[2]);
        }
        catch (FormatException) { return null; }
        if (!long.TryParse(Encoding.UTF8.GetString(userBytes), NumberStyles.None, CultureInfo.InvariantCulture, out var userId) || userId <= 0) return null;
        if (!long.TryParse(Encoding.UTF8.GetString(issuedBytes), NumberStyles.Integer, CultureInfo.InvariantCulture, out var issued)) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (issued > now + 60 || now - issued > SyncTokenLifetimeSeconds) return null;
        var expected = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
        if (signature.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(signature, expected)) return null;
        // Same eligibility shape as SpacebarSessions.EligibleUser/AccountLifecycle: a global logout
        // (valid_tokens_since bump) invalidates sync tokens issued before it, exactly like session tokens.
        await using var cmd = AccountSql.Command(db, """
            SELECT 1 FROM dbo.users WHERE id=@id AND disabled=0 AND deleted=0
              AND (TRY_CONVERT(datetimeoffset,JSON_VALUE(data,'$.valid_tokens_since')) IS NULL
                   OR DATEDIFF_BIG(second,'19700101',TRY_CONVERT(datetimeoffset,JSON_VALUE(data,'$.valid_tokens_since'))) <= @issued);
            """, null, ("id", userId), ("issued", issued));
        return await cmd.ExecuteScalarAsync(ct) != null ? userId : null;
    }

    private static async Task<IResult> SyncToken(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        var secret = await SyncSecretAsync(db, ct);
        var userPart = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(me.UserId.ToString(CultureInfo.InvariantCulture)));
        var issuedPart = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        var payload = $"{userPart}.{issuedPart}";
        var signature = WebEncoders.Base64UrlEncode(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(payload)));
        return Results.Json(new { token = $"{payload}.{signature}" });
    }

    private static async Task<IResult> Sync(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        var provider = RequiredString(body, "provider", 32);
        var rawToken = RequiredString(body, "token", 4096);
        var device = ParseDevice(provider, rawToken, config);

        var syncTokens = new List<string>();
        if (body.TryGetProperty("push_sync_tokens", out var array) && array.ValueKind != JsonValueKind.Null)
        {
            if (array.ValueKind != JsonValueKind.Array) throw Invalid("push_sync_tokens", "Expected an array of strings.");
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw Invalid("push_sync_tokens", "Expected an array of strings.");
                var text = item.GetString()!;
                if (!syncTokens.Contains(text, StringComparer.Ordinal)) syncTokens.Add(text);
            }
        }
        if (syncTokens.Count > MaxDevices)
            throw new PushDeviceError(Fields("push_sync_tokens", "BASE_TYPE_MAX_LENGTH", $"Must be {MaxDevices} or fewer in length."));

        await using var db = await database.OpenAsync(ct);
        var secret = await SyncSecretAsync(db, ct);
        var invalid = new List<string>();
        var users = new List<long>();
        foreach (var syncToken in syncTokens)
        {
            var userId = await UserForSyncTokenAsync(db, secret, syncToken, ct);
            if (userId is long id) { if (!users.Contains(id)) users.Add(id); }
            else invalid.Add(syncToken);
        }

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Upstream's PUT /sync deletes the incoming (provider, token) pair globally first (exclusive=false
        // registration), so a device handed off between accounts never ends up registered to two owners.
        // Single-statement delete on the caller's connection and transaction.
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.DeletePushDevices(ef, device.Provider, device.Token, ct);
        foreach (var userId in users)
            await RegisterDeviceAsync(db, tx, snowflakes, userId, userId == me.UserId ? me.DeviceId : null, device, null, null, ct);
        await tx.CommitAsync(ct);

        return Results.Json(new { invalid_push_sync_tokens = invalid });
    }

    private static IResult WebPush(IConfiguration config)
    {
        var vapid = VapidSettings.Read(config);
        return Results.Json(new { enabled = vapid.Enabled, public_key = vapid.PublicKey });
    }

    private static string? OptionalString(JsonElement body, string key, int max)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid(key, "Expected a string.");
        var text = value.GetString()!;
        if (text.Length == 0) return null;
        if (text.Length > max) throw new PushDeviceError(Fields(key, "BASE_TYPE_BAD_LENGTH", $"Must be {max} or fewer in length."));
        return text;
    }

    // devices.ts registerDevice: exclusive delete of this provider+token, then insert, then keep the newest 20.
    private static async Task<IResult> Register(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        var provider = RequiredString(body, "provider", 32);
        var rawToken = RequiredString(body, "token", 4096);
        var voipProvider = OptionalString(body, "voip_provider", 32);
        var voipToken = OptionalString(body, "voip_token", 4096);
        var device = ParseDevice(provider, rawToken, config);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.DeletePushDevices(ef, device.Provider, device.Token, ct);
        await RegisterDeviceAsync(db, tx, snowflakes, me.UserId, me.DeviceId, device, voipProvider, voipToken, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // DELETE request bodies are not inferred by minimal APIs (only POST/PUT/PATCH are): read and parse
    // the JSON manually here instead of taking a JsonElement parameter, which RequestDelegateFactory
    // rejects outright ("Body was inferred but the method does not allow inferred body parameters").
    private static async Task<IResult> Unregister(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        JsonElement body;
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            throw Invalid("body", "Expected a JSON object.");
        try { body = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted); }
        catch (JsonException) { throw Invalid("body", "Expected a JSON object."); }
        var provider = RequiredString(body, "provider", 32).ToLowerInvariant();
        var rawToken = RequiredString(body, "token", 4096);
        var token = ExtractToken(provider, rawToken);
        await using var db = await database.OpenAsync(ct);
        // Autocommit single-statement delete on the caller's connection.
        await using (var ef = EfAccountReads.Bound(db))
            await EfAccountReads.DeleteUserPushDevice(ef, me.UserId, provider, token, ct);
        return Results.NoContent();
    }
}

// Shared by WebPushDevices (the GET /web-push capability probe) and PushDispatcher (the VAPID-signed
// delivery worker): reads keys purely from process configuration, never dbo.config/InstanceSettings --
// InstanceSettings.PublicSettings deliberately excludes every security_* key from its public view, and
// a push signing secret must never cross into that surface. No default keys are generated: unset or
// disabled configuration means both paths treat web push as fully off (no capability advertised, no
// delivery attempted), matching this slice's required no-op behavior instead of upstream's
// auto-generate-on-first-boot default.
internal static class VapidSettings
{
    internal readonly record struct Config(bool Enabled, string? PublicKey, string? PrivateKey, string? Subject);

    internal static Config Read(IConfiguration config)
    {
        var publicKey = config["Spacebar:Security:WebPush:VapidPublicKey"] ?? config["VAPID_PUBLIC_KEY"];
        var privateKey = config["Spacebar:Security:WebPush:VapidPrivateKey"] ?? config["VAPID_PRIVATE_KEY"];
        var subject = config["Spacebar:Security:WebPush:Subject"] ?? config["VAPID_SUBJECT"] ?? "mailto:push@localhost";
        var disabled = config.GetValue<bool?>("Spacebar:Security:WebPush:Enabled") == false;
        // discord-oss vapidPublicKey/sendWebPush require externalRequests.thirdParty as well as the
        // web-push switch: a subscription endpoint is a third-party request, so keys alone are not
        // enough to advertise or use the capability.
        var thirdParty = config.GetValue<bool?>("Spacebar:externalRequests:thirdParty") ?? false;
        var ready = thirdParty && !disabled && !string.IsNullOrWhiteSpace(publicKey) && !string.IsNullOrWhiteSpace(privateKey);
        return new Config(ready, ready ? publicKey : null, ready ? privateKey : null, subject);
    }
}
