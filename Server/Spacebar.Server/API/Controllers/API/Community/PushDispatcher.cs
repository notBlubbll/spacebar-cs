// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/util/utility/{notifications,webPush}.ts (dispatchMessagePush), scoped to this port's
// web-push slice. Mirrors the ScheduledEventsSweep/ScheduledMessageSendService BackgroundService
// pattern: a periodic poll over dbo.message_user_mentions rather than a true pub/sub hook into
// SpacebarEvents, since Gateway/* wiring belongs to another slice and this file must not touch it.
// No-ops entirely whenever VAPID keys are unconfigured (see VapidSettings in WebPushDevices.cs).
//
// Known scope limitation vs. upstream: web push payload encryption (RFC 8188 aes128gcm, see
// webPush.ts#encryptWebPushPayload) is NOT implemented here. Every push this dispatcher sends is a
// zero-length-body, VAPID-authenticated request (RFC 8030 §5 explicitly allows an empty payload with
// no encryption), so clients receive a wake-up notification but must re-fetch message content over the
// existing REST API instead of reading it out of the push event. Real ES256 VAPID JWT signing and
// delivery are otherwise implemented in full (see VapidToken below).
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
            await DispatchAsync(db, vapid, recipients, ct);
        }
    }

    private async Task DispatchAsync(SqlConnection db, VapidSettings.Config vapid, long[] recipients, CancellationToken ct)
    {
        var devices = new List<(long Id, string Token)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, token FROM dbo.push_devices
            WHERE provider = 'webpush' AND keys IS NOT NULL
              AND user_id IN (SELECT CONVERT(bigint,[value]) FROM OPENJSON(@ids));
            """, null, ("ids", JsonSerializer.Serialize(recipients))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                devices.Add((reader.GetInt64(0), reader.GetString(1)));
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
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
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
