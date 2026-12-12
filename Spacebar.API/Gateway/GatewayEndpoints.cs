// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar and Spacebar Contributors. See Gateway/Parity.md for the pinned protocol sources.
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class GatewayEndpoints
{
    public static void MapGateway(this WebApplication app)
    {
        // 15s presence expiry (gateway/util/Utils.ts startPresenceSweep). ApplicationStarted, so
        // --list-routes never opens a database.
        PresenceSweepRegistration.Register(app);
        // Root remains the host's normal HTTP endpoint. CONNECT also permits HTTP/2 WebSockets.
        app.Use(async (context, next) => {
            if (context.Request.Path == "/" && context.WebSockets.IsWebSocketRequest) await Accept(context);
            else await next(context);
        });
        app.MapMethods("/gateway", ["GET", "CONNECT"], Accept);
        // discord-oss gateway/routes/_spacebar/gateway/admin/introspect.ts. OPERATOR only.
        // Node event-loop samples and the full websocket object are not available here.
        app.MapGet("/_spacebar/gateway/admin/introspect", Introspect).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
    }

    private static IResult Introspect(HttpContext http)
    {
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var sessions = events.GatewaySessions();
        // accessToken, encoding and compress stay null: this snapshot never copies credentials
        // or per-socket compression state. wsReadystate uses the ws numbers 1 (open) and 3 (closed).
        return Results.Json(new
        {
            uptime = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds,
            resourceUsage = new
            {
                userCPUTime = (long)process.UserProcessorTime.TotalMicroseconds,
                systemCPUTime = (long)process.PrivilegedProcessorTime.TotalMicroseconds,
                maxRSS = process.PeakWorkingSet64,
                rss = process.WorkingSet64
            },
            eventLoop = Array.Empty<object>(),
            cpu = new[] { new { user = process.UserProcessorTime.TotalMilliseconds, system = process.PrivilegedProcessorTime.TotalMilliseconds } },
            socketStates = new
            {
                open = sessions.Count(s => !s.Detached && s.ReadyState == 1),
                sessions = sessions.Select(s => new
                {
                    user_id = s.UserId.ToString(CultureInfo.InvariantCulture),
                    session_id = s.SessionId,
                    wsReadystate = s.ReadyState,
                    detached = s.Detached,
                    queued = s.Queued,
                    accessToken = (string?)null,
                    encoding = (string?)null,
                    compress = (string?)null
                })
            }
        });
    }

    private static async Task Accept(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        // Raw HTTP/1.1 upgrade when available: the built-in WebSocket hides ping/pong
        // control frames, and ping-heartbeat clients (Phoenix/libdiscord, Gravecord)
        // would otherwise look idle and be closed 4009. HTTP/2 keeps the built-in path.
        WebSocket ws;
        Func<TimeSpan>? wireActivity = null;
        if (http.Request.Protocol == "HTTP/1.1" && http.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true } upgrade)
        {
            // Kestrel's UpgradeAsync writes the 101 status line plus the response
            // headers accumulated so far; the websocket handshake headers go on first.
            http.Response.Headers["Upgrade"] = "websocket";
            http.Response.Headers["Sec-WebSocket-Accept"] = RawWebSocket.AcceptKey(http.Request.Headers["Sec-WebSocket-Key"].ToString());
            var raw = new RawWebSocket(await upgrade.UpgradeAsync());
            wireActivity = () => raw.LastFrameElapsed;
            ws = raw;
        }
        else ws = await http.WebSockets.AcceptWebSocketAsync();
        using var wsOwner = ws;
        int code = 1000;
        string reason = "";
        var logger = http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>();
        try
        {
            using var codec = new GatewayCodec(http.Request.Query);
            var connection = new GatewayConnection(http, ws, codec, wireActivity);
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

internal sealed class GatewayConnection(HttpContext http, WebSocket socket, GatewayCodec codec, Func<TimeSpan>? wireActivity = null)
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
    private string? gatewaySessionId;
    private GatewayResumeStore.State? resumeState;
    private bool terminalClose;
    private bool isBot;
    private long intents;
    private int threshold = 250;
    private long sequence;
    private TimeSpan lastHeartbeat;
    private TimeSpan lastWireActivity;
    // gateway/events/Message.ts: 240 frames and 120 non-heartbeat commands per 60s, then close 4008.
    private const int FrameLimit = 240;
    private const int CommandLimit = 120;
    private const long CommandWindowMs = 60_000;
    private long frameWindowStart;
    private int frameCount;
    private long commandWindowStart;
    private int commandCount;
    // PresenceUpdate.ts: five presence saves per 20s per socket; a sixth is coalesced and saved
    // once the window frees up, so the final status is never lost.
    private const int PresenceLimit = 5;
    private const long PresenceWindowMs = 20_000;
    private readonly object presenceGate = new();
    private readonly List<long> presenceWindow = [];
    private JsonElement? pendingPresence;
    private int presenceFlush;

    private void ChargeInbound(int op)
    {
        long now = Environment.TickCount64;
        if (frameWindowStart == 0 || now - frameWindowStart >= CommandWindowMs) { frameWindowStart = now; frameCount = 0; }
        if (++frameCount > FrameLimit) throw new GatewayError(4008, "Rate limited.");
        // Heartbeat (1) and SetQoS (40) are frames but not commands.
        if (op is 1 or 40) return;
        if (commandWindowStart == 0 || now - commandWindowStart >= CommandWindowMs) { commandWindowStart = now; commandCount = 0; }
        if (++commandCount > CommandLimit) throw new GatewayError(4008, "Rate limited.");
    }

    private async Task Send(object frame)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await codec.SendAsync(socket, frame, timeout.Token);
    }
    private async Task Dispatch(string name, object data)
    {
        // gateway/util/Send.ts:21: every bot dispatch is filtered by the socket's intents before it
        // is sent or recorded for resume. A filtered dispatch is never part of the sequence.
        if (isBot)
        {
            var filtered = GatewayIntents.Filter(intents, me!.UserId, name, JsonSerializer.SerializeToElement(data));
            if (filtered is not JsonElement kept) return;
            data = kept;
        }
        long seq = sequence++;
        await Send(new { op = 0, t = name, s = seq, d = data });
        // listener.ts: member-list-affecting guild events mark every list of that guild stale;
        // the debounced refresh delivers the diff ops to each subscriber.
        if (name is "PRESENCE_UPDATE" or "GUILD_MEMBER_ADD" or "GUILD_MEMBER_UPDATE" or "GUILD_MEMBER_REMOVE"
            or "GUILD_ROLE_CREATE" or "GUILD_ROLE_UPDATE" or "GUILD_ROLE_DELETE" or "CHANNEL_UPDATE")
        {
            bool members = name != "PRESENCE_UPDATE";
            long? guild = ReplicationEnvelope.Snow(JsonSerializer.SerializeToElement(data), "guild_id");
            if (guild is long id) GatewayMemberLists.MarkStale(id, members);
            else foreach (long subscribed in sub?.MemberLists.Keys ?? Enumerable.Empty<long>()) GatewayMemberLists.MarkStale(subscribed, members);
        }
        if (resumeState != null)
        {
            var element = JsonSerializer.SerializeToElement(data);
            RemoteAccess? access = RemoteAccess.ResourceEvent(name) ? RemoteAccess.FromDispatch(name, element) : null;
            long? presenceUser = null;
            long? presenceGuild = null;
            if (name == "PRESENCE_UPDATE")
            {
                presenceUser = ReplicationEnvelope.Snow(GatewayInput.Property(element, "user"), "id");
                presenceGuild = ReplicationEnvelope.Snow(element, "guild_id");
            }
            bool stored = events.RecordDispatch(resumeState, seq, name, data, access, presenceUser, presenceGuild);
            if (!stored && RemoteAccess.ResourceEvent(name)) events.MarkTerminal(resumeState);
        }
    }

    // PresenceUpdate.ts: the session row is written on every update, but the broadcast (and
    // SESSIONS_REPLACE) is limited to five per 20s; later updates are coalesced and flushed once.
    private async Task Presence(GatewayState state, JsonElement data)
    {
        await state.UpdatePresence(data, false);
        int wait;
        lock (presenceGate)
        {
            long now = Environment.TickCount64;
            presenceWindow.RemoveAll(t => now - t >= PresenceWindowMs);
            if (presenceWindow.Count < PresenceLimit)
            {
                presenceWindow.Add(now);
                wait = 0;
            }
            else
            {
                pendingPresence = data.Clone();
                wait = (int)Math.Max(1, PresenceWindowMs - (now - presenceWindow[0]));
            }
        }
        if (wait == 0)
        {
            await BroadcastPresence(state);
            return;
        }
        SchedulePresenceFlush(wait);
    }

    private async Task BroadcastPresence(GatewayState state)
    {
        await state.DistributePresence(events);
        events.PublishToUser(me!.UserId, "SESSIONS_REPLACE", await state.Sessions());
    }

    private void SchedulePresenceFlush(int delay)
    {
        if (Interlocked.Exchange(ref presenceFlush, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, ct);
                JsonElement? pending;
                lock (presenceGate) { pending = pendingPresence; pendingPresence = null; }
                if (pending is not JsonElement value) return;
                await using var db = await database.OpenAsync(ct);
                var state = new GatewayState(db, null, http, me!, ct);
                await state.UpdatePresence(value, false);
                lock (presenceGate) { presenceWindow.Add(Environment.TickCount64); }
                await BroadcastPresence(state);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or Microsoft.Data.SqlClient.SqlException or ObjectDisposedException) { }
            finally
            {
                Interlocked.Exchange(ref presenceFlush, 0);
                int again;
                lock (presenceGate) again = pendingPresence == null ? 0 : 1000;
                if (again != 0) SchedulePresenceFlush(again);
            }
        });
    }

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
                if (stopping.IsCancellationRequested || sub?.Resync == true || events.IsResumeResync(resumeState)) { terminalClose = true; await Send(new { op = 7, s = sequence++, d = Random.Shared.Next(5001) }); return; }
                ct.ThrowIfCancellationRequested();
                if (wireActivity != null)
                {
                    var wire = wireActivity();
                    if (wire > lastWireActivity) lastWireActivity = wire;
                }
                // 90s grace (upstream discord-oss uses 30s pre-identify / 45s heartbeat):
                // ping-heartbeat clients ping at the 30s HELLO interval, so post-identify
                // liveness counts wire frames (ping/pong/data), not only decoded op 1s.
                var lastActivity = lastHeartbeat > lastWireActivity ? lastHeartbeat : lastWireActivity;
                var remaining = me == null ? TimeSpan.FromSeconds(90) - elapsed.Elapsed : lastActivity + TimeSpan.FromSeconds(90) - elapsed.Elapsed;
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
                    try { await Handle(message.Value); }
                    catch (GatewayError) { terminalClose = true; throw; }
                }
                if (queued?.IsCompletedSuccessfully == true && sub is { Resync: false, Overflow: false })
                {
                    queued = null;
                    try { await CheckIdentity(credential); }
                    catch (GatewayError error) when (error.Code == 4004)
                    {
                        // SessionEndpoints deletes dbo.sessions before it publishes SB_SESSION_REMOVE,
                        // so the live revalidation above can fail before the queued control frame is
                        // drained. Deliver that frame (op 9 + 4006) instead of closing with a bare 4004.
                        bool removed = false;
                        while (sub.Queue.Reader.TryRead(out var pending))
                            if (pending.SessionControl) { removed = true; break; }
                        if (!removed) throw;
                        terminalClose = true;
                        await Send(new { op = 9, s = sequence++ });
                        throw new GatewayError(4006, "Session removed");
                    }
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
                            if (item.Name == "SB_SESSION_CLOSE") { terminalClose = true; await Send(new { op = 7, s = sequence++, d = item.Data }); return; }
                            terminalClose = true;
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
            // me is guaranteed non-null in both branches below: resumeState and sub are only ever set
            // after a successful Identify/Resume, which always assigns me first.
            var cleanup = me != null ? CreateCleanup(closed, me, deviceLease) : null;
            try
            {
                if (resumeState != null)
                {
                    bool resumable = !terminalClose && me != null && !stopping.IsCancellationRequested &&
                        socket.CloseStatus is not ((WebSocketCloseStatus)1000) and not ((WebSocketCloseStatus)1001);
                    var closedState = events.CloseResume(resumeState, this, resumable, cleanup!);
                    if (closedState.Owned && !closedState.Detached) { DropMemberLists(); await cleanup!(closedState.LastLocal); }
                }
                else
                {
                    DropMemberLists();
                    bool lastLocal = sub != null && events.Unsubscribe(sub);
                    if (cleanup != null) await cleanup(lastLocal);
                }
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
        ChargeInbound(op);
        // Any decoded frame is liveness activity; wire-level ping/pong counts too,
        // via wireActivity in Run(), because the built-in transport hides it.
        lastHeartbeat = elapsed.Elapsed;
        var data = GatewayInput.Property(message, "d");
        if (op is 1 or 40)
        {
            lastHeartbeat = elapsed.Elapsed;
            if (me != null) await CheckIdentity(credential);
            await Send(new { op = 11, d = new { } });
            return;
        }
        if (op == 6) { await Resume(data); return; }
        if (op == 2) { await Identify(data); return; }
        if (me == null) throw new GatewayError(4003, "Not authenticated");
        if (op == 41) return;
        await CheckIdentity(credential);
        await using var db = await database.OpenAsync(ct);
        var state = new GatewayState(db, null, http, me, ct);
        switch (op)
        {
            case 3: await Presence(state, data); break;
            case 8: case 12: case 14: case 15: case 36: case 37: case 43:
                await state.HandleGuildOp(op, data, threshold, Dispatch, events, sub!, isBot, intents); break;
            case 4: case 18: case 19: case 20:
                await state.HandleVoice(op, data, events); break;
            case 28: await state.RequestForumUnreads(data, Dispatch); break;
            case 31: await state.RequestSoundboardSounds(data, Dispatch); break;
            // Opcodes 13/22 have no GatewayState dependency of their own (ring state and stream-pause
            // state are both owned by Chat/Calls.cs, alongside the REST ring/stop-ringing/voice-status
            // routes it implements); routed straight there instead of adding another GatewayState partial.
            case 13: await ChatEndpoints.HandleCallConnect(db, me.UserId, data, Dispatch, ct); break;
            case 22: await ChatEndpoints.HandleStreamSetPaused(db, me.UserId, data, events, ct); break;
            // Unknown opcodes have no handler in fb69198a, rather than a synthetic dispatch.
        }
    }

    private async Task Identify(JsonElement data)
    {
        if (me != null) throw new GatewayError(4005, "Already authenticated");
        credential = GatewayInput.Text(data, "token");
        me = await CheckIdentity(credential);
        // Identify.ts:151-157: intents default to every user bit for an account and to none for a
        // bot; a bot may only ask for a privileged intent its application is approved for (or, under
        // 10k reached users, the limited bit).
        bool bot;
        long applicationFlags = 0;
        long userCount = 0;
        await using (var probe = await database.OpenAsync(ct))
        {
            var lookup = new GuildStore(probe, null, ct);
            bot = await lookup.Scalar("SELECT bot FROM dbo.users WHERE id=@u", ("u", me.UserId)) is bool flag && flag;
            if (bot)
            {
                // dbo.applications.flags is an int column: SqlClient returns Int32, so an
                // "is long" pattern would always miss and every bot would look unapproved.
                var storedFlags = await lookup.Scalar("SELECT flags FROM dbo.applications WHERE id=@u", ("u", me.UserId));
                applicationFlags = storedFlags == null ? 0 : Convert.ToInt64(storedFlags, CultureInfo.InvariantCulture);
                // "Users reached" is the distinct users across every guild the bot is in, not the
                // guild count (discord-userdoccers #637: 100 guilds -> 10k users).
                userCount = Convert.ToInt64(await lookup.Scalar("SELECT COUNT(DISTINCT reach.id) FROM dbo.members mine JOIN dbo.members reach ON reach.guild_id=mine.guild_id WHERE mine.id=@u", ("u", me.UserId)) ?? 0);
            }
        }
        var intentsValue = GatewayInput.Property(data, "intents");
        long requestedIntents = intentsValue.ValueKind switch {
            JsonValueKind.Undefined or JsonValueKind.Null => bot ? 0 : GatewayIntents.AllUser,
            JsonValueKind.Number when intentsValue.TryGetInt64(out long number) && number >= 0 => number,
            JsonValueKind.String when long.TryParse(intentsValue.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number >= 0 => number,
            _ => throw new GatewayError(4002, "Invalid gateway payload")
        };
        isBot = bot;
        intents = requestedIntents;
        // GW-05 (documented non-gap): discord-oss e9d908f3 declares 4011 SHARDING_REQUIRED and
        // 4013 INVALID_INTENTS in src/util/util/Constants.ts:13-14 and the CLOSECODES enum in
        // src/gateway/util/Constants.ts:45,47, but src/gateway never emits them. The only intent/
        // shard closes upstream emits are Disallowed_intent here (Identify.ts:156 -> 4014) and
        // Invalid_shard below (Identify.ts:170 -> 4010); native matches both and adds neither 4011 nor 4013.
        if (bot && !GatewayIntents.BotIntentsAllowed(requestedIntents, applicationFlags, userCount))
            throw new GatewayError(4014, "Disallowed intent(s)");
        // discord-oss gateway identify bucket: 12 requests / 60s (bot 60), keyed per identified account.
        var rateWindows = http.RequestServices.GetRequiredService<RateWindows>();
        if (rateWindows.Policy.Enabled)
        {
            var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
            var address = ClientAddress.Resolve(http, configuration["Spacebar:Security:TrustedProxies"], configuration["Spacebar:Security:ForwardedFor"]);
            var secret = ClientAddress.Secret(configuration);
            var ipExecutor = ClientAddress.Executor(address, secret);
            var admission = await rateWindows.BeginAsync(me.UserId.ToString(CultureInfo.InvariantCulture), ipExecutor, "POST", "/gateway", credential?.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase) == true, RateScope.Identify, 0, ct);
            if (admission.Rejected) { terminalClose = true; await Send(new { op = 9, d = false }); throw new GatewayError(4008, "You are identifying too fast."); }
        }
        var shard = GatewayInput.Property(data, "shard");
        if (shard.ValueKind != JsonValueKind.Undefined && (shard.ValueKind != JsonValueKind.Array || shard.GetArrayLength() != 2 ||
            !shard[0].TryGetInt32(out int id) || !shard[1].TryGetInt32(out int count) || id < 0 || count < 1 || id >= count)) throw new GatewayError(4010, "Invalid shard");
        threshold = GatewayInput.Int(data, "large_threshold", 250, 1, int.MaxValue);
        var capabilities = GatewayInput.Int(data, "capabilities", 0, 0, int.MaxValue);
        // QoS token (discord-userdoccers #629): IDENTIFY may carry the client's QosToken. Decode
        // client_provided.is_active, but never retain QoS telemetry (see Parity.md).
        _ = GatewayQosToken.ClientProvidedActive(GatewayInput.Text(data, "qos_token"));
        if (events.DeviceLocks is { } locks) deviceLease = await locks.Acquire(me.UserId,me.DeviceId,ct);

        // In-memory only, and created exactly once before any SQL attempt below: an event another
        // connection commits during our hydration (or a retry of it) is queued, never lost or queued twice.
        // The voice gateway identifies with READY's session_id, VoiceEndpoint validates it against
        // dbo.voice_states.session_id (a dbo.sessions.session_id) and libdiscord drops the call with
        // JoinedElsewhere when the voice state carries another id, so the session row's id is used.
        gatewaySessionId = me.DeviceId;
        sub = events.Subscribe(me.UserId, me.DeviceId);
        sub.IsBot = isBot;
        sub.Intents = intents;
        sub.Threshold = threshold;
        var presence = GatewayInput.Property(data, "presence");
        var properties = GatewayInput.Property(data, "properties");
        bool clientStateV2 = false; // (capabilities & (1 << 10)) != 0;
        string url = http.RequestServices.GetRequiredService<InstanceSettings>().Gateway;

        long traceStart = Stopwatch.GetTimestamp();
        http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>().LogInformation("ZZMARKER1 identify: hydrate start user={User}", me.UserId);
        var (db, snapshot) = await HydrateReady(presence, properties, clientStateV2, url, gatewaySessionId);
        http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>().LogInformation("identify: hydrate done user={User}", me.UserId);
        await using (db)
        {
            if (snapshot.Ready is Dictionary<string, object?> ready)
            {
                ready["session_id"] = gatewaySessionId;
                // QoS token (discord-userdoccers #629): READY carries the gateway-derived QosToken
                // for users. Bots are not tracked, so the field is omitted for them (Ready footnote 1).
                if (!isBot)
                    ready["qos_token"] = GatewayQosToken.Derive(me.UserId,
                        (me.Flags & 1L) != 0 || (me.Rights & AdminAccess.StaffRights) != 0,
                        credential ?? "", http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());
                // GW-S03: discord-oss Identify.ts:892-898,968-971 builds
                // _trace = [JSON.stringify([gatewayShardName, {micros, calls:[...]}])] and assigns
                // d._trace unconditionally; Event.ts:130 declares _trace?: string[] on ReadyEventData.
                // gatewayShardName is WORKER_NAME ?? "sb-gateway" (Identify.ts:99). Native READY has
                // no per-phase stopwatches, so the trace carries the hydration elapsed and the
                // upstream terminal buildTraceTime node (Identify.ts:968) with the same shape.
                long micros = (long)((Stopwatch.GetTimestamp() - traceStart) * 1_000_000.0 / Stopwatch.Frequency);
                string shardName = Environment.GetEnvironmentVariable("WORKER_NAME") ?? "sb-gateway";
                var traceRoot = new object[] {
                    shardName,
                    new { micros, calls = new object[] { "buildTraceTime", new { micros } } }
                };
                ready["_trace"] = new[] { JsonSerializer.Serialize(traceRoot) };
            }
            http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>().LogInformation("identify: before resume create");
            resumeState = events.CreateResume(sub, gatewaySessionId!, me.DeviceId, deviceLease, CreateCleanup(DateTime.UtcNow, me, deviceLease), this);
            http.RequestServices.GetRequiredService<ILogger<GatewayConnection>>().LogInformation("identify: before READY dispatch");
            await Dispatch("READY", snapshot.Ready);
            foreach (var guild in snapshot.BotGuilds) await Dispatch("GUILD_CREATE", guild);
            await Dispatch("READY_SUPPLEMENTAL", snapshot.Supplemental);
            events.PublishExcept(me.UserId, "SESSIONS_REPLACE", snapshot.Sessions, sub);
            await new GatewayState(db, null, http, me, ct).DistributePresence(events, sub);
            lastHeartbeat = elapsed.Elapsed;
        }
    }

    private void DropMemberLists()
    {
        if (sub == null) return;
        foreach (var memberList in sub.MemberLists.Values)
        {
            GatewayMemberLists.UnbindQueue(memberList);
            GatewayMemberLists.Drop(memberList);
        }
        sub.MemberLists.Clear();
    }

    private Func<bool, Task> CreateCleanup(DateTime closed, SpacebarSessions.Identity identity, GatewayDeviceLocks.Lease? lease)
    {
        // This closure can be invoked long after this connection's own HTTP request has ended - a
        // resumable detach's cleanup is stored on GatewayResumeStore.State and can fire up to
        // ResumeWindow later from an unrelated Timer callback, with no HTTP request in flight at all.
        // It must never dereference the original request's HttpContext/RequestServices (that scope is
        // disposed, and Kestrel may have since reused/pooled the HttpContext object for a later,
        // unrelated request). IServiceScopeFactory is a framework singleton safe to retain indefinitely;
        // a fresh scope + throwaway HttpContext give GatewayState the same shape without retaining
        // anything request-scoped. The SqlConnection is likewise opened fresh on each invocation, never captured.
        var scopeFactory = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
        async Task Disconnect()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var scope = scopeFactory.CreateScope();
            var background = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            await using var db = await database.OpenAsync(cleanup.Token);
            await new GatewayState(db, null, background, identity, cleanup.Token).Disconnect(closed, events);
        }
        return async lastLocal =>
        {
            if (lease != null && events.DeviceLocks is { } locks)
                await locks.Release(lease, () => lastLocal ? Disconnect() : Task.CompletedTask);
            else if (lastLocal) await Disconnect();
        };
    }

    private async Task Resume(JsonElement data)
    {
        if (me != null) { terminalClose = true; throw new GatewayError(4005, "Already authenticated"); }
        string? token = GatewayInput.Text(data, "token");
        string? session = GatewayInput.Text(data, "session_id");
        int seq = GatewayInput.Int(data, "seq", -1, 0, int.MaxValue);
        if (token == null || session is not { Length: 32 } || session.Any(c => !char.IsAsciiHexDigit(c)) || seq < 0)
        { await Send(new { op = 9, d = false }); return; }

        // CheckIdentity re-validates the RESUME token live against the DB (SpacebarSessions.LookupAsync
        // requires the dbo.sessions row to still exist and the user to still be eligible), so a
        // revoked/logged-out session is already rejected here. TryResume then requires this token's own
        // (UserId, DeviceId) to match exactly what was captured at the ORIGINAL Identify - the same
        // credential/session binding upstream's Resume.ts performs via its own authSessionId/sameAuthSession
        // check, just expressed through this native implementation's unified session-row model.
        SpacebarSessions.Identity identity;
        try { identity = await CheckIdentity(token); }
        catch (GatewayError error) when (error.Code == 4004) { await Send(new { op = 9, d = false }); return; }
        var resumed = events.TryResume(session, identity.UserId, identity.DeviceId, seq, resync: false);
        if (resumed == null) { await Send(new { op = 9, d = false }); return; }
        var state = resumed.State;
        bool keepReservation = false;
        try
        {
            // Access is revalidated against current membership/permissions before any retained payload is sent.
            await using var db = await database.OpenAsync(ct);
            var store = new GuildStore(db, null, ct);

            // Shared by both the pre-detach replay buffer and the detached-window pending queue: an
            // event the resuming connection has since lost access to (membership/permission changed
            // while it was away) must never be delivered; a guild-scoped PRESENCE_UPDATE needs its
            // guild_id re-attached exactly as the live delivery path does; and a stale aggregate
            // GUILD_CREATE/UPDATE snapshot must be re-projected against the CURRENT state, not resent
            // verbatim. Returns null to mean "drop this one", never to mean "failure".
            //
            // Replay frames always arrive with Access already computed (GatewayConnection.Dispatch
            // calls RemoteAccess.FromDispatch for every ResourceEvent-classified name before recording
            // it). Pending (detached-window) items do NOT: they are delivered via PublishToUser/
            // PublishExcept, which precomputes its own recipient list once at send time and leaves
            // Access null by design. Recomputing it here from the payload's own identifying fields
            // re-checks a pending item exactly as rigorously as a replay frame, instead of silently
            // skipping the whole access check whenever Access happened to be null going in.
            bool corrupted = false;
            async Task<object?> Authorize(string name, JsonElement payload, RemoteAccess? access, long? presenceUser, long? presenceGuild)
            {
                access ??= RemoteAccess.ResourceEvent(name) ? RemoteAccess.FromDispatch(name, payload) : null;
                if (RemoteAccess.ResourceEvent(name) && access == null) { corrupted = true; return null; }
                if (access != null && !await access.Allows(store, identity.UserId)) return null;
                if (presenceUser is long subject)
                {
                    var check = new GatewayState(db, null, http, identity, ct);
                    if (!await check.CanReceivePresence(subject, presenceGuild)) return null;
                    if (presenceGuild is long presGuild)
                    {
                        var presence = JsonSerializer.SerializeToNode(payload)!.AsObject();
                        presence["guild_id"] = AccountSql.Id(presGuild);
                        return presence;
                    }
                }
                if (access?.Guild is long guild && name is "GUILD_CREATE" or "GUILD_UPDATE" && payload.ValueKind == JsonValueKind.Object &&
                    (name == "GUILD_CREATE" || payload.EnumerateObject().Any(p => p.Name is "channels" or "members" or "threads" or "voice_states" or "presences")))
                {
                    var request = new GuildRequest(http, store, identity.UserId, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
                    try { return await GuildEndpoints.ReplicatedGuild(request, guild); }
                    catch (GuildError) { return null; }
                }
                return payload;
            }

            if (!events.TransferResume(state, this, CreateCleanup(DateTime.UtcNow, identity, state.Lease)))
            { await Send(new { op = 9, d = false }); return; }
            me = identity;
            credential = token;
            gatewaySessionId = session;
            sub = state.Subscription;
            isBot = sub.IsBot;
            intents = sub.Intents;
            threshold = sub.Threshold;
            deviceLease = state.Lease;
            resumeState = state;
            sequence = state.NextSequence;
            keepReservation = true;
            // Resume.ts:52-53: the socket keeps its member_lists views across the reconnect; re-add
            // every subscription to its shared list state and rebuild it once (LazyRequest.ts
            // resubscribeMemberLists + the staleness refresh).
            foreach (var memberList in sub.MemberLists.Values)
            {
                GatewayMemberLists.BindQueue(memberList, sub.Queue.Writer);
                GatewayMemberLists.Resubscribe(memberList);
            }

            // Replay frames are a non-destructive snapshot of state.Replay: a send failure here leaves
            // the source buffer untouched for a future resume attempt.
            foreach (var frame in resumed.Replay)
            {
                var payload = await Authorize(frame.Name, frame.Data, frame.Access, frame.PresenceUser, frame.PresenceGuild);
                if (corrupted) { await events.TerminateResume(state); terminalClose = true; await Send(new { op = 9, d = false }); return; }
                if (payload != null) await Send(new { op = 0, t = frame.Name, s = frame.Sequence, d = payload });
            }

            // Dequeued one at a time (not snapshot-and-clear): if Dispatch throws partway (send failure,
            // the connection dropping again mid-resume), every item not yet popped is still safely in
            // the store - Run()'s own finally block will then re-detach this same state (Detach() resets
            // Resuming/Detached unconditionally) for a later resume to pick up where this one stopped,
            // instead of the remainder being silently discarded by an eager upfront drain.
            while (events.DequeueResumePending(state) is { } item)
            {
                var payload = await Authorize(item.Name, item.Data, item.Access, item.PresenceUser, item.PresenceGuild);
                if (corrupted) { await events.TerminateResume(state); terminalClose = true; await Send(new { op = 9, d = false }); return; }
                if (payload != null) await Dispatch(item.Name, payload);
            }

            if (!events.FinishResume(state))
            {
                terminalClose = true;
                await Send(new { op = 9, d = false });
                return;
            }
            await Dispatch("RESUMED", new { });
            lastHeartbeat = elapsed.Elapsed;
        }
        finally
        {
            if (!keepReservation) events.AbortResume(state);
        }
    }

    // Nothing has been dispatched to the client yet at this point: a retry here repeats only SQL work,
    // never duplicates the one subscription made above, and never produces a partial/duplicate READY.
    private async Task<(SqlConnection Connection, GatewayState.Snapshot Snapshot)> HydrateReady(
        JsonElement presence, JsonElement properties, bool clientStateV2, string url, string gatewaySessionId)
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
                var snapshot = await state.Ready(clientStateV2, url, gatewaySessionId, intents);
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
