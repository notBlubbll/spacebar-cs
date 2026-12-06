// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire protocol: discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/webrtc/events/{Connection,Message,Close}.ts,
// src/webrtc/opcodes/* and src/webrtc/util/{Constants,VoiceSessions,Send}.ts.
// Socket loop, Identify and SelectProtocol live here; the session registry/resume (VoiceSessions.cs),
// DAVE/MLS (VoiceDave.cs) and Go Live tickets (VoiceStreamTickets.cs) are the other partials.
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Spacebar.Server.Pion;

namespace Spacebar.Server;

internal sealed partial class VoiceEndpoint
{
    private readonly Lock roomLock = new();
    // Installed by Run() for every connection: the host's database and the optional SFU adapter.
    private SpacebarDatabase db = null!;
    private PionSignalingAdapter? pion;
    private sealed record Ticket(long Channel, long? Guild, bool CanSend, bool CanHear)
    {
        // Raw server-side voice-state flags (Identify.ts moderate(): mute = mute || suppress, deaf = deaf).
        internal bool ServerMute, ServerDeaf, Suppress;
        // Video is moderated unless the user holds STREAM in the channel (video: !has("STREAM")).
        internal bool CanStream = true;
    }
    private sealed record Credentials(long Server, long User, string Session, string Token);
    private sealed class Closed(int code, string reason) : Exception(reason) { internal int Code => code; }
    private sealed record VoiceTransport(IPAddress PublicIp, ushort Port, IPAddress Bind);
    // Message.ts: 10 commands per 10 s before authentication, 200 after; upstream maxPayload is 1 MiB.
    private const int MaxPayloadBytes = 1024 * 1024;

    internal static void Map(WebApplication app)
    {
        var endpoint = new VoiceEndpoint();
        app.MapMethods("/voice", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapMethods("/webrtc", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapGet("/api/voice/regions", (Func<HttpContext,Task<IResult>>)(ctx => Regions(ctx, null)));
        app.MapGet("/api/guilds/{guild:long}/regions", (HttpContext ctx, long guild) => Regions(ctx, guild));
        // Hosted services (Media/VoiceMaintenance.cs) read the live session list through this seam.
        VoiceMaintenance.LiveSessions = () => endpoint.LiveSessions();
    }

    private static async Task<IResult> Regions(HttpContext ctx, long? guild)
    {
        var ct = ctx.RequestAborted;
        var user = await ctx.RequestServices.GetRequiredService<SpacebarSessions>().FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return Results.Unauthorized();
        var ef = EfMediaReads.Context(ctx);
        bool vip = true;
        if (guild != null)
        {
            if (await EfMediaReads.GuildFeatures(ef, ct, guild.Value, user.Value) is not string features) return Results.NotFound();
            vip = (JsonSerializer.Deserialize<string[]>(features) ?? []).Contains("VIP_REGIONS");
        }
        var entries = new SortedDictionary<int, Dictionary<string,string>>();
        var defaultId = "spacebar";
        foreach (var row in await EfMediaReads.RegionConfig(ef, ct))
        {
            var key = row.Key;
            if (row.Value is not string json) continue;
            var value = JsonSerializer.Deserialize<JsonElement>(json).ToString();
            if (key == "regions_default") defaultId = value;
            var parts = key.Split('_');
            if (parts.Length != 4 || parts[1] != "available" || !int.TryParse(parts[2], out int idx)) continue;
            if (!entries.TryGetValue(idx, out var region)) entries[idx] = region = [];
            region[parts[3]] = value;
        }
        if (entries.Count == 0) entries[0] = new() { ["id"] = "spacebar", ["name"] = "spacebar" };
        static bool Flag(Dictionary<string,string> r, string key) => bool.TryParse(r.GetValueOrDefault(key), out var flag) && flag;
        return Results.Ok(entries.Values.Where(r => r.ContainsKey("id") && (vip || !Flag(r,"vip"))).Select(r => new { id = r["id"], name = r.GetValueOrDefault("name",r["id"]), custom = Flag(r,"custom"), deprecated = Flag(r,"deprecated"), optimal = r["id"] == defaultId }));
    }

    private static async Task<Ticket?> Authenticate(SpacebarDatabase db, Credentials c, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = MediaAttachments.Command(conn, """
            SELECT vs.channel_id, vs.guild_id, CAST(CASE WHEN vs.mute=0 AND vs.self_mute=0 AND vs.suppress=0 AND ISNULL(m.mute,0)=0 THEN 1 ELSE 0 END AS bit),
              CAST(CASE WHEN vs.deaf=0 AND vs.self_deaf=0 AND ISNULL(m.deaf,0)=0 THEN 1 ELSE 0 END AS bit),
              CAST(CASE WHEN vs.mute=1 OR vs.suppress=1 OR ISNULL(m.mute,0)=1 THEN 1 ELSE 0 END AS bit),
              CAST(CASE WHEN vs.deaf=1 OR ISNULL(m.deaf,0)=1 THEN 1 ELSE 0 END AS bit)
            FROM dbo.voice_states vs JOIN dbo.channels ch ON ch.id=vs.channel_id JOIN dbo.users u ON u.id=vs.user_id
            JOIN dbo.sessions s ON s.user_id=vs.user_id AND s.session_id=vs.session_id AND s.is_admin_session=0
            LEFT JOIN dbo.members m ON m.guild_id=vs.guild_id AND m.id=vs.user_id
            WHERE vs.user_id=@user AND vs.token COLLATE Latin1_General_100_BIN2=@token AND DATALENGTH(vs.token)=DATALENGTH(@token)
              AND vs.session_id COLLATE Latin1_General_100_BIN2=@session AND DATALENGTH(vs.session_id)=DATALENGTH(@session) AND u.disabled=0 AND u.deleted=0
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans b WHERE b.user_id=vs.user_id AND b.is_allowlisted=0)
              AND ((vs.guild_id=@server AND ch.guild_id=vs.guild_id AND ch.type IN (2,13)) OR (vs.guild_id IS NULL AND ch.guild_id IS NULL AND ch.id=@server AND ch.type IN (1,3)))
            """, null, ("user",c.User), ("server",c.Server), ("token",c.Token), ("session",c.Session));
        Ticket t;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            t = new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetBoolean(2), r.GetBoolean(3)) { ServerMute = r.GetBoolean(4), ServerDeaf = r.GetBoolean(5) };
        }
        // One permission probe: CONNECT (required), SPEAK and STREAM (moderation inputs).
        ulong bits = await ChannelAccess.BitsAsync(new GuildStore(conn, null, ct), c.User, t.Channel);
        if ((bits & ConnectPermission) == 0) return null;
        return t with { CanSend = t.CanSend && (bits & (1UL << 21)) != 0, CanStream = (bits & StreamPermission) != 0 };
    }

    // ---- helpers over the session registry -------------------------------------------------------------

    private VoiceSession? Other(VoiceSession client) { lock (roomLock) return usersByUser.Values.FirstOrDefault(c => c.ChannelId == client.ChannelId && c.TwoPeer is not null && c.UserId != client.UserId); }
    private VoiceSession[] OthersInRoom(VoiceSession client) { lock (roomLock) return usersByUser.Values.Where(c => c.ChannelId == client.ChannelId && c.UserId != client.UserId).ToArray(); }
    private VoiceSession[] AllInRoom(long channel) { lock (roomLock) return usersByUser.Values.Where(c => c.ChannelId == channel).ToArray(); }

    /// <summary>Sessions bound to the same media room. Pion rooms are keyed by voiceRoomId (the
    /// stream id for Go Live, the channel id otherwise); the two-peer path has no SFU rooms.</summary>
    private VoiceSession[] MediaRoom(VoiceSession client) =>
        client.PionClient is { } pc && pion is not null
            ? [.. pion.ClientsInRoom(pc.RoomId).Select(SessionByPion).OfType<VoiceSession>()]
            : AllInRoom(client.ChannelId);

    private static async Task Close(WebSocket ws, int code, string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try { await ws.CloseOutputAsync((WebSocketCloseStatus)code,reason,timeout.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
    }

    /// <summary>Upstream onMessage accepts text JSON or a binary frame of `[op][payload]` for any
    /// opcode; only the MLS handlers read a binary `d`. A 1 MiB ceiling matches ws maxPayload.</summary>
    private static async Task<(int Op, byte[]? Binary, JsonElement D)?> Receive(WebSocket ws, CancellationToken ct)
    {
        using var msg = new MemoryStream();
        byte[] buf = new byte[4096];
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await ws.ReceiveAsync(buf.AsMemory(),ct);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary) || msg.Length + frame.Count > MaxPayloadBytes) throw new Closed(4002,"Expected bounded voice payload");
            msg.Write(buf,0,frame.Count);
        } while (!frame.EndOfMessage);
        var bytes = msg.GetBuffer();
        int length = (int)msg.Length;
        if (frame.MessageType == WebSocketMessageType.Binary)
        {
            if (length < 1) throw new Closed(4002,"Empty binary voice frame");
            return (bytes[0], bytes.AsSpan(1, length - 1).ToArray(), default);
        }
        using var doc = JsonDocument.Parse(bytes.AsMemory(0, length));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.GetProperty("op").ValueKind != JsonValueKind.Number
            || !doc.RootElement.GetProperty("op").TryGetInt32(out int op)) throw new Closed(4002,"Invalid voice payload");
        doc.RootElement.TryGetProperty("d", out var d);
        // The element outlives this call (the socket loop hands it to async handlers) while the
        // document and the pooled receive buffer are released here: Clone() detaches it.
        return (op, null, d.ValueKind is JsonValueKind.Undefined ? d : d.Clone());
    }

    private async Task Run(HttpContext ctx)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!config.GetValue<bool>("Spacebar:Voice:Enabled")) { ctx.Response.StatusCode = 503; return; }
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 426; return; }
        var database = ctx.RequestServices.GetRequiredService<SpacebarDatabase>();
        db = database;
        pion = ctx.RequestServices.GetService<PionSignalingAdapter>(); // null if SFU not configured
        var ct = ctx.RequestAborted;
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        VoiceSession? client = null;
        Credentials? credentials = null;
        int closeCode = 1000;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var nextCheck = DateTime.UtcNow.AddSeconds(5);
        var socket = new VoiceSocket(ws);
        try
        {
            // Connection.ts: version = min(Number(v) || 3, 9); below 3 is refused.
            int version = 3;
            if (ctx.Request.Query.TryGetValue("v", out var v))
            {
                if (!int.TryParse(v, out int parsed) || parsed < 3) throw new Closed(4020,"Invalid voice version");
                version = Math.Min(parsed, 9);
            }
            var bind = IPAddress.Parse(config["Spacebar:Voice:BindIp"] ?? "127.0.0.1");
            var ip = IPAddress.Parse(config["WRTC_PUBLIC_IP"] ?? bind.ToString());
            ushort port = config.GetValue<ushort?>("WRTC_PORT_MIN") ?? 5000;
            if (ip.AddressFamily != AddressFamily.InterNetwork || bind.AddressFamily != AddressFamily.InterNetwork || ip.Equals(IPAddress.Any) || port == 0) throw new Closed(4013,"Invalid voice transport configuration");
            var transport = new VoiceTransport(ip, port, bind);
            await SendHello(ws, version, ct);
            Task<(int Op, byte[]? Binary, JsonElement D)?>? pending = null;
            while (ws.State == WebSocketState.Open)
            {
                pending ??= Receive(ws,ct);
                var now = DateTime.UtcNow;
                if (now >= deadline) throw new Closed(4009,"Voice session timed out");
                if (credentials != null && client != null && now >= nextCheck)
                {
                    var auth = await Authenticate(database,credentials,ct) ?? throw new Closed(4014,"Voice session ended");
                    if (auth.Channel != client.ChannelId) throw new Closed(4014,"Voice session ended");
                    if (client.TwoPeer is { } tp) { tp.MayHear = auth.CanHear; tp.MaySend = auth.CanSend; }
                    // A server mute/deafen or stage suppression applied mid-session reaches the SFU
                    // here (Identify.ts re-runs moderate() on every VOICE_STATE_UPDATE for the user).
                    await ApplyModeration(client, auth, ct);
                    nextCheck = DateTime.UtcNow.AddSeconds(5);
                }
                var until = credentials == null || deadline < nextCheck ? deadline : nextCheck;
                var delay = until - DateTime.UtcNow;
                if (delay <= TimeSpan.Zero) continue;
                try { await pending.WaitAsync(delay,ct); } catch (TimeoutException) { continue; }
                var message = await pending;
                pending = null;
                if (message is null) throw new Closed(1000,"Closed");
                int op = message.Value.Op;
                var d = message.Value.D;
                // Message.ts: IDENTIFY, RESUME and HEARTBEAT are the only opcodes allowed before auth.
                if (op is not (0 or 7 or 3) && client == null) throw new Closed(4003,"Identify first");
                if (client != null && op is 0 or 7) throw new Closed(4005,"Already authenticated");
                switch (op)
                {
                    case 0: // IDENTIFY
                    {
                        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4004,"Invalid voice credentials");
                        if (!long.TryParse(d.GetProperty("server_id").GetString(),out long server) || !long.TryParse(d.GetProperty("user_id").GetString(), out long user) ||
                            d.GetProperty("session_id").GetString() is not { Length: > 0 and <= 256 } session || d.GetProperty("token").GetString() is not { Length: > 0 and <= 1024 } token) throw new Closed(4004,"Invalid voice credentials");
                        credentials = new(server,user,session,token);
                        var candidate = new VoiceSession { UserId = user, SessionId = session, ServerId = server, Token = token, Socket = socket, Version = version };
                        await Identify(candidate, d, transport, credentials, ct);
                        client = candidate;
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    }

                    case 7: // RESUME
                    {
                        string? resumeSession = d.ValueKind == JsonValueKind.Object ? (d.GetProperty("session_id").GetString() ?? "") : null;
                        long resumeServer = d.ValueKind == JsonValueKind.Object && long.TryParse(d.GetProperty("server_id").GetString(), out long rs) ? rs : 0;
                        var previous = resumeSession is null ? null : FindSession(resumeServer, resumeSession);
                        if (previous is null || previous.Token != (d.GetProperty("token").GetString() ?? "") || previous.SessionEnded || previous.ResumedBy is not null) throw new Closed(4006,"Session no longer valid");
                        if (!await SessionIsValid(previous, ct)) { await EndSession(previous, true); throw new Closed(4006,"Session no longer valid"); }
                        int seqAck = d.TryGetProperty("seq_ack", out var ack) && ack.TryGetInt32(out int a) ? a : -1;
                        var candidate = new VoiceSession { Socket = socket, Version = version };
                        var replayed = await ResumeSession(candidate, previous, seqAck);
                        if (replayed is null) throw new Closed(4006,"Session no longer valid");
                        client = candidate;
                        credentials = new(previous.ServerId, previous.UserId, previous.SessionId, previous.Token);
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    }

                    case 3: // HEARTBEAT
                        // Heartbeat.ts: nonce is d.t for objects, else d; v >= 8 answers {t: nonce}.
                        if (d.ValueKind is not (JsonValueKind.Number or JsonValueKind.Object)) throw new Closed(4002,"Invalid heartbeat");
                        if (d.ValueKind == JsonValueKind.Object && !(d.TryGetProperty("t", out var nonce) && nonce.ValueKind == JsonValueKind.Number)) throw new Closed(4002,"Invalid heartbeat");
                        await Send(client!, 6, version >= 8 ? new { t = d.ValueKind == JsonValueKind.Object ? d.GetProperty("t") : d } : (object)d, ct);
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;

                    case 1: // SELECT_PROTOCOL
                        await SelectProtocol(client!, d, transport, credentials!, ct);
                        break;

                    case 5: // SPEAKING
                        await Speaking(client!, d, ct);
                        break;

                    case 12: // VIDEO
                        await Video(client!, d, ct);
                        break;

                    case 16: // VERSION
                        await Send(client!, 16, new { voice = "Spacebar.Server", rtc_worker = client!.IsPion ? "pion-sfu" : "libdatachannel/0.24.6" }, ct);
                        break;

                    // Upstream deliberately ignores these three (opcodes/index.ts `ignore`).
                    case 14: case 15: case 32: break;

                    case 23: // DAVE_PROTOCOL_TRANSITION_READY
                        if (message.Value.Binary is null && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("transition_id", out var tid) && tid.TryGetInt32(out int transition))
                            voiceDave.OnReadyForTransition(client!, transition);
                        break;

                    case 31: // MLS_INVALID_COMMIT_WELCOME
                        if (message.Value.Binary is null && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("transition_id", out var tid2) && tid2.TryGetInt32(out int transition2))
                            voiceDave.OnInvalidCommitWelcome(client!, transition2);
                        break;

                    case 26: // MLS_KEY_PACKAGE
                        if (message.Value.Binary is { } keyPackage) await voiceDave.OnKeyPackage(client!, keyPackage);
                        break;

                    case 28: // MLS_COMMIT_WELCOME
                        if (message.Value.Binary is { } commit) await voiceDave.OnCommitWelcome(client!, commit);
                        break;

                    default: throw new Closed(4001,"Unsupported voice opcode");
                }
            }
        }
        catch (Closed e) { closeCode = e.Code; await Close(ws,e.Code,e.Message); }
        catch (PionIpcDisconnectedException) { closeCode = 4013; await Close(ws, 4013, "WebRTC transport unavailable"); }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or InvalidDataException) { closeCode = 4002; Console.Error.WriteLine($"[WebRTC] closing 4002: {e.GetType().Name}: {e.Message}"); await Close(ws,4002,"Invalid voice payload"); }
        catch (Exception e) when (e is IOException or TimeoutException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { closeCode = 4013; await Close(ws,4013,"WebRTC transport unavailable"); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            // Close.ts -> VoiceSessions.onSocketClosed: the socket is gone; a non-final close keeps
            // the session alive for the resume window, a final one ends it at once.
            socket.Open = false;
            if (client is not null && ReferenceEquals(client.Socket, socket) && client.ResumedBy is null && !client.SessionEnded)
            {
                if (FinalCloseCodes.Contains(closeCode)) await EndSession(client, true);
                else OnSocketClosed(client, closeCode);
            }
            if (client is null || client.ResumedBy is not null) { /* nothing of this loop's own left to dispose */ }
        }
    }

    private VoiceEndpoint() { voiceDave = new DaveFacade(this); }

    private static async Task SendHello(WebSocket ws, int version, CancellationToken ct)
    {
        // Connection.ts HELLO: heartbeat_interval 13750 (gateway setHeartbeat default), d carries v.
        var frame = JsonSerializer.SerializeToUtf8Bytes(new { op = 8, d = new { v = version, heartbeat_interval = 13750 } });
        await ws.SendAsync(frame, WebSocketMessageType.Text, true, ct);
    }

    private async Task Identify(VoiceSession candidate, JsonElement d, VoiceTransport transport, Credentials credentials, CancellationToken ct)
    {
        // Identify.ts: guild/DM voice first, then a Go Live stream ticket.
        var ticket = await Authenticate(db, credentials, ct);
        if (ticket is not null)
        {
            candidate.Type = ticket.Guild is null ? VoiceSessionType.DmVoice : VoiceSessionType.GuildVoice;
            candidate.ChannelId = ticket.Channel;
        }
        else
        {
            var stream = await RedeemStreamTicket(db, credentials, ct);
            if (stream is null) throw new Closed(4004,"Invalid voice credentials");
            candidate.Type = VoiceSessionType.Stream;
            candidate.ChannelId = stream.ChannelId;
            // voiceRoomId is the stream id; channel_id is streamId - 1 upstream (the gateway mints them
            // adjacently in StreamCreate); natively the row carries the real channel, so keep that.
            candidate.SessionCleanups.Add(ReleaseStreamTicket(db, stream.StreamSessionId));
            candidate.ServerId = stream.StreamId;
        }
        candidate.LastActivity = Environment.TickCount64;
        candidate.MaxDaveVersion = d.TryGetProperty("max_dave_protocol_version", out var mdv) && mdv.TryGetInt32(out int m) ? m
            : d.TryGetProperty("max_secure_frames_version", out var msf) && msf.TryGetInt32(out int m2) ? m2 : 0;

        // One live voice session per user; a resume in progress keeps its own registry entry.
        lock (roomLock)
        {
            if (usersByUser.TryGetValue(candidate.UserId, out var existing) && existing.ResumedBy is null && !existing.SessionEnded) throw new Closed(4005,"User already connected");
            usersByUser[candidate.UserId] = candidate;
        }
        await RegisterSession(candidate);

        if (pion is not null)
        {
            var roomType = candidate.Type == VoiceSessionType.Stream ? PionRoomType.Stream : ticket?.Guild is null ? PionRoomType.DmVoice : PionRoomType.GuildVoice;
            string roomId = candidate.Type == VoiceSessionType.Stream ? candidate.ServerId.ToString() : candidate.ChannelId.ToString();
            try { candidate.PionClient = await pion.JoinAsync(roomId, candidate.UserId.ToString(), roomType, ct); }
            catch (Exception e) when (e is not Closed && e is not OperationCanceledException) { throw new Closed(4013, "WebRTC transport unavailable"); }
        }
        else
        {
            // Two-party fallback path (libdatachannel): at most two peers per channel.
            RtcAudioPeer peer;
            lock (roomLock)
            {
                var occupants = usersByUser.Values.Where(x => x.ChannelId == candidate.ChannelId && x.TwoPeer is not null && x != candidate).Take(2).ToArray();
                if (occupants.Length == 2) throw new Closed(4011,"Two-peer voice room is full");
                peer = new RtcAudioPeer(transport.Bind, transport.Port) { MayHear = ticket?.CanHear ?? true, MaySend = ticket?.CanSend ?? true };
                candidate.TwoPeer = peer;
                if (occupants.Length != 0 && occupants[0].TwoPeer is { } otherPeer) { otherPeer.Partner = peer; peer.Partner = otherPeer; }
            }
        }
        // Moderation on Identify (Identify.ts moderate()): applied for SFU sessions as well as two-peer.
        if (candidate.Type != VoiceSessionType.Stream && ticket is not null) await ApplyModeration(candidate, ticket, ct);

        // READY: upstream sends the server-generated SSRC plus a generated (ssrc, rtx_ssrc) pair per
        // requested stream; UDP clients honour it, WebRTC clients generate their own.
        var streams = new List<object>();
        uint audioSsrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        if (d.TryGetProperty("streams", out var requested) && requested.ValueKind == JsonValueKind.Array)
            foreach (var _ in requested.EnumerateArray())
                streams.Add(new { ssrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue), rtx_ssrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue), type = "video" });
        // The SSRC the client sends on: its own for WebRTC, the server-generated one for UDP.
        candidate.IncomingSsrc = candidate.PionClient is not null ? audioSsrc : candidate.TwoPeer?.Ssrc ?? audioSsrc;
        if (candidate.PionClient is { } ready) ready.Incoming = new PionSsrcs(Audio: audioSsrc);
        await Send(candidate, 2, new { ssrc = candidate.IncomingSsrc, ip = transport.PublicIp.ToString(), port = transport.Port,
            modes = NativeVoiceModes, experiments = Array.Empty<string>(), streams }, ct);
    }

    // NativeVoice.ts NATIVE_VOICE_MODES
    private static readonly string[] NativeVoiceModes = ["aead_aes256_gcm_rtpsize", "aead_aes256_gcm", "xsalsa20_poly1305_lite_rtpsize", "xsalsa20_poly1305_lite", "xsalsa20_poly1305"];

    /// <summary>Identify.ts moderate(): <c>mute = mute || suppress</c>, <c>deaf = deaf</c>, and
    /// <c>video = (stage &amp;&amp; suppress) || !STREAM</c>, enforced through the media server (SFU
    /// <c>moderate</c>) or the two-peer send/hear flags. Applied on Identify for SFU sessions too.</summary>
    private async Task ApplyModeration(VoiceSession session, Ticket ticket, CancellationToken ct)
    {
        bool stage = await IsStageChannel(session.ChannelId, ct);
        var moderation = new VoiceModeration(
            Mute: ticket.ServerMute,                       // server mute or stage suppression
            Deaf: ticket.ServerDeaf,                       // server deafen (self-deaf is not moderation)
            Video: stage && ticket.ServerMute || !ticket.CanStream);
        session.Moderation = moderation;
        if (session.TwoPeer is { } peer) { peer.MaySend = !moderation.Mute; peer.MayHear = !moderation.Deaf; }
        if (session.PionClient is { } pc && pion is not null) await pion.ModerateAsync(pc, new PionModeration(moderation.Mute, moderation.Video, moderation.Deaf), ct);
    }

    private async Task<bool> IsStageChannel(long channel, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await new GuildStore(conn, null, ct).Scalar("SELECT 1 FROM dbo.channels WHERE id=@c AND type=13", ("c", channel)) is not null;
    }

    // ---- opcode 1: SELECT_PROTOCOL (SelectProtocol.ts) ----------------------------------------------------

    /// <summary>Returns true once a transport is selected. WebRTC relays the offer through the SFU (or
    /// answers it on the two-peer path); UDP is only available when the SFU advertises native voice.</summary>
    private async Task SelectProtocol(VoiceSession client, JsonElement d, VoiceTransport transport, Credentials credentials, CancellationToken ct)
    {
        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4002,"Invalid voice payload");
        string protocol = d.GetProperty("protocol").GetString() ?? "";
        var codecsList = new List<PionCodec>();
        PionCodec? opus = null, h264 = null;
        if (d.TryGetProperty("codecs", out var codecs) && codecs.ValueKind == JsonValueKind.Array)
            foreach (var codec in codecs.EnumerateArray())
            {
                var name = codec.GetProperty("name").GetString() ?? "";
                var pt = codec.GetProperty("payload_type").GetInt32();
                int? rtx = codec.TryGetProperty("rtx_payload_type", out var rtxEl) && rtxEl.ValueKind == JsonValueKind.Number ? rtxEl.GetInt32() : null;
                codecsList.Add(new(name, pt, rtx));
                if (name.Equals("opus", StringComparison.OrdinalIgnoreCase)) opus ??= new(name, pt, rtx);
                if (name.Equals("H264", StringComparison.OrdinalIgnoreCase)) h264 ??= new(name, pt, rtx);
            }
        client.DaveVersion = Math.Min(client.MaxDaveVersion, DaveProtocolVersion);

        if (protocol == "udp")
        {
            // selectUdp: only when the media server is a native-capable SFU; the two-peer
            // libdatachannel path has no UDP transport, so close exactly as upstream does.
            if (pion is null || client.PionClient is not { } native) throw new Closed(4000,"udp voice is not enabled on this instance");
            string mode = d.TryGetProperty("data", out var inline) && inline.ValueKind == JsonValueKind.Object ? inline.GetProperty("mode").GetString() ?? "" : d.GetProperty("mode").GetString() ?? "";
            if (!NativeVoiceModes.Contains(mode)) throw new Closed(4016,"Unknown encryption mode");
            uint ssrc = native.IncomingSsrc;
            if (ssrc == 0) throw new Closed(4000,"no ssrc for this session");
            var key = await pion.UseNativeTransportAsync(native, ssrc, mode, new PionNativePayloadTypes(opus?.PayloadType, h264?.PayloadType, h264?.RtxPayloadType), ct);
            client.VoiceProtocol = "udp";
            await Send(client, 4, new { mode, secret_key = key.Select(b => (int)b).ToArray(), audio_codec = "opus", video_codec = "H264", media_session_id = credentials.Session,
                dave_protocol_version = client.DaveVersion, keyframe_interval = client.Type == VoiceSessionType.Stream ? 5000 : (int?)null }, ct);
        }
        else
        {
            string offerSdp = d.TryGetProperty("sdp", out var sdp) ? sdp.GetString() ?? "" : d.GetProperty("data").GetString() ?? "";
            if (client.IsPion && pion is not null && client.PionClient is not null)
            {
                var (answerSdp, videoCodec) = await pion.OnOfferAsync(client.PionClient, offerSdp, codecsList, ct);
                await Send(client, 4, new { sdp = answerSdp, media_session_id = credentials.Session, audio_codec = "opus", video_codec = videoCodec, dave_protocol_version = client.DaveVersion }, ct);
            }
            else
            {
                string answer = await client.TwoPeer!.Answer(offerSdp, opus?.PayloadType, transport.PublicIp, transport.Port, ct);
                await Send(client, 4, new { sdp = answer, media_session_id = credentials.Session, audio_codec = "opus" }, ct);
            }
            client.VoiceProtocol = "webrtc";
        }
        client.Selected = true;
        await Announce(client, ct);
        if (client.VoiceProtocol == "udp")
        {
            // SelectProtocol.ts: a UDP client cannot send VIDEO with an ssrc, so start audio for it.
            await Video(client, JsonSerializer.SerializeToElement(new { audio_ssrc = client.IncomingSsrc, video_ssrc = 0, rtx_ssrc = 0, streams = Array.Empty<object>() }), ct);
        }
    }

    /// <summary>SelectProtocol.ts announce(): tell the room who is here, exchange CLIENT_FLAGS (18) and
    /// CLIENT_PLATFORM (20) with every other member, and join the DAVE group when DAVE is in use.</summary>
    private async Task Announce(VoiceSession client, CancellationToken ct)
    {
        var others = MediaRoom(client).Where(c => c.UserId != client.UserId).ToArray();
        if (others.Length != 0)
        {
            var ids = others.Select(c => c.UserId.ToString()).ToArray();
            await Send(client, 11, new { user_ids = ids }, ct);
            foreach (var other in others)
            {
                await Notify(other, 11, new { user_ids = new[] { client.UserId.ToString() } }, ct);
                await Notify(other, 18, new { user_id = client.UserId.ToString(), flags = 0 }, ct);
                await Notify(other, 20, new { user_id = client.UserId.ToString(), platform = 0 }, ct);
                await Send(client, 18, new { user_id = other.UserId.ToString(), flags = 0 }, ct);
                await Send(client, 20, new { user_id = other.UserId.ToString(), platform = 0 }, ct);
            }
        }
        // Identify.ts: once the transport is up, subscribe to the producers already in the room.
        await SubscribeToProducers(client, ct);
        if (client.DaveVersion > 0) await voiceDave.Join(client);
    }

    // ---- opcode 5: SPEAKING (Speaking.ts) ---------------------------------------------------------------

    /// <summary>relaySpeaking: tell everyone else in the room what this user's speaking state is, with the
    /// ssrc they receive it on. A moderated (server-muted) user is always relayed as silent.</summary>
    private async Task RelaySpeaking(VoiceSession socket, int speaking, CancellationToken ct)
    {
        foreach (var client in MediaRoom(socket))
        {
            if (client.UserId == socket.UserId) continue;
            uint? ssrc = OutgoingSsrc(client, socket.UserId, PionTrackType.Audio);
            if (ssrc is null) continue;
            await Notify(client, 5, new { user_id = socket.UserId.ToString(), speaking, ssrc }, ct);
        }
    }

    private async Task Speaking(VoiceSession client, JsonElement d, CancellationToken ct)
    {
        if (!client.Selected) throw new Closed(4003,"Select protocol first");
        client.Speaking = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("speaking", out var s) && s.TryGetInt32(out int state) ? state : 0;
        client.LastActivity = Environment.TickCount64;
        await RelaySpeaking(client, client.Moderation?.Mute == true ? 0 : client.Speaking, ct);
    }

    // ---- opcode 12: VIDEO (Video.ts) ----------------------------------------------------------------------

    /// <summary>Subscribe this session to every track the room is already producing. Each new
    /// subscription is announced with a VIDEO frame carrying the outgoing (subscriber-specific) ssrcs.</summary>
    private async Task SubscribeToProducers(VoiceSession client, CancellationToken ct)
    {
        if (pion is null || client.PionClient is not { } me || !me.WebrtcConnected) return;
        foreach (var publisher in MediaRoom(client))
        {
            if (publisher.UserId == client.UserId || publisher.PionClient is not { } them) continue;
            bool needsUpdate = false;
            if (pion.IsProducing(them, PionTrackType.Audio) && !pion.IsSubscribed(me, them.UserId, PionTrackType.Audio))
            { await pion.SubscribeToTrackAsync(me, them.UserId, PionTrackType.Audio, ct); needsUpdate = true; }
            if (pion.IsProducing(them, PionTrackType.Video) && !pion.IsSubscribed(me, them.UserId, PionTrackType.Video))
            { await pion.SubscribeToTrackAsync(me, them.UserId, PionTrackType.Video, ct); needsUpdate = true; }
            if (needsUpdate) await SendVideoUpdate(client, publisher, ct);
        }
    }

    /// <summary>Video.ts per-subscriber announcement: audio_ssrc is never 0 (the client breaks), so the
    /// publisher's server-generated ssrc is the fallback; video/rtx are 0 when there is no video.</summary>
    private static uint? OutgoingSsrc(VoiceSession subscriber, long publisherUserId, PionTrackType type)
    {
        var ssrcs = subscriber.PionClient?.OutgoingSsrcs(publisherUserId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return type == PionTrackType.Audio ? ssrcs?.Audio : ssrcs?.Video;
    }

    private bool IsProducingVideo(VoiceSession publisher) =>
        publisher.PionClient is { } them && pion is not null && pion.IsProducing(them, PionTrackType.Video);

    /// <summary>Video.ts per-subscriber announcement: audio_ssrc is never 0 (the client breaks), so the
    /// publisher's server-generated ssrc is the fallback; video/rtx are 0 when there is no video.</summary>
    private async Task SendVideoUpdate(VoiceSession subscriber, VoiceSession publisher, CancellationToken ct)
    {
        var ssrcs = subscriber.PionClient?.OutgoingSsrcs(publisher.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? new PionSsrcs();
        object stream = publisher.VideoStream is { } described ? described.ToJson(ssrcs.Video ?? 0, ssrcs.Rtx ?? 0)
            : new { type = "video", rid = "100", ssrc = ssrcs.Video ?? 0, active = IsProducingVideo(publisher), quality = 100, rtx_ssrc = ssrcs.Rtx ?? 0, max_bitrate = 2500000, max_framerate = 20,
                max_resolution = new { type = "fixed", width = 1280, height = 720 } };
        await Send(subscriber, 12, new { user_id = publisher.UserId.ToString(), audio_ssrc = ssrcs.Audio ?? publisher.IncomingSsrc, video_ssrc = ssrcs.Video ?? 0,
            rtx_ssrc = ssrcs.Rtx ?? 0, streams = new[] { stream } }, ct);
        if (subscriber.VoiceProtocol == "udp") await RelaySpeaking(publisher, publisher.Moderation?.Mute == true ? 0 : publisher.Speaking, ct);
        else if (publisher.Speaking != 0 && publisher.Moderation?.Mute != true && ssrcs.Audio is not null)
            await Send(subscriber, 5, new { user_id = publisher.UserId.ToString(), speaking = publisher.Speaking, ssrc = ssrcs.Audio }, ct);
    }

    private async Task Video(VoiceSession client, JsonElement d, CancellationToken ct)
    {
        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4002,"Invalid voice payload");
        if (!client.Selected) throw new Closed(4003,"Select protocol first");
        // Video.ts: for a Go Live stream only the owner may publish.
        if (client.Type == VoiceSessionType.Stream && !await OwnsStream(client, ct)) return;
        // The best active stream (highest quality) wins; otherwise the top-level video_ssrc.
        VideoStreamState? best = null;
        if (d.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var element in list.EnumerateArray())
            {
                var state = VideoStreamState.From(element);
                if (state is { Active: true } && (state.Quality ?? 0) > (best?.Quality ?? -1)) best = state;
            }
        uint videoSsrc = best?.Ssrc is > 0 ? best.Ssrc : d.TryGetProperty("video_ssrc", out var v) && v.TryGetUInt32(out var vu) ? vu : 0;
        uint rtxSsrc = best is not null ? best.RtxSsrc ?? 0 : d.TryGetProperty("rtx_ssrc", out var r) && r.TryGetUInt32(out var ru) ? ru : 0;
        uint audioSsrc = d.TryGetProperty("audio_ssrc", out var a) && a.TryGetUInt32(out var au) ? au : 0;
        bool wantsAudio = audioSsrc != 0;
        bool wantsVideo = videoSsrc != 0 && best?.Active == true && client.Moderation?.Video != true;

        // Before the transport is up nothing can be published yet; a producer that wants to send is
        // retried from the "connected" announcement (Announce -> SubscribeToProducers).
        if (client.PionClient is { } pc && !pc.WebrtcConnected)
        {
            if (!wantsAudio && !wantsVideo) return;
            await Send(client, 15, new { any = 100 }, ct);
            return;
        }
        await Send(client, 15, new { any = 100 }, ct);

        if (pion is not null && client.PionClient is { } me)
        {
            if (!wantsAudio && pion.IsProducing(me, PionTrackType.Audio)) await pion.StopPublishingTrackAsync(me, PionTrackType.Audio, ct);
            if (!wantsVideo && pion.IsProducing(me, PionTrackType.Video)) await pion.StopPublishingTrackAsync(me, PionTrackType.Video, ct);
            var updated = new HashSet<VoiceSession>();
            if (wantsAudio)
            {
                if (!pion.IsProducing(me, PionTrackType.Audio)) await pion.PublishTrackAsync(me, PionTrackType.Audio, new PionSsrcs(Audio: audioSsrc), ct);
                await SubscribeRoom(client, PionTrackType.Audio, updated, ct);
            }
            if (wantsVideo)
            {
                client.VideoStream = best;
                me.VideoStream = new PionVideoStream(best?.Rid, best?.Quality, best?.MaxBitrate, best?.MaxFramerate, best?.MaxResolution);
                if (!pion.IsProducing(me, PionTrackType.Video)) await pion.PublishTrackAsync(me, PionTrackType.Video, new PionSsrcs(Video: videoSsrc, Rtx: rtxSsrc), ct);
                await SubscribeRoom(client, PionTrackType.Video, updated, ct);
            }
            foreach (var subscriber in updated) await SendVideoUpdate(subscriber, client, ct);
            return;
        }

        // Two-peer path: libdatachannel carries one Opus audio track; video cannot be relayed.
        if (videoSsrc != 0) throw new Closed(4012,"Video is unsupported");
    }

    /// <summary>subscribeRoom: every other member not yet subscribed to this publisher's track.</summary>
    private async Task SubscribeRoom(VoiceSession publisher, PionTrackType type, HashSet<VoiceSession> subscribed, CancellationToken ct)
    {
        if (pion is null || publisher.PionClient is not { } me) return;
        foreach (var subscriber in MediaRoom(publisher))
        {
            if (subscriber.UserId == publisher.UserId || subscriber.PionClient is not { } them || pion.IsSubscribed(them, publisher.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture), type)) continue;
            await pion.SubscribeToTrackAsync(them, publisher.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture), type, ct);
            subscribed.Add(subscriber);
        }
    }

    private async Task<bool> OwnsStream(VoiceSession client, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await new GuildStore(conn, null, ct).Scalar("SELECT 1 FROM dbo.streams WHERE id=@s AND owner_id=@u", ("s", client.ServerId), ("u", client.UserId)) is not null;
    }
}

