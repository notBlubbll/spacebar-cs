// SPDX-License-Identifier: AGPL-3.0-or-later
// E2EE (DAVE Protocol) endpoints for end-to-end encrypted DMs.
// Ported from discord-oss/src/api/routes/users/@me/e2ee and /e2ee.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSec.Cryptography;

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

    // Node crypto.verify(null, utf8, createPublicKey({kty:OKP,crv:Ed25519}), base64url sig): raw
    // Ed25519 (RFC 8032), not Ed25519ph. ECDsa.Create rejects a 32-byte OKP key on this runtime
    // (it requires Q.Y), so verification uses libsodium. Checked against a signature Node's
    // crypto.verify accepts for the same public key and message.
    internal static bool VerifyEd25519(string publicKey, string message, string signature)
    {
        var pubBytes = DecodeKey(publicKey, 32);
        var sigBytes = DecodeKey(signature, 64);
        if (pubBytes == null || sigBytes == null) return false;
        try
        {
            var key = PublicKey.Import(SignatureAlgorithm.Ed25519, pubBytes, KeyBlobFormat.RawPublicKey);
            return SignatureAlgorithm.Ed25519.Verify(key, Encoding.UTF8.GetBytes(message), sigBytes);
        }
        catch (CryptographicException) { return false; }
        catch (ArgumentException) { return false; }
        catch (FormatException) { return false; }
    }

    private static async Task<SqlConnection> OpenDb(HttpContext http)
    {
        return await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
    }

    // e2ee.ts e2eeUserKeys: publish the backup key only when it was sealed to the current identity.
    private static async Task<object?> BackupPublicKey(SqlConnection db, long userId, string? identityKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(identityKey)) return null;
        var row = await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking()
            .Where(b => b.UserId == userId && b.IdentityKey == identityKey)
            .Select(b => new { b.BackupPublicKey, b.BackupKeySignature })
            .FirstOrDefaultAsync(ct));
        return row is null ? null : new { public_key = row.BackupPublicKey, signature = row.BackupKeySignature };
    }

    // e2ee.ts revokeStaleE2eeDevices: a device whose session row is gone can never be re-signed,
    // so revoke it and notify the owner plus everyone sharing a DM/group-DM channel with them.
    internal static async Task RevokeStaleE2eeDevices(SqlConnection db, long userId, IServiceProvider services, CancellationToken ct)
    {
        var live = await EfAdminReads.Read(db, null, ctx => ctx.Sessions.AsNoTracking()
            .Where(s => s.UserId == userId).Select(s => s.SessionId).ToListAsync(ct));
        var liveIds = new HashSet<string>(live, StringComparer.Ordinal);
        var devices = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking()
            .Where(d => d.UserId == userId && d.Status != "revoked")
            .Select(d => new { d.Id, d.SessionId }).ToListAsync(ct));
        var stale = devices.Where(d => d.SessionId == null || !liveIds.Contains(d.SessionId)).Select(d => d.Id).ToList();
        if (stale.Count == 0) return;

        var revokedAt = DateTime.UtcNow;
        await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => stale.Contains(d.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "revoked").SetProperty(d => d.RevokedAt, revokedAt), ct));

        var peers = await EfAdminReads.Read(db, null, ctx =>
            (from mine in ctx.Recipients.AsNoTracking()
             where mine.UserId == userId
             join peer in ctx.Recipients.AsNoTracking() on mine.ChannelId equals peer.ChannelId
             select peer.UserId).Distinct().ToListAsync(ct));
        var events = services.GetRequiredService<SpacebarEvents>();
        foreach (var target in new HashSet<long>(peers) { userId })
            events.PublishToUser(target, "E2EE_DEVICES_UPDATE", new { user_id = Id(userId) });
    }

    // ========================================================================
    // Device Endpoints
    // ========================================================================

    private static async Task<IResult> ListDevices(HttpContext http)
    {
        var userId = UserId(http);
        await using var db = await OpenDb(http);
        var deviceRows = await EfAdminReads.Read(db, null, ctx =>
            (from d in ctx.E2eeDevices.AsNoTracking()
             join s in ctx.Sessions.AsNoTracking().Where(s => s.UserId == userId) on d.SessionId equals s.SessionId into sessions
             from s in sessions.DefaultIfEmpty()
             where d.UserId == userId
             orderby d.CreatedAt
             select new
             {
                 d.Id, d.Name, d.SigningKey, d.IdentitySignature, d.Status, d.PrekeyId, d.PrekeyPublic, d.PrekeySignature, d.CreatedAt, d.SessionId,
                 LastSeen = s == null ? (DateTime?)null : s.LastSeen,
                 ClientInfo = s == null ? null : s.ClientInfo
             }).ToListAsync(http.RequestAborted));
        var devices = new List<object>();
        foreach (var row in deviceRows)
        {
            var clientInfo = row.ClientInfo is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(row.ClientInfo);
            devices.Add(new
            {
                device_id = row.Id,
                name = row.Name,
                signing_key = row.SigningKey,
                identity_signature = row.IdentitySignature,
                status = row.Status,
                prekey = new { id = row.PrekeyId, public_key = row.PrekeyPublic, signature = row.PrekeySignature },
                created_at = row.CreatedAt.ToString("O"),
                session = row.SessionId == null ? null : new
                {
                    signed_in = row.LastSeen.HasValue,
                    last_seen = row.LastSeen?.ToString("O"),
                    os = clientInfo?.TryGetProperty("os", out var os) == true ? os.GetString() : null,
                    browser = clientInfo?.TryGetProperty("browser", out var browser) == true ? browser.GetString() : null
                }
            });
        }

        var identity = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == userId)
            .Select(i => new { i.PublicKey, i.PreviousKey, i.RotationSignature, i.CreatedAt }).FirstOrDefaultAsync(http.RequestAborted));
        string? identityKey = identity?.PublicKey, previousKey = identity?.PreviousKey, rotationSig = identity?.RotationSignature;
        DateTime? identityCreated = identity?.CreatedAt;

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
        var identityKey = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == userId).Select(i => i.PublicKey).FirstOrDefaultAsync(http.RequestAborted));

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
        var existing = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => new { d.UserId, d.Status }).FirstOrDefaultAsync(http.RequestAborted));
        string? existingStatus = existing?.Status;
        long? existingUserId = existing?.UserId;

        if (existingUserId != null)
        {
            if (existingUserId != userId || existingStatus == "revoked")
                throw UnknownDevice();

            // Update existing device
            await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.Id == deviceId && d.UserId == userId).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.IdentitySignature, identitySig)
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.Name, name)
                .SetProperty(d => d.PrekeyId, prekeyId)
                .SetProperty(d => d.PrekeyPublic, prekeyPublic!)
                .SetProperty(d => d.PrekeySignature, prekeySig!)
                .SetProperty(d => d.PrekeyUpdatedAt, now)
                .SetProperty(d => d.SessionId, sessionId), http.RequestAborted));
        }
        else
        {
            // Insert new device
            await EfAdminReads.Write(db, null, ctx =>
            {
                ctx.E2eeDevices.Add(new Data.Entities.E2eeDevice
                {
                    Id = deviceId, UserId = userId, Name = name, SigningKey = signingKey, IdentitySignature = identitySig, Status = status,
                    PrekeyId = prekeyId, PrekeyPublic = prekeyPublic!, PrekeySignature = prekeySig!, PrekeyUpdatedAt = now, SessionId = sessionId, CreatedAt = now
                });
                return ctx.SaveChangesAsync(http.RequestAborted);
            });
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

        var revokedAt = DateTime.UtcNow;
        var affected = await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.Id == deviceId && d.UserId == userId && d.Status != "revoked")
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "revoked").SetProperty(d => d.RevokedAt, revokedAt), http.RequestAborted));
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
        var current = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking()
            .Where(d => d.Id == deviceId && d.UserId == userId)
            .Select(d => new { d.SigningKey, d.PrekeyId, d.Status })
            .FirstOrDefaultAsync(http.RequestAborted));
        if (current is null)
            return Results.Json(new { code = 10006, message = "Unknown device" }, statusCode: 404);
        var signingKey = current.SigningKey;
        var currentPrekeyId = current.PrekeyId;
        var status = current.Status;

        if (status == "revoked")
            return Results.Json(new { code = 10006, message = "Unknown device" }, statusCode: 404);

        if (prekeyId <= currentPrekeyId)
            throw InvalidSignature();

        if (!VerifyEd25519(signingKey!, PrekeyMessage(deviceId, prekeyId, prekeyPublic!), prekeySig!))
            throw InvalidSignature();

        var updated = DateTime.UtcNow;
        await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.Id == deviceId && d.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.PrekeyId, prekeyId)
            .SetProperty(d => d.PrekeyPublic, prekeyPublic!)
            .SetProperty(d => d.PrekeySignature, prekeySig!)
            .SetProperty(d => d.PrekeyUpdatedAt, updated), http.RequestAborted));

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
        var existingKey = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == userId).Select(i => i.PublicKey).FirstOrDefaultAsync(http.RequestAborted));

        if (existingKey == null)
        {
            // Create new identity
            await EfAdminReads.Write(db, null, ctx =>
            {
                ctx.E2eeIdentities.Add(new Data.Entities.E2eeIdentity { UserId = userId, PublicKey = publicKey!, CreatedAt = DateTime.UtcNow });
                return ctx.SaveChangesAsync(http.RequestAborted);
            });
        }
        else if (existingKey != publicKey)
        {
            // Rotate identity - requires signature from old key
            if (string.IsNullOrEmpty(previousSig))
                throw IdentityExists();

            if (!VerifyEd25519(existingKey, RotationMessage(userId, existingKey, publicKey!), previousSig))
                throw IdentityExists();

            // Update identity with rotation record
            await EfAdminReads.Write(db, null, ctx => ctx.E2eeIdentities.Where(i => i.UserId == userId).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.PublicKey, publicKey!)
                .SetProperty(i => i.PreviousKey, existingKey)
                .SetProperty(i => i.RotationSignature, previousSig), http.RequestAborted));

            // Mark all devices as pending (need re-signing with new identity)
            await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.UserId == userId && d.Status != "revoked")
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "pending").SetProperty(d => d.IdentitySignature, (string?)null), http.RequestAborted));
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
        var deviceRows = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking().Where(d => d.UserId == userId).OrderBy(d => d.CreatedAt)
            .Select(d => new { d.Id, d.Name, d.SigningKey, d.IdentitySignature, d.Status, d.PrekeyId, d.PrekeyPublic, d.PrekeySignature, d.CreatedAt })
            .ToListAsync(http.RequestAborted));
        var devices = deviceRows.Select(row => (object)new
        {
            device_id = row.Id,
            name = row.Name,
            signing_key = row.SigningKey,
            identity_signature = row.IdentitySignature,
            status = row.Status,
            prekey = new { id = row.PrekeyId, public_key = row.PrekeyPublic, signature = row.PrekeySignature },
            created_at = row.CreatedAt.ToString("O")
        }).ToList();

        var identity = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == userId)
            .Select(i => new { i.PublicKey, i.PreviousKey, i.RotationSignature, i.CreatedAt }).FirstOrDefaultAsync(http.RequestAborted));
        string? identityKey = identity?.PublicKey, previousKey = identity?.PreviousKey, rotationSig = identity?.RotationSignature;
        DateTime? identityCreated = identity?.CreatedAt;

        // Get encrypted channel IDs
        var channelIds = await EfAdminReads.Read(db, null, ctx =>
            (from c in ctx.Channels.AsNoTracking()
             join r in ctx.Recipients.AsNoTracking() on c.Id equals r.ChannelId
             where r.UserId == userId && (c.Type == 1 || c.Type == 3 || c.E2eeEnabledAt != null)
             select c.Id).Distinct().ToListAsync(http.RequestAborted));
        var channels = channelIds.Select(Id).ToList();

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
        var data = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Data).FirstOrDefaultAsync(http.RequestAborted));
        var hash = OfficialCommunications.UserDataText(data, "hash");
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
        var data = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Data).FirstOrDefaultAsync(http.RequestAborted));
        var hash = OfficialCommunications.UserDataText(data, "hash");
        if (string.IsNullOrEmpty(hash) || !BCrypt.Net.BCrypt.Verify(password, hash))
            throw PasswordMismatch();

        // Revoke all devices
        var revokedAt = DateTime.UtcNow;
        await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.UserId == userId && d.Status != "revoked")
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "revoked").SetProperty(d => d.RevokedAt, revokedAt), http.RequestAborted));

        // Delete recovery, backup keys, backup, identity (same order as the previous per-table deletes).
        await EfAdminReads.Write(db, null, async ctx =>
        {
            await ctx.E2eeRecoveries.Where(r => r.UserId == userId).ExecuteDeleteAsync(http.RequestAborted);
            await ctx.E2eeBackupKeys.Where(k => k.UserId == userId).ExecuteDeleteAsync(http.RequestAborted);
            await ctx.E2eeBackups.Where(b => b.UserId == userId).ExecuteDeleteAsync(http.RequestAborted);
            return await ctx.E2eeIdentities.Where(i => i.UserId == userId).ExecuteDeleteAsync(http.RequestAborted);
        });

        // Create new identity
        await EfAdminReads.Write(db, null, ctx =>
        {
            ctx.E2eeIdentities.Add(new Data.Entities.E2eeIdentity { UserId = userId, PublicKey = publicKey!, CreatedAt = DateTime.UtcNow });
            return ctx.SaveChangesAsync(http.RequestAborted);
        });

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

        var row = await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking().FirstOrDefaultAsync(b => b.UserId == userId, http.RequestAborted));
        if (row is null)
            return Results.Json(null as object);

        return Results.Json(new
        {
            mode = row.Mode,
            kdf = JsonSerializer.Deserialize<JsonElement>(row.Kdf),
            salt = row.Salt,
            wrapped_secret = row.WrappedSecret,
            identity_key = row.IdentityKey,
            wrapped_identity = row.WrappedIdentity,
            backup_public_key = row.BackupPublicKey,
            backup_key_signature = row.BackupKeySignature,
            wrapped_backup_key = row.WrappedBackupKey,
            version = row.Version,
            trust = row.Trust is null ? null : new { version = row.TrustVersion, data = row.Trust }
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
        var currentIdentity = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == userId).Select(i => i.PublicKey).FirstOrDefaultAsync(http.RequestAborted));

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
                await EfAdminReads.Write(db, null, ctx =>
                {
                    ctx.E2eeBackups.Add(new Data.Entities.E2eeBackup
                    {
                        UserId = userId, Mode = mode, Kdf = kdfJson, Salt = salt!, WrappedSecret = wrappedSecret, IdentityKey = identityKey!,
                        WrappedIdentity = wrappedIdentity, BackupPublicKey = backupPublicKey!, BackupKeySignature = backupKeySig,
                        WrappedBackupKey = wrappedBackupKey, Version = 1, UpdatedAt = DateTime.UtcNow
                    });
                    return ctx.SaveChangesAsync(http.RequestAborted);
                });
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException sql && sql.Number is 2601 or 2627)
            {
                throw BackupConflict();
            }
        }
        else
        {
            // Update existing backup
            var touched = DateTime.UtcNow;
            var affected = await EfAdminReads.Write(db, null, ctx => ctx.E2eeBackups.Where(b => b.UserId == userId && b.Version == version).ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Mode, mode)
                .SetProperty(b => b.Kdf, kdfJson)
                .SetProperty(b => b.Salt, salt!)
                .SetProperty(b => b.WrappedSecret, wrappedSecret)
                .SetProperty(b => b.IdentityKey, identityKey!)
                .SetProperty(b => b.WrappedIdentity, wrappedIdentity)
                .SetProperty(b => b.BackupPublicKey, backupPublicKey!)
                .SetProperty(b => b.BackupKeySignature, backupKeySig)
                .SetProperty(b => b.WrappedBackupKey, wrappedBackupKey)
                .SetProperty(b => b.Version, b => b.Version + 1)
                .SetProperty(b => b.UpdatedAt, touched), http.RequestAborted));
            if (affected == 0)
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

        var touched = DateTime.UtcNow;
        var affected = await EfAdminReads.Write(db, null, ctx => ctx.E2eeBackups.Where(b => b.UserId == userId && b.Version == version).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.Mode, mode)
            .SetProperty(b => b.Kdf, kdfJson)
            .SetProperty(b => b.Salt, salt!)
            .SetProperty(b => b.WrappedSecret, wrappedSecret)
            .SetProperty(b => b.Version, b => b.Version + 1)
            .SetProperty(b => b.UpdatedAt, touched), http.RequestAborted));
        if (affected == 0)
        {
            if (!await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking().AnyAsync(b => b.UserId == userId, http.RequestAborted)))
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

        var affected = await EfAdminReads.Write(db, null, ctx => ctx.E2eeBackups.Where(b => b.UserId == userId && b.TrustVersion == version).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.Trust, data)
            .SetProperty(b => b.TrustVersion, b => b.TrustVersion + 1), http.RequestAborted));
        if (affected == 0)
        {
            if (!await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking().AnyAsync(b => b.UserId == userId, http.RequestAborted)))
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

    // discord-oss e2eeRecovery.ts + routes/users/@me/e2ee/backup/escrow.ts. The master key is
    // E2EE_RECOVERY_MASTER_KEY (64 hex or 32-byte base64url); without it the routes stay
    // unavailable instead of silently storing a secret no one can open.
    private static async Task<IResult> GetRecoveryStatus(HttpContext http)
    {
        if (!E2eeRecovery.Configured) return Results.Json(new { ready = false });
        var userId = UserId(http);
        await using var db = await OpenDb(http);

        var row = await EfAdminReads.Read(db, null, ctx =>
            (from i in ctx.E2eeIdentities.AsNoTracking()
             join b in ctx.E2eeBackups.AsNoTracking() on i.UserId equals b.UserId into backups
             from b in backups.DefaultIfEmpty()
             join r in ctx.E2eeRecoveries.AsNoTracking() on i.UserId equals r.UserId into recoveries
             from r in recoveries.DefaultIfEmpty()
             where i.UserId == userId
             select new
             {
                 IdentityKey = i.PublicKey,
                 BackupIdentityKey = b == null ? null : b.IdentityKey,
                 BackupPublicKey = b == null ? null : b.BackupPublicKey,
                 BackupVersion = b == null ? (int?)null : b.Version,
                 WrappedIdentity = b == null ? null : b.WrappedIdentity,
                 WrappedBackupKey = b == null ? null : b.WrappedBackupKey,
                 BackupKeySignature = b == null ? null : b.BackupKeySignature,
                 RecoveryIdentityKey = r == null ? null : r.IdentityKey,
                 RecoveryBackupKey = r == null ? null : r.BackupPublicKey,
                 RecoverySecret = r == null ? null : r.EncryptedSecret
             }).FirstOrDefaultAsync(http.RequestAborted));
        if (row is null)
            return Results.Json(new { ready = false });

        var identityKey = row.IdentityKey;
        var backupIdentityKey = row.BackupIdentityKey;
        var backupPublicKey = row.BackupPublicKey;
        var backupVersion = row.BackupVersion ?? 0;
        var recoveryIdentityKey = row.RecoveryIdentityKey;
        var recoveryBackupKey = row.RecoveryBackupKey;

        if (backupIdentityKey != identityKey || recoveryIdentityKey != identityKey || recoveryBackupKey != backupPublicKey
            || row.RecoverySecret is null)
            return Results.Json(new { ready = false });

        var secret = E2eeRecovery.Open(userId, identityKey, backupPublicKey!, row.RecoverySecret);
        if (secret is null || !E2eeRecovery.ValidateBackupSecret(userId, identityKey, backupPublicKey!,
                row.WrappedIdentity!, row.WrappedBackupKey!, row.BackupKeySignature!, secret))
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
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);

        var identityKey = body.TryGetProperty("identity_key", out var ik) ? ik.GetString() : null;
        var version = body.TryGetProperty("backup_version", out var v) && v.TryGetInt32(out var parsedVersion) ? parsedVersion : 0;
        var deviceId = body.TryGetProperty("device_id", out var did) ? did.GetString() : null;
        var backupSecret = body.TryGetProperty("backup_secret", out var bs) ? bs.GetString() : null;
        var signature = body.TryGetProperty("signature", out var sig) ? sig.GetString() : null;

        if (DecodeKey(backupSecret, 32) == null || version < 1 || string.IsNullOrEmpty(deviceId))
            throw InvalidBackup();
        if (!E2eeRecovery.Configured) throw Unsupported();

        await using var db = await OpenDb(http);

        var identity = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking()
            .Where(i => i.UserId == userId).Select(i => i.PublicKey).FirstOrDefaultAsync(http.RequestAborted));
        var backup = await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking()
            .Where(b => b.UserId == userId)
            .Select(b => new { b.IdentityKey, b.BackupPublicKey, b.Version, b.WrappedIdentity, b.WrappedBackupKey, b.BackupKeySignature })
            .FirstOrDefaultAsync(http.RequestAborted));
        if (identity is null || backup is null) throw NoBackup();
        if (identity != identityKey || backup.IdentityKey != identity || backup.Version != version) throw BackupConflict();

        var device = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking()
            .Where(d => d.Id == deviceId && d.UserId == userId)
            .Select(d => new { d.Status, d.SessionId, d.SigningKey, d.IdentitySignature })
            .FirstOrDefaultAsync(http.RequestAborted));
        if (device is null || device.Status != "active" || device.SessionId != SessionId(http)) throw UnknownDevice();
        if (string.IsNullOrEmpty(device.IdentitySignature)
            || !VerifyEd25519(identity, DeviceMessage(userId, deviceId!, device.SigningKey), device.IdentitySignature))
            throw InvalidSignature();
        if (!VerifyEd25519(identity, E2eeRecovery.RecoveryProof(userId, identityKey!, version, deviceId!, backupSecret!), signature))
            throw InvalidSignature();
        if (!E2eeRecovery.ValidateBackupSecret(userId, identity, backup.BackupPublicKey, backup.WrappedIdentity,
                backup.WrappedBackupKey, backup.BackupKeySignature, backupSecret!))
            throw InvalidBackup();

        var sealedSecret = E2eeRecovery.Seal(userId, identity, backup.BackupPublicKey, backupSecret!) ?? throw Unsupported();
        var updatedAt = DateTime.UtcNow;
        await EfAdminReads.Write(db, null, async ctx =>
        {
            var row = await ctx.E2eeRecoveries.FirstOrDefaultAsync(r => r.UserId == userId, http.RequestAborted);
            if (row is null)
            {
                ctx.E2eeRecoveries.Add(new Data.Entities.E2eeRecovery
                {
                    UserId = userId, IdentityKey = identity, BackupPublicKey = backup.BackupPublicKey,
                    BackupVersion = version, EncryptedSecret = sealedSecret, UpdatedAt = updatedAt
                });
            }
            else
            {
                row.IdentityKey = identity;
                row.BackupPublicKey = backup.BackupPublicKey;
                row.BackupVersion = version;
                row.EncryptedSecret = sealedSecret;
                row.UpdatedAt = updatedAt;
            }
            return await ctx.SaveChangesAsync(http.RequestAborted);
        });
        return Results.StatusCode(204);
    }

    private static async Task<IResult> RecoverWithPassword(HttpContext http)
    {
        var userId = UserId(http);
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
        var password = body.TryGetProperty("password", out var p) ? p.GetString() : null;
        if (string.IsNullOrEmpty(password)) throw PasswordMismatch();
        if (!E2eeRecovery.Configured) throw Unsupported();

        await using var db = await OpenDb(http);
        var data = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Data).FirstOrDefaultAsync(http.RequestAborted));
        var hash = OfficialCommunications.UserDataText(data, "hash");
        if (string.IsNullOrEmpty(hash) || !BCrypt.Net.BCrypt.Verify(password, hash)) throw PasswordMismatch();

        var row = await EfAdminReads.Read(db, null, ctx =>
            (from i in ctx.E2eeIdentities.AsNoTracking()
             join b in ctx.E2eeBackups.AsNoTracking() on i.UserId equals b.UserId
             join r in ctx.E2eeRecoveries.AsNoTracking() on i.UserId equals r.UserId
             where i.UserId == userId
             select new
             {
                 IdentityKey = i.PublicKey,
                 BackupIdentityKey = b.IdentityKey, b.BackupPublicKey, b.WrappedIdentity, b.WrappedBackupKey, b.BackupKeySignature,
                 RecoveryIdentityKey = r.IdentityKey, RecoveryBackupKey = r.BackupPublicKey, RecoverySecret = r.EncryptedSecret
             }).FirstOrDefaultAsync(http.RequestAborted));
        if (row is null) throw NoBackup();
        if (row.IdentityKey != row.RecoveryIdentityKey || row.BackupIdentityKey != row.RecoveryIdentityKey
            || row.BackupPublicKey != row.RecoveryBackupKey) throw BackupConflict();

        var secret = E2eeRecovery.Open(userId, row.IdentityKey, row.BackupPublicKey, row.RecoverySecret) ?? throw InvalidBackup();
        if (!E2eeRecovery.ValidateBackupSecret(userId, row.IdentityKey, row.BackupPublicKey,
                row.WrappedIdentity, row.WrappedBackupKey, row.BackupKeySignature, secret))
            throw InvalidBackup();
        return Results.Json(new { backup_secret = secret });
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
            var count = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking().CountAsync(d => deviceIds.Contains(d.Id) && d.UserId == userId && d.Status != "revoked", http.RequestAborted));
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
            var revokedAt = DateTime.UtcNow;
            var affected = await EfAdminReads.Write(db, null, ctx => ctx.E2eeDevices.Where(d => d.Id == toDevice && d.UserId == userId && d.Status == "pending")
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "revoked").SetProperty(d => d.RevokedAt, revokedAt), http.RequestAborted));
            if (affected > 0)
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

        var friends = await EfAdminReads.Read(db, null, ctx => ctx.Relationships.AsNoTracking()
            .Where(r => r.FromId == userId && r.Type == 1 && targets.Contains(r.ToId))
            .Select(r => r.ToId).ToListAsync(ct));
        foreach (var id in friends) allowed.Add(id);

        var shared = await EfAdminReads.Read(db, null, ctx =>
        {
            var mine = ctx.Recipients.AsNoTracking().Where(r => r.UserId == userId).Select(r => r.ChannelId);
            var current = ctx.Recipients.AsNoTracking().Where(r => mine.Contains(r.ChannelId) && targets.Contains(r.UserId)).Select(r => r.UserId);
            var former = ctx.FormerRecipients.AsNoTracking().Where(f => mine.Contains(f.ChannelId) && targets.Contains(f.UserId)).Select(f => f.UserId);
            return current.Union(former).Distinct().ToListAsync(ct);
        });
        foreach (var id in shared) allowed.Add(id);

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
                var memberIds = await EfAdminReads.Read(db, null, ctx => ctx.Recipients.AsNoTracking().Where(r => r.ChannelId == long.Parse(channelId)).Select(r => r.UserId).ToListAsync(http.RequestAborted));
                channelMembers = new List<string>();
                bool userInChannel = false;
                foreach (var member in memberIds)
                {
                    var memberId = Id(member);
                    channelMembers.Add(memberId);
                    if (memberId == Id(userId)) userInChannel = true;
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
                var deviceRows = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking().Where(d => d.UserId == targetId).OrderBy(d => d.CreatedAt)
                    .Select(d => new { d.Id, d.SigningKey, d.IdentitySignature, d.Status, d.PrekeyId, d.PrekeyPublic, d.PrekeySignature })
                    .ToListAsync(http.RequestAborted));
                var devices = deviceRows.Select(row => (object)new
                {
                    device_id = row.Id,
                    signing_key = row.SigningKey,
                    identity_signature = row.IdentitySignature,
                    status = row.Status,
                    prekey = new { id = row.PrekeyId, public_key = row.PrekeyPublic, signature = row.PrekeySignature }
                }).ToList();

                var identity = await EfAdminReads.Read(db, null, ctx => ctx.E2eeIdentities.AsNoTracking().Where(i => i.UserId == targetId)
                    .Select(i => new { i.PublicKey, i.PreviousKey, i.RotationSignature, i.CreatedAt }).FirstOrDefaultAsync(http.RequestAborted));
                string? identityKey = identity?.PublicKey, previousKey = identity?.PreviousKey, rotationSig = identity?.RotationSignature;
                DateTime? identityCreated = identity?.CreatedAt;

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

        // embeds.ts getOrUpdateEmbedCache is cache-first: every URL with a cache row gets a key
        // (even an empty card array), and only uncached URLs are generated. generateEmbedSingle
        // returns null when external requests are off, so a miss stays keyless.
        var embeds = new Dictionary<string, object>();
        var previews = http.RequestServices.GetService<MessagePreviewService>();
        if (urls.Count > 0 && previews?.Policy is { } policy)
        {
            var cache = new PreviewCache(policy, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
            var generator = policy.Enabled && previews.Http is { } transport ? new PreviewGenerator(policy, transport) : null;
            await using var db = await OpenDb(http);
            foreach (var url in urls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
                var (stored, fresh) = await cache.Read(db, uri, http.RequestAborted);
                if (fresh)
                {
                    embeds[url] = stored.Select(node => cache.Rehydrate(uri, node)).OfType<JsonObject>().ToList();
                    continue;
                }
                if (generator == null) continue;
                try
                {
                    if (await generator.Generate(uri, http.RequestAborted) is JsonObject card)
                    {
                        await cache.Write(db, uri, card, http.RequestAborted);
                        embeds[url] = new List<JsonObject> { card };
                    }
                }
                catch (Exception ex) when (ex is PreviewFailure or HttpRequestException
                    || ex is OperationCanceledException && !http.RequestAborted.IsCancellationRequested) { }
            }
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
            var soundIds = custom.Select(r => long.Parse(r.SoundId)).ToArray();
            var rows = await EfAdminReads.Read(db, null, ctx => ctx.SoundboardSounds.AsNoTracking()
                .Where(s => s.Available && soundIds.Contains(s.Id))
                .Select(s => new { s.Id, s.GuildId, s.Name, s.UserId, s.Volume, s.EmojiId, s.EmojiName, s.Available })
                .ToListAsync(http.RequestAborted));
            foreach (var row in rows)
            {
                if (!custom.Any(r => r.SoundId == Id(row.Id) && r.GuildId == Id(row.GuildId))) continue;
                sounds.Add(new
                {
                    sound_id = Id(row.Id),
                    guild_id = Id(row.GuildId),
                    name = row.Name,
                    user_id = row.UserId is { } user ? Id(user) : null,
                    volume = row.Volume,
                    emoji_id = row.EmojiId is { } emoji ? Id(emoji) : null,
                    emoji_name = row.EmojiName,
                    available = row.Available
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
        var channel = await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking().Where(c => c.Id == channelId).Select(c => new { c.Type, c.E2eeEnabledAt }).FirstOrDefaultAsync(ct));
        if (channel is null) return (false, 0, null, new List<long>());
        var members = await EfAdminReads.Read(db, null, ctx => ctx.Recipients.AsNoTracking().Where(r => r.ChannelId == channelId).Select(r => r.UserId).ToListAsync(ct));
        return (true, channel.Type, channel.E2eeEnabledAt, members);
    }

    // "Private by default": DM/group DM channels are considered encrypted from their first
    // e2ee-aware read/write even if no client ever called PUT. Mirrors discord-oss's
    // Channel.ensureDefaultPrivateEncryption, which — unlike the explicit PUT enable path — does
    // NOT gate on recipients having active devices, but DOES notify every recipient via
    // CHANNEL_E2EE_UPDATE the moment it actually flips (not on a no-op/race-lost call).
    internal static async Task<DateTime?> EnsureDefaultPrivateEncryption(HttpContext http, SqlConnection db, long channelId, int type, DateTime? current, List<long> members, long actorUserId, CancellationToken ct)
    {
        if (current != null || !IsE2eeChannelType(type)) return current;

        // OUTPUT INTO keeps the server clock and the SqlClient DateTime kind the response formats
        // with. A bare OUTPUT is rejected with SQL error 334 whenever dbo.channels has an enabled
        // trigger applicable to the DML, and the table already carries tr_channels_delete.
        var stamped = await EfAdminReads.Read(db, null, ctx => ctx.Database.QueryScalarsAsync<DateTime>("""
            DECLARE @changed TABLE (e2ee_enabled_at datetime2(6));
            UPDATE dbo.channels
            SET e2ee_enabled_at = SYSUTCDATETIME()
            OUTPUT INSERTED.e2ee_enabled_at INTO @changed
            WHERE id = @channelId AND e2ee_enabled_at IS NULL;
            SELECT e2ee_enabled_at FROM @changed;
            """, ct, new SqlParameter("@channelId", SqlDbType.BigInt) { Value = channelId }));
        if (stamped.Count == 1 && stamped[0] is DateTime dt)
        {
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            var data = new { channel_id = Id(channelId), enabled = true, enabled_at = dt.ToString("O"), user_id = Id(actorUserId) };
            foreach (var member in members)
                events.PublishToUser(member, "CHANNEL_E2EE_UPDATE", data);
            return dt;
        }

        // Lost the race to a concurrent request: re-read the value it set, no event of our own.
        return await EfAdminReads.Read(db, null, ctx => ctx.Channels.AsNoTracking().Where(c => c.Id == channelId).Select(c => c.E2eeEnabledAt).FirstOrDefaultAsync(ct));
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
            var active = await EfAdminReads.Read(db, null, ctx => ctx.E2eeDevices.AsNoTracking()
                .Where(d => d.Status == "active" && members.Contains(d.UserId))
                .Select(d => d.UserId).Distinct().ToListAsync(http.RequestAborted));
            foreach (var id in active) activeUsers.Add(id);
        }

        var missing = members.Where(m => !activeUsers.Contains(m)).ToList();
        if (missing.Count > 0)
            return Results.Json(new
            {
                code = 90007,
                message = "E2EE_RECIPIENT_NO_DEVICES",
                user_ids = missing.Select(Id)
            }, statusCode: 400);

        var stamped = await EfAdminReads.Read(db, null, ctx => ctx.Database.QueryScalarsAsync<DateTime>("""
            DECLARE @changed TABLE (e2ee_enabled_at datetime2(6));
            UPDATE dbo.channels
            SET e2ee_enabled_at = SYSUTCDATETIME()
            OUTPUT INSERTED.e2ee_enabled_at INTO @changed
            WHERE id = @channelId;
            SELECT e2ee_enabled_at FROM @changed;
            """, http.RequestAborted, new SqlParameter("@channelId", SqlDbType.BigInt) { Value = cid }));
        var newEnabledAt = stamped.Single();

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

        if (!await EfAdminReads.Read(db, null, ctx => ctx.E2eeBackups.AsNoTracking().AnyAsync(b => b.UserId == userId, http.RequestAborted)))
            throw NoBackup();

        // Only keys for messages in channels the user currently belongs to are persisted.
        var parsedIds = new List<long>();
        foreach (var e in entries)
            if (long.TryParse(e.MessageId, out var parsed))
                parsedIds.Add(parsed);

        var known = new HashSet<string>();
        if (parsedIds.Count > 0)
        {
            var found = await EfAdminReads.Read(db, null, ctx =>
                (from m in ctx.Messages.AsNoTracking()
                 join r in ctx.Recipients.AsNoTracking() on m.ChannelId equals r.ChannelId
                 where r.UserId == userId && m.Id != 0 && parsedIds.Contains(m.Id)
                 select m.Id).Distinct().ToListAsync(http.RequestAborted));
            foreach (var id in found) known.Add(Id(id));
        }

        // UpsertAsync adds UPDLOCK/HOLDLOCK and its own transaction, and a lost insert then overwrites.
        // The original batch autocommits the update and swallows only a duplicate-key insert, so the
        // first writer wins. That catch is not expressible by the helper.
        await EfAdminReads.Read(db, null, async ctx =>
        {
            foreach (var row in entries.Where(e => known.Contains(e.MessageId)))
            {
                await ctx.Database.QueryScalarsAsync<int>("""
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
                    SELECT 1;
                    """, http.RequestAborted,
                    new SqlParameter("@userId", SqlDbType.BigInt) { Value = userId },
                    new SqlParameter("@messageId", SqlDbType.BigInt) { Value = long.Parse(row.MessageId, CultureInfo.InvariantCulture) },
                    new SqlParameter("@enc", SqlDbType.NVarChar, 64) { Value = row.Enc },
                    new SqlParameter("@wrapped", SqlDbType.NVarChar, 256) { Value = row.Wrapped });
            }
            return 0;
        });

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
            var rows = await EfAdminReads.Read(db, null, ctx => ctx.E2eeMessageBackupKeys.AsNoTracking()
                .Where(k => k.UserId == userId && parsed.Contains(k.MessageId))
                .Select(k => new { k.MessageId, k.Enc, k.Wrapped })
                .ToListAsync(http.RequestAborted));
            foreach (var row in rows)
                keys.Add(new { message_id = Id(row.MessageId), enc = row.Enc, wrapped = row.Wrapped });
        }

        return Results.Json(new { keys });
    }
}
