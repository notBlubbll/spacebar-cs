// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac3 src/api/util/utility/e2ee.ts (isEnvelope, applyE2eeToMessage) and
// src/api/util/utility/reports.ts (openEnvelope). The envelope is stored as JSON on
// dbo.messages.encrypted (Database/0037_encrypted_reports.sql).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using NSec.Cryptography;

namespace Spacebar.Server;

/// <summary>
/// E2EE message envelopes: shape check on write, Ed25519 + AES-256-GCM open on report intake.
/// </summary>
internal static class MessageEnvelope
{
    internal const string Algorithm = "x25519-hpke-aes256gcm-ed25519";
    internal const string FallbackContent = "\uD83D\uDD12 Encrypted message";
    internal const int MaxBytes = 65536;
    internal const int MaxDevices = 256;
    internal const int MaxMentions = 100;

    private static readonly System.Text.RegularExpressions.Regex Base64Url = new("^[A-Za-z0-9_-]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    // Shape readers that never dereference a missing or wrong-typed node. IsEnvelope is the
    // boundary that decides whether the rest of the pipeline may use these values.
    private static string? Text(JsonObject value, string name) =>
        value[name] is JsonValue node && node.GetValueKind() == JsonValueKind.String && node.TryGetValue<string>(out var text) ? text : null;

    private static async Task<bool> HasActiveDeviceAsync(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.e2ee_devices WHERE user_id=@u AND status='active') OR EXISTS(SELECT 1 FROM dbo.e2ee_identities WHERE user_id=@u) THEN 1 ELSE 0 END;",
            null, ("u", userId));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private static int? Integer(JsonObject value, string name) =>
        value[name] is JsonValue node && node.GetValueKind() == JsonValueKind.Number && node.TryGetValue<int>(out var number) ? number : null;

    /// <summary>One opened envelope. Reason is set only when verification failed.</summary>
    internal readonly record struct Opened(bool Verified, string? Reason, string? Content, IReadOnlyList<string> Files);

    /// <summary>
    /// Read encrypted from a message body. Null means plaintext. Throws ChatError with the
    /// upstream E2EE codes when the envelope is present but this server will not store it.
    /// </summary>
    /// <remarks>
    /// discord-oss applyE2eeToMessage (src/api/util/utility/e2ee.ts): every active device of a
    /// current member must have a key slot whose user and prekey id match the directory, and every
    /// backup or mention user must be a current member. Each slot's enc/wrapped must be the HPKE
    /// content-key shape (32-byte X25519 enc, 48-byte AES-256-GCM ciphertext of a 32-byte key).
    /// unverified: the AEAD tag on keys[] and backup[]. Opening it is HPKE base-mode open, which
    /// needs the recipient private key. The server stores public keys only, and upstream's server
    /// does not open the wraps either (the client seals them in client/e2ee/src/crypto.ts).
    /// HpkeBase.Open implements that open and is checked against a Node @hpke/core vector.
    /// </remarks>
    internal static async Task<string?> ForWriteAsync(JsonObject body, bool editing, long? messageId, long authorId, long channelId, bool channelEncrypted, string? nonce, SqlConnection db, CancellationToken ct)
    {
        // A create that simply omits encrypted is plaintext. Upstream applyE2eeToMessage treats
        // that the same as encrypted: null and refuses it once the channel is encrypted. Older
        // clients and builds without E2EE keys still send plaintext, so a plaintext create is
        // accepted in an encrypted channel instead of failing with 90002. An edit that omits the
        // field keeps the stored envelope (MessageWrites only writes the column when the body
        // includes it).
        if (!body.ContainsKey("encrypted"))
        {
            // discord-oss applyE2eeToMessage refuses a plaintext create once the channel is encrypted.
            // Clients without E2EE (Gravecord) register no device and keep sending plaintext, so
            // only an author with an active device is held to the encrypted envelope.
            if (channelEncrypted && !editing
                && body["content"] is JsonValue plain && plain.TryGetValue<string>(out var plainText) && !string.IsNullOrWhiteSpace(plainText)
                && await HasActiveDeviceAsync(db, authorId, ct))
                throw new ChatEndpoints.ChatError(400, 90002, "E2EE_REQUIRED");
            return null;
        }
        var node = body["encrypted"];
        if (node is null || node.GetValueKind() == JsonValueKind.Null) return null;
        if (!channelEncrypted) throw new ChatEndpoints.ChatError(400, 90005, "E2EE_NOT_ENABLED");
        if (node is not JsonObject envelope) throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
        var json = envelope.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes || !IsEnvelope(envelope))
            throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");

        var content = body["content"] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;
        // A client may omit content; upstream replaces it with the fallback. Anything else is plaintext leakage.
        if (!string.IsNullOrEmpty(content) && content != FallbackContent)
            throw new ChatEndpoints.ChatError(400, 90002, "E2EE_REQUIRED");

        string? mid = envelope.ContainsKey("mid") ? envelope["mid"]?.ToString() : null;
        if (mid is not null && (!editing || messageId is not long id || mid != id.ToString(CultureInfo.InvariantCulture)))
            throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");

        // An edit that keeps the stored binding (no mid) is a re-wrap of an already accepted
        // envelope; upstream skips the device-set check on that path. Everything else must cover
        // the members' current active devices.
        if (!editing || mid is not null)
            await RequireKeySlots(db, envelope, authorId, channelId, ct);

        string sender = Text(envelope, "sender_device") ?? throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
        var device = await SenderDevice(db, authorId, sender, ct);
        if (device is null || device.Value.Status != "active")
            throw new ChatEndpoints.ChatError(403, 90006, "E2EE_UNKNOWN_DEVICE");

        // The signature covers the envelope exactly as openEnvelope rebuilds it. A message whose
        // signature does not check is not stored: a later report could never verify it.
        // nonce is the value persisted on the row (create: the request nonce, edit: the stored nonce).
        if (!SignatureValid(envelope, channelId, authorId, nonce, device.Value.SigningKey))
            throw new ChatEndpoints.ChatError(400, 90009, "E2EE_INVALID_SIGNATURE");

        body["content"] = FallbackContent;
        if (body.ContainsKey("embeds")) body["embeds"] = new JsonArray();
        return json;
    }

    /// <summary>
    /// applyE2eeToMessage's device-set check (discord-oss e2ee.ts). 90003 when a mention names the
    /// author or a backup user id is empty. 90001 when a mention or backup user is not a current
    /// member, an active member device has no key slot, or a slot names a device, user or prekey
    /// that is not current. 90003 again when a slot's enc/wrapped is not the HPKE content-key shape
    /// for the public key stored for it (32-byte X25519 enc, 48-byte AES-256-GCM ciphertext).
    /// </summary>
    private static async Task RequireKeySlots(SqlConnection db, JsonObject envelope, long authorId, long channelId, CancellationToken ct)
    {
        var members = await ChannelMembers(db, channelId, ct);
        string author = authorId.ToString(CultureInfo.InvariantCulture);
        if (envelope["mentions"] is JsonArray mentions)
            foreach (var item in mentions)
            {
                string id = item?.ToString() ?? "";
                if (id.Length == 0 || id == author)
                    throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
                if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mentioned) || !members.Contains(mentioned))
                    throw new ChatEndpoints.ChatError(409, 90001, "E2EE_DEVICE_MISMATCH");
            }
        if (envelope["backup"] is JsonArray backups)
            foreach (var entry in backups.OfType<JsonObject>())
            {
                string id = entry["user_id"]?.ToString() ?? "";
                if (id.Length == 0)
                    throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
                if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var backupUser) || !members.Contains(backupUser))
                    throw new ChatEndpoints.ChatError(409, 90001, "E2EE_DEVICE_MISMATCH");
            }

        var devices = await ActiveDevices(db, members, ct);
        var required = devices.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var given = new HashSet<string>(StringComparer.Ordinal);
        var backupKeys = await BackupKeys(db, members, ct);
        foreach (var key in (envelope["keys"] as JsonArray ?? []).OfType<JsonObject>())
        {
            string deviceId = Text(key, "device_id") ?? throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
            given.Add(deviceId);
            if (!required.TryGetValue(deviceId, out var device)
                || device.UserId.ToString(CultureInfo.InvariantCulture) != Text(key, "user_id")
                || Integer(key, "prekey_id") is not int prekey || prekey != device.PrekeyId)
                throw new ChatEndpoints.ChatError(409, 90001, "E2EE_DEVICE_MISMATCH");
            if (!HpkeBase.IsContentKeyWrap(device.PrekeyPublic, Text(key, "enc"), Text(key, "wrapped")))
                throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
        }
        if (devices.Any(d => !given.Contains(d.Id)))
            throw new ChatEndpoints.ChatError(409, 90001, "E2EE_DEVICE_MISMATCH");
        if (envelope["backup"] is JsonArray backupEntries)
            foreach (var entry in backupEntries.OfType<JsonObject>())
            {
                string user = Text(entry, "user_id") ?? throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
                // No published backup key: upstream still stores the entry. The 48-byte shape was
                // already required by IsEnvelope. A published key lets us reject a wrap that is not
                // even the right size for that key.
                if (backupKeys.TryGetValue(user, out var backupKey)
                    && !HpkeBase.IsContentKeyWrap(backupKey, Text(entry, "enc"), Text(entry, "wrapped")))
                    throw new ChatEndpoints.ChatError(400, 90003, "E2EE_INVALID_ENVELOPE");
            }
    }


    /// <summary>True when the object matches e2ee.ts isEnvelope (v1, algorithm, key lengths, unique devices).</summary>
    internal static bool IsEnvelope(JsonObject env)
    {
        if (Integer(env, "v") != 1) return false;
        if (Text(env, "alg") != Algorithm) return false;
        if (Text(env, "sender_device") is null) return false;
        if (env["keys"] is not JsonArray keys || keys.Count is < 1 or > MaxDevices) return false;
        if (!KeyOf(Text(env, "iv"), 12) || Text(env, "ct") is not { } ciphertext || !Base64Url.IsMatch(ciphertext)
            || !KeyOf(Text(env, "sig"), 64)) return false;
        if (env.ContainsKey("mid") && (Text(env, "mid") is not { } mid || !Digits(mid))) return false;
        if (env.ContainsKey("backup"))
        {
            if (env["backup"] is not JsonArray backup || backup.Count > MaxDevices) return false;
            var users = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in backup)
            {
                if (entry is not JsonObject b || Text(b, "user_id") is not { } userId) return false;
                if (!users.Add(userId) || !KeyOf(Text(b, "enc"), 32) || !KeyOf(Text(b, "wrapped"), HpkeBase.WrappedBytes)) return false;
            }
        }
        if (env.ContainsKey("mentions"))
        {
            if (env["mentions"] is not JsonArray mentions || mentions.Count is < 1 or > MaxMentions) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in mentions)
            {
                if (item is not JsonValue value || value.GetValueKind() != JsonValueKind.String
                    || !value.TryGetValue<string>(out var mention) || !seen.Add(mention)) return false;
            }
        }
        var devices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in keys)
        {
            if (item is not JsonObject key) return false;
            if (Text(key, "user_id") is null || Text(key, "device_id") is not { } device || Integer(key, "prekey_id") is null) return false;
            if (!devices.Add(device) || !KeyOf(Text(key, "enc"), 32) || !KeyOf(Text(key, "wrapped"), HpkeBase.WrappedBytes)) return false;
        }
        return true;
    }

    /// <summary>reports.ts openEnvelope: signature first, then AES-256-GCM with the reporter's content key.</summary>
    internal static async Task<Opened> OpenAsync(SqlConnection db, long messageId, long channelId, long? authorId, DateTime? timestamp, string? nonce, string? envelopeJson, string? encodedKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(envelopeJson) || JsonNode.Parse(envelopeJson) is not JsonObject envelope)
            return new(false, null, null, []);
        if (encodedKey is not { Length: 43 } || !Base64Url.IsMatch(encodedKey) || FromBase64Url(encodedKey) is not { Length: 32 } key)
            return new(false, "The reporter's client didn't share the key for this message.", null, []);
        if (authorId is not long author) return new(false, "The message has no author.", null, []);

        string? sender = envelope["sender_device"]?.ToString();
        var device = sender is null ? null : await SenderDevice(db, author, sender, ct);
        if (device is null) return new(false, "The device that sent this message no longer exists.", null, []);
        if (device.Value.RevokedAt is DateTime revoked && timestamp is DateTime sent && sent >= DateTime.SpecifyKind(revoked, DateTimeKind.Utc))
            return new(false, "This message was sent from a removed device.", null, []);
        if (envelope["v"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != 1)
            return new(false, "This message uses an envelope version this instance doesn't read.", null, []);

        string idText = messageId.ToString(CultureInfo.InvariantCulture);
        string? mid = envelope.ContainsKey("mid") ? envelope["mid"]?.ToString() : null;
        if (mid is not null && mid != idText) return new(false, "The envelope belongs to another message.", null, []);
        if (!SignatureValid(envelope, channelId, author, nonce, device.Value.SigningKey))
            return new(false, "The sender's signature on this message doesn't check out.", null, []);

        try
        {
            var sealedBytes = FromBase64Url(envelope["ct"]!.ToString());
            var iv = FromBase64Url(envelope["iv"]!.ToString());
            if (sealedBytes is not { Length: > 16 } || iv is not { Length: 12 })
                return new(false, "The shared key doesn't open this message.", null, []);
            string bind = mid is not null ? "m:" + mid : "n:" + (nonce ?? "");
            var aad = Encoding.UTF8.GetBytes(string.Concat(
                "fosscord-e2ee/v1/msg\n",
                channelId.ToString(CultureInfo.InvariantCulture), "\n",
                author.ToString(CultureInfo.InvariantCulture), "\n",
                sender, "\n", bind));
            var plain = new byte[sealedBytes.Length - 16];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(iv, sealedBytes.AsSpan(0, sealedBytes.Length - 16), sealedBytes.AsSpan(sealedBytes.Length - 16), plain, aad);
            var payload = JsonNode.Parse(plain);
            string opened = payload?["content"]?.ToString() ?? "";
            if (opened.Length > 4000) opened = opened[..4000];
            var files = new List<string>();
            if (payload?["attachments"] is JsonArray attachments)
                foreach (var file in attachments)
                {
                    if (files.Count == 10) break;
                    if (file?["filename"]?.ToString() is { Length: > 0 } name)
                        files.Add(name.Length > 200 ? name[..200] : name);
                }
            return new(true, null, opened, files);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or InvalidOperationException)
        {
            return new(false, "The shared key doesn't open this message.", null, []);
        }
    }

    /// <summary>The canonical signed document from reports.ts openEnvelope, as JSON.stringify emits it.</summary>
    internal static string SignedDocument(JsonObject envelope, long channelId, long authorId, string? nonce)
    {
        string? mid = envelope.ContainsKey("mid") ? envelope["mid"]?.ToString() : null;
        string bind = mid is not null ? "m:" + mid : "n:" + (nonce ?? "");
        var keys = new JsonArray();
        foreach (var key in (envelope["keys"] as JsonArray ?? []).OfType<JsonObject>().OrderBy(k => k["device_id"]?.ToString() ?? "", StringComparer.Ordinal))
            keys.Add(new JsonArray(key["user_id"]?.DeepClone(), key["device_id"]?.DeepClone(), key["prekey_id"]?.DeepClone(), key["enc"]?.DeepClone(), key["wrapped"]?.DeepClone()));
        var signed = new JsonArray
        {
            "fosscord-e2ee/v1/sig",
            channelId.ToString(CultureInfo.InvariantCulture),
            authorId.ToString(CultureInfo.InvariantCulture),
            bind,
            envelope["v"]?.DeepClone(),
            envelope["alg"]?.DeepClone(),
            envelope["sender_device"]?.DeepClone(),
            mid is null ? null : JsonValue.Create(mid),
            envelope["iv"]?.DeepClone(),
            envelope["ct"]?.DeepClone(),
            keys
        };
        // JSON.stringify omits a null backup/mentions (falsy) but keeps an empty array (truthy).
        if (envelope["backup"] is JsonArray backupEntries)
        {
            var backup = new JsonArray();
            foreach (var entry in backupEntries.OfType<JsonObject>().OrderBy(b => b["user_id"]?.ToString() ?? "", StringComparer.Ordinal))
                backup.Add(new JsonArray(entry["user_id"]?.DeepClone(), entry["enc"]?.DeepClone(), entry["wrapped"]?.DeepClone()));
            signed.Add(backup);
        }
        if (envelope["mentions"] is JsonArray mentionEntries)
        {
            var mentions = new JsonArray();
            foreach (var mention in mentionEntries.Select(m => m?.ToString() ?? "").Order(StringComparer.Ordinal))
                mentions.Add(mention);
            signed.Add(new JsonObject { ["mentions"] = mentions });
        }
        return signed.ToJsonString();
    }

    private static bool SignatureValid(JsonObject envelope, long channelId, long authorId, string? nonce, string signingKey) =>
        VerifyEd25519(signingKey, SignedDocument(envelope, channelId, authorId, nonce), envelope["sig"]?.ToString());

    private readonly record struct DeviceRow(string SigningKey, string Status, DateTime? RevokedAt);
    private readonly record struct ActiveDevice(string Id, long UserId, int PrekeyId, string PrekeyPublic);

    private static async Task<DeviceRow?> SenderDevice(SqlConnection db, long authorId, string deviceId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT signing_key, status, revoked_at FROM dbo.e2ee_devices WHERE id=@d AND user_id=@u;",
            null, ("d", deviceId), ("u", authorId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    // applyE2eeToMessage reads channel.recipients. Closed DM rows stay members until the user is
    // removed; a closed flag only hides the channel from the owner's list.
    private static async Task<HashSet<long>> ChannelMembers(SqlConnection db, long channelId, CancellationToken ct)
    {
        var members = new HashSet<long>();
        await using var cmd = AccountSql.Command(db, "SELECT user_id FROM dbo.recipients WHERE channel_id=@c;", null, ("c", channelId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) members.Add(reader.GetInt64(0));
        return members;
    }

    private static async Task<List<ActiveDevice>> ActiveDevices(SqlConnection db, HashSet<long> members, CancellationToken ct)
    {
        var devices = new List<ActiveDevice>();
        if (members.Count == 0) return devices;
        var ids = string.Join(",", members.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        await using var cmd = AccountSql.Command(db,
            "SELECT id, user_id, prekey_id, prekey_public FROM dbo.e2ee_devices WHERE status=N'active' AND user_id IN (" + ids + ");");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) devices.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3)));
        return devices;
    }

    // e2ee.ts e2eeUserKeys publishes a backup key only while it is sealed to the user's current identity.
    private static async Task<Dictionary<string, string>> BackupKeys(SqlConnection db, HashSet<long> members, CancellationToken ct)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (members.Count == 0) return keys;
        var ids = string.Join(",", members.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        await using var cmd = AccountSql.Command(db,
            "SELECT b.user_id, b.backup_public_key FROM dbo.e2ee_backups b "
            + "JOIN dbo.e2ee_identities i ON i.user_id=b.user_id AND i.public_key=b.identity_key "
            + "WHERE b.user_id IN (" + ids + ");");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) keys[reader.GetInt64(0).ToString(CultureInfo.InvariantCulture)] = reader.GetString(1);
        return keys;
    }

    // Node's crypto.verify(null, message, ed25519Key, sig) is raw Ed25519 over the UTF-8 document.
    // Same primitive as E2eeEndpoints.VerifyEd25519 (NSec Ed25519, checked against a Node signature).
    private static bool VerifyEd25519(string? publicKey, string message, string? signature)
    {
        var pub = KeyOf(publicKey, 32) ? FromBase64Url(publicKey!) : null;
        var sig = KeyOf(signature, 64) ? FromBase64Url(signature!) : null;
        if (pub is null || sig is null) return false;
        try
        {
            var key = PublicKey.Import(SignatureAlgorithm.Ed25519, pub, KeyBlobFormat.RawPublicKey);
            return SignatureAlgorithm.Ed25519.Verify(key, Encoding.UTF8.GetBytes(message), sig);
        }
        catch (CryptographicException) { return false; }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool Digits(string value)
    {
        if (value.Length == 0) return false;
        foreach (var c in value) if (c is < '0' or > '9') return false;
        return true;
    }

    private static bool KeyOf(string? value, int length) =>
        value is not null && Base64Url.IsMatch(value) && FromBase64Url(value) is { } bytes && bytes.Length == length;

    private static byte[]? FromBase64Url(string value)
    {
        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
            return Convert.FromBase64String(padded);
        }
        catch (FormatException) { return null; }
    }
}