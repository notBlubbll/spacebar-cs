// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/util/utility/{notifications,webPush}.ts (dispatchMessagePush), scoped to this port's
// web-push slice. Mirrors the ScheduledEventsSweep/ScheduledMessageSendService BackgroundService
// pattern: a periodic poll over dbo.message_user_mentions rather than a true pub/sub hook into
// SpacebarEvents, since Gateway/* wiring belongs to another slice and this file must not touch it.
// No-ops entirely whenever VAPID keys are unconfigured (see VapidSettings in WebPushDevices.cs).
//
// Web push payload encryption is implemented: RFC 8188 aes128gcm with the subscription's
// p256dh/auth keys (see the encryption path below), plus ES256 VAPID JWT signing and delivery.
// The web_push contract decrypts the delivered body, so clients can read the event payload
// without a follow-up REST fetch.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class PushDispatcherRegistration
{
    public static IServiceCollection AddPushDispatcher(this IServiceCollection services)
    {
        services.AddHttpClient();
        services.AddHostedService<PushDispatcher>();
        return services;
    }
}

internal sealed class PushDispatcher(IServiceProvider services, IConfiguration config, IHttpClientFactory clients, ILogger<PushDispatcher> logger) : BackgroundService
{
    private long cursor = -1;

    // Same invariant as GatewayReplication.StartAsync's own comment: establish the baseline before the
    // host starts accepting HTTP traffic, never lazily on the first periodic tick. Otherwise a message
    // posted (and its dbo.message_user_mentions row inserted) during that first ~10-second window would
    // land at or below the cursor the instant it's read and be silently skipped forever, not just
    // delayed -- IHostedService.StartAsync completes before Kestrel begins listening, so this closes
    // that race rather than narrowing it.
    public override async Task StartAsync(CancellationToken ct)
    {
        await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var seed = AccountSql.Command(db, "SELECT ISNULL(MAX(id),0) FROM dbo.messages;");
        cursor = Convert.ToInt64(await seed.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            do
            {
                try { await Sweep(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error) { logger.LogWarning(error, "Push dispatch sweep failed"); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task Sweep(CancellationToken ct)
    {
        var database = services.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(ct);

        var vapid = VapidSettings.Read(config);
        if (!vapid.Enabled)
        {
            // Still advance the cursor so enabling VAPID later doesn't suddenly replay the backlog
            // that accumulated while push was off.
            await using var advance = AccountSql.Command(db, "SELECT ISNULL(MAX(id),@cursor) FROM dbo.messages;", null, ("cursor", cursor));
            cursor = Convert.ToInt64(await advance.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            return;
        }

        var rows = new List<(long MessageId, long ChannelId, long? AuthorId, long UserId)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT m.id, m.channel_id, m.author_id, mm.user_id
            FROM dbo.message_user_mentions mm JOIN dbo.messages m ON m.id = mm.message_id
            WHERE mm.message_id > @cursor
            ORDER BY mm.message_id ASC;
            """, null, ("cursor", cursor)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt64(3)));

        if (rows.Count == 0) return;
        cursor = rows[^1].MessageId;

        foreach (var group in rows.GroupBy(r => r.MessageId))
        {
            var first = group.First();
            var recipients = group.Select(r => r.UserId).Where(u => u != first.AuthorId).Distinct().ToArray();
            if (recipients.Length == 0) continue;
            await DispatchAsync(db, vapid, first.MessageId, first.ChannelId, first.AuthorId, recipients, ct);
        }
    }

    private async Task DispatchAsync(SqlConnection db, VapidSettings.Config vapid, long messageId, long channelId, long? authorId, long[] recipients, CancellationToken ct)
    {
        // notifications.ts dispatchMessagePush/pushRecipients: only offline recipients, not the
        // author, not users blocking the author, with push settings that allow this channel.
        long? guildId; int channelType; long? parentId;
        await using (var channel = AccountSql.Command(db, "SELECT guild_id,type,parent_id FROM dbo.channels WHERE id=@c;", null, ("c", channelId)))
        await using (var reader = await channel.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            guildId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            channelType = reader.GetInt32(1);
            parentId = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        }
        bool isThread = channelType is 10 or 11 or 12;
        recipients = await FilterRecipients(db, guildId, channelId, parentId, isThread, authorId, recipients, ct);
        if (recipients.Length == 0) return;
        var devices = new List<(long Id, long UserId, string Token, string Keys)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, user_id, token, keys FROM dbo.push_devices
            WHERE provider = 'webpush' AND keys IS NOT NULL
              AND user_id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));
            """, null, ("ids", JsonSerializer.Serialize(recipients))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                devices.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
        if (devices.Count == 0) return;

        var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        var gone = new List<long>();
        foreach (var device in devices)
        {
            try
            {
                if (!Uri.TryCreate(device.Token, UriKind.Absolute, out var endpoint)) continue;
                var audience = endpoint.GetLeftPart(UriPartial.Authority);
                var jwt = VapidToken.Sign(vapid, audience);
                // webPush.ts pushPayload + dispatchMessagePush: the notification JSON is encrypted per
                // device (RFC 8188 aes128gcm) and the device's user id is folded into its own payload.
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    title = "New message",
                    body = "You were mentioned in a message",
                    tag = channelId.ToString(CultureInfo.InvariantCulture),
                    url = $"/channels/@me/{channelId}/{messageId}",
                    channel_id = channelId.ToString(CultureInfo.InvariantCulture),
                    guild_id = (string?)null,
                    message_id = messageId.ToString(CultureInfo.InvariantCulture),
                    user_id = device.UserId.ToString(CultureInfo.InvariantCulture)
                });
                using var content = new ByteArrayContent(WebPushPayload.Encrypt(payload, device.Keys));
                content.Headers.TryAddWithoutValidation("Content-Encoding", "aes128gcm");
                content.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
                request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={jwt}, k={vapid.PublicKey}");
                request.Headers.TryAddWithoutValidation("TTL", "86400");
                request.Headers.TryAddWithoutValidation("Urgency", "high");
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone) gone.Add(device.Id);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogDebug(error, "Web push delivery to device {Id} failed", device.Id);
            }
        }
        if (gone.Count == 0) return;
        await using var delete = AccountSql.Command(db, "DELETE FROM dbo.push_devices WHERE id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));",
            null, ("ids", JsonSerializer.Serialize(gone)));
        await delete.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long[]> FilterRecipients(SqlConnection db, long? guildId, long channelId, long? parentId,
        bool isThread, long? authorId, long[] recipients, CancellationToken ct)
    {
        var allowed = new List<long>();
        foreach (var user in recipients.Distinct())
        {
            if (user == authorId) continue;
            // usersBlocking: a block or an ignore from the recipient to the author.
            await using (var blocked = AccountSql.Command(db, """
                SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.relationships WHERE from_id=@u AND to_id=@a AND (type=2 OR user_ignored=1)) THEN 1 ELSE 0 END;
                """, null, ("u", user), ("a", authorId ?? 0)))
                if (Convert.ToInt32(await blocked.ExecuteScalarAsync(ct) ?? 0) != 0) continue;
            // onlineUsers/dndUsers: a fresh non-admin session that is not offline.
            await using (var online = AccountSql.Command(db, """
                SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.sessions WHERE user_id=@u AND status<>'offline' AND is_admin_session=0
                  AND last_seen > DATEADD(minute,-5,SYSUTCDATETIME())) THEN 1 ELSE 0 END;
                """, null, ("u", user)))
                if (Convert.ToInt32(await online.ExecuteScalarAsync(ct) ?? 0) != 0) continue;
            if (await PushAllowed(db, guildId, channelId, parentId, isThread, user, ct)) allowed.Add(user);
        }
        return allowed.ToArray();
    }

    private static async Task<bool> PushAllowed(SqlConnection db, long? guildId, long channelId, long? parentId,
        bool isThread, long user, CancellationToken ct)
    {
        if (guildId is not long guild)
        {
            // DM/group DM: must be an open recipient; mobile_push may not be false.
            string? settingsJson;
            bool recipient;
            await using (var cmd = AccountSql.Command(db, """
                SELECT (SELECT private_channel_settings FROM dbo.users WHERE id=@u),
                  CASE WHEN EXISTS(SELECT 1 FROM dbo.recipients WHERE channel_id=@c AND user_id=@u AND message_request_timestamp IS NULL) THEN 1 ELSE 0 END;
                """, null, ("u", user), ("c", channelId)))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return false;
                settingsJson = reader.IsDBNull(0) ? null : reader.GetString(0);
                recipient = reader.GetInt32(1) == 1;
            }
            return recipient && MobilePush(settingsJson);
        }
        // Guild: membership (and thread membership) first.
        string? memberSettings; int defaultNotifications;
        await using (var cmd = AccountSql.Command(db, """
            SELECT m.settings, COALESCE(g.default_message_notifications,1)
            FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id WHERE m.guild_id=@g AND m.id=@u;
            """, null, ("g", guild), ("u", user)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            memberSettings = reader.IsDBNull(0) ? null : reader.GetString(0);
            defaultNotifications = reader.GetInt32(1);
        }
        if (isThread)
        {
            await using var thread = AccountSql.Command(db, """
                SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
                  WHERE t.id=@c AND m.id=@u) THEN 1 ELSE 0 END;
                """, null, ("c", channelId), ("u", user));
            if (Convert.ToInt32(await thread.ExecuteScalarAsync(ct) ?? 0) == 0) return false;
        }
        if (!MobilePush(memberSettings)) return false;
        // message_notifications: 0 all, 1 only mentions (the recipient IS mentioned), 2 none, 3 inherit.
        return NotificationLevel(memberSettings, channelId, parentId, defaultNotifications) != 2;
    }

    private static bool MobilePush(string? settingsJson)
    {
        if (settingsJson is null) return true;
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            return !(document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("mobile_push", out var value)
                && value.ValueKind == JsonValueKind.False);
        }
        catch (JsonException) { return true; }
    }

    private static int NotificationLevel(string? settingsJson, long channelId, long? parentId, int guildDefault)
    {
        if (settingsJson is null) return guildDefault;
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return guildDefault;
            if (root.TryGetProperty("channel_overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object)
            {
                foreach (var id in new[] { parentId, channelId })
                {
                    if (id is not long key) continue;
                    if (!overrides.TryGetProperty(key.ToString(CultureInfo.InvariantCulture), out var entry) || entry.ValueKind != JsonValueKind.Object) continue;
                    if (entry.TryGetProperty("message_notifications", out var level) && level.TryGetInt32(out var value) && value != 3) return value;
                }
            }
            if (root.TryGetProperty("message_notifications", out var own) && own.TryGetInt32(out var ownLevel) && ownLevel != 3) return ownLevel;
        }
        catch (JsonException) { }
        return guildDefault;
    }
}

// webPush.ts#encryptWebPushPayload: RFC 8188 aes128gcm over ECDH(P-256) + HKDF-SHA256, with the
// subscription's p256dh point and auth secret. The single 0x02 padding delimiter marks the last record.
internal static class WebPushPayload
{
    private const int RecordSize = 4096;

    internal static byte[] Encrypt(byte[] payload, string keysJson)
    {
        using var keys = JsonDocument.Parse(keysJson);
        var p256dh = WebEncoders.Base64UrlDecode(keys.RootElement.GetProperty("p256dh").GetString()!);
        var auth = WebEncoders.Base64UrlDecode(keys.RootElement.GetProperty("auth").GetString()!);
        if (p256dh.Length != 65 || p256dh[0] != 4 || auth.Length != 16) throw new InvalidOperationException("Malformed web push keys.");

        using var server = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var client = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = p256dh[1..33], Y = p256dh[33..65] }
        });
        var serverPublic = Uncompressed(server.PublicKey.ExportParameters().Q);
        // Raw X coordinate: DeriveKeyMaterial would hash it and break RFC 8291 interoperability.
        var shared = server.DeriveRawSecretAgreement(client.PublicKey);
        var salt = RandomNumberGenerator.GetBytes(16);

        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: auth,
            info: [.. "WebPush: info\u0000"u8, .. p256dh, .. serverPublic]);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\u0000"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\u0000"u8.ToArray());

        var plaintext = new byte[payload.Length + 1];
        payload.CopyTo(plaintext, 0);
        plaintext[^1] = 2;
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16)) aes.Encrypt(nonce, plaintext, ciphertext, tag);

        var header = new byte[21 + serverPublic.Length];
        salt.CopyTo(header, 0);
        header[18] = RecordSize >> 8 & 0xff;
        header[19] = RecordSize & 0xff;
        header[20] = (byte)serverPublic.Length;
        serverPublic.CopyTo(header, 21);
        return [.. header, .. ciphertext, .. tag];
    }

    private static byte[] Uncompressed(ECPoint point)
    {
        var result = new byte[65];
        result[0] = 4;
        point.X!.CopyTo(result, 1 + (32 - point.X!.Length));
        point.Y!.CopyTo(result, 33 + (32 - point.Y!.Length));
        return result;
    }
}

// Real ES256 VAPID JWT signing (RFC 8292), matching upstream webPush.ts#vapidToken: raw P-256
// public/private key components from base64url config, a short-lived per-audience token cache.
internal static class VapidToken
{
    private const long LifetimeSeconds = 12 * 60 * 60;
    private static readonly ConcurrentDictionary<string, (string Token, long Expires)> Cache = new();

    internal static string Sign(VapidSettings.Config vapid, string audience)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Cache.TryGetValue(audience, out var cached) && cached.Expires - 60 > now) return cached.Token;

        var publicKey = WebEncoders.Base64UrlDecode(vapid.PublicKey!);
        if (publicKey.Length != 65 || publicKey[0] != 4) throw new InvalidOperationException("Malformed VAPID public key.");
        var privateKey = Pad32(WebEncoders.Base64UrlDecode(vapid.PrivateKey!));
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] },
            D = privateKey,
        });

        var expires = now + LifetimeSeconds;
        var header = Base64UrlJson(new { typ = "JWT", alg = "ES256" });
        var payload = Base64UrlJson(new { aud = audience, exp = expires, sub = vapid.Subject });
        var unsigned = $"{header}.{payload}";
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var token = $"{unsigned}.{WebEncoders.Base64UrlEncode(signature)}";
        Cache[audience] = (token, expires);
        return token;
    }

    private static string Base64UrlJson(object value) => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(value));

    private static byte[] Pad32(byte[] value) => value.Length >= 32 ? value[^32..] : [.. new byte[32 - value.Length], .. value];
}
