// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/gateway/events/RemoteAuth.ts +
// src/api/routes/users/@me/remote-auth/{index,finish,cancel,login}.ts: QR-code "Remote Auth"
// desktop/mobile login pairing. A desktop/mobile app opens a raw WebSocket at /remote-auth,
// generates an RSA keypair, proves possession of the private key (nonce_proof) and is assigned a
// fingerprint. The already-signed-in client that scanned the QR code (which encodes that
// fingerprint) calls POST /users/@me/remote-auth with it, handing the desktop app an
// RSA-OAEP-encrypted copy of the scanning user's public profile (REMOTE_AUTH_PENDING_TICKET); once
// the user confirms on their phone, POST .../finish fires REMOTE_AUTH_PENDING_LOGIN, the desktop
// app receives a one-time login ticket over the socket and trades it via POST .../login for an
// RSA-OAEP-encrypted session token nobody else in transit can read.
//
// RemoteAuthHub below is an in-memory, single-process relay (ConcurrentDictionary), not
// SpacebarEvents (which is user_id-keyed and AMQP-replicated for the real gateway dispatch -
// extending it for an arbitrary string topic is a Gateway/SpacebarEvents.cs change outside this
// slice's one permitted surgical edit, which this feature does not need: unlike opcodes 13/22,
// Remote Auth upstream is architecturally a SEPARATE ws.Server mounted on the /remote-auth path,
// never routed through the numeric gateway opcode switch at all - see Gateway/Server.ts's
// `request.url?.startsWith("/remote-auth")` branch). A multi-instance deployment needs a shared
// bus for this to pair across instances; documented as a known limitation, not fixed here.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapRemoteAuth(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        api.MapPost("/users/@me/remote-auth/login", RemoteAuthLogin);

        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) => {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });
        auth.MapPost("/users/@me/remote-auth", RemoteAuthStart);
        auth.MapPost("/users/@me/remote-auth/finish", RemoteAuthFinish);
        auth.MapPost("/users/@me/remote-auth/cancel", RemoteAuthCancel);
    }

    /// <summary>The companion raw-WebSocket endpoint (separate from /gateway's numeric opcode protocol).</summary>
    public static void MapRemoteAuthGateway(this WebApplication app) =>
        app.MapMethods("/remote-auth", ["GET", "CONNECT"], RemoteAuthAccept);

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex RemoteAuthFingerprintShape();

    private static async Task<IResult> RemoteAuthStart(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var fingerprint = Text(body, "fingerprint", 64, true)!;
        // discord-oss remote-auth/index.ts: ResponseError(400, { message, code: 10061 }), not 50035.
        if (!RemoteAuthFingerprintShape().IsMatch(fingerprint)) throw new AccountError(Error(400, 10061, "Invalid remote auth fingerprint"));
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        // Plain autocommit identity read on the caller's connection.
        (string Username, string Discriminator, string? Avatar)? identity;
        await using (var ef = EfAccountReads.Bound(db))
            identity = await EfAccountReads.PublicIdentity(ef, me.UserId, ct);
        if (identity is null) return Error(404, 10013, "Unknown User");
        string username = identity.Value.Username, discriminator = identity.Value.Discriminator; string? avatar = identity.Value.Avatar;
        var userPayload = $"{AccountSql.Id(me.UserId)}:{discriminator}:{avatar ?? "0"}:{username}";
        RemoteAuthHub.Publish(fingerprint, "REMOTE_AUTH_PENDING_TICKET", new { user = userPayload });
        var handshake = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        RemoteAuthHub.SaveHandshake(TicketHash(handshake), me.UserId, fingerprint);
        return Results.Json(new { handshake_token = handshake });
    }

    private static (long UserId, string Fingerprint) ReadRemoteAuthHandshake(JsonElement body, HttpContext http)
    {
        var token = Text(body, "handshake_token", 256, true)!;
        var me = Me(http);
        if (RemoteAuthHub.ReadHandshake(TicketHash(token)) is not { } handshake || handshake.UserId != me.UserId)
            // finish.ts readHandshake: ResponseError(400, { message, code: 10061 }).
            throw new AccountError(Error(400, 10061, "Invalid remote auth handshake token"));
        return (handshake.UserId, handshake.Fingerprint);
    }

    private static Task<IResult> RemoteAuthFinish(JsonElement body, HttpContext http)
    {
        var (userId, fingerprint) = ReadRemoteAuthHandshake(body, http);
        RemoteAuthHub.Publish(fingerprint, "REMOTE_AUTH_PENDING_LOGIN", new { user_id = AccountSql.Id(userId) });
        return Task.FromResult(Results.NoContent());
    }

    private static Task<IResult> RemoteAuthCancel(JsonElement body, HttpContext http)
    {
        var (_, fingerprint) = ReadRemoteAuthHandshake(body, http);
        RemoteAuthHub.Publish(fingerprint, "REMOTE_AUTH_CANCEL", new { });
        return Task.FromResult(Results.NoContent());
    }

    private static async Task<IResult> RemoteAuthLogin(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var invalid = Error(400, 10061, "Invalid remote auth ticket");
        if (RemoteAuthHub.ConsumeLoginTicket(ticket) is not { } claim) return invalid;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        string token;
        // Plain read on the caller's connection and transaction.
        (bool Disabled, bool Deleted)? state;
        await using (var ef = EfAccountReads.Bound(db, tx))
            state = await EfAccountReads.AccountState(ef, claim.UserId, ct);
        if (state is null || state.Value.Disabled || state.Value.Deleted) return invalid;
        using var key = RSA.Create();
        try { key.ImportSubjectPublicKeyInfo(claim.PublicKey, out _); }
        catch (CryptographicException) { await tx.CommitAsync(ct); return invalid; }
        try { token = await sessions.IssueCompactRemoteSession(db, tx, claim.UserId, Ip(http), ct); }
        catch (SpacebarSessions.CompactSessionDeniedException)
        {
            await tx.RollbackAsync(ct);
            return Error(403, 403, "Account suspended");
        }
        var encryptedToken = Convert.ToBase64String(key.Encrypt(Encoding.UTF8.GetBytes(token), RSAEncryptionPadding.OaepSHA256));
        await tx.CommitAsync(ct);
        return Results.Json(new { encrypted_token = encryptedToken });
    }

    private static async Task RemoteAuthAccept(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        // remote-authentication/desktop.mdx: ?v= names the Gateway version (2 available, 1 discontinued).
        // An absent version defaults to 2 for existing clients; anything else closes 4000.
        var versions = http.Request.Query["v"];
        if (versions.Count > 0 && !(versions.Count == 1 && versions[0] == "2"))
        {
            using var rejected = await http.WebSockets.AcceptWebSocketAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await rejected.CloseOutputAsync((WebSocketCloseStatus)4000, "Invalid version", deadline.Token); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
            return;
        }
        using var ws = await http.WebSockets.AcceptWebSocketAsync();
        var origin = http.Request.Headers.Origin.ToString();
        // The client opens this socket from the web origin while the host is the gateway host,
        // so the configured public origin is an allowed authority as well.
        string? publicOrigin = http.RequestServices.GetRequiredService<InstanceSettings>().PublicOrigin;
        if (origin.Length > 0 && origin != "null" &&
            (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) ||
             !string.Equals(originUri.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase) &&
             !(Uri.TryCreate(publicOrigin, UriKind.Absolute, out var publicUri) &&
               string.Equals(originUri.Authority, publicUri.Authority, StringComparison.OrdinalIgnoreCase))))
        {
            using var reject = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await ws.CloseAsync((WebSocketCloseStatus)4000, "Invalid origin", reject.Token); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
            return;
        }
        int code = 1000; string reason = "";
        try { await new RemoteAuthConnection(http, ws).Run(); }
        catch (GatewayError error) { code = error.Code; reason = error.Message; }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception error)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.RemoteAuth")
                .LogError("Remote auth gateway failed: {ExceptionType}", error.GetType().Name);
            code = 4000; reason = "Remote auth operation failed";
        }
        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, deadline.Token); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        }
    }
}

public sealed partial class SpacebarSessions
{
    // RSA-2048/OAEP-SHA256 has a 190-byte plaintext limit. Like discord-oss's
    // generateCompactToken, use a separately keyed HS256 JWT with only native device claims.
    private static readonly string CompactHeader = WebEncoders.Base64UrlEncode("{\"alg\":\"HS256\",\"kid\":\"c\"}"u8.ToArray()) + ".";

    private byte[] CompactMac(string input, SigningKey signing)
    {
        byte[] scalar;
        lock (keyLock) scalar = signing.Key.ExportParameters(true).D!;
        Span<byte> key = stackalloc byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, scalar, key, salt: default, info: "Spacebar/RemoteAuth/compact-session/v1"u8);
            return HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(input));
        }
        finally { CryptographicOperations.ZeroMemory(scalar); CryptographicOperations.ZeroMemory(key); }
    }

    internal async Task<string> IssueCompactRemoteSession(SqlConnection db, SqlTransaction tx, long userId, string? ip, CancellationToken ct)
    {
        await EnsureCompactIssuable(db, tx, userId, ct);
        var (device, now) = await CreateDeviceAsync(db, tx, userId, ip, ct);
        var input = CompactHeader + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new {
            id = AccountSql.Id(userId), iat = now.ToUnixTimeSeconds(), ver = 3, did = device
        }));
        return input + "." + WebEncoders.Base64UrlEncode(CompactMac(input, GetSigningKey(forSigning: true)!));
    }

    private Credential? ParseVerifiedRemoteCredential(string? authorization)
    {
        var token = authorization;
        if (token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) token = token[7..];
        if (token is null || token.Length > 190 || !token.StartsWith(CompactHeader, StringComparison.Ordinal)) return null;
        int dot = token.LastIndexOf('.');
        if (dot < CompactHeader.Length || token.Length - dot != 44 || GetSigningKey(forSigning: false) is not { } key) return null;
        var expected = WebEncoders.Base64UrlEncode(CompactMac(token[..dot], key));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(token[(dot + 1)..]))) return null;
        // Only our exact session issuer can produce this MAC. Enforce its native v3 shape.
        using var doc = JsonDocument.Parse(WebEncoders.Base64UrlDecode(token[CompactHeader.Length..dot]));
        var claims = doc.RootElement;
        if (claims.GetProperty("ver").GetInt32() != 3 || !long.TryParse(claims.GetProperty("id").GetString(), out var id) || id <= 0 ||
            claims.GetProperty("did").GetString() is not { Length: 10 } device || device.Any(c => c is < 'A' or > 'Z')) return null;
        return new(3, id, claims.GetProperty("iat").GetInt64(), device, [], []);
    }
}

/// <summary>
/// In-memory relay + ticket store for the /remote-auth gateway and its users/@me/remote-auth* REST
/// companions. Deliberately not SpacebarEvents/SQL-backed: every row here is single-instance,
/// single-attempt and seconds-to-minutes lived, only ever needed on the one process holding the
/// matching open WebSocket.
/// </summary>
internal static class RemoteAuthHub
{
    private sealed record Handshake(long UserId, string Fingerprint, DateTimeOffset Expires);
    private sealed record LoginClaim(long UserId, byte[] PublicKey, DateTimeOffset Expires);

    private static readonly ConcurrentDictionary<string, Channel<(string Op, object Data)>> Subscribers = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Handshake> Handshakes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, LoginClaim> LoginTickets = new(StringComparer.Ordinal);

    internal static Channel<(string, object)> Subscribe(string fingerprint)
    {
        var channel = Channel.CreateBounded<(string, object)>(new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = false });
        Subscribers[fingerprint] = channel;
        return channel;
    }

    internal static void Unsubscribe(string fingerprint, Channel<(string, object)> channel)
    {
        if (Subscribers.TryGetValue(fingerprint, out var current) && current == channel) Subscribers.TryRemove(fingerprint, out _);
    }

    internal static void Publish(string fingerprint, string op, object data)
    {
        if (Subscribers.TryGetValue(fingerprint, out var channel)) channel.Writer.TryWrite((op, data));
    }

    internal static void SaveHandshake(string handshakeHash, long userId, string fingerprint)
    {
        Sweep();
        Handshakes[handshakeHash] = new(userId, fingerprint, DateTimeOffset.UtcNow.AddSeconds(300));
    }

    internal static (long UserId, string Fingerprint)? ReadHandshake(string handshakeHash) =>
        Handshakes.TryGetValue(handshakeHash, out var h) && h.Expires > DateTimeOffset.UtcNow ? (h.UserId, h.Fingerprint) : null;

    internal static string CreateLoginTicket(long userId, byte[] publicKey)
    {
        Sweep();
        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        LoginTickets[ticket] = new(userId, publicKey, DateTimeOffset.UtcNow.AddSeconds(120));
        return ticket;
    }

    internal static (long UserId, byte[] PublicKey)? ConsumeLoginTicket(string ticket)
    {
        if (!LoginTickets.TryRemove(ticket, out var claim) || claim.Expires <= DateTimeOffset.UtcNow) return null;
        return (claim.UserId, claim.PublicKey);
    }

    private static void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in Handshakes) if (value.Expires <= now) Handshakes.TryRemove(key, out _);
        foreach (var (key, value) in LoginTickets) if (value.Expires <= now) LoginTickets.TryRemove(key, out _);
    }
}

/// <summary>
/// One /remote-auth WebSocket connection: JSON string-op protocol (hello/heartbeat/init/nonce_proof/
/// pending_remote_init/pending_ticket/pending_login/cancel), entirely separate from the numeric
/// opcode protocol GatewayConnection implements for /gateway. Mirrors discord-oss's RemoteAuthConnection.
/// </summary>
internal sealed class RemoteAuthConnection(HttpContext http, WebSocket socket)
{
    private const int TimeoutMs = 150000;
    private const int HeartbeatIntervalMs = 41250;
    private const int MaxInbound = 4096;
    private readonly byte[] receiveBuffer = new byte[MaxInbound];
    private readonly CancellationToken ct = http.RequestAborted;

    private RSA? publicKey;
    private byte[]? encodedKey;
    private byte[]? nonce;
    private string? fingerprint;
    private Channel<(string Op, object Data)>? subscription;

    private async Task Send(object frame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, timeout.Token);
    }

    private async Task<JsonElement?> Receive()
    {
        using var frame = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(receiveBuffer.AsMemory(), ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            if (frame.Length + part.Count > MaxInbound) throw new GatewayError(4001, "Payload too large");
            frame.Write(receiveBuffer, 0, part.Count);
            if (part.EndOfMessage) break;
        }
        try { return JsonSerializer.Deserialize<JsonElement>(frame.ToArray()); }
        catch (JsonException) { throw new GatewayError(4001, "Invalid JSON payload"); }
    }

    internal async Task Run()
    {
        var stopping = http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        var deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);
        var lastHeartbeat = DateTime.UtcNow;
        await Send(new { op = "hello", timeout_ms = TimeoutMs, heartbeat_interval = HeartbeatIntervalMs });
        Task<JsonElement?>? inbound = null;
        Task<bool>? subscribed = null;
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                if (DateTime.UtcNow >= deadline) throw new GatewayError(4003, "Remote auth timed out");
                if (DateTime.UtcNow - lastHeartbeat > TimeSpan.FromMilliseconds(HeartbeatIntervalMs * 2 + 5000)) throw new GatewayError(4003, "Remote auth heartbeat timed out");
                inbound ??= Receive();
                var remaining = deadline - DateTime.UtcNow;
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var timeoutTask = Task.Delay(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, timer.Token);
                if (subscription != null) subscribed ??= subscription.Reader.WaitToReadAsync(lifetime.Token).AsTask();
                await Task.WhenAny(subscribed == null ? [inbound, timeoutTask] : [inbound, subscribed, timeoutTask]);
                await timer.CancelAsync();
                if (inbound.IsCompleted)
                {
                    var message = await inbound;
                    inbound = null;
                    if (message == null) return;
                    if (await Handle(message.Value)) lastHeartbeat = DateTime.UtcNow;
                }
                if (subscribed?.IsCompletedSuccessfully == true)
                {
                    subscribed = null;
                    while (subscription!.Reader.TryRead(out var item))
                        if (!await Deliver(item.Op, item.Data)) return;
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            if (inbound != null) _ = inbound.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (fingerprint != null && subscription != null) RemoteAuthHub.Unsubscribe(fingerprint, subscription);
            publicKey?.Dispose();
        }
    }

    // Returns true for messages that count as heartbeat activity (every well-formed message does).
    private async Task<bool> Handle(JsonElement message)
    {
        var op = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("op", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        switch (op)
        {
            case "heartbeat":
                await Send(new { op = "heartbeat_ack" });
                return true;
            case "init":
            {
                if (publicKey != null || !message.TryGetProperty("encoded_public_key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String)
                    throw new GatewayError(4001, "Invalid remote auth init");
                byte[] der;
                try { der = Convert.FromBase64String(keyEl.GetString()!); }
                catch (FormatException) { throw new GatewayError(4001, "Invalid remote auth public key"); }
                var rsa = RSA.Create();
                try { rsa.ImportSubjectPublicKeyInfo(der, out _); }
                catch (CryptographicException) { rsa.Dispose(); throw new GatewayError(4001, "Invalid remote auth public key"); }
                publicKey = rsa;
                encodedKey = der;
                nonce = RandomNumberGenerator.GetBytes(32);
                var encryptedNonce = Convert.ToBase64String(publicKey.Encrypt(nonce, RSAEncryptionPadding.OaepSHA256));
                await Send(new { op = "nonce_proof", encrypted_nonce = encryptedNonce });
                return true;
            }
            case "nonce_proof":
            {
                if (publicKey == null || nonce == null || encodedKey == null || fingerprint != null) throw new GatewayError(4001, "Invalid remote auth nonce proof");
                var provided = message.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (provided != WebEncoders.Base64UrlEncode(nonce)) throw new GatewayError(4002, "Remote auth nonce mismatch");
                fingerprint = WebEncoders.Base64UrlEncode(SHA256.HashData(encodedKey));
                subscription = RemoteAuthHub.Subscribe(fingerprint);
                await Send(new { op = "pending_remote_init", fingerprint });
                return true;
            }
            default: throw new GatewayError(4001, "Unknown remote auth opcode");
        }
    }

    // Returns false once the socket should close (a login ticket was delivered, or the pairing was cancelled).
    private async Task<bool> Deliver(string eventName, object data)
    {
        var element = JsonSerializer.SerializeToElement(data);
        switch (eventName)
        {
            case "REMOTE_AUTH_PENDING_TICKET":
                if (element.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.String)
                    await Send(new { op = "pending_ticket", encrypted_user_payload = Convert.ToBase64String(publicKey!.Encrypt(Encoding.UTF8.GetBytes(user.GetString()!), RSAEncryptionPadding.OaepSHA256)) });
                return true;
            case "REMOTE_AUTH_PENDING_LOGIN":
                if (element.TryGetProperty("user_id", out var uid) && uid.ValueKind == JsonValueKind.String && long.TryParse(uid.GetString(), out long userId))
                {
                    var ticket = RemoteAuthHub.CreateLoginTicket(userId, encodedKey!);
                    await Send(new { op = "pending_login", ticket });
                }
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { }
                return false;
            case "REMOTE_AUTH_CANCEL":
                await Send(new { op = "cancel" });
                return false;
            default: return true;
        }
    }
}
