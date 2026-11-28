// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar and Spacebar Contributors. See Gateway/Parity.md for the pinned protocol sources.
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class GatewayEndpoints
{
    public static void MapGateway(this WebApplication app)
    {
        // Root remains the host's normal HTTP endpoint. CONNECT also permits HTTP/2 WebSockets.
        app.Use(async (context, next) => {
            if (context.Request.Path == "/" && context.WebSockets.IsWebSocketRequest) await Accept(context);
            else await next(context);
        });
        app.MapMethods("/gateway", ["GET", "CONNECT"], Accept);
    }

    private static async Task Accept(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        using var ws = await http.WebSockets.AcceptWebSocketAsync();
        int code = 1000;
        string reason = "";
        var logger = http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>();
        try
        {
            using var codec = new GatewayCodec(http.Request.Query);
            var connection = new GatewayConnection(http, ws, codec);
            await connection.Run();
        }
        catch (GatewayError error) { code = error.Code; reason = error.Message; }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception error)
        {
            // No client payloads, identify properties, tokens or untrusted exception text in logs.
            logger.LogError("Gateway failed: {ExceptionType}, SQL error number {SqlNumber}\n{StackTrace}", error.GetType().Name, (error as SqlException)?.Number, error.StackTrace);
            code = 4000; reason = "Gateway operation failed";
        }
        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, deadline.Token); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
        }
    }
}

internal static class GatewayInput
{
    internal static GatewayError Invalid() => new(4002, "Invalid gateway payload");
    internal static JsonElement Property(JsonElement body, string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) ? value : default;
    internal static string? Text(JsonElement body, string key) => Property(body, key) switch {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null, _ => throw Invalid() };
    internal static int Int(JsonElement body, string key, int fallback, int min, int max) => Property(body, key) switch {
        { ValueKind: JsonValueKind.Undefined } => fallback,
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out int n) && n >= min && n <= max => n, _ => throw Invalid() };
    internal static long Id(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0 ? n : throw Invalid();
    internal static long[] Ids(JsonElement value, int max, bool allowSingle = false) => value switch {
        { ValueKind: JsonValueKind.Array } a when a.GetArrayLength() <= max => a.EnumerateArray().Select(i => Id(i.ToString())).ToArray(),
        { ValueKind: JsonValueKind.String or JsonValueKind.Number } v when allowSingle => [Id(v.ToString())], _ => throw Invalid() };
}

internal sealed class GatewayConnection(HttpContext http, WebSocket socket, GatewayCodec codec)
{
    private readonly SpacebarEvents events = http.RequestServices.GetRequiredService<SpacebarEvents>();
    private readonly SpacebarDatabase database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
    private readonly SpacebarSessions sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly byte[] receiveBuffer = new byte[4096];
    private readonly CancellationToken ct = http.RequestAborted;
    private SpacebarEvents.Subscription? sub;
    private GatewayDeviceLocks.Lease? deviceLease;
    private SpacebarSessions.Identity? me;
    private string? credential;
    private int threshold = 250;
    private long sequence;
    private TimeSpan lastHeartbeat;

    private async Task Send(object frame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await codec.SendAsync(socket, frame, timeout.Token);
    }
    private Task Dispatch(string name, object data) => Send(new { op = 0, t = name, s = sequence++, d = data });

    private async Task<JsonElement?> Receive()
    {
        using var frame = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(receiveBuffer.AsMemory(), ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            if (frame.Length + part.Count > GatewayCodec.MaxInbound) throw new GatewayError(4002, "Payload too large");
            frame.Write(receiveBuffer, 0, part.Count);
            if (part.EndOfMessage) return codec.Decode(frame.ToArray(), part.MessageType);
        }
    }

    internal async Task Run()
    {
        var stopping = http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        Task<JsonElement?>? inbound = null;
        Task<bool>? queued = null;
        try
        {
            await Send(new { op = 10, d = new { heartbeat_interval = 30000 } });
            while (socket.State == WebSocketState.Open)
            {
                if (stopping.IsCancellationRequested || sub?.Resync == true) { await Send(new { op = 7, s = sequence++, d = Random.Shared.Next(5001) }); return; }
                ct.ThrowIfCancellationRequested();
                var remaining = me == null ? TimeSpan.FromSeconds(30) - elapsed.Elapsed : lastHeartbeat + TimeSpan.FromSeconds(45) - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new GatewayError(4009, "Session timed out");
                if (sub?.Overflow == true) throw new GatewayError(4008, "Too many pending events");
                inbound ??= Receive();
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var deadline = Task.Delay(remaining, timer.Token);
                if (sub != null) queued ??= sub.Queue.Reader.WaitToReadAsync(lifetime.Token).AsTask();
                await Task.WhenAny(queued == null ? [inbound, deadline] : new Task[] { inbound, queued, deadline });
                await timer.CancelAsync();
                if (inbound.IsCompleted)
                {
                    var message = await inbound;
                    inbound = null;
                    if (message == null) return;
                    await Handle(message.Value);
                }
                if (queued?.IsCompletedSuccessfully == true && sub is { Resync: false, Overflow: false })
                {
                    queued = null;
                    await CheckIdentity(credential);
                    for (int i = 0; i < 32 && sub.Queue.Reader.TryRead(out var item); i++)
                    {
                        if (item.Access != null)
                        {
                            await using var db = await database.OpenAsync(ct);
                            var store = new GuildStore(db, null, ct);
                            if (!await item.Access.Allows(store, sub.User)) continue;
                            if (item.Access.Guild is long gid && item.Name is "GUILD_CREATE" or "GUILD_UPDATE" && item.Data.ValueKind == JsonValueKind.Object &&
                                (item.Name == "GUILD_CREATE" || item.Data.EnumerateObject().Any(p => p.Name is "channels" or "members" or "threads" or "voice_states" or "presences")))
                            {
                                var request = new GuildRequest(http,store,sub.User,http.RequestServices.GetRequiredService<SpacebarSnowflake>());
                                try { await Dispatch(item.Name,await GuildEndpoints.ReplicatedGuild(request,gid)); }
                                catch (GuildError) { /* Membership was removed during projection. */ }
                                continue;
                            }
                        }
                        if (item.SessionControl)
                        {
                            if (item.Name == "SB_SESSION_CLOSE") { await Send(new { op = 7, s = sequence++, d = item.Data }); return; }
                            await Send(new { op = 9, s = sequence++ });
                            throw new GatewayError(4006, "Session removed");
                        }
                        if (item.PresenceUser is long subject && subject != me!.UserId)
                        {
                            await using var db = await database.OpenAsync(ct);
                            var state = new GatewayState(db, null, http, me, ct);
                            if (!await state.CanReceivePresence(subject, item.PresenceGuild)) continue;
                            if (item.PresenceGuild is long guild)
                            {
                                var presence = JsonSerializer.SerializeToNode(item.Data)!.AsObject();
                                presence["guild_id"] = AccountSql.Id(guild);
                                await Dispatch(item.Name, presence);
                                continue;
                            }
                        }
                        await Dispatch(item.Name, item.Data);
                    }
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            // The outer handler sends CloseOutput before disposing the socket and releasing a pending ReceiveAsync.
            // Observe the result if that receive exits by exception after this handler has left the loop.
            if (inbound != null) _ = inbound.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var closed = DateTime.UtcNow;
            bool lastLocal = sub != null && events.Unsubscribe(sub);
            async Task Cleanup()
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await using var db = await database.OpenAsync(cleanup.Token);
                await new GatewayState(db, null, http, me!, cleanup.Token).Disconnect(closed, events);
            }
            try
            {
                if (deviceLease != null) await events.DeviceLocks!.Release(deviceLease,Cleanup);
                else if (lastLocal) await Cleanup();
            }
            catch (Exception error) when (error is SqlException or OperationCanceledException or IOException) { }
        }
    }

    private async Task<SpacebarSessions.Identity> CheckIdentity(string? supplied)
    {
        string? fp = http.Request.Cookies["__sb_sessid"];
        var identity = await sessions.AuthenticateAsync(supplied, http.Connection.RemoteIpAddress?.ToString(), fp is { Length: <= 256 } ? fp : null, ct);
        if (identity == null) throw new GatewayError(4004, "Authentication failed");
        return identity;
    }

    private async Task Handle(JsonElement message)
    {
        int op = GatewayInput.Int(message, "op", -1, 0, int.MaxValue);
        if (op < 0) throw GatewayInput.Invalid();
        var data = GatewayInput.Property(message, "d");
        if (op is 1 or 40)
        {
            lastHeartbeat = elapsed.Elapsed;
            if (me != null) await CheckIdentity(credential);
            await Send(new { op = 11, d = new { } });
            return;
        }
        if (op == 6) { await Send(new { op = 9, d = false }); return; }
        if (op == 2) { await Identify(data); return; }
        if (me == null) throw new GatewayError(4003, "Not authenticated");
        if (op == 41) return;
        await CheckIdentity(credential);
        await using var db = await database.OpenAsync(ct);
        var state = new GatewayState(db, null, http, me, ct);
        switch (op)
        {
            case 3: await state.UpdatePresence(data, false); await state.DistributePresence(events); break;
            case 8: case 12: case 14: case 36: case 37: case 43:
                await state.HandleGuildOp(op, data, threshold, Dispatch, events, sub!); break;
            case 4: case 18: case 19: case 20:
                await state.HandleVoice(op, data, events); break;
            // Unknown opcodes have no handler in fb69198a, rather than a synthetic dispatch.
        }
    }

    private async Task Identify(JsonElement data)
    {
        if (me != null) throw new GatewayError(4005, "Already authenticated");
        credential = GatewayInput.Text(data, "token");
        me = await CheckIdentity(credential);
        var shard = GatewayInput.Property(data, "shard");
        if (shard.ValueKind != JsonValueKind.Undefined && (shard.ValueKind != JsonValueKind.Array || shard.GetArrayLength() != 2 ||
            !shard[0].TryGetInt32(out int id) || !shard[1].TryGetInt32(out int count) || id < 0 || count < 1 || id >= count)) throw new GatewayError(4010, "Invalid shard");
        threshold = GatewayInput.Int(data, "large_threshold", 250, 1, int.MaxValue);
        var capabilities = GatewayInput.Int(data, "capabilities", 0, 0, int.MaxValue);
        if (events.DeviceLocks is { } locks) deviceLease = await locks.Acquire(me.UserId,me.DeviceId,ct);

        // In-memory only, and created exactly once before any SQL attempt below: an event another
        // connection commits during our hydration (or a retry of it) is queued, never lost or queued twice.
        sub = events.Subscribe(me.UserId, me.DeviceId);
        var presence = GatewayInput.Property(data, "presence");
        var properties = GatewayInput.Property(data, "properties");
        bool clientStateV2 = (capabilities & (1 << 10)) != 0;
        string url = http.RequestServices.GetRequiredService<InstanceSettings>().Gateway;

        var (db, snapshot) = await HydrateReady(presence, properties, clientStateV2, url);
        await using (db)
        {
            await Dispatch("READY", snapshot.Ready);
            foreach (var guild in snapshot.BotGuilds) await Dispatch("GUILD_CREATE", guild);
            await Dispatch("READY_SUPPLEMENTAL", snapshot.Supplemental);
            events.PublishExcept(me.UserId, "SESSIONS_REPLACE", snapshot.Sessions, sub);
            await new GatewayState(db, null, http, me, ct).DistributePresence(events, sub);
        }
    }

    // Nothing has been dispatched to the client yet at this point: a retry here repeats only SQL work,
    // never duplicates the one subscription made above, and never produces a partial/duplicate READY.
    private async Task<(SqlConnection Connection, GatewayState.Snapshot Snapshot)> HydrateReady(
        JsonElement presence, JsonElement properties, bool clientStateV2, string url)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            var db = await database.OpenAsync(ct);
            try
            {
                // No explicit multi-statement transaction wraps this: UpdatePresence's single-row write
                // to the caller's own session commits (and releases its lock) immediately, before the
                // read-only hydration below runs. The original bug held that write's lock for the whole
                // hydration, and GatewayState.Ready's own-member lookup touched every other guild
                // member's session row while scanning (see GatewayMembers.SelfMember) - concurrent
                // IDENTIFYs for different guild members each had the row the others were trying to read
                // locked by their own pending UpdatePresence, an N-way wait cycle (SQL error 1205).
                // Not holding this transaction's own write lock during the reads removes that class of
                // conflict entirely, including for any other read of another user's session (e.g. a
                // mutual friend's presence) - not just the one guild-member path that reproduced it.
                var state = new GatewayState(db, null, http, me!, ct);
                await state.UpdatePresence(presence, true, properties);
                var snapshot = await state.Ready(clientStateV2, url);
                return (db, snapshot);
            }
            catch (SqlException error) when (error.Number == 1205 && attempt < maxAttempts)
            {
                // UpdatePresence is a deterministic SET from the IDENTIFY payload, not an increment, so
                // repeating it on retry is safe. Each attempt starts from a fresh connection: a statement
                // killed as a deadlock victim leaves its connection's state unreliable for reuse.
                await db.DisposeAsync();
                await Task.Delay(Random.Shared.Next(10, 20) * attempt, ct);
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
    }
}
