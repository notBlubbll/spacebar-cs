// SPDX-License-Identifier: AGPL-3.0-or-later
// E2EE (DAVE Protocol) endpoints for end-to-end encrypted DMs.
// Ported from discord-oss/src/api/routes/users/@me/e2ee and /e2ee.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

/// <summary>
/// End-to-end encryption (E2EE) endpoints implementing the DAVE protocol.
/// Routes:
///   POST /api/users/@me/e2ee/devices — Register device with Ed25519 public key
///   GET  /api/users/@me/e2ee/devices — List user's devices
///   DELETE /api/users/@me/e2ee/devices/{device_id} — Remove a device
///   PUT  /api/users/@me/e2ee/devices/{device_id}/prekey — Update prekey
///   PUT  /api/users/@me/e2ee/identity — Create/rotate identity key
///   GET  /api/users/@me/e2ee — Get E2EE state
///   POST /api/users/@me/e2ee/password — Verify password for E2EE operations
///   POST /api/users/@me/e2ee/reset — Reset E2EE (new identity, revoke all devices)
///   PUT  /api/users/@me/e2ee/backup — Store Argon2id-encrypted key backup
///   GET  /api/users/@me/e2ee/backup — Retrieve backup
///   PATCH /api/users/@me/e2ee/backup — Update backup secret
///   PUT  /api/users/@me/e2ee/backup/trust — Update trusted devices list
///   GET  /api/users/@me/e2ee/backup/escrow — Get recovery status
///   PUT  /api/users/@me/e2ee/backup/escrow — Upload recovery secret
///   POST /api/users/@me/e2ee/backup/escrow/recover — Password recovery flow
///   POST /api/users/@me/e2ee/link — Device link protocol messages
///   POST /api/e2ee/keys/query — Fetch prekeys for recipients
///   POST /api/e2ee/embeds — Proxy link previews for encrypted chats
///   POST /api/e2ee/soundmoji — Resolve soundmoji ids for encrypted chats
///   GET  /api/channels/{channelId}/e2ee — Per-channel encryption state
///   PUT  /api/channels/{channelId}/e2ee — Enable/disable per-channel encryption
///   POST /api/users/@me/e2ee/backup/keys — Upload per-message encrypted key backups
///   POST /api/users/@me/e2ee/backup/keys/query — Fetch per-message encrypted key backups
/// </summary>
public static class E2eeEndpoints
{
    private const string E2EE_ALGORITHM = "x25519-hpke-aes256gcm-ed25519";
    private const string E2EE_FALLBACK_CONTENT = "🔒 Encrypted message";
    private const int MAX_ENVELOPE_DEVICES = 100;
    private const int MAX_ENVELOPE_BYTES = 65536;

    public static void MapE2ee(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (E2eeError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });

        // Authenticated endpoints
        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) => {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(
                http.Request.Headers.Authorization.ToString(),
                http.Connection.RemoteIpAddress?.ToString(),
                SpacebarSessions.RequestFingerprint(http),
                http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items["E2eeUserId"] = identity.UserId;
            http.Items["E2eeSessionId"] = identity.DeviceId;
            return await next(context);
        });

        // Device management
        auth.MapGet("/users/@me/e2ee/devices", (Delegate)ListDevices);
        auth.MapPost("/users/@me/e2ee/devices", (Delegate)RegisterDevice);
        auth.MapDelete("/users/@me/e2ee/devices/{deviceId}", (Delegate)RemoveDevice);
        auth.MapPut("/users/@me/e2ee/devices/{deviceId}/prekey", (Delegate)UpdatePrekey);

        // Identity management
        auth.MapPut("/users/@me/e2ee/identity", (Delegate)UpdateIdentity);
        auth.MapGet("/users/@me/e2ee", (Delegate)GetE2eeState);
        auth.MapPost("/users/@me/e2ee/password", (Delegate)VerifyPassword);
        auth.MapPost("/users/@me/e2ee/reset", (Delegate)ResetE2ee);

        // Backup management
        auth.MapGet("/users/@me/e2ee/backup", (Delegate)GetBackup);
        auth.MapPut("/users/@me/e2ee/backup", (Delegate)CreateBackup);
        auth.MapPatch("/users/@me/e2ee/backup", (Delegate)UpdateBackupSecret);
        auth.MapPut("/users/@me/e2ee/backup/trust", (Delegate)UpdateTrust);

        // Recovery (escrow)
        auth.MapGet("/users/@me/e2ee/backup/escrow", (Delegate)GetRecoveryStatus);
        auth.MapPut("/users/@me/e2ee/backup/escrow", (Delegate)UploadRecoverySecret);
        auth.MapPost("/users/@me/e2ee/backup/escrow/recover", (Delegate)RecoverWithPassword);

        // Device linking
        auth.MapPost("/users/@me/e2ee/link", (Delegate)DeviceLink);

        // Key queries (for fetching recipient prekeys)
        auth.MapPost("/e2ee/keys/query", (Delegate)QueryKeys);

        // Link previews for encrypted chats
        auth.MapPost("/e2ee/embeds", (Delegate)GetEncryptedEmbeds);

        // Soundmoji resolution for encrypted chats (server can't see message content)
        auth.MapPost("/e2ee/soundmoji", (Delegate)ResolveSoundmoji);

        // Per-channel encryption state (DM/group DM "private by default")
        auth.MapGet("/channels/{channelId}/e2ee", (Delegate)GetChannelE2ee);
        auth.MapPut("/channels/{channelId}/e2ee", (Delegate)UpdateChannelE2ee);

        // Per-message encrypted key backup pool (restores old message keys after re-login)
        auth.MapPost("/users/@me/e2ee/backup/keys", (Delegate)UploadBackupKeys);
        auth.MapPost("/users/@me/e2ee/backup/keys/query", (Delegate)QueryBackupKeys);
    }

    // ========================================================================
    // Error Helpers
    // ========================================================================

    private sealed class E2eeError(IResult result) : Exception { internal IResult Result => result; }
    private static IResult Error(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static E2eeError DeviceMismatch() => new(Error(409, 90001, "E2EE_DEVICE_MISMATCH"));
    private static E2eeError Required() => new(Error(400, 90002, "E2EE_REQUIRED"));
    private static E2eeError InvalidEnvelope() => new(Error(400, 90003, "E2EE_INVALID_ENVELOPE"));
    private static E2eeError Unsupported() => new(Error(400, 90004, "E2EE_UNSUPPORTED"));
    private static E2eeError NotEnabled() => new(Error(400, 90005, "E2EE_NOT_ENABLED"));
    private static E2eeError UnknownDevice() => new(Error(403, 90006, "E2EE_UNKNOWN_DEVICE"));
    private static E2eeError RecipientNoDevices() => new(Error(400, 90007, "E2EE_RECIPIENT_NO_DEVICES"));
    private static E2eeError IdentityExists() => new(Error(409, 90008, "E2EE_IDENTITY_EXISTS"));
    private static E2eeError InvalidSignature() => new(Error(400, 90009, "E2EE_INVALID_SIGNATURE"));
    private static E2eeError NoIdentity() => new(Error(400, 90010, "E2EE_NO_IDENTITY"));
    private static E2eeError CannotDisable() => new(Error(400, 90011, "E2EE_CANNOT_DISABLE"));
    private static E2eeError BackupConflict() => new(Error(409, 90012, "E2EE_BACKUP_CONFLICT"));
    private static E2eeError NoBackup() => new(Error(404, 90013, "E2EE_NO_BACKUP"));
    private static E2eeError InvalidBackup() => new(Error(400, 90014, "E2EE_INVALID_BACKUP"));
    private static E2eeError InvalidLink() => new(Error(400, 90015, "E2EE_INVALID_LINK"));
    private static E2eeError PasswordMismatch() => new(Error(400, 50018, "PASSWORD_DOES_NOT_MATCH"));

    // ========================================================================
    // Helpers
    // ========================================================================

    private static long UserId(HttpContext http) => (long)http.Items["E2eeUserId"]!;
    private static string? SessionId(HttpContext http) => http.Items["E2eeSessionId"] as string;
    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static byte[]? DecodeKey(string? value, int length)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));
            return bytes.Length == length ? bytes : null;
        }
        catch { return null; }
    }

    private static string ComputeDeviceId(string signingKey)
    {
        var bytes = DecodeKey(signingKey, 32);
        if (bytes == null) return "";
        return Convert.ToBase64String(SHA256.HashData(bytes)[..16])
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string DeviceMessage(long userId, string deviceId, string signingKey) =>
        $"fosscord-e2ee/v1/device\n{Id(userId)}\n{deviceId}\n{signingKey}";

    private static string PrekeyMessage(string deviceId, int prekeyId, string publicKey) =>
        $"fosscord-e2ee/v1/prekey\n{deviceId}\n{prekeyId}\n{publicKey}";

    private static string RotationMessage(long userId, string previousKey, string nextKey) =>
        $"fosscord-e2ee/v1/identity-rotate\n{Id(userId)}\n{previousKey}\n{nextKey}";

    private static string BackupKeyMessage(long userId, string publicKey) =>
        $"fosscord-e2ee/v1/backup-key\n{Id(userId)}\n{publicKey}";

    private static bool VerifyEd25519(string publicKey, string message, string signature)
    {
        var pubBytes = DecodeKey(publicKey, 32);
        var sigBytes = DecodeKey(signature, 64);
        if (pubBytes == null || sigBytes == null) return false;
        try
        {
            using var ed = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.CreateFromFriendlyName("Ed25519"),
                Q = new ECPoint { X = pubBytes }
            });
            return ed.VerifyData(Encoding.UTF8.GetBytes(message), sigBytes, HashAlgorithmName.SHA512);
        }
        catch
        {
            // Ed25519 may not be fully supported on all platforms; fallback
            return false;
        }
    }

    private static async Task<SqlConnection> OpenDb(HttpContext http)
    {
        return await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
    }

    // e2ee.ts e2eeUserKeys: publish the backup key only when it was sealed to the current identity.
    private static async Task<object?> BackupPublicKey(SqlConnection db, long userId, string? identityKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(identityKey)) return null;
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT backup_public_key, backup_key_signature FROM dbo.e2ee_backups WHERE user_id=@userId AND identity_key=@key";
        cmd.Parameters.AddWithValue("@userId", userId);
        cmd.Parameters.AddWithValue("@key", identityKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new { public_key = reader.GetString(0), signature = reader.GetString(1) };
    }

    // ========================================================================
    // Device Endpoints
    // ========================================================================

    private static async Task<IResult> ListDevices(HttpContext http)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);
        var devices = new List<object>();

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.name, d.signing_key, d.identity_signature, d.status,
                   d.prekey_id, d.prekey_public, d.prekey_signature, d.created_at,
                   d.session_id, s.last_seen, s.client_info
            FROM dbo.e2ee_devices d
            LEFT JOIN dbo.sessions s ON s.session_id = d.session_id AND s.user_id = @userId
            WHERE d.user_id = @userId
            ORDER BY d.created_at ASC
        """;
        cmd.Parameters.AddWithValue("@userId", userId);

        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        while (await reader.ReadAsync(http.RequestAborted))
        {
            var sessionId = reader.IsDBNull(9) ? null : reader.GetString(9);
            var lastSeen = reader.IsDBNull(10) ? (DateTime?)null : reader.GetDateTime(10);
            var clientInfo = reader.IsDBNull(11) ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(11));

            devices.Add(new
            {
                device_id = reader.GetString(0),
                name = reader.IsDBNull(1) ? null : reader.GetString(1),
                signing_key = reader.GetString(2),
                identity_signature = reader.IsDBNull(3) ? null : reader.GetString(3),
                status = reader.GetString(4),
                prekey = new
                {
                    id = reader.GetInt32(5),
                    public_key = reader.GetString(6),
                    signature = reader.GetString(7)
                },
                created_at = reader.GetDateTime(8).ToString("O"),
                session = sessionId == null ? null : new
                {
                    signed_in = lastSeen.HasValue,
                    last_seen = lastSeen?.ToString("O"),
                    os = clientInfo?.TryGetProperty("os", out var os) == true ? os.GetString() : null,
                    browser = clientInfo?.TryGetProperty("browser", out var browser) == true ? browser.GetString() : null
                }
            });
        }
        await reader.CloseAsync();

        // Also get identity
        await using var idCmd = db.CreateCommand();
        idCmd.CommandText = "SELECT public_key, previous_key, rotation_signature, created_at FROM dbo.e2ee_identities WHERE user_id = @userId";
        idCmd.Parameters.AddWithValue("@userId", userId);

        string? identityKey = null, previousKey = null, rotationSig = null;
        DateTime? identityCreated = null;

        await using var idReader = await idCmd.ExecuteReaderAsync(http.RequestAborted);
        if (await idReader.ReadAsync(http.RequestAborted))
        {
            identityKey = idReader.GetString(0);
            previousKey = idReader.IsDBNull(1) ? null : idReader.GetString(1);
            rotationSig = idReader.IsDBNull(2) ? null : idReader.GetString(2);
            identityCreated = idReader.GetDateTime(3);
        }
        await idReader.CloseAsync();

        var backupKey = await BackupPublicKey(db, userId, identityKey, http.RequestAborted);
        return Results.Json(new
        {
            identity_key = identityKey,
            identity_created_at = identityCreated?.ToString("O"),
            previous_identity = previousKey != null && rotationSig != null ? new { public_key = previousKey, signature = rotationSig } : null,
            backup_key = backupKey,
            devices
        });
    }

    private static async Task<IResult> RegisterDevice(HttpContext http)
    {
        var userId = UserId(http);
        var sessionId = SessionId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var deviceId = body.TryGetProperty("device_id", out var did) ? did.GetString() : null;
        var signingKey = body.TryGetProperty("signing_key", out var sk) ? sk.GetString() : null;
        var identitySig = body.TryGetProperty("identity_signature", out var isig) ? isig.GetString() : null;
        var name = body.TryGetProperty("name", out var n) ? n.GetString()?.Substring(0, Math.Min(n.GetString()?.Length ?? 0, 64)) : null;

        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(signingKey))
            throw InvalidSignature();

        if (DecodeKey(signingKey, 32) == null || ComputeDeviceId(signingKey) != deviceId)
            throw InvalidSignature();

        // Parse and validate prekey
        if (!body.TryGetProperty("prekey", out var prekeyObj))
            throw InvalidSignature();

        var prekeyId = prekeyObj.TryGetProperty("id", out var pid) ? pid.GetInt32() : -1;
        var prekeyPublic = prekeyObj.TryGetProperty("public_key", out var ppk) ? ppk.GetString() : null;
        var prekeySig = prekeyObj.TryGetProperty("signature", out var psig) ? psig.GetString() : null;

        if (prekeyId < 0 || DecodeKey(prekeyPublic, 32) == null || DecodeKey(prekeySig, 64) == null)
            throw InvalidSignature();

        if (!VerifyEd25519(signingKey, PrekeyMessage(deviceId, prekeyId, prekeyPublic!), prekeySig!))
            throw InvalidSignature();

        await using var db = await OpenDb(http);

        // Check identity exists
        await using var idCmd = db.CreateCommand();
        idCmd.CommandText = "SELECT public_key FROM dbo.e2ee_identities WHERE user_id = @userId";
        idCmd.Parameters.AddWithValue("@userId", userId);
        var identityKey = await idCmd.ExecuteScalarAsync(http.RequestAborted) as string;

        if (identityKey == null)
            throw NoIdentity();

        // Verify identity signature if provided
        bool signed = false;
        if (!string.IsNullOrEmpty(identitySig))
        {
            signed = VerifyEd25519(identityKey, DeviceMessage(userId, deviceId, signingKey), identitySig);
            if (!signed) throw InvalidSignature();
        }

        var now = DateTime.UtcNow;
        var status = signed ? "active" : "pending";

        // Check if device exists
        await using var checkCmd = db.CreateCommand();
        checkCmd.CommandText = "SELECT id, user_id, status FROM dbo.e2ee_devices WHERE id = @deviceId";
        checkCmd.Parameters.AddWithValue("@deviceId", deviceId);

        string? existingStatus = null;
        long? existingUserId = null;

        await using (var reader = await checkCmd.ExecuteReaderAsync(http.RequestAborted))
        {
            if (await reader.ReadAsync(http.RequestAborted))
            {
                existingUserId = reader.GetInt64(1);
                existingStatus = reader.GetString(2);
            }
        }

        if (existingUserId != null)
        {
            if (existingUserId != userId || existingStatus == "revoked")
                throw UnknownDevice();

            // Update existing device
            await using var updateCmd = db.CreateCommand();
            updateCmd.CommandText = """
                UPDATE dbo.e2ee_devices
                SET identity_signature = @identitySig, status = @status, name = @name,
                    prekey_id = @prekeyId, prekey_public = @prekeyPublic, prekey_signature = @prekeySig,
                    prekey_updated_at = @now, session_id = @sessionId
                WHERE id = @deviceId AND user_id = @userId
            """;
            updateCmd.Parameters.AddWithValue("@deviceId", deviceId);
            updateCmd.Parameters.AddWithValue("@userId", userId);
            updateCmd.Parameters.AddWithValue("@identitySig", (object?)identitySig ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@status", status);
            updateCmd.Parameters.AddWithValue("@name", (object?)name ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@prekeyId", prekeyId);
            updateCmd.Parameters.AddWithValue("@prekeyPublic", prekeyPublic!);
            updateCmd.Parameters.AddWithValue("@prekeySig", prekeySig!);
            updateCmd.Parameters.AddWithValue("@now", now);
            updateCmd.Parameters.AddWithValue("@sessionId", (object?)sessionId ?? DBNull.Value);
            await updateCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }
        else
        {
            // Insert new device
            await using var insertCmd = db.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO dbo.e2ee_devices
                    (id, user_id, name, signing_key, identity_signature, status, prekey_id, prekey_public, prekey_signature, prekey_updated_at, session_id, created_at)
                VALUES
                    (@deviceId, @userId, @name, @signingKey, @identitySig, @status, @prekeyId, @prekeyPublic, @prekeySig, @now, @sessionId, @now)
            """;
            insertCmd.Parameters.AddWithValue("@deviceId", deviceId);
            insertCmd.Parameters.AddWithValue("@userId", userId);
            insertCmd.Parameters.AddWithValue("@name", (object?)name ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@signingKey", signingKey);
            insertCmd.Parameters.AddWithValue("@identitySig", (object?)identitySig ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@status", status);
            insertCmd.Parameters.AddWithValue("@prekeyId", prekeyId);
            insertCmd.Parameters.AddWithValue("@prekeyPublic", prekeyPublic!);
            insertCmd.Parameters.AddWithValue("@prekeySig", prekeySig!);
            insertCmd.Parameters.AddWithValue("@now", now);
            insertCmd.Parameters.AddWithValue("@sessionId", (object?)sessionId ?? DBNull.Value);
            await insertCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }

        // Emit E2EE_DEVICES_UPDATE event
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });

        return Results.Json(new
        {
            device_id = deviceId,
            name,
            signing_key = signingKey,
            identity_signature = identitySig,
            status,
            prekey = new { id = prekeyId, public_key = prekeyPublic, signature = prekeySig },
            created_at = now.ToString("O")
        });
    }

    private static async Task<IResult> RemoveDevice(HttpContext http, string deviceId)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE dbo.e2ee_devices
            SET status = 'revoked', revoked_at = SYSUTCDATETIME()
            WHERE id = @deviceId AND user_id = @userId AND status != 'revoked'
        """;
        cmd.Parameters.AddWithValue("@deviceId", deviceId);
        cmd.Parameters.AddWithValue("@userId", userId);

        var affected = await cmd.ExecuteNonQueryAsync(http.RequestAborted);
        if (affected == 0) return Results.Json(new { code = 10006, message = "Unknown device" }, statusCode: 404);

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });

        return Results.StatusCode(204);
    }

    private static async Task<IResult> UpdatePrekey(HttpContext http, string deviceId)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var prekeyId = body.TryGetProperty("id", out var pid) ? pid.GetInt32() : -1;
        var prekeyPublic = body.TryGetProperty("public_key", out var ppk) ? ppk.GetString() : null;
        var prekeySig = body.TryGetProperty("signature", out var psig) ? psig.GetString() : null;

        if (prekeyId < 0 || DecodeKey(prekeyPublic, 32) == null || DecodeKey(prekeySig, 64) == null)
            throw InvalidSignature();

        await using var db = await OpenDb(http);

        // Get device signing key and current prekey
        await using var getCmd = db.CreateCommand();
        getCmd.CommandText = "SELECT signing_key, prekey_id, status FROM dbo.e2ee_devices WHERE id = @deviceId AND user_id = @userId";
        getCmd.Parameters.AddWithValue("@deviceId", deviceId);
        getCmd.Parameters.AddWithValue("@userId", userId);

        string? signingKey = null;
        int currentPrekeyId = 0;
        string? status = null;

        await using (var reader = await getCmd.ExecuteReaderAsync(http.RequestAborted))
        {
            if (!await reader.ReadAsync(http.RequestAborted))
                return Results.Json(new { code = 10006, message = "Unknown device" }, statusCode: 404);

            signingKey = reader.GetString(0);
            currentPrekeyId = reader.GetInt32(1);
            status = reader.GetString(2);
        }

        if (status == "revoked")
            return Results.Json(new { code = 10006, message = "Unknown device" }, statusCode: 404);

        if (prekeyId <= currentPrekeyId)
            throw InvalidSignature();

        if (!VerifyEd25519(signingKey!, PrekeyMessage(deviceId, prekeyId, prekeyPublic!), prekeySig!))
            throw InvalidSignature();

        await using var updateCmd = db.CreateCommand();
        updateCmd.CommandText = """
            UPDATE dbo.e2ee_devices
            SET prekey_id = @prekeyId, prekey_public = @prekeyPublic, prekey_signature = @prekeySig, prekey_updated_at = SYSUTCDATETIME()
            WHERE id = @deviceId AND user_id = @userId
        """;
        updateCmd.Parameters.AddWithValue("@deviceId", deviceId);
        updateCmd.Parameters.AddWithValue("@userId", userId);
        updateCmd.Parameters.AddWithValue("@prekeyId", prekeyId);
        updateCmd.Parameters.AddWithValue("@prekeyPublic", prekeyPublic!);
        updateCmd.Parameters.AddWithValue("@prekeySig", prekeySig!);
        await updateCmd.ExecuteNonQueryAsync(http.RequestAborted);

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });

        return Results.Json(new
        {
            device_id = deviceId,
            signing_key = signingKey,
            status,
            prekey = new { id = prekeyId, public_key = prekeyPublic, signature = prekeySig }
        });
    }

    // ========================================================================
    // Identity Endpoints
    // ========================================================================

    private static async Task<IResult> UpdateIdentity(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var publicKey = body.TryGetProperty("public_key", out var pk) ? pk.GetString() : null;
        var previousSig = body.TryGetProperty("previous_signature", out var ps) ? ps.GetString() : null;

        if (DecodeKey(publicKey, 32) == null)
            throw InvalidSignature();

        await using var db = await OpenDb(http);

        // Check existing identity
        await using var checkCmd = db.CreateCommand();
        checkCmd.CommandText = "SELECT public_key FROM dbo.e2ee_identities WHERE user_id = @userId";
        checkCmd.Parameters.AddWithValue("@userId", userId);
        var existingKey = await checkCmd.ExecuteScalarAsync(http.RequestAborted) as string;

        if (existingKey == null)
        {
            // Create new identity
            await using var insertCmd = db.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO dbo.e2ee_identities (user_id, public_key, created_at)
                VALUES (@userId, @publicKey, SYSUTCDATETIME())
            """;
            insertCmd.Parameters.AddWithValue("@userId", userId);
            insertCmd.Parameters.AddWithValue("@publicKey", publicKey!);
            await insertCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }
        else if (existingKey != publicKey)
        {
            // Rotate identity - requires signature from old key
            if (string.IsNullOrEmpty(previousSig))
                throw IdentityExists();

            if (!VerifyEd25519(existingKey, RotationMessage(userId, existingKey, publicKey!), previousSig))
                throw IdentityExists();

            // Update identity with rotation record
            await using var updateCmd = db.CreateCommand();
            updateCmd.CommandText = """
                UPDATE dbo.e2ee_identities
                SET public_key = @publicKey, previous_key = @previousKey, rotation_signature = @rotationSig
                WHERE user_id = @userId
            """;
            updateCmd.Parameters.AddWithValue("@userId", userId);
            updateCmd.Parameters.AddWithValue("@publicKey", publicKey!);
            updateCmd.Parameters.AddWithValue("@previousKey", existingKey);
            updateCmd.Parameters.AddWithValue("@rotationSig", previousSig);
            await updateCmd.ExecuteNonQueryAsync(http.RequestAborted);

            // Mark all devices as pending (need re-signing with new identity)
            await using var devCmd = db.CreateCommand();
            devCmd.CommandText = "UPDATE dbo.e2ee_devices SET status = 'pending', identity_signature = NULL WHERE user_id = @userId AND status != 'revoked'";
            devCmd.Parameters.AddWithValue("@userId", userId);
            await devCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_IDENTITY_UPDATE", new { user_id = Id(userId) });

        return await GetE2eeStateInternal(http, db, userId);
    }

    private static async Task<IResult> GetE2eeState(HttpContext http)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);
        return await GetE2eeStateInternal(http, db, userId);
    }

    private static async Task<IResult> GetE2eeStateInternal(HttpContext http, SqlConnection db, long userId)
    {
        var devices = new List<object>();

        await using var devCmd = db.CreateCommand();
        devCmd.CommandText = """
            SELECT id, name, signing_key, identity_signature, status, prekey_id, prekey_public, prekey_signature, created_at
            FROM dbo.e2ee_devices WHERE user_id = @userId ORDER BY created_at ASC
        """;
        devCmd.Parameters.AddWithValue("@userId", userId);

        await using (var reader = await devCmd.ExecuteReaderAsync(http.RequestAborted))
        {
            while (await reader.ReadAsync(http.RequestAborted))
            {
                devices.Add(new
                {
                    device_id = reader.GetString(0),
                    name = reader.IsDBNull(1) ? null : reader.GetString(1),
                    signing_key = reader.GetString(2),
                    identity_signature = reader.IsDBNull(3) ? null : reader.GetString(3),
                    status = reader.GetString(4),
                    prekey = new
                    {
                        id = reader.GetInt32(5),
                        public_key = reader.GetString(6),
                        signature = reader.GetString(7)
                    },
                    created_at = reader.GetDateTime(8).ToString("O")
                });
            }
        }

        // Get identity
        await using var idCmd = db.CreateCommand();
        idCmd.CommandText = "SELECT public_key, previous_key, rotation_signature, created_at FROM dbo.e2ee_identities WHERE user_id = @userId";
        idCmd.Parameters.AddWithValue("@userId", userId);

        string? identityKey = null, previousKey = null, rotationSig = null;
        DateTime? identityCreated = null;

        await using (var idReader = await idCmd.ExecuteReaderAsync(http.RequestAborted))
        {
            if (await idReader.ReadAsync(http.RequestAborted))
            {
                identityKey = idReader.GetString(0);
                previousKey = idReader.IsDBNull(1) ? null : idReader.GetString(1);
                rotationSig = idReader.IsDBNull(2) ? null : idReader.GetString(2);
                identityCreated = idReader.GetDateTime(3);
            }
        }

        // Get encrypted channel IDs
        var channels = new List<string>();
        await using var chCmd = db.CreateCommand();
        chCmd.CommandText = """
            SELECT DISTINCT c.id FROM dbo.channels c
            INNER JOIN dbo.recipients r ON r.channel_id = c.id
            WHERE r.user_id = @userId AND (c.type IN (1, 3) OR c.e2ee_enabled_at IS NOT NULL)
        """;
        chCmd.Parameters.AddWithValue("@userId", userId);

        await using (var chReader = await chCmd.ExecuteReaderAsync(http.RequestAborted))
        {
            while (await chReader.ReadAsync(http.RequestAborted))
                channels.Add(Id(chReader.GetInt64(0)));
        }

        return Results.Json(new
        {
            identity_key = identityKey,
            identity_created_at = identityCreated?.ToString("O"),
            previous_identity = previousKey != null && rotationSig != null ? new { public_key = previousKey, signature = rotationSig } : null,
            backup_key = await BackupPublicKey(db, userId, identityKey, http.RequestAborted),
            devices,
            channels,
            private_by_default = true
        });
    }

    private static async Task<IResult> VerifyPassword(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
        var password = body.TryGetProperty("password", out var p) ? p.GetString() : null;

        if (string.IsNullOrEmpty(password))
            throw PasswordMismatch();

        await using var db = await OpenDb(http);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT JSON_VALUE(data, '$.hash') FROM dbo.users WHERE id = @userId";
        cmd.Parameters.AddWithValue("@userId", userId);

        var hash = await cmd.ExecuteScalarAsync(http.RequestAborted) as string;
        if (string.IsNullOrEmpty(hash) || !BCrypt.Net.BCrypt.Verify(password, hash))
            throw PasswordMismatch();

        return Results.StatusCode(204);
    }

    private static async Task<IResult> ResetE2ee(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var password = body.TryGetProperty("password", out var p) ? p.GetString() : null;
        var publicKey = body.TryGetProperty("public_key", out var pk) ? pk.GetString() : null;

        if (string.IsNullOrEmpty(password) || DecodeKey(publicKey, 32) == null)
            throw PasswordMismatch();

        await using var db = await OpenDb(http);

        // Verify password
        await using var pwCmd = db.CreateCommand();
        pwCmd.CommandText = "SELECT JSON_VALUE(data, '$.hash') FROM dbo.users WHERE id = @userId";
        pwCmd.Parameters.AddWithValue("@userId", userId);

        var hash = await pwCmd.ExecuteScalarAsync(http.RequestAborted) as string;
        if (string.IsNullOrEmpty(hash) || !BCrypt.Net.BCrypt.Verify(password, hash))
            throw PasswordMismatch();

        // Revoke all devices
        await using var revCmd = db.CreateCommand();
        revCmd.CommandText = "UPDATE dbo.e2ee_devices SET status = 'revoked', revoked_at = SYSUTCDATETIME() WHERE user_id = @userId AND status != 'revoked'";
        revCmd.Parameters.AddWithValue("@userId", userId);
        await revCmd.ExecuteNonQueryAsync(http.RequestAborted);

        // Delete recovery, backup keys, backup, identity
        foreach (var table in new[] { "e2ee_recovery", "e2ee_backup_keys", "e2ee_backups", "e2ee_identities" })
        {
            await using var delCmd = db.CreateCommand();
            delCmd.CommandText = $"DELETE FROM dbo.{table} WHERE user_id = @userId";
            delCmd.Parameters.AddWithValue("@userId", userId);
            await delCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }

        // Create new identity
        await using var insertCmd = db.CreateCommand();
        insertCmd.CommandText = "INSERT INTO dbo.e2ee_identities (user_id, public_key, created_at) VALUES (@userId, @publicKey, SYSUTCDATETIME())";
        insertCmd.Parameters.AddWithValue("@userId", userId);
        insertCmd.Parameters.AddWithValue("@publicKey", publicKey!);
        await insertCmd.ExecuteNonQueryAsync(http.RequestAborted);

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_IDENTITY_UPDATE", new { user_id = Id(userId) });
        events.PublishToUser(userId, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });

        return await GetE2eeStateInternal(http, db, userId);
    }

    // ========================================================================
    // Backup Endpoints
    // ========================================================================

    private static async Task<IResult> GetBackup(HttpContext http)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT mode, kdf, salt, wrapped_secret, identity_key, wrapped_identity,
                   backup_public_key, backup_key_signature, wrapped_backup_key, version, trust, trust_version
            FROM dbo.e2ee_backups WHERE user_id = @userId
        """;
        cmd.Parameters.AddWithValue("@userId", userId);

        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted))
            return Results.Json(null as object);

        return Results.Json(new
        {
            mode = reader.GetString(0),
            kdf = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1)),
            salt = reader.GetString(2),
            wrapped_secret = reader.IsDBNull(3) ? null : reader.GetString(3),
            identity_key = reader.GetString(4),
            wrapped_identity = reader.GetString(5),
            backup_public_key = reader.GetString(6),
            backup_key_signature = reader.GetString(7),
            wrapped_backup_key = reader.GetString(8),
            version = reader.GetInt32(9),
            trust = reader.IsDBNull(10) ? null : new
            {
                version = reader.GetInt32(11),
                data = reader.GetString(10)
            }
        });
    }

    private static async Task<IResult> CreateBackup(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        // Validate required fields
        var mode = body.TryGetProperty("mode", out var m) ? m.GetString() : null;
        var kdf = body.TryGetProperty("kdf", out var k) ? k : default;
        var salt = body.TryGetProperty("salt", out var s) ? s.GetString() : null;
        var wrappedSecret = body.TryGetProperty("wrapped_secret", out var ws) ? ws.GetString() : null;
        var identityKey = body.TryGetProperty("identity_key", out var ik) ? ik.GetString() : null;
        var wrappedIdentity = body.TryGetProperty("wrapped_identity", out var wi) ? wi.GetString() : null;
        var backupPublicKey = body.TryGetProperty("backup_public_key", out var bpk) ? bpk.GetString() : null;
        var backupKeySig = body.TryGetProperty("backup_key_signature", out var bks) ? bks.GetString() : null;
        var wrappedBackupKey = body.TryGetProperty("wrapped_backup_key", out var wbk) ? wbk.GetString() : null;
        var version = body.TryGetProperty("version", out var v) ? v.GetInt32() : 0;

        if (mode is not ("password" or "recovery") || DecodeKey(salt, 16) == null ||
            string.IsNullOrEmpty(wrappedIdentity) || DecodeKey(backupPublicKey, 32) == null ||
            string.IsNullOrEmpty(backupKeySig) || string.IsNullOrEmpty(wrappedBackupKey))
            throw InvalidBackup();

        await using var db = await OpenDb(http);

        // Check identity matches
        await using var idCmd = db.CreateCommand();
        idCmd.CommandText = "SELECT public_key FROM dbo.e2ee_identities WHERE user_id = @userId";
        idCmd.Parameters.AddWithValue("@userId", userId);
        var currentIdentity = await idCmd.ExecuteScalarAsync(http.RequestAborted) as string;

        if (currentIdentity == null) throw NoIdentity();
        if (currentIdentity != identityKey) throw InvalidBackup();

        // Verify backup key signature
        if (!VerifyEd25519(currentIdentity, BackupKeyMessage(userId, backupPublicKey!), backupKeySig))
            throw InvalidSignature();

        var kdfJson = kdf.ValueKind == JsonValueKind.Object ? kdf.GetRawText() : "{}";

        if (version == 0)
        {
            // Insert new backup
            try
            {
                await using var insertCmd = db.CreateCommand();
                insertCmd.CommandText = """
                    INSERT INTO dbo.e2ee_backups
                        (user_id, mode, kdf, salt, wrapped_secret, identity_key, wrapped_identity,
                         backup_public_key, backup_key_signature, wrapped_backup_key, version, updated_at)
                    VALUES
                        (@userId, @mode, @kdf, @salt, @wrappedSecret, @identityKey, @wrappedIdentity,
                         @backupPublicKey, @backupKeySig, @wrappedBackupKey, 1, SYSUTCDATETIME())
                """;
                insertCmd.Parameters.AddWithValue("@userId", userId);
                insertCmd.Parameters.AddWithValue("@mode", mode);
                insertCmd.Parameters.AddWithValue("@kdf", kdfJson);
                insertCmd.Parameters.AddWithValue("@salt", salt!);
                insertCmd.Parameters.AddWithValue("@wrappedSecret", (object?)wrappedSecret ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("@identityKey", identityKey!);
                insertCmd.Parameters.AddWithValue("@wrappedIdentity", wrappedIdentity);
                insertCmd.Parameters.AddWithValue("@backupPublicKey", backupPublicKey!);
                insertCmd.Parameters.AddWithValue("@backupKeySig", backupKeySig);
                insertCmd.Parameters.AddWithValue("@wrappedBackupKey", wrappedBackupKey);
                await insertCmd.ExecuteNonQueryAsync(http.RequestAborted);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                throw BackupConflict();
            }
        }
        else
        {
            // Update existing backup
            await using var updateCmd = db.CreateCommand();
            updateCmd.CommandText = """
                UPDATE dbo.e2ee_backups
                SET mode = @mode, kdf = @kdf, salt = @salt, wrapped_secret = @wrappedSecret,
                    identity_key = @identityKey, wrapped_identity = @wrappedIdentity,
                    backup_public_key = @backupPublicKey, backup_key_signature = @backupKeySig,
                    wrapped_backup_key = @wrappedBackupKey, version = version + 1, updated_at = SYSUTCDATETIME()
                WHERE user_id = @userId AND version = @version
            """;
            updateCmd.Parameters.AddWithValue("@userId", userId);
            updateCmd.Parameters.AddWithValue("@mode", mode);
            updateCmd.Parameters.AddWithValue("@kdf", kdfJson);
            updateCmd.Parameters.AddWithValue("@salt", salt!);
            updateCmd.Parameters.AddWithValue("@wrappedSecret", (object?)wrappedSecret ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@identityKey", identityKey!);
            updateCmd.Parameters.AddWithValue("@wrappedIdentity", wrappedIdentity);
            updateCmd.Parameters.AddWithValue("@backupPublicKey", backupPublicKey!);
            updateCmd.Parameters.AddWithValue("@backupKeySig", backupKeySig);
            updateCmd.Parameters.AddWithValue("@wrappedBackupKey", wrappedBackupKey);
            updateCmd.Parameters.AddWithValue("@version", version);

            if (await updateCmd.ExecuteNonQueryAsync(http.RequestAborted) == 0)
                throw BackupConflict();
        }

        return await GetBackup(http);
    }

    private static async Task<IResult> UpdateBackupSecret(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var mode = body.TryGetProperty("mode", out var m) ? m.GetString() : null;
        var kdf = body.TryGetProperty("kdf", out var k) ? k : default;
        var salt = body.TryGetProperty("salt", out var s) ? s.GetString() : null;
        var wrappedSecret = body.TryGetProperty("wrapped_secret", out var ws) ? ws.GetString() : null;
        var version = body.TryGetProperty("version", out var v) ? v.GetInt32() : 0;

        if (mode is not ("password" or "recovery") || DecodeKey(salt, 16) == null || string.IsNullOrEmpty(wrappedSecret))
            throw InvalidBackup();

        await using var db = await OpenDb(http);

        var kdfJson = kdf.ValueKind == JsonValueKind.Object ? kdf.GetRawText() : "{}";

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE dbo.e2ee_backups
            SET mode = @mode, kdf = @kdf, salt = @salt, wrapped_secret = @wrappedSecret, version = version + 1, updated_at = SYSUTCDATETIME()
            WHERE user_id = @userId AND version = @version
        """;
        cmd.Parameters.AddWithValue("@userId", userId);
        cmd.Parameters.AddWithValue("@mode", mode);
        cmd.Parameters.AddWithValue("@kdf", kdfJson);
        cmd.Parameters.AddWithValue("@salt", salt!);
        cmd.Parameters.AddWithValue("@wrappedSecret", wrappedSecret);
        cmd.Parameters.AddWithValue("@version", version);

        if (await cmd.ExecuteNonQueryAsync(http.RequestAborted) == 0)
        {
            // Check if backup exists
            await using var checkCmd = db.CreateCommand();
            checkCmd.CommandText = "SELECT 1 FROM dbo.e2ee_backups WHERE user_id = @userId";
            checkCmd.Parameters.AddWithValue("@userId", userId);
            if (await checkCmd.ExecuteScalarAsync(http.RequestAborted) == null)
                throw NoBackup();
            throw BackupConflict();
        }

        return await GetBackup(http);
    }

    private static async Task<IResult> UpdateTrust(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var version = body.TryGetProperty("version", out var v) ? v.GetInt32() : -1;
        var data = body.TryGetProperty("data", out var d) ? d.GetString() : null;

        if (version < 0 || string.IsNullOrEmpty(data) || data.Length > 65536)
            throw InvalidBackup();

        await using var db = await OpenDb(http);

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE dbo.e2ee_backups
            SET trust = @data, trust_version = @version + 1
            WHERE user_id = @userId AND trust_version = @version
        """;
        cmd.Parameters.AddWithValue("@userId", userId);
        cmd.Parameters.AddWithValue("@data", data);
        cmd.Parameters.AddWithValue("@version", version);

        if (await cmd.ExecuteNonQueryAsync(http.RequestAborted) == 0)
        {
            await using var checkCmd = db.CreateCommand();
            checkCmd.CommandText = "SELECT 1 FROM dbo.e2ee_backups WHERE user_id = @userId";
            checkCmd.Parameters.AddWithValue("@userId", userId);
            if (await checkCmd.ExecuteScalarAsync(http.RequestAborted) == null)
                throw NoBackup();
            throw BackupConflict();
        }

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(userId, "E2EE_TRUST_UPDATE", new { version = version + 1 });

        return Results.Json(new { version = version + 1, data });
    }

    // ========================================================================
    // Recovery (Escrow) Endpoints
    // ========================================================================

    private static async Task<IResult> GetRecoveryStatus(HttpContext http)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT i.public_key, b.identity_key, b.backup_public_key, b.version, r.identity_key, r.backup_public_key
            FROM dbo.e2ee_identities i
            LEFT JOIN dbo.e2ee_backups b ON b.user_id = i.user_id
            LEFT JOIN dbo.e2ee_recovery r ON r.user_id = i.user_id
            WHERE i.user_id = @userId
        """;
        cmd.Parameters.AddWithValue("@userId", userId);

        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted))
            return Results.Json(new { ready = false });

        var identityKey = reader.GetString(0);
        var backupIdentityKey = reader.IsDBNull(1) ? null : reader.GetString(1);
        var backupPublicKey = reader.IsDBNull(2) ? null : reader.GetString(2);
        var backupVersion = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
        var recoveryIdentityKey = reader.IsDBNull(4) ? null : reader.GetString(4);
        var recoveryBackupKey = reader.IsDBNull(5) ? null : reader.GetString(5);

        if (backupIdentityKey != identityKey || recoveryIdentityKey != identityKey || recoveryBackupKey != backupPublicKey)
            return Results.Json(new { ready = false });

        return Results.Json(new
        {
            ready = true,
            identity_key = identityKey,
            backup_public_key = backupPublicKey,
            backup_version = backupVersion
        });
    }

    private static async Task<IResult> UploadRecoverySecret(HttpContext http)
    {
        // Simplified recovery upload - full implementation requires server-side key management
        return Results.Json(new { code = 90004, message = "Server-side recovery is not configured" }, statusCode: 400);
    }

    private static async Task<IResult> RecoverWithPassword(HttpContext http)
    {
        // Simplified recovery - full implementation requires server-side key management
        return Results.Json(new { code = 90004, message = "Server-side recovery is not configured" }, statusCode: 400);
    }

    // ========================================================================
    // Device Link Endpoints
    // ========================================================================

    private static async Task<IResult> DeviceLink(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var stage = body.TryGetProperty("stage", out var st) ? st.GetString() : null;
        var requestId = body.TryGetProperty("request_id", out var rid) ? rid.GetString() : null;
        var deviceId = body.TryGetProperty("device_id", out var did) ? did.GetString() : null;
        var toDevice = body.TryGetProperty("to_device", out var td) ? td.GetString() : null;
        var name = body.TryGetProperty("name", out var n) ? n.GetString() : null;

        var validStages = new[] { "request", "offer", "reveal", "approve", "deny", "cancel", "invite" };
        if (!validStages.Contains(stage) || string.IsNullOrEmpty(requestId) || requestId.Length < 16 || requestId.Length > 64)
            throw InvalidLink();

        await using var db = await OpenDb(http);

        // Verify devices exist
        var deviceIds = new List<string>();
        if (!string.IsNullOrEmpty(deviceId)) deviceIds.Add(deviceId);
        if (!string.IsNullOrEmpty(toDevice)) deviceIds.Add(toDevice);

        if (deviceIds.Count > 0)
        {
            await using var devCmd = db.CreateCommand();
            devCmd.CommandText = $"""
                SELECT COUNT(*) FROM dbo.e2ee_devices
                WHERE id IN ({string.Join(",", deviceIds.Select((_, i) => $"@d{i}"))})
                AND user_id = @userId AND status != 'revoked'
            """;
            for (int i = 0; i < deviceIds.Count; i++)
                devCmd.Parameters.AddWithValue($"@d{i}", deviceIds[i]);
            devCmd.Parameters.AddWithValue("@userId", userId);

            var count = Convert.ToInt32(await devCmd.ExecuteScalarAsync(http.RequestAborted));
            if (count != deviceIds.Count)
                throw UnknownDevice();
        }

        // Build event data
        var eventData = new Dictionary<string, object?>
        {
            ["request_id"] = requestId,
            ["stage"] = stage,
            ["device_id"] = deviceId,
            ["to_device"] = toDevice
        };

        if (stage == "request" && !string.IsNullOrEmpty(name))
            eventData["name"] = name.Substring(0, Math.Min(name.Length, 64));

        if (body.TryGetProperty("commit", out var commit)) eventData["commit"] = commit.GetString();
        if (body.TryGetProperty("public_key", out var pk)) eventData["public_key"] = pk.GetString();
        if (body.TryGetProperty("iv", out var iv)) eventData["iv"] = iv.GetString();
        if (body.TryGetProperty("ct", out var ct)) eventData["ct"] = ct.GetString();

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        var eventName = stage == "request" ? "E2EE_LINK_REQUEST" : "E2EE_LINK_RESPONSE";
        events.PublishToUser(userId, eventName, eventData);

        // If denying a pending device, revoke it
        if (stage == "deny" && !string.IsNullOrEmpty(toDevice))
        {
            await using var revokeCmd = db.CreateCommand();
            revokeCmd.CommandText = """
                UPDATE dbo.e2ee_devices
                SET status = 'revoked', revoked_at = SYSUTCDATETIME()
                WHERE id = @toDevice AND user_id = @userId AND status = 'pending'
            """;
            revokeCmd.Parameters.AddWithValue("@toDevice", toDevice);
            revokeCmd.Parameters.AddWithValue("@userId", userId);

            if (await revokeCmd.ExecuteNonQueryAsync(http.RequestAborted) > 0)
                events.PublishToUser(userId, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });
        }

        return Results.StatusCode(204);
    }

    // ========================================================================
    // Key Query Endpoints
    // ========================================================================

    // Mirrors discord-oss sharesE2eeContext (src/api/util/utility/e2ee.ts): the requester may only
    // fetch device/identity keys for users it has an e2ee-relevant relationship with — mutual
    // friends, or anyone sharing (even formerly) a DM/group-DM channel with it. channel_id results
    // are allowed separately by the caller (that membership was already just verified).
    private static async Task<HashSet<long>> SharesE2eeContext(SqlConnection db, long userId, List<long> targets, CancellationToken ct)
    {
        var allowed = new HashSet<long> { userId };
        targets = targets.Where(t => t != userId).Distinct().ToList();
        if (targets.Count == 0) return allowed;

        var inList = string.Join(",", targets.Select((_, i) => $"@t{i}"));

        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT to_id FROM dbo.relationships
                WHERE from_id = @userId AND type = 1 AND to_id IN ({inList})
            """;
            cmd.Parameters.AddWithValue("@userId", userId);
            for (int i = 0; i < targets.Count; i++) cmd.Parameters.AddWithValue($"@t{i}", targets[i]);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) allowed.Add(reader.GetInt64(0));
        }

        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT DISTINCT r.user_id FROM dbo.recipients r
                WHERE r.channel_id IN (SELECT channel_id FROM dbo.recipients WHERE user_id = @userId)
                  AND r.user_id IN ({inList})
                UNION
                SELECT DISTINCT f.user_id FROM dbo.former_recipients f
                WHERE f.channel_id IN (SELECT channel_id FROM dbo.recipients WHERE user_id = @userId)
                  AND f.user_id IN ({inList})
            """;
            cmd.Parameters.AddWithValue("@userId", userId);
            for (int i = 0; i < targets.Count; i++) cmd.Parameters.AddWithValue($"@t{i}", targets[i]);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) allowed.Add(reader.GetInt64(0));
        }

        return allowed;
    }

    private static async Task<IResult> QueryKeys(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var userIds = new List<string>();
        if (body.TryGetProperty("user_ids", out var uids) && uids.ValueKind == JsonValueKind.Array)
        {
            foreach (var uid in uids.EnumerateArray())
            {
                var id = uid.GetString();
                if (!string.IsNullOrEmpty(id) && long.TryParse(id, out _))
                    userIds.Add(id);
            }
        }

        string? channelId = null;
        List<string>? channelMembers = null;
        await using var db = await OpenDb(http);

        if (body.TryGetProperty("channel_id", out var cid))
        {
            channelId = cid.GetString();
            if (!string.IsNullOrEmpty(channelId))
            {
                await using var recCmd = db.CreateCommand();
                recCmd.CommandText = "SELECT user_id FROM dbo.recipients WHERE channel_id = @channelId";
                recCmd.Parameters.AddWithValue("@channelId", long.Parse(channelId));

                channelMembers = new List<string>();
                bool userInChannel = false;

                await using (var reader = await recCmd.ExecuteReaderAsync(http.RequestAborted))
                {
                    while (await reader.ReadAsync(http.RequestAborted))
                    {
                        var memberId = Id(reader.GetInt64(0));
                        channelMembers.Add(memberId);
                        if (memberId == Id(userId)) userInChannel = true;
                    }
                }

                if (!userInChannel)
                    return Results.Json(new { code = 10003, message = "Unknown channel" }, statusCode: 404);

                userIds = userIds.Union(channelMembers).Distinct().ToList();
            }
        }

        if (userIds.Count > 100)
            return Results.Json(new { code = 50035, message = "Must be 100 or fewer user IDs" }, statusCode: 400);

        // Authorization: only users the requester shares an e2ee context with (friends, or DM/group-DM
        // co-members past or present) may have their keys returned — channel_id members are an
        // exception since membership in that exact channel was just verified above.
        var ids = userIds;
        if (userIds.Count > 0)
        {
            var targets = userIds.Select(long.Parse).ToList();
            var allowed = await SharesE2eeContext(db, userId, targets, http.RequestAborted);
            if (channelMembers != null)
                foreach (var m in channelMembers)
                    if (long.TryParse(m, out var mid)) allowed.Add(mid);
            ids = userIds.Where(id => allowed.Contains(long.Parse(id))).ToList();
        }

        // Fetch keys for all authorized requested users
        var users = new Dictionary<string, object>();

        if (ids.Count > 0)
        {
            foreach (var id in ids.Distinct())
            {
                var targetId = long.Parse(id);
                var devices = new List<object>();

                // Get devices
                await using var devCmd = db.CreateCommand();
                devCmd.CommandText = """
                    SELECT id, signing_key, identity_signature, status, prekey_id, prekey_public, prekey_signature
                    FROM dbo.e2ee_devices WHERE user_id = @userId ORDER BY created_at ASC
                """;
                devCmd.Parameters.AddWithValue("@userId", targetId);

                await using (var reader = await devCmd.ExecuteReaderAsync(http.RequestAborted))
                {
                    while (await reader.ReadAsync(http.RequestAborted))
                    {
                        devices.Add(new
                        {
                            device_id = reader.GetString(0),
                            signing_key = reader.GetString(1),
                            identity_signature = reader.IsDBNull(2) ? null : reader.GetString(2),
                            status = reader.GetString(3),
                            prekey = new
                            {
                                id = reader.GetInt32(4),
                                public_key = reader.GetString(5),
                                signature = reader.GetString(6)
                            }
                        });
                    }
                }

                // Get identity
                await using var idCmd = db.CreateCommand();
                idCmd.CommandText = "SELECT public_key, previous_key, rotation_signature, created_at FROM dbo.e2ee_identities WHERE user_id = @userId";
                idCmd.Parameters.AddWithValue("@userId", targetId);

                string? identityKey = null, previousKey = null, rotationSig = null;
                DateTime? identityCreated = null;

                await using (var idReader = await idCmd.ExecuteReaderAsync(http.RequestAborted))
                {
                    if (await idReader.ReadAsync(http.RequestAborted))
                    {
                        identityKey = idReader.GetString(0);
                        previousKey = idReader.IsDBNull(1) ? null : idReader.GetString(1);
                        rotationSig = idReader.IsDBNull(2) ? null : idReader.GetString(2);
                        identityCreated = idReader.GetDateTime(3);
                    }
                }

                users[id] = new
                {
                    identity_key = identityKey,
                    identity_created_at = identityCreated?.ToString("O"),
                    previous_identity = previousKey != null && rotationSig != null ? new { public_key = previousKey, signature = rotationSig } : null,
                    backup_key = await BackupPublicKey(db, targetId, identityKey, http.RequestAborted),
                    devices
                };
            }
        }

        var response = new Dictionary<string, object> { ["users"] = users };
        if (channelMembers != null)
            response["channel_members"] = channelMembers;

        return Results.Json(response);
    }

    // ========================================================================
    // Encrypted Embeds
    // ========================================================================

    private static async Task<IResult> GetEncryptedEmbeds(HttpContext http)
    {
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var urls = new List<string>();
        if (body.TryGetProperty("urls", out var urlArray) && urlArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var url in urlArray.EnumerateArray())
            {
                var u = url.GetString();
                if (!string.IsNullOrEmpty(u) && u.Length < 2048 && (u.StartsWith("http://") || u.StartsWith("https://")))
                    urls.Add(u);
            }
        }

        urls = urls.Distinct().Take(5).ToList();

        var embeds = new Dictionary<string, object[]>();

        // For now, return empty embeds - full implementation would use the preview service
        foreach (var url in urls)
        {
            embeds[url] = Array.Empty<object>();
        }

        return Results.Json(new { embeds });
    }

    // ========================================================================
    // Soundmoji Resolution
    // ========================================================================

    // Mirrors discord-oss DEFAULT_SOUNDBOARD_SOUNDS (src/api/util/utility/Soundboard.ts):
    // "guild_id" 0 addresses these built-ins instead of a real dbo.soundboard_sounds row.
    private static readonly Dictionary<string, (string Name, string Emoji)> DefaultSoundboardSounds = new()
    {
        ["1"] = ("quack", "🦆"),
        ["2"] = ("airhorn", "🔊"),
        ["3"] = ("cricket", "🦗"),
        ["4"] = ("golf clap", "⛳"),
        ["5"] = ("sad horn", "🎺"),
        ["7"] = ("ba dum tss", "🥁"),
    };

    private static readonly Regex SoundmojiRefPattern = new("^([0-9]{1,20}):([0-9]{1,20})$", RegexOptions.Compiled);

    private static async Task<IResult> ResolveSoundmoji(HttpContext http)
    {
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var refs = new List<(string GuildId, string SoundId)>();
        if (body.TryGetProperty("refs", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>();
            foreach (var r in refsEl.EnumerateArray())
            {
                var value = r.GetString();
                if (string.IsNullOrEmpty(value) || !seen.Add(value)) continue;
                var match = SoundmojiRefPattern.Match(value);
                if (!match.Success) continue;
                refs.Add((match.Groups[1].Value, match.Groups[2].Value));
                if (refs.Count >= 25) break;
            }
        }

        var sounds = new List<object>();

        foreach (var (guildId, soundId) in refs.Where(r => r.GuildId == "0"))
        {
            if (DefaultSoundboardSounds.TryGetValue(soundId, out var builtin))
                sounds.Add(new
                {
                    sound_id = soundId,
                    guild_id = "0",
                    name = builtin.Name,
                    emoji_name = builtin.Emoji,
                    emoji_id = (string?)null,
                    volume = 1.0,
                    available = true,
                    user_id = (string?)null
                });
        }

        var custom = refs.Where(r => r.GuildId != "0").ToList();
        if (custom.Count > 0)
        {
            await using var db = await OpenDb(http);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, guild_id, name, user_id, volume, emoji_id, emoji_name, available
                FROM dbo.soundboard_sounds
                WHERE available = 1 AND id IN ({string.Join(",", custom.Select((_, i) => $"@id{i}"))})
            """;
            for (int i = 0; i < custom.Count; i++)
                cmd.Parameters.AddWithValue($"@id{i}", long.Parse(custom[i].SoundId));

            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            while (await reader.ReadAsync(http.RequestAborted))
            {
                var id = reader.GetInt64(0);
                var guildId = reader.GetInt64(1);
                if (!custom.Any(r => r.SoundId == Id(id) && r.GuildId == Id(guildId))) continue;

                sounds.Add(new
                {
                    sound_id = Id(id),
                    guild_id = Id(guildId),
                    name = reader.GetString(2),
                    user_id = reader.IsDBNull(3) ? null : Id(reader.GetInt64(3)),
                    volume = reader.GetDouble(4),
                    emoji_id = reader.IsDBNull(5) ? null : Id(reader.GetInt64(5)),
                    emoji_name = reader.IsDBNull(6) ? null : reader.GetString(6),
                    available = reader.GetBoolean(7)
                });
            }
        }

        return Results.Json(new { sounds });
    }

    // ========================================================================
    // Per-Channel Encryption State
    // ========================================================================

    private static bool IsE2eeChannelType(int type) => type == 1 || type == 3; // DM, GROUP_DM

    private static IResult UnknownChannel() => Results.Json(new { code = 10003, message = "Unknown Channel" }, statusCode: 404);

    private static object ChannelE2eeResponse(long channelId, DateTime? enabledAt) => new
    {
        channel_id = Id(channelId),
        enabled = enabledAt != null,
        enabled_at = enabledAt?.ToString("O")
    };

    private static async Task<(bool Found, int Type, DateTime? EnabledAt, List<long> Members)> LoadChannelE2ee(SqlConnection db, long channelId, CancellationToken ct)
    {
        int type = 0;
        DateTime? enabledAt = null;
        bool found = false;

        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT type, e2ee_enabled_at FROM dbo.channels WHERE id = @channelId";
            cmd.Parameters.AddWithValue("@channelId", channelId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                found = true;
                type = reader.GetInt32(0);
                enabledAt = reader.IsDBNull(1) ? (DateTime?)null : reader.GetDateTime(1);
            }
        }

        if (!found) return (false, 0, null, new List<long>());

        var members = new List<long>();
        await using (var recCmd = db.CreateCommand())
        {
            recCmd.CommandText = "SELECT user_id FROM dbo.recipients WHERE channel_id = @channelId";
            recCmd.Parameters.AddWithValue("@channelId", channelId);
            await using var reader = await recCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                members.Add(reader.GetInt64(0));
        }

        return (true, type, enabledAt, members);
    }

    // "Private by default": DM/group DM channels are considered encrypted from their first
    // e2ee-aware read/write even if no client ever called PUT. Mirrors discord-oss's
    // Channel.ensureDefaultPrivateEncryption, which — unlike the explicit PUT enable path — does
    // NOT gate on recipients having active devices, but DOES notify every recipient via
    // CHANNEL_E2EE_UPDATE the moment it actually flips (not on a no-op/race-lost call).
    private static async Task<DateTime?> EnsureDefaultPrivateEncryption(HttpContext http, SqlConnection db, long channelId, int type, DateTime? current, List<long> members, long actorUserId, CancellationToken ct)
    {
        if (current != null || !IsE2eeChannelType(type)) return current;

        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE dbo.channels
            SET e2ee_enabled_at = SYSUTCDATETIME()
            OUTPUT INSERTED.e2ee_enabled_at
            WHERE id = @channelId AND e2ee_enabled_at IS NULL
        """;
        cmd.Parameters.AddWithValue("@channelId", channelId);
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result is DateTime dt)
        {
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            var data = new { channel_id = Id(channelId), enabled = true, enabled_at = dt.ToString("O"), user_id = Id(actorUserId) };
            foreach (var member in members)
                events.PublishToUser(member, "CHANNEL_E2EE_UPDATE", data);
            return dt;
        }

        // Lost the race to a concurrent request: re-read the value it set, no event of our own.
        await using var reread = db.CreateCommand();
        reread.CommandText = "SELECT e2ee_enabled_at FROM dbo.channels WHERE id = @channelId";
        reread.Parameters.AddWithValue("@channelId", channelId);
        return await reread.ExecuteScalarAsync(ct) as DateTime?;
    }

    private static async Task<IResult> GetChannelE2ee(HttpContext http, string channelId)
    {
        var userId = UserId(http);
        if (!long.TryParse(channelId, out var cid))
            return UnknownChannel();

        await using var db = await OpenDb(http);
        var (found, type, enabledAt, members) = await LoadChannelE2ee(db, cid, http.RequestAborted);
        // Upstream gates both GET and PUT on permission:"VIEW_CHANNEL", not DM-style recipient
        // membership — a `dbo.recipients` membership check alone would 404 every guild channel
        // (recipients only ever covers DM/group-DM), including for the channel's own guild owner.
        // ChannelAccess.HasAsync covers both shapes: recipients for DM/group-DM, guild role/overwrite
        // bits otherwise.
        if (!found || !await ChannelAccess.HasAsync(db, userId, cid, 0, http.RequestAborted))
            return UnknownChannel();

        enabledAt = await EnsureDefaultPrivateEncryption(http, db, cid, type, enabledAt, members, userId, http.RequestAborted);
        return Results.Json(ChannelE2eeResponse(cid, enabledAt));
    }

    private static async Task<IResult> UpdateChannelE2ee(HttpContext http, string channelId)
    {
        var userId = UserId(http);
        if (!long.TryParse(channelId, out var cid))
            return UnknownChannel();

        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
        if (!body.TryGetProperty("enabled", out var enabledEl) || enabledEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Results.Json(new { code = 50035, message = "enabled is required and must be a boolean" }, statusCode: 400);
        var requestedEnabled = enabledEl.GetBoolean();

        await using var db = await OpenDb(http);
        var (found, type, enabledAt, members) = await LoadChannelE2ee(db, cid, http.RequestAborted);
        if (!found || !await ChannelAccess.HasAsync(db, userId, cid, 0, http.RequestAborted))
            return UnknownChannel();

        if (!IsE2eeChannelType(type))
            throw Unsupported();

        enabledAt = await EnsureDefaultPrivateEncryption(http, db, cid, type, enabledAt, members, userId, http.RequestAborted);

        if (!requestedEnabled)
        {
            if (enabledAt != null) throw CannotDisable();
            return Results.Json(ChannelE2eeResponse(cid, enabledAt));
        }

        if (enabledAt != null)
            return Results.Json(ChannelE2eeResponse(cid, enabledAt));

        // Enabling for the first time: every current member needs at least one active device.
        var activeUsers = new HashSet<long>();
        if (members.Count > 0)
        {
            await using var devCmd = db.CreateCommand();
            devCmd.CommandText = $"""
                SELECT DISTINCT user_id FROM dbo.e2ee_devices
                WHERE status = 'active' AND user_id IN ({string.Join(",", members.Select((_, i) => $"@m{i}"))})
            """;
            for (int i = 0; i < members.Count; i++)
                devCmd.Parameters.AddWithValue($"@m{i}", members[i]);
            await using var reader = await devCmd.ExecuteReaderAsync(http.RequestAborted);
            while (await reader.ReadAsync(http.RequestAborted))
                activeUsers.Add(reader.GetInt64(0));
        }

        var missing = members.Where(m => !activeUsers.Contains(m)).ToList();
        if (missing.Count > 0)
            return Results.Json(new
            {
                code = 90007,
                message = "E2EE_RECIPIENT_NO_DEVICES",
                user_ids = missing.Select(Id)
            }, statusCode: 400);

        await using var updateCmd = db.CreateCommand();
        updateCmd.CommandText = """
            UPDATE dbo.channels
            SET e2ee_enabled_at = SYSUTCDATETIME()
            OUTPUT INSERTED.e2ee_enabled_at
            WHERE id = @channelId
        """;
        updateCmd.Parameters.AddWithValue("@channelId", cid);
        var newEnabledAt = (DateTime)(await updateCmd.ExecuteScalarAsync(http.RequestAborted))!;

        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        var data = new { channel_id = Id(cid), enabled = true, enabled_at = newEnabledAt.ToString("O"), user_id = Id(userId) };
        foreach (var member in members)
            events.PublishToUser(member, "CHANNEL_E2EE_UPDATE", data);

        return Results.Json(ChannelE2eeResponse(cid, newEnabledAt));
    }

    // ========================================================================
    // Per-Message Encrypted Key Backup Pool
    // ========================================================================

    private static readonly Regex MessageIdPattern = new("^[0-9]{1,20}$", RegexOptions.Compiled);
    private static readonly Regex WrappedKeyPattern = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);

    private static async Task<IResult> UploadBackupKeys(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        if (!body.TryGetProperty("keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Array)
            throw InvalidBackup();

        var entries = new List<(string MessageId, string Enc, string Wrapped)>();
        foreach (var k in keysEl.EnumerateArray())
        {
            var messageId = k.TryGetProperty("message_id", out var mid) ? mid.GetString() : null;
            var enc = k.TryGetProperty("enc", out var e) ? e.GetString() : null;
            var wrapped = k.TryGetProperty("wrapped", out var w) ? w.GetString() : null;
            if (messageId == null || !MessageIdPattern.IsMatch(messageId) || DecodeKey(enc, 32) == null ||
                wrapped == null || !WrappedKeyPattern.IsMatch(wrapped))
                throw InvalidBackup();
            entries.Add((messageId, enc!, wrapped));
        }

        if (entries.Count > 100 || entries.Select(e => e.MessageId).Distinct().Count() != entries.Count)
            throw InvalidBackup();

        if (entries.Count == 0) return Results.StatusCode(204);

        await using var db = await OpenDb(http);

        await using (var backupCheck = db.CreateCommand())
        {
            backupCheck.CommandText = "SELECT 1 FROM dbo.e2ee_backups WHERE user_id = @userId";
            backupCheck.Parameters.AddWithValue("@userId", userId);
            if (await backupCheck.ExecuteScalarAsync(http.RequestAborted) == null)
                throw NoBackup();
        }

        // Only keys for messages in channels the user currently belongs to are persisted.
        var parsedIds = new List<long>();
        foreach (var e in entries)
            if (long.TryParse(e.MessageId, out var parsed))
                parsedIds.Add(parsed);

        var known = new HashSet<string>();
        if (parsedIds.Count > 0)
        {
            await using var knownCmd = db.CreateCommand();
            knownCmd.CommandText = $"""
                SELECT DISTINCT m.id FROM dbo.messages m
                INNER JOIN dbo.recipients r ON r.channel_id = m.channel_id AND r.user_id = @userId
                WHERE m.id IN ({string.Join(",", parsedIds.Select((_, i) => $"@id{i}"))})
            """;
            knownCmd.Parameters.AddWithValue("@userId", userId);
            for (int i = 0; i < parsedIds.Count; i++)
                knownCmd.Parameters.AddWithValue($"@id{i}", parsedIds[i]);
            await using var reader = await knownCmd.ExecuteReaderAsync(http.RequestAborted);
            while (await reader.ReadAsync(http.RequestAborted))
                known.Add(Id(reader.GetInt64(0)));
        }

        foreach (var row in entries.Where(e => known.Contains(e.MessageId)))
        {
            await using var mergeCmd = db.CreateCommand();
            mergeCmd.CommandText = """
                UPDATE dbo.e2ee_message_backup_keys
                SET enc = @enc, wrapped = @wrapped, created_at = SYSUTCDATETIME()
                WHERE user_id = @userId AND message_id = @messageId;
                IF @@ROWCOUNT = 0
                BEGIN
                    BEGIN TRY
                        INSERT INTO dbo.e2ee_message_backup_keys (user_id, message_id, enc, wrapped, created_at)
                        VALUES (@userId, @messageId, @enc, @wrapped, SYSUTCDATETIME());
                    END TRY
                    BEGIN CATCH
                        IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
                    END CATCH
                END
            """;
            mergeCmd.Parameters.AddWithValue("@userId", userId);
            mergeCmd.Parameters.AddWithValue("@messageId", long.Parse(row.MessageId));
            mergeCmd.Parameters.AddWithValue("@enc", row.Enc);
            mergeCmd.Parameters.AddWithValue("@wrapped", row.Wrapped);
            await mergeCmd.ExecuteNonQueryAsync(http.RequestAborted);
        }

        return Results.StatusCode(204);
    }

    private static async Task<IResult> QueryBackupKeys(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        if (!body.TryGetProperty("message_ids", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
            throw InvalidBackup();

        var messageIds = new List<string>();
        foreach (var idEl in idsEl.EnumerateArray())
        {
            var id = idEl.GetString();
            if (id == null || !MessageIdPattern.IsMatch(id))
                throw InvalidBackup();
            messageIds.Add(id);
        }
        if (messageIds.Count > 100)
            throw InvalidBackup();

        var keys = new List<object>();
        var parsed = messageIds
            .Select(id => long.TryParse(id, out var v) ? v : (long?)null)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .Distinct()
            .ToList();

        if (parsed.Count > 0)
        {
            await using var db = await OpenDb(http);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT message_id, enc, wrapped FROM dbo.e2ee_message_backup_keys
                WHERE user_id = @userId AND message_id IN ({string.Join(",", parsed.Select((_, i) => $"@id{i}"))})
            """;
            cmd.Parameters.AddWithValue("@userId", userId);
            for (int i = 0; i < parsed.Count; i++)
                cmd.Parameters.AddWithValue($"@id{i}", parsed[i]);

            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            while (await reader.ReadAsync(http.RequestAborted))
                keys.Add(new { message_id = Id(reader.GetInt64(0)), enc = reader.GetString(1), wrapped = reader.GetString(2) });
        }

        return Results.Json(new { keys });
    }
}
