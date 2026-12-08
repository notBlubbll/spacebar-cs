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

    /// <summary>One opened envelope. Reason is set only when verification failed.</summary>
    internal readonly record struct Opened(bool Verified, string? Reason, string? Content, IReadOnlyList<string> Files);

    /// <summary>
    /// Read encrypted from a message body. Null means plaintext. Throws ChatError with the
    /// upstream E2EE codes when the envelope is present but this server will not store it.
    /// </summary>
    /// <remarks>
    /// unverified: HPKE recipient-key wrapping (envelope.keys[].enc/wrapped and backup[]) is
    /// opaque to the server upstream too; only shape, the sender device and the signature are
    /// checked. Device-set completeness (every active member device must have a key slot) is
    /// not reproduced: the native send path does not load the recipient device list.
    /// </remarks>
    internal static async Task<string?> ForWriteAsync(JsonObject body, bool editing, long? messageId, long authorId, long channelId, bool channelEncrypted, string? nonce, SqlConnection db, CancellationToken ct)
    {
        if (!body.ContainsKey("encrypted")) return null;
        var node = body["encrypted"];
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
        {
            if (channelEncrypted) throw new ChatEndpoints.ChatError(400, 90002, "E2EE_REQUIRED");
            return null;
        }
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

        string sender = envelope["sender_device"]!.ToString();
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

    /// <summary>True when the object matches e2ee.ts isEnvelope (v1, algorithm, key lengths, unique devices).</summary>
    internal static bool IsEnvelope(JsonObject env)
    {
        if (env["v"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != 1) return false;
        if (env["alg"]?.ToString() != Algorithm) return false;
        if (env["sender_device"] is not JsonValue || env["sender_device"]!.GetValueKind() != JsonValueKind.String) return false;
        if (env["keys"] is not JsonArray keys || keys.Count is < 1 or > MaxDevices) return false;
        if (!KeyOf(env["iv"]?.ToString(), 12) || !Base64Url.IsMatch(env["ct"]?.ToString() ?? "") || !KeyOf(env["sig"]?.ToString(), 64)) return false;
        if (env.ContainsKey("mid") && (env["mid"] is not JsonValue || env["mid"]!.GetValueKind() != JsonValueKind.String || !Digits(env["mid"]!.ToString()))) return false;
        if (env.ContainsKey("backup"))
        {
            if (env["backup"] is not JsonArray backup || backup.Count > MaxDevices) return false;
            var users = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in backup)
            {
                if (entry is not JsonObject b || b["user_id"] is not JsonValue || b["user_id"]!.GetValueKind() != JsonValueKind.String) return false;
                if (!users.Add(b["user_id"]!.ToString()) || !KeyOf(b["enc"]?.ToString(), 32) || !Base64Url.IsMatch(b["wrapped"]?.ToString() ?? "")) return false;
            }
        }
        if (env.ContainsKey("mentions"))
        {
            if (env["mentions"] is not JsonArray mentions || mentions.Count is < 1 or > MaxMentions) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in mentions)
            {
                if (item is not JsonValue || item.GetValueKind() != JsonValueKind.String || !seen.Add(item.ToString())) return false;
            }
        }
        var devices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in keys)
        {
            if (item is not JsonObject key) return false;
            if (key["user_id"] is not JsonValue || key["device_id"] is not JsonValue device || device.GetValueKind() != JsonValueKind.String) return false;
            if (key["prekey_id"] is not JsonValue prekey || !prekey.TryGetValue<int>(out _)) return false;
            if (!devices.Add(device.ToString()) || !KeyOf(key["enc"]?.ToString(), 32) || !Base64Url.IsMatch(key["wrapped"]?.ToString() ?? "")) return false;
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

    private static async Task<DeviceRow?> SenderDevice(SqlConnection db, long authorId, string deviceId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db,
            "SELECT signing_key, status, revoked_at FROM dbo.e2ee_devices WHERE id=@d AND user_id=@u;",
            null, ("d", deviceId), ("u", authorId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    // Node's crypto.verify(null, message, ed25519Key, sig) is raw Ed25519 over the UTF-8 document.
    // ECDsa.Create rejects a 32-byte OKP key on this runtime (Q.Y is required), so verification uses
    // libsodium, the same primitive. unverified: E2eeEndpoints.VerifyEd25519 still uses ECDsa and is
    // not this path; device registration signatures are unchanged.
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