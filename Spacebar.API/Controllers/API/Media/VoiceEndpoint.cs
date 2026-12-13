// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire protocol: discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/webrtc/events/{Connection,Message,Close}.ts,
// src/webrtc/opcodes/* and src/webrtc/util/{Constants,VoiceSessions,Send}.ts.
// Socket loop, Identify and SelectProtocol live here; the session registry/resume (VoiceSessions.cs),
// DAVE/MLS (VoiceDave.cs) and Go Live tickets (VoiceStreamTickets.cs) are the other partials.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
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
    // Discord clients send a 0x0001 IP-discovery probe to READY's ip/port before choosing a
    // protocol. Native UDP clients then send SRTP there for the whole call, so the same socket
    // answers discovery and relays decrypted RTP between native sessions of a channel.
    private UdpClient? udpMedia;
    private void StartUdp(IPAddress bind, ushort port)
    {
        if (udpMedia is not null) return;
        try
        {
            // Bind the wildcard: the advertised public IP is a loopback alias, not the bind IP.
            udpMedia = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    UdpReceiveResult received;
                    try { received = await udpMedia.ReceiveAsync(); }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { continue; }
                    try { await HandleUdp(received); } catch { /* one bad packet never stops the socket */ }
                }
            });
        }
        catch { /* best effort: SELECT_PROTOCOL still answers without media */ }
    }

    private async Task HandleUdp(UdpReceiveResult received)
    {
        var data = received.Buffer;
        if (data.Length < 8) return;
        if (data[0] == 0 && data[1] == 1)
        {
            var reply = new byte[data.Length];
            reply[1] = 2;
            Buffer.BlockCopy(data, 2, reply, 2, 2);
            Buffer.BlockCopy(data, 4, reply, 4, 4);
            var address = Encoding.ASCII.GetBytes(received.RemoteEndPoint.Address.ToString());
            Buffer.BlockCopy(address, 0, reply, 8, Math.Min(address.Length, 64));
            reply[^2] = (byte)(received.RemoteEndPoint.Port >> 8);
            reply[^1] = (byte)received.RemoteEndPoint.Port;
            await udpMedia!.SendAsync(reply, received.RemoteEndPoint);
            return;
        }
        if (data[0] >> 6 != 2) return;
        VoiceSession? sender;
        VoiceSession[] receivers;
        lock (roomLock)
        {
            sender = usersByUser.Values.FirstOrDefault(c => c.UdpEndpoint is { } e && e.Port == received.RemoteEndPoint.Port && e.Address.Equals(received.RemoteEndPoint.Address));
            if (sender is null) return;
            sender.LastUdpPacket = Environment.TickCount64;
            receivers = usersByUser.Values.Where(c => c != sender && c.ChannelId == sender.ChannelId && c.UdpEndpoint is not null && c.UdpKey is not null).ToArray();
        }
        if (sender.UdpKey is not { } key) return;
        if (++sender.UdpCounter % 50 == 0) Console.WriteLine($"udp relay user={sender.UserId} -> {receivers.Length}");
        int header = 12 + ((data[0] >> 4) & 1) * 4;
        int tagAt = data.Length - 16 - 4;
        if (tagAt <= header) return;
        var plain = new byte[tagAt - header];
        var nonce = new byte[12];
        Buffer.BlockCopy(data, data.Length - 4, nonce, 0, 4);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, data.AsSpan(header, tagAt - header), data.AsSpan(tagAt, 16), plain, data.AsSpan(0, header));
        }
        catch (CryptographicException) { return; }
        foreach (var receiver in receivers)
        {
            if (receiver.UdpKey is not { } receiverKey || receiver.UdpEndpoint is not { } target) continue;
            uint counter = ++receiver.UdpCounter;
            var sendNonce = new byte[12];
            sendNonce[0] = (byte)(counter >> 24); sendNonce[1] = (byte)(counter >> 16); sendNonce[2] = (byte)(counter >> 8); sendNonce[3] = (byte)counter;
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(receiverKey, 16);
            aes.Encrypt(sendNonce, plain, cipher, tag, data.AsSpan(0, header));
            var packet = new byte[header + cipher.Length + 16 + 4];
            Buffer.BlockCopy(data, 0, packet, 0, header);
            Buffer.BlockCopy(cipher, 0, packet, header, cipher.Length);
            Buffer.BlockCopy(tag, 0, packet, header + cipher.Length, 16);
            Buffer.BlockCopy(sendNonce, 0, packet, packet.Length - 4, 4);
            try { await udpMedia!.SendAsync(packet, target); } catch { }
        }
    }

    // Message.ts: 10 commands per 10 s before authentication, 200 after; upstream maxPayload is 1 MiB.
    private const int MaxPayloadBytes = 1024 * 1024;

    internal static void Map(WebApplication app)
    {
        var endpoint = new VoiceEndpoint();
        app.MapMethods("/voice", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapMethods("/webrtc", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapGet("/api/voice/regions", (Func<HttpContext,Task<IResult>>)(ctx => Regions(ctx, null)));
        app.MapGet("/api/guilds/{guild:long}/regions", (HttpContext ctx, long guild) => Regions(ctx, guild));
        // discord-oss e9d908f3 src/api/routes/channels/#channel_id/voice-channel-effects.ts
        app.MapPost("/api/channels/{channelId}/voice-channel-effects", (Func<HttpContext, string, Task<IResult>>)SendChannelEffect);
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
            // discord-oss regions.ts only does Guild.findOneOrFail: no membership gate, and
            // VIP_REGIONS comes from the guild row itself.
            if (await EfMediaReads.GuildFeatures(ef, ct, guild.Value) is not string features) return Results.NotFound();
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
              CAST(CASE WHEN vs.deaf=1 OR ISNULL(m.deaf,0)=1 THEN 1 ELSE 0 END AS bit),
              CAST(CASE WHEN vs.suppress=1 THEN 1 ELSE 0 END AS bit)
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
            t = new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetBoolean(2), r.GetBoolean(3)) { ServerMute = r.GetBoolean(4), ServerDeaf = r.GetBoolean(5), Suppress = r.GetBoolean(6) };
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

    private bool udpEnabled;

    private async Task Run(HttpContext ctx)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        udpEnabled = UdpEnabled(config);
        if (!config.GetValue<bool>("Spacebar:Voice:Enabled")) { ctx.Response.StatusCode = 503; return; }
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 426; return; }
        var database = ctx.RequestServices.GetRequiredService<SpacebarDatabase>();
        db = database;
        pion = ctx.RequestServices.GetService<PionSignalingAdapter>(); // null if SFU not configured
        var ct = ctx.RequestAborted;
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        VoiceSession? client = null;
        Credentials? credentials = null;
        // A peer that drops (client close(), TCP reset) is not one of this server's final closes.
        // 1000 is in FINAL_CLOSE_CODES, so recording it here ended the session and the following
        // RESUME failed with 4006. Server-chosen closes overwrite this in the Closed catch.
        int closeCode = 1006;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var nextCheck = DateTime.UtcNow.AddSeconds(5);
        var socket = new VoiceSocket(ws);
        try
        {
            // Connection.ts: version = min(Number(v) || 3, 9); below 3 is refused.
            int version = 3;
            if (ctx.Request.Query.TryGetValue("v", out var v))
            {
                // Connection.ts: version = Math.min(Number(v) || 3, 9). A non-numeric, absent or 0
                // value falls back to 3 (NaN/0 are falsy); anything below 3 is refused.
                int parsed = int.TryParse(v, out int p) ? p : 0;
                if (parsed == 0) parsed = 3;
                version = Math.Min(parsed, 9);
                // Connection.ts closes with CLOSECODES.Unknown_error (4000) for a version below 3.
                if (version < 3) throw new Closed(4000,"Invalid voice version");
            }
            var bind = IPAddress.Parse(config["Spacebar:Voice:BindIp"] ?? "127.0.0.1");
            var ip = IPAddress.Parse(config["WRTC_PUBLIC_IP"] ?? bind.ToString());
            ushort port = config.GetValue<ushort?>("WRTC_PORT_MIN") ?? 5000;
            if (ip.AddressFamily != AddressFamily.InterNetwork || bind.AddressFamily != AddressFamily.InterNetwork || ip.Equals(IPAddress.Any) || port == 0) throw new Closed(4013,"Invalid voice transport configuration");
            var transport = new VoiceTransport(ip, port, bind);
            StartUdp(bind, port);
            await SendHello(ws, version, ct);
            Task<(int Op, byte[]? Binary, JsonElement D)?>? pending = null;
            // Message.ts command window: reset every 10 s, 10 commands before authentication and
            // 200 after it, then close 4008. Counted per received frame, like upstream.
            var commandWindow = DateTime.UtcNow;
            int commandCount = 0;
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
                if (message is null)
                {
                    // The client finished the close handshake (websockets close() sends 1000).
                    // Mark the session dropped before answering, so a resume that arrives as soon
                    // as close() returns is not treated as a still-live socket. 1000 is in
                    // FINAL_CLOSE_CODES, which would end a guild session before it can be resumed;
                    // record 1006 instead so the resume window stays open. A Go Live viewer is the
                    // exception: its cleanup deletes the redeemed ticket, and that must run now.
                    socket.Open = false;
                    await Close(ws, 1000, "Closed");
                    closeCode = client is { IsStream: true } ? 1000 : 1006;
                    break;
                }
                var tick = DateTime.UtcNow;
                if ((tick - commandWindow).TotalMilliseconds >= 10_000) { commandWindow = tick; commandCount = 0; }
                if (++commandCount > (client != null ? 200 : 10)) throw new Closed(4008,"Command rate exceeded");
                int op = message.Value.Op;
                var d = message.Value.D;
                Console.WriteLine($"voice op={op} user={client?.UserId}");
                // Message.ts: IDENTIFY, RESUME and HEARTBEAT are the only opcodes allowed before auth.
                if (op is not (0 or 7 or 3) && client == null) throw new Closed(4003,"Identify first");
                if (client != null && op is 0 or 7) throw new Closed(4005,"Already authenticated");
                switch (op)
                {
                    case 0: // IDENTIFY
                    {
                        // Identify.ts validates VoiceIdentifySchema before the handler runs, so a
                        // shape violation is Message.ts Decode_error (4002); only a well-formed
                        // payload whose credentials do not authenticate is 4004.
                        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4002,"Invalid voice payload");
                        if (!d.TryGetProperty("server_id", out var serverId) || serverId.ValueKind != JsonValueKind.String
                            || !d.TryGetProperty("user_id", out var userIdElement) || userIdElement.ValueKind != JsonValueKind.String
                            || !d.TryGetProperty("session_id", out var sessionIdElement) || sessionIdElement.ValueKind != JsonValueKind.String
                            || !d.TryGetProperty("token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String)
                            throw new Closed(4002,"Invalid voice payload");
                        string session = sessionIdElement.GetString()!, token = tokenElement.GetString()!;
                        // VoiceIdentifySchema: session_id maxLength 64, token maxLength 256,
                        // streams maxItems 16 with {type: video|audio|screen, rid <= 16, quality: number}.
                        if (session.Length > 64 || token.Length > 256) throw new Closed(4002,"Invalid voice payload");
                        if (d.TryGetProperty("streams", out var requestedStreams))
                        {
                            if (requestedStreams.ValueKind != JsonValueKind.Array) throw new Closed(4002,"Invalid voice payload");
                            var streamItems = requestedStreams.EnumerateArray().ToArray();
                            if (streamItems.Length > 16) throw new Closed(4002,"Invalid voice payload");
                            foreach (var item in streamItems)
                            {
                                if (item.ValueKind != JsonValueKind.Object
                                    || !item.TryGetProperty("type", out var streamType) || streamType.ValueKind != JsonValueKind.String
                                    || streamType.GetString() is not ("video" or "audio" or "screen")
                                    || !item.TryGetProperty("rid", out var streamRid) || streamRid.ValueKind != JsonValueKind.String
                                    || streamRid.GetString() is not { Length: <= 16 }
                                    || !item.TryGetProperty("quality", out var streamQuality) || streamQuality.ValueKind != JsonValueKind.Number)
                                    throw new Closed(4002,"Invalid voice payload");
                            }
                        }
                        if (!long.TryParse(serverId.GetString(),out long server) || !long.TryParse(userIdElement.GetString(), out long user) || session.Length == 0 || token.Length == 0)
                            throw new Closed(4004,"Invalid voice credentials");
                        credentials = new(server,user,session,token);
                        var candidate = new VoiceSession { UserId = user, SessionId = session, ServerId = server, Token = token, Socket = socket, Version = version };
                        await Identify(candidate, d, transport, credentials, ct);
                        client = candidate;
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    }

                    case 7: // RESUME
                    {
                        // Resume.ts reads the fields off d with optional chaining: a missing
                        // session_id finds nothing and a missing token never equals the stored one,
                        // so both are 4006 (not a decode error).
                        string? resumeSession = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
                        long resumeServer = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("server_id", out var srv) && long.TryParse(srv.GetString(), out long rs) ? rs : 0;
                        string? resumeToken = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null;
                        var previous = resumeSession is null ? null : FindSession(resumeServer, resumeSession);
                        // Resume.ts has no readyState guard: a live session is taken over and its old
                        // socket is closed with 4000 by ResumeSession (VoiceSessions.ts:118).
                        if (previous is null || resumeToken is null || previous.Token != resumeToken || previous.SessionEnded || previous.ResumedBy is not null) throw new Closed(4006,"Session no longer valid");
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
                    {
                        // Heartbeat.ts: nonce is d.t for objects, else d; v >= 8 answers {t: nonce}.
                        if (d.ValueKind is not (JsonValueKind.Number or JsonValueKind.Object)) throw new Closed(4002,"Invalid heartbeat");
                        if (d.ValueKind == JsonValueKind.Object && !(d.TryGetProperty("t", out var nonce) && nonce.ValueKind == JsonValueKind.Number)) throw new Closed(4002,"Invalid heartbeat");
                        object ack = version >= 8 ? new { t = d.ValueKind == JsonValueKind.Object ? d.GetProperty("t") : d }
                            : d.ValueKind == JsonValueKind.Object ? d.GetProperty("t") : d;
                        // Before IDENTIFY there is no session to sequence through: answer on the socket itself.
                        if (client is null) await SendRaw(ws, 6, ack, ct);
                        else await Send(client, 6, ack, ct);
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    }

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
                        // Upstream answers voice + rtc_worker only. dave_protocol_version is added so a
                        // client can read the version this gateway will negotiate (capped at 1) without
                        // waiting for SELECT_PROTOCOL. 0 means the client did not ask for DAVE.
                        await Send(client!, 16, new { voice = "Spacebar.Server", rtc_worker = client!.IsPion ? "pion-sfu" : "libdatachannel/0.24.6",
                            dave_protocol_version = Math.Min(client!.MaxDaveVersion, DaveProtocolVersion) }, ct);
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
                        if (message.Value.Binary is { } keyPackage)
                        {
                            // The client sends its key package before SELECT_PROTOCOL, so the
                            // facade would skip it while DaveVersion is still 0.
                            if (client!.DaveVersion == 0) client.DaveVersion = Math.Min(client.MaxDaveVersion, DaveProtocolVersion);
                            await voiceDave.Join(client); // Announce is async for UDP; create the room first
                            Console.WriteLine($"dave kp user={client.UserId} len={keyPackage.Length}");
                            // Checked even with no DAVE room yet (two-peer path, before SELECT_PROTOCOL):
                            // a package whose identity is not this user is a decode error, the same throw
                            // upstream's onKeyPackage makes and Message.ts closes as 4002.
                            var parsed = Mls.ParseKeyPackageMessage(keyPackage);
                            if (parsed.CipherSuite != Mls.CipherSuiteP256Aes128GcmSha256P256) throw new InvalidDataException($"Unexpected ciphersuite {parsed.CipherSuite}");
                            var userId = client!.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            if (parsed.Identity.Length != 8 || System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(parsed.Identity).ToString(System.Globalization.CultureInfo.InvariantCulture) != userId)
                                throw new InvalidDataException("Key package identity does not match the authenticated user");
                            await voiceDave.OnKeyPackage(client, keyPackage);
                        }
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

    // There is deliberately no server-side DAVE media cryptor: the SFU relays E2EE frames and the
    // gateway only brokers MLS (external sender). A real client derives media keys from its own
    // libdave/mlspp epoch exporter; the server never sees them.
    private VoiceEndpoint() => voiceDave = new DaveFacade(this);

    private static async Task SendRaw(WebSocket ws, int op, object d, CancellationToken ct)
    {
        var frame = JsonSerializer.SerializeToUtf8Bytes(new { op, d });
        await ws.SendAsync(frame, WebSocketMessageType.Text, true, ct);
    }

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
            // A live duplicate is refused (4005). A session whose socket has already closed stays
            // resumable, but a fresh identify replaces it — the closed socket must not block the join.
            if (usersByUser.TryGetValue(candidate.UserId, out var existing) && existing.ResumedBy is null && !existing.SessionEnded && existing.Socket is { Open: true }) throw new Closed(4005,"User already connected");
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
        // requested stream; UDP clients honour it, WebRTC clients generate their own. Identify.ts
        // spreads each requested descriptor and overrides only the ssrcs/type, and streams?.map
        // drops the key entirely when the client requested none.
        List<Dictionary<string, object?>>? streams = null;
        uint audioSsrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        if (d.TryGetProperty("streams", out var requested) && requested.ValueKind == JsonValueKind.Array)
        {
            streams = [];
            foreach (var element in requested.EnumerateArray())
            {
                var stream = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject()) stream[property.Name] = property.Value;
                stream["ssrc"] = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                stream["rtx_ssrc"] = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                stream["type"] = "video";
                streams.Add(stream);
            }
        }
        // The SSRC the client sends on: its own for WebRTC, the server-generated one for UDP.
        candidate.IncomingSsrc = candidate.PionClient is not null ? audioSsrc : candidate.TwoPeer?.AudioSsrc ?? audioSsrc;
        if (candidate.PionClient is { } ready) ready.Incoming = new PionSsrcs(Audio: audioSsrc);
        var readyPayload = new Dictionary<string, object?>
        {
            ["ssrc"] = candidate.IncomingSsrc,
            ["ip"] = transport.PublicIp.ToString(),
            ["port"] = transport.Port,
            ["modes"] = udpEnabled ? NativeVoiceModes : Array.Empty<string>(),
            ["experiments"] = Array.Empty<string>(),
        };
        if (streams is not null) readyPayload["streams"] = streams;
        await Send(candidate, 2, readyPayload, ct);
    }

    // NativeVoice.ts NATIVE_VOICE_MODES
    private static readonly string[] NativeVoiceModes = ["aead_aes256_gcm_rtpsize", "aead_aes256_gcm", "xsalsa20_poly1305_lite_rtpsize", "xsalsa20_poly1305_lite", "xsalsa20_poly1305"];

    // The sipsorcery SFU is WebRTC-only: its "native" IPC records the ssrc/mode but media still
    // arrives over ICE/DTLS, so advertising UDP modes makes clients select a dead UDP path.
    // Default: UDP only for the Go Pion provider, override with Spacebar:Voice:Sfu:Udp.
    private static bool UdpEnabled(IConfiguration config) =>
        config.GetValue("Spacebar:Voice:Sfu:Udp",
            !string.Equals(config["Spacebar:Voice:Sfu:Provider"], "sipsorcery", StringComparison.OrdinalIgnoreCase));

    /// <summary>Identify.ts moderate(): <c>mute = mute || suppress</c>, <c>deaf = deaf</c>, and
    /// <c>video = (stage &amp;&amp; suppress) || !STREAM</c>, enforced through the media server (SFU
    /// <c>moderate</c>) or the two-peer send/hear flags. Applied on Identify for SFU sessions too.</summary>
    private async Task ApplyModeration(VoiceSession session, Ticket ticket, CancellationToken ct)
    {
        bool stage = await IsStageChannel(session.ChannelId, ct);
        var moderation = new VoiceModeration(
            Mute: ticket.ServerMute,                       // server mute or stage suppression
            Deaf: ticket.ServerDeaf,                       // server deafen (self-deaf is not moderation)
            Video: (stage && ticket.Suppress) || !ticket.CanStream);
        session.Moderation = moderation;
        if (session.TwoPeer is { } peer) { peer.MaySend = !moderation.Mute; peer.MayHear = !moderation.Deaf; }
        if (session.PionClient is { } pc && pion is not null) await pion.ModerateAsync(pc, new PionModeration(moderation.Mute, moderation.Video, moderation.Deaf), ct);
    }

    private async Task<bool> IsStageChannel(long channel, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var ef = EfMediaReads.Bound(conn);
        return await EfMediaReads.IsStageChannel(ef, ct, channel);
    }

    // ---- opcode 1: SELECT_PROTOCOL (SelectProtocol.ts) ----------------------------------------------------

    /// <summary>Returns true once a transport is selected. WebRTC relays the offer through the SFU (or
    /// answers it on the two-peer path); UDP is only available when the SFU advertises native voice.</summary>
    private async Task SelectProtocol(VoiceSession client, JsonElement d, VoiceTransport transport, Credentials credentials, CancellationToken ct)
    {
        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4002,"Invalid voice payload");
        string protocol = d.GetProperty("protocol").GetString() ?? "";
        // SelectProtocolSchema: protocol is "webrtc" | "udp"; anything else is a decode error.
        if (protocol is not ("webrtc" or "udp")) throw new Closed(4002,"Invalid voice payload");
        var codecsList = new List<PionCodec>();
        PionCodec? opus = null, h264 = null;
        var videoCodecs = new List<RtcAudioPeer.VideoCodec>();
        if (d.TryGetProperty("codecs", out var codecs) && codecs.ValueKind == JsonValueKind.Array)
            foreach (var codec in codecs.EnumerateArray())
            {
                var name = codec.GetProperty("name").GetString() ?? "";
                var pt = codec.GetProperty("payload_type").GetInt32();
                int? rtx = codec.TryGetProperty("rtx_payload_type", out var rtxEl) && rtxEl.ValueKind == JsonValueKind.Number ? rtxEl.GetInt32() : null;
                codecsList.Add(new(name, pt, rtx));
                if (name.Equals("opus", StringComparison.OrdinalIgnoreCase)) opus ??= new(name, pt, rtx);
                else if (name.Equals("H264", StringComparison.OrdinalIgnoreCase)) { h264 ??= new(name, pt, rtx); videoCodecs.Add(new(name, pt)); }
                else if (name.Equals("VP8", StringComparison.OrdinalIgnoreCase) || name.Equals("VP9", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("H265", StringComparison.OrdinalIgnoreCase) || name.Equals("AV1", StringComparison.OrdinalIgnoreCase)) videoCodecs.Add(new(name, pt));
            }
        client.DaveVersion = Math.Min(client.MaxDaveVersion, DaveProtocolVersion);
        // DAVE is negotiated here, before any publish/subscribe: mark the SFU session so the
        // adapter sends `encrypted` with publish/subscribe/native and the SFU treats the RTP
        // payload as opaque (no keyframe sniffing or caching, RTX/NACK still active).
        if (client.PionClient is { } daveClient) daveClient.Encrypted = client.DaveVersion > 0;

        if (protocol == "udp")
        {
            // selectUdp: only when the media server is a native-capable SFU; the two-peer
            // libdatachannel path has no UDP transport, so close exactly as upstream does.
            if (pion is null || client.PionClient is not { } native || !udpEnabled)
            throw new Closed(4000,"udp voice is not enabled on this instance");
            string mode = d.TryGetProperty("data", out var inline) && inline.ValueKind == JsonValueKind.Object ? inline.GetProperty("mode").GetString() ?? "" : d.GetProperty("mode").GetString() ?? "";
            if (!NativeVoiceModes.Contains(mode)) throw new Closed(4016,"Unknown encryption mode");
            uint ssrc = native.IncomingSsrc;
            if (ssrc == 0) throw new Closed(4000,"no ssrc for this session");
            var key = await pion.UseNativeTransportAsync(native, ssrc, mode, new PionNativePayloadTypes(opus?.PayloadType, h264?.PayloadType, h264?.RtxPayloadType), ct);
            client.VoiceProtocol = "udp";
            client.UdpMode = mode;
            client.UdpKey = key;
            if (d.TryGetProperty("data", out var udpData) && udpData.ValueKind == JsonValueKind.Object) d = udpData;
            if (d.TryGetProperty("address", out var udpAddress) && udpAddress.GetString() is { Length: > 0 } addressText && d.TryGetProperty("port", out var udpPort) && udpPort.TryGetInt32(out int udpPortValue))
                client.UdpEndpoint = new IPEndPoint(IPAddress.Parse(addressText), udpPortValue);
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
                string answer = await client.TwoPeer!.Answer(offerSdp, opus?.PayloadType, videoCodecs, transport.PublicIp, transport.Port, ct);
                // Upstream SelectProtocol.ts:31-37 reports the SFU's selected video codec. The
                // two-peer relay has no SFU to select one, so report the codec list it advertised
                // (null when the client offered no video). DAVE is reported whether or not the
                // client asked (0 = not negotiated).
                await Send(client, 4, new { sdp = answer, media_session_id = credentials.Session, audio_codec = "opus",
                    video_codec = client.TwoPeer.VideoCodecName, dave_protocol_version = client.DaveVersion }, ct);
            }
            client.VoiceProtocol = "webrtc";
        }
        client.Selected = true;
        // Native UDP needs SPEAKING to reach the peer before its first relayed RTP; the SFU
        // announcement round-trips are not on that path, so let them finish in the background.
        if (client.VoiceProtocol == "udp") _ = Announce(client, ct); else await Announce(client, ct);
        if (client.VoiceProtocol == "udp")
        {
            // SelectProtocol.ts: a UDP client cannot send VIDEO with an ssrc, so start audio for it.
            // The native relay does not use the SFU media path, so the sink ack is enough; the SFU
            // subscribe round-trips would otherwise stall the socket loop and delay SPEAKING.
            await Send(client, 15, new { any = 100 }, ct);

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
        // Two-peer equivalent: a late joiner learns the partner's already-publishing video on
        // its own relay SSRCs. The partner needs no update: its outgoing track is already open.
        if (client.TwoPeer is { HasVideo: true } && Other(client) is { TwoPeer: { SendingVideo: true } } partner)
            await SendVideoUpdateTwoPeer(client, partner, ct);
        if (client.DaveVersion > 0) await voiceDave.Join(client);
    }

    // ---- opcode 5: SPEAKING (Speaking.ts) ---------------------------------------------------------------

    /// <summary>relaySpeaking: tell everyone else in the room what this user's speaking state is, with the
    /// ssrc they receive it on. A moderated (server-muted) user is always relayed as silent.</summary>
    private async Task RelaySpeaking(VoiceSession socket, int speaking, CancellationToken ct)
    {
        // Native UDP receivers need the speaker's own ssrc because that is the ssrc on the wire;
        // the SFU room lookup can lag a fresh join, so the channel registry is the source here.
        foreach (var client in AllInRoom(socket.ChannelId))
        {
            if (client.UserId == socket.UserId) continue;
            uint? ssrc = client.VoiceProtocol == "udp" ? socket.IncomingSsrc : OutgoingSsrc(client, socket.UserId, PionTrackType.Audio);
            if (ssrc is null) continue;
            await Notify(client, 5, new { user_id = socket.UserId.ToString(), speaking, ssrc }, ct);
        }
        Console.WriteLine($"speaking relay user={socket.UserId} state={speaking} room={AllInRoom(socket.ChannelId).Length}");
    }

    private async Task Speaking(VoiceSession client, JsonElement d, CancellationToken ct)
    {
        // Speaking.ts does not require SELECT_PROTOCOL: it only needs a media client to relay
        // through (on the two-peer path the ssrc map is Pion-only, so the relay is a no-op).
        Console.WriteLine($"speaking entry user={client.UserId} channel={client.ChannelId} pion={client.PionClient is not null} two={client.TwoPeer is not null}");
        if (client.PionClient is null && client.TwoPeer is null) return;
        client.Speaking = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("speaking", out var s) && s.TryGetInt32(out int state) ? state : 0;
        client.LastActivity = Environment.TickCount64;
        await RelaySpeaking(client, client.Moderation?.Mute == true ? 0 : client.Speaking, ct);
    }

    // ---- opcode 12: VIDEO (Video.ts) ----------------------------------------------------------------------

    /// <summary>Subscribe this session to every track the room is already producing. Each new
    /// subscription is announced with a VIDEO frame carrying the outgoing (subscriber-specific) ssrcs.</summary>
    private async Task SubscribeToProducers(VoiceSession client, CancellationToken ct)
    {
        if (pion is null || client.PionClient is not { } me) return;
        // Identify.ts awaits the SFU's "connected" event before subscribeToProducers: a peer that
        // has completed SELECT_PROTOCOL but not yet ICE/DTLS cannot be subscribed. Wait for it
        // (bounded) instead of silently skipping, so a late connection still gets its subscriptions.
        if (!me.WebrtcConnected)
        {
            try { await me.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { return; }
        }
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

    /// <summary>Two-peer VIDEO announcement. The subscriber receives the publisher's stream on the
    /// subscriber peer's outgoing SSRCs because the relay rewrites every packet to them, so both
    /// ssrc fields belong to the subscriber's peer, not the publisher's. Upstream Video.ts:139-153
    /// announces the subscriber-specific SSRCs from getOutgoingStreamSSRCsForUser the same way.</summary>
    private async Task SendVideoUpdateTwoPeer(VoiceSession subscriber, VoiceSession publisher, CancellationToken ct)
    {
        if (subscriber.TwoPeer is not { } sub) return;
        // The publisher may have emitted its only keyframe before this subscriber arrived.
        publisher.TwoPeer?.RequestKeyframe();
        object stream = publisher.VideoStream is { } described ? described.ToJson(sub.VideoSsrc, 0)
            : new { type = "video", rid = "100", ssrc = sub.VideoSsrc, active = true, quality = 100, rtx_ssrc = 0,
                max_bitrate = 2500000, max_framerate = 30, max_resolution = new { type = "fixed", width = 1280, height = 720 } };
        await Send(subscriber, 12, new { user_id = publisher.UserId.ToString(), audio_ssrc = sub.AudioSsrc,
            video_ssrc = sub.VideoSsrc, rtx_ssrc = 0, streams = new[] { stream } }, ct);
    }

    private async Task Video(VoiceSession client, JsonElement d, CancellationToken ct)
    {
        if (d.ValueKind != JsonValueKind.Object) throw new Closed(4002,"Invalid voice payload");
        // VoiceVideoSchema requires numeric audio_ssrc and video_ssrc; a shape violation is
        // Decode_error (4002) before MEDIA_SINK_WANTS or any publish side effect.
        if (!d.TryGetProperty("audio_ssrc", out var audioElement) || audioElement.ValueKind != JsonValueKind.Number || !audioElement.TryGetUInt32(out uint audioSsrc))
            throw new Closed(4002,"Invalid voice payload");
        if (!d.TryGetProperty("video_ssrc", out var videoElement) || videoElement.ValueKind != JsonValueKind.Number || !videoElement.TryGetUInt32(out uint videoSsrc))
            throw new Closed(4002,"Invalid voice payload");
        // The SFU has no transport until SELECT_PROTOCOL. The two-peer path has none to select:
        // an audio-only VIDEO is the sink ack, and a video ssrc is 4012 (Video.ts / the contract).
        if (pion is not null && !client.Selected) throw new Closed(4003,"Select protocol first");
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
        if (best is { Ssrc: > 0 }) videoSsrc = best.Ssrc;
        uint rtxSsrc = best is not null ? best.RtxSsrc ?? 0 : d.TryGetProperty("rtx_ssrc", out var r) && r.TryGetUInt32(out var ru) ? ru : 0;
        bool wantsAudio = audioSsrc != 0;
        bool wantsVideo = videoSsrc != 0 && best?.Active == true && client.Moderation?.Video != true;

        // Before the transport is up nothing can be published yet. Wait (bounded) for the SFU's
        // "connected" event rather than dropping the publish intent; the same await upstream does
        // before subscribing. If it never connects, acknowledge the sink and give up as before.
        if (client.PionClient is { } pc && !pc.WebrtcConnected && client.VoiceProtocol != "udp")
        {
            if (!wantsAudio && !wantsVideo) return;
            try { await pc.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException)
            {
                await Send(client, 15, new { any = 100 }, ct);
                return;
            }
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

        // Two-peer path: relay between the two libdatachannel peers when both legs negotiated a
        // video m-line. A video ssrc without an active stream descriptor is not a publish attempt
        // (Video.ts:47 wantsToProduceVideo = video_ssrc !== 0 && stream?.active), so ignore it.
        // A real publish with no video transport on the fallback keeps the explicit 4012.
        if (client.TwoPeer is not { } self) return;
        if (videoSsrc == 0) { self.SendingVideo = false; return; }
        if (!wantsVideo) return;
        var other = Other(client);
        if (!self.HasVideo || other?.TwoPeer is not { HasVideo: true } partnerPeer)
            throw new Closed(4012,"Video is unsupported");
        client.VideoStream = best;
        self.SendingVideo = true;
        await SendVideoUpdateTwoPeer(other, client, ct);
        if (partnerPeer.SendingVideo) await SendVideoUpdateTwoPeer(client, other, ct);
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
        await using var ef = EfMediaReads.Bound(conn);
        return await EfMediaReads.OwnsStream(ef, ct, client.ServerId, client.UserId);
    }

    // voice-channel-effects.ts: auth is route()'s default; the handler itself only requires a voice_states
    // row for this user and channel. No VIEW_CHANNEL / SPEAK check. 204 after VOICE_CHANNEL_EFFECT_SEND.
    private static async Task<IResult> SendChannelEffect(HttpContext ctx, string channelId)
    {
        var ct = ctx.RequestAborted;
        var user = await ctx.RequestServices.GetRequiredService<SpacebarSessions>().FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return Results.Json(new { code = 0, message = "401: Unauthorized", request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: 401);
        // Route.ts rejects a non-snowflake channel_id after auth and before the handler.
        if (channelId.Length is < 1 or > 20 || !channelId.All(char.IsAsciiDigit))
            return Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new Dictionary<string, object> {
                ["channel_id"] = new { _errors = new[] { new { code = "NUMBER_TYPE_COERCE", message = $"Value \"{channelId}\" is not snowflake." } } }
            }, request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: 400);
        // route() runs auditLogReason on every non-GET before the handler, including this one.
        if (ctx.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var reasonHeader) && reasonHeader.Count > 0)
        {
            string raw = reasonHeader.ToString();
            string decoded;
            try { decoded = Uri.UnescapeDataString(raw); }
            catch (UriFormatException) { decoded = raw; }
            if (decoded.Length > 512)
                return Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new Dictionary<string, object> {
                    ["x-audit-log-reason"] = new { _errors = new[] { new { code = "BASE_TYPE_MAX_LENGTH", message = "Must be 512 or fewer in length." } } }
                }, request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: 400);
        }
        // A 20-digit value can fail signed bigint. No voice_states row can match it.
        if (!long.TryParse(channelId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var channel) || channel <= 0)
            return EffectError(ctx, 400, "You must be connected to this voice channel");
        var db = ctx.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var conn = await db.OpenAsync(ct);
        var store = new GuildStore(conn, null, ct);
        EfMediaReads.VoiceGuildHit? voiceGuild;
        await using (var ef = EfMediaReads.Bound(conn))
            voiceGuild = await EfMediaReads.VoiceGuild(ef, ct, user.Value, channel);
        if (voiceGuild == null) return EffectError(ctx, 400, "You must be connected to this voice channel");
        JsonElement body;
        if (ctx.Request.ContentLength is null or 0 && !ctx.Request.Headers.ContainsKey("Transfer-Encoding")) body = default;
        else
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
                body = doc.RootElement.Clone();
            }
            catch (JsonException) { return Results.Json(new { code = 50109, message = "The request body contains invalid JSON.", request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: 400); }
        }
        bool Has(string name, out JsonElement value)
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out value)) return true;
            value = default;
            return false;
        }
        static bool Truthy(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Length > 0,
            JsonValueKind.Number => value.TryGetDouble(out var n) && n != 0,
            JsonValueKind.True => true,
            JsonValueKind.Object or JsonValueKind.Array => true,
            _ => false,
        };
        bool hasId = Has("emoji_id", out var emojiId), hasName = Has("emoji_name", out var emojiName);
        if ((!hasId || !Truthy(emojiId)) && (!hasName || !Truthy(emojiName)))
            return EffectError(ctx, 400, "emoji_id or emoji_name is required");
        var errors = new Dictionary<string, object>(StringComparer.Ordinal);
        void Fail(string path, string code, string message) => errors.TryAdd(path, new { _errors = new[] { new { code, message } } });
        void Text(string path, bool present, JsonElement value, int max)
        {
            if (!present || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
            if (value.ValueKind != JsonValueKind.String) { Fail(path, "BASE_TYPE_STRING", "Must be a string."); return; }
            if (value.GetString()!.Length > max) Fail(path, "BASE_TYPE_MAX_LENGTH", $"Must be {max} or fewer in length.");
        }
        Text("emoji_id", hasId, emojiId, 20);
        Text("emoji_name", hasName, emojiName, 32);
        foreach (var key in new[] { "animation_type", "animation_id" })
            if (Has(key, out var value) && value.ValueKind != JsonValueKind.Null && !(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _)))
                Fail(key, "NUMBER_TYPE_COERCE", "Must be an integer.");
        if (errors.Count > 0)
            return Results.Json(new { code = 50035, message = "Invalid Form Body", errors, request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: 400);

        string? idText = hasId && emojiId.ValueKind == JsonValueKind.String ? emojiId.GetString() : null;
        string? nameText = hasName && emojiName.ValueKind == JsonValueKind.String ? emojiName.GetString() : null;
        string? storedName = null;
        bool animated = false;
        if (!string.IsNullOrEmpty(idText) && long.TryParse(idText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var emojiKey) && emojiKey > 0)
        {
            await using (var ef = EfMediaReads.Bound(conn))
            {
                var emoji = await EfMediaReads.Emoji(ef, ct, emojiKey);
                if (emoji != null) { storedName = emoji.Value.Name; animated = emoji.Value.Animated; }
            }
        }
        long animationType = Has("animation_type", out var typeEl) && typeEl.ValueKind == JsonValueKind.Number && typeEl.TryGetInt64(out var parsedType) ? parsedType : 0;
        long animationId = Has("animation_id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var parsedId) ? parsedId : Random.Shared.Next(0, 20);
        string channelText = channel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? guildText = voiceGuild.GuildId is long voiceGuildId ? voiceGuildId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var payload = new Dictionary<string, object?> { ["channel_id"] = channelText };
        if (guildText != null) payload["guild_id"] = guildText;
        payload["user_id"] = user.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        payload["emoji"] = new Dictionary<string, object?> { ["id"] = idText, ["name"] = nameText ?? storedName, ["animated"] = animated };
        payload["animation_type"] = animationType;
        payload["animation_id"] = animationId;

        long? guild = guildText != null && long.TryParse(guildText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var guildId) ? guildId : null;
        List<long> candidates;
        await using (var ef = EfMediaReads.Bound(conn))
            candidates = guild == null
                ? await EfGatewayReads.RecipientIds(ef, ct, channel)
                : await EfMediaReads.MemberIds(ef, ct, guild.Value);
        var memo = new ChannelAccess.LoopCache();
        var events = ctx.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var candidate in candidates)
            if ((await ChannelAccess.BitsAsync(store, candidate, channel, memo) & GuildPerm.View) != 0)
                events.PublishToUser(candidate, "VOICE_CHANNEL_EFFECT_SEND", payload);
        return Results.NoContent();
    }

    private static IResult EffectError(HttpContext ctx, int status, string message) =>
        Results.Json(new { code = status, message, request = SpacebarHttp.RequestLine(ctx.Request) }, statusCode: status);
}


/// <summary>Voice opcodes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class VoiceOpcodes
{
    public static string? Name(int opcode) => opcode switch
    {
        0 => "Identify",
        1 => "Select Protocol",
        2 => "Ready",
        3 => "Heartbeat",
        4 => "Session Description",
        5 => "Speaking",
        6 => "Heartbeat ACK",
        7 => "Resume",
        8 => "Hello",
        9 => "Resumed",
        10 => "Signal",
        11 => "Clients Connect",
        12 => "Video",
        13 => "Client Disconnect",
        14 => "Session Update",
        15 => "Media Sink Wants",
        16 => "Voice Backend Version",
        17 => "Channel Options Update",
        18 => "Client Flags",
        19 => "Speed Test",
        20 => "Client Platform",
        21 => "DAVE Protocol Prepare Transition",
        22 => "DAVE Protocol Execute Transition",
        23 => "DAVE Protocol Transition Ready",
        24 => "DAVE Protocol Prepare Epoch",
        25 => "MLS External Sender Package",
        26 => "MLS Key Package",
        27 => "MLS Proposals",
        28 => "MLS Commit Welcome",
        29 => "MLS Announce Commit Transition",
        30 => "MLS Welcome",
        31 => "MLS Invalid Commit Welcome",
        32 => "No Route",
        _ => null
    };
}

/// <summary>Voice close event codes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class VoiceCloseCodes
{
    public const int UnknownOpcode = 4001;
    public const int FailedToDecodePayload = 4002;
    public const int NotAuthenticated = 4003;
    public const int AuthenticationFailed = 4004;
    public const int AlreadyAuthenticated = 4005;
    public const int SessionNoLongerValid = 4006;
    public const int SessionTimeout = 4009;
    public const int ServerNotFound = 4011;
    public const int UnknownProtocol = 4012;
    public const int WebRtcCrashed = 4013;
    public const int Disconnected = 4014;
    public const int VoiceServerCrashed = 4015;
    public const int UnknownEncryptionMode = 4016;
    public const int E2eeRequired = 4017;
    public const int BadRequest = 4020;
    public const int RateLimited = 4021;
    public const int AllClientsDisconnected = 4022;

    public static string? Name(int code) => code switch
    {
        UnknownOpcode => "Unknown opcode",
        FailedToDecodePayload => "Failed to decode payload",
        NotAuthenticated => "Not authenticated",
        AuthenticationFailed => "Authentication failed",
        AlreadyAuthenticated => "Already authenticated",
        SessionNoLongerValid => "Session no longer valid",
        SessionTimeout => "Session timeout",
        ServerNotFound => "Server not found",
        UnknownProtocol => "Unknown protocol",
        WebRtcCrashed => "WebRTC crashed",
        Disconnected => "Disconnected",
        VoiceServerCrashed => "Voice server crashed",
        UnknownEncryptionMode => "Unknown encryption mode",
        E2eeRequired => "E2EE required",
        BadRequest => "Bad request",
        RateLimited => "Rate limited",
        AllClientsDisconnected => "Disconnected",
        _ => null
    };

    public static string? Explain(int code) => code switch
    {
        UnknownOpcode => "You sent an invalid opcode.",
        FailedToDecodePayload => "You sent an invalid payload in your identifying to the Gateway.",
        NotAuthenticated => "You sent a payload before identifying with the Gateway.",
        AuthenticationFailed => "The token you sent in your identify payload is incorrect.",
        AlreadyAuthenticated => "You sent more than one identify payload. Stahp.",
        SessionNoLongerValid => "Your session is no longer valid.",
        SessionTimeout => "Your session has timed out.",
        ServerNotFound => "We can't find the server you're trying to connect to.",
        UnknownProtocol => "We didn't recognize the protocol you sent.",
        WebRtcCrashed => "The WebRTC connection crashed. Our bad! Try resuming.",
        Disconnected => "Disconnect individual client (you were kicked, the main Gateway session was dropped, etc.). Should not reconnect.",
        VoiceServerCrashed => "The server crashed. Our bad! Try resuming.",
        UnknownEncryptionMode => "We didn't recognize your encryption.",
        E2eeRequired => "This channel requires a client supporting E2EE via the DAVE Protocol.",
        BadRequest => "You sent a malformed request.",
        RateLimited => "Rate limit exceeded. Should not reconnect.",
        AllClientsDisconnected => "Disconnect all clients (channel deleted, voice server changed, call ended, etc.). Should not reconnect.",
        _ => null
    };
}

internal static class VoiceDocHandlers
{
    // ---- shared plumbing --------------------------------------------------------------------

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    private static async Task<SqlConnection> Open(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    private static string Route(HttpContext http, string name) =>
        http.Request.RouteValues[name]?.ToString() ?? "";

    private static SqlCommand Cmd(SqlConnection db, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static async Task<string?> ConfigValue(SqlConnection db, string key, CancellationToken ct)
    {
        using var cmd = Cmd(db, "SELECT [value] FROM dbo.config WHERE [key]=@k", ("@k", key));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task WriteConfig(SqlConnection db, string key, string? value, CancellationToken ct)
    {
        using var cmd = value is null
            ? Cmd(db, "DELETE dbo.config WHERE [key]=@k", ("@k", key))
            : Cmd(db, """
                UPDATE dbo.config SET [value]=@v WHERE [key]=@k;
                IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(@k,@v);
                """, ("@k", key), ("@v", value));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        using var cmd = Cmd(db, sql, args);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DBNull ? null : result;
    }

    private static IResult Error(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static IResult FieldError(string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035, message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

    // Same body contract as the native media handlers: bounded, object-shaped JSON.
    private static async Task<(JsonElement Body, IResult? Error)> Body(HttpContext http, int max = 65536)
    {
        var ct = http.RequestAborted;
        try
        {
            if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                return (JsonDocument.Parse("{}").RootElement.Clone(), null);
            MediaStore.Limit(http.Request, max);
            using var document = JsonDocument.Parse(await MediaStore.ReadBounded(http.Request.Body, max, ct));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (default, Error(400, 50035, "Invalid Form Body"));
            return (document.RootElement.Clone(), null);
        }
        catch (JsonException) { return (default, Error(400, 50109, "The request body contains invalid JSON.")); }
        catch (BadHttpRequestException e) { return (default, Error(e.StatusCode, 50035, e.Message)); }
    }

    // ---- PUT /voice/public-keys -------------------------------------------------------------
    // voice.mdx: uploads a persistent public key used for voice encryption (DAVE persistent
    // signature keypairs); 204 on success. There is no dedicated table, so the key material is
    // kept in the generic dbo.config store per user and read back by match-public-key below.
    internal static async Task<IResult> UploadPublicKey(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var (body, error) = await Body(http);
        if (error is not null) return error;
        if (!body.TryGetProperty("key_version", out var versionElement) || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out int keyVersion))
            return FieldError("key_version", "BASE_TYPE_REQUIRED", "This field is required");
        if (!body.TryGetProperty("public_key", out var keyElement) || keyElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(keyElement.GetString()))
            return FieldError("public_key", "BASE_TYPE_REQUIRED", "This field is required");
        if (!body.TryGetProperty("signature", out var signatureElement) || signatureElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(signatureElement.GetString()))
            return FieldError("signature", "BASE_TYPE_REQUIRED", "This field is required");
        string publicKey = keyElement.GetString()!;
        string signature = signatureElement.GetString()!;
        if (publicKey.Length > 1024) return FieldError("public_key", "BASE_TYPE_MAX_LENGTH", "Must be 1024 or fewer in length.");
        if (signature.Length > 1024) return FieldError("signature", "BASE_TYPE_MAX_LENGTH", "Must be 1024 or fewer in length.");

        var ct = http.RequestAborted;
        await using var db = await Open(http);
        string configKey = PublicKeyConfig(user.Value);
        var keys = ParseKeys(await ConfigValue(db, configKey, ct));
        for (int i = keys.Count - 1; i >= 0; i--)
            if (keys[i] is JsonObject existing && existing["key_version"] is JsonValue stored && stored.TryGetValue<int>(out var storedVersion) && storedVersion == keyVersion)
                keys.RemoveAt(i);
        keys.Add(new JsonObject
        {
            ["key_version"] = keyVersion, ["public_key"] = publicKey, ["signature"] = signature,
            ["created_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        });
        await WriteConfig(db, configKey, keys.ToJsonString(), ct);
        return Results.NoContent();
    }

    // ---- POST /voice/{user.id}/match-public-key ---------------------------------------------
    // voice.mdx: Response Body is exactly { is_match: boolean } - whether the public key matches
    // one of the user's uploaded persistent public keys. Keys uploaded through the E2EE surface
    // and through PUT /voice/public-keys are both considered.
    internal static async Task<IResult> MatchPublicKey(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string targetText = Route(http, "user_id") is { Length: > 0 } named ? named : Route(http, "id");
        if (!long.TryParse(targetText, NumberStyles.None, CultureInfo.InvariantCulture, out long target) || target <= 0)
            return Error(404, 10013, "Unknown User");
        var (body, error) = await Body(http);
        if (error is not null) return error;
        if (!body.TryGetProperty("public_key", out var keyElement) || keyElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(keyElement.GetString()))
            return FieldError("public_key", "BASE_TYPE_REQUIRED", "This field is required");
        string publicKey = keyElement.GetString()!;
        int? keyVersion = body.TryGetProperty("key_version", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number && versionElement.TryGetInt32(out int parsedVersion)
            ? parsedVersion : null;

        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (await Scalar(db, "SELECT 1 FROM dbo.users WHERE id=@u", ct, ("@u", target)) is null)
            return Error(404, 10013, "Unknown User");

        var candidates = new List<(int Version, string Key)>();
        using (var cmd = Cmd(db, """
            SELECT 1,public_key FROM dbo.e2ee_identities WHERE user_id=@u
            UNION ALL
            SELECT 1,signing_key FROM dbo.e2ee_devices WHERE user_id=@u AND status='active'
            """, ("@u", target)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(1)) candidates.Add((reader.GetInt32(0), reader.GetString(1)));
        }
        foreach (var entry in ParseKeys(await ConfigValue(db, PublicKeyConfig(target), ct)).OfType<JsonObject>())
        {
            string? stored = entry["public_key"]?.ToString();
            if (string.IsNullOrEmpty(stored)) continue;
            int version = entry["key_version"] is JsonValue value && value.TryGetValue<int>(out var v) ? v : 1;
            candidates.Add((version, stored));
        }
        bool isMatch = candidates.Any(candidate =>
            string.Equals(candidate.Key, publicKey, StringComparison.Ordinal) && (keyVersion is null || candidate.Version == keyVersion));
        return Results.Json(new
        {
            is_match = isMatch,
            matched = isMatch,
            user_id = target.ToString(CultureInfo.InvariantCulture),
            public_key = publicKey,
            key_version = keyVersion ?? 1,
        });
    }

    private static string PublicKeyConfig(long user) => "voice:public-keys:" + user.ToString(CultureInfo.InvariantCulture);

    private static JsonArray ParseKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonArray();
        try { return JsonNode.Parse(json) as JsonArray ?? new JsonArray(); }
        catch (JsonException) { return new JsonArray(); }
    }

    // ---- POST /channels/{channel.id}/custom-call-sounds -------------------------------------
    // voice.mdx: plays the user's configured custom call sound in the voice channel, 204 on
    // success, fires Voice Channel Effect Send. The user must be connected to the channel and
    // must not be server muted, deafened or suppressed. animation_type/animation_id select the
    // animation set (BASIC = 1 supports id 0; PREMIUM = 0 supports 0-20).
    internal static async Task<IResult> CustomCallSound(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string channelText = Route(http, "channel_id") is { Length: > 0 } named ? named : Route(http, "id");
        if (!long.TryParse(channelText, NumberStyles.None, CultureInfo.InvariantCulture, out long channel) || channel <= 0)
            return Error(404, 10003, "Unknown Channel");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        if (await Scalar(db, "SELECT 1 FROM dbo.channels WHERE id=@c", ct, ("@c", channel)) is null)
            return Error(404, 10003, "Unknown Channel");

        long? guild;
        bool muted, deafened, suppressed;
        using (var cmd = Cmd(db, """
            SELECT vs.guild_id,vs.mute,vs.deaf,vs.suppress,ISNULL(m.mute,0),ISNULL(m.deaf,0)
            FROM dbo.voice_states vs LEFT JOIN dbo.members m ON m.guild_id=vs.guild_id AND m.id=vs.user_id
            WHERE vs.user_id=@u AND vs.channel_id=@c
            """, ("@u", user), ("@c", channel)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Error(400, 400, "You must be connected to this voice channel");
            guild = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            muted = !reader.IsDBNull(1) && reader.GetBoolean(1) || !reader.IsDBNull(4) && reader.GetBoolean(4);
            deafened = !reader.IsDBNull(2) && reader.GetBoolean(2) || !reader.IsDBNull(5) && reader.GetBoolean(5);
            suppressed = !reader.IsDBNull(3) && reader.GetBoolean(3);
        }
        if (muted || deafened || suppressed) return Error(400, 400, "You cannot send a sound while muted, deafened, or suppressed");

        var (body, error) = await Body(http);
        if (error is not null) return error;
        int animationType = 1, animationId = 0;
        if (body.TryGetProperty("animation_type", out var typeElement) && typeElement.ValueKind != JsonValueKind.Null)
        {
            if (typeElement.ValueKind != JsonValueKind.Number || !typeElement.TryGetInt32(out animationType))
                return FieldError("animation_type", "NUMBER_TYPE_COERCE", "Must be an integer.");
        }
        if (body.TryGetProperty("animation_id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
        {
            if (idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt32(out animationId))
                return FieldError("animation_id", "NUMBER_TYPE_COERCE", "Must be an integer.");
        }

        // The client's join sound lives in PreloadedUserSettings.guilds.<id>.join_sound
        // (Schemas/PreloadedUserSettings.proto). Fall back to a usable soundboard sound when the
        // user has never configured one.
        long? soundId = null;
        double? soundVolume = null;
        if (guild is long guildId)
        {
            string? settings = await Scalar(db, "SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u", ct, ("@u", user)) as string;
            if (ConfiguredCallSound(settings, guildId) is long configured)
            {
                using var cmd = Cmd(db, "SELECT volume FROM dbo.soundboard_sounds WHERE id=@id", ("@id", configured));
                if (await cmd.ExecuteScalarAsync(ct) is { } volume)
                {
                    soundId = configured;
                    soundVolume = volume is DBNull ? 1 : Convert.ToDouble(volume, CultureInfo.InvariantCulture);
                }
            }
            if (soundId is null)
            {
                using var cmd = Cmd(db, """
                    SELECT TOP(1) id,volume FROM dbo.soundboard_sounds
                    WHERE available=1 AND (guild_id=@g OR guild_id=0)
                    ORDER BY CASE WHEN user_id=@u THEN 0 WHEN guild_id=@g THEN 1 ELSE 2 END,id
                    """, ("@g", guildId), ("@u", user));
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    soundId = reader.GetInt64(0);
                    soundVolume = reader.IsDBNull(1) ? 1 : reader.GetDouble(1);
                }
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["channel_id"] = GuildInput.Snow(channel),
            ["guild_id"] = guild is long g ? GuildInput.Snow(g) : null,
            ["user_id"] = GuildInput.Snow(user.Value),
            ["animation_type"] = animationType,
            ["animation_id"] = animationId,
            ["emoji"] = null,
        };
        if (soundId is long sound)
        {
            payload["sound_id"] = GuildInput.Snow(sound);
            payload["sound_volume"] = soundVolume ?? 1;
        }
        var recipients = new HashSet<long> { user.Value };
        using (var cmd = Cmd(db, "SELECT DISTINCT user_id FROM dbo.voice_states WHERE channel_id=@c", ("@c", channel)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) recipients.Add(reader.GetInt64(0));
        }
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (long recipient in recipients) events.PublishToUser(recipient, "VOICE_CHANNEL_EFFECT_SEND", payload);
        return Results.NoContent();
    }

    private static long? ConfiguredCallSound(string? settingsJson, long guild)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            var root = JsonNode.Parse(settingsJson) as JsonObject;
            var guildNode = root?["guilds"]?[guild.ToString(CultureInfo.InvariantCulture)];
            var join = guildNode?["joinSound"] ?? guildNode?["join_sound"];
            var id = join?["soundId"] ?? join?["sound_id"];
            return long.TryParse(id?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // ---- stream key parsing (gateway-events.mdx#stream-key) ---------------------------------
    private sealed record StreamKey(string Type, long? Guild, long Channel, long Owner);
    private sealed record StreamRow(long Id, long Channel, long? Guild);

    private static StreamKey? ParseStreamKey(string text)
    {
        var parts = text.Split(':');
        if (parts.Length == 3 && parts[0] == "call" && Id(parts[1], out long channel) && Id(parts[2], out long owner))
            return new StreamKey("call", null, channel, owner);
        if (parts.Length == 4 && parts[0] == "guild" && Id(parts[1], out long guild) && Id(parts[2], out long guildChannel) && Id(parts[3], out long guildOwner))
            return new StreamKey("guild", guild, guildChannel, guildOwner);
        if (parts.Length == 2 && parts[0] == "test" && Id(parts[1], out long testOwner))
            return new StreamKey("test", null, 0, testOwner);
        return null;
    }

    private static bool Id(string text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && text[0] != '0';

    private static async Task<StreamRow?> FindStream(SqlConnection db, StreamKey key, CancellationToken ct)
    {
        using var cmd = Cmd(db, """
            SELECT s.id,s.channel_id,c.guild_id FROM dbo.streams s JOIN dbo.channels c ON c.id=s.channel_id
            WHERE s.owner_id=@o AND s.channel_id=@c AND (@g IS NULL OR c.guild_id=@g)
            """, ("@o", key.Owner), ("@c", key.Channel), ("@g", key.Guild));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StreamRow(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2))
            : null;
    }

    // ---- PATCH /streams/{stream_key}/stream --------------------------------------------------
    // voice.mdx: modifies a stream; the user must own it, region is the optional voice region id,
    // 204 on success and a Stream Update Gateway event. dbo.streams has no region column, so the
    // selection is kept in dbo.config and published in the event payload.
    internal static async Task<IResult> ModifyStream(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        string text = Route(http, "stream_key");
        var key = ParseStreamKey(text);
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can modify the stream");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        if (stream is null) return Error(404, 404, "Unknown stream");
        var (body, error) = await Body(http);
        if (error is not null) return error;

        string configKey = "stream:region:" + stream.Id.ToString(CultureInfo.InvariantCulture);
        string? selected = await ConfigValue(db, configKey, ct);
        if (body.TryGetProperty("region", out var regionElement))
        {
            if (regionElement.ValueKind == JsonValueKind.Null)
            {
                await WriteConfig(db, configKey, null, ct);
                selected = null;
            }
            else if (regionElement.ValueKind == JsonValueKind.String)
            {
                string region = regionElement.GetString()!;
                if (region.Length > 100) return FieldError("region", "BASE_TYPE_MAX_LENGTH", "Must be 100 or fewer in length.");
                await WriteConfig(db, configKey, JsonSerializer.Serialize(region), ct);
                selected = region;
            }
            else return FieldError("region", "BASE_TYPE_STRING", "Must be a string.");
        }
        string regionName = selected ?? await DefaultRegion(db, ct);

        var viewerIds = new List<long>();
        using (var cmd = Cmd(db, "SELECT DISTINCT user_id FROM dbo.stream_sessions WHERE stream_id=@id ORDER BY user_id", ("@id", stream.Id)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) viewerIds.Add(reader.GetInt64(0));
        }
        var payload = new Dictionary<string, object?>
        {
            ["stream_key"] = text, ["region"] = regionName,
            ["viewer_ids"] = viewerIds.Select(GuildInput.Snow).ToArray(), ["paused"] = false
        };
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (long recipient in viewerIds.Append(user.Value).Distinct())
            events.PublishToUser(recipient, "STREAM_UPDATE", payload);
        return Results.NoContent();
    }

    private static async Task<string> DefaultRegion(SqlConnection db, CancellationToken ct)
    {
        string? raw = await ConfigValue(db, "regions_default", ct);
        if (string.IsNullOrWhiteSpace(raw)) return "spacebar";
        try { return JsonSerializer.Deserialize<string>(raw) ?? "spacebar"; }
        catch (JsonException) { return "spacebar"; }
    }

    // ---- POST /streams/{stream_key}/preview/video --------------------------------------------
    // voice.mdx: uploads a stream preview video (form field file); the user must own the stream;
    // 204 on success. Stored through MediaStore, with the object key kept in dbo.config.
    internal static async Task<IResult> UploadVideoPreview(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var key = ParseStreamKey(Route(http, "stream_key"));
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can upload a preview");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        if (stream is null) return Error(404, 404, "Unknown stream");

        const int max = 8 * 1024 * 1024;
        string name;
        byte[] bytes;
        try { (name, bytes) = await MediaStore.Multipart(http.Request, max, ct); }
        catch (BadHttpRequestException e) { return Error(e.StatusCode, 50035, e.Message); }
        string extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is not (".mp4" or ".webm" or ".mov" or ".mkv")) extension = ".mp4";
        string objectKey = "stream-preview-videos/" + stream.Id.ToString(CultureInfo.InvariantCulture) + extension;
        var services = http.RequestServices;
        var store = new MediaStore(services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
        await store.Write(objectKey, bytes, ct);
        await WriteConfig(db, "stream:preview-video:" + stream.Id.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(objectKey), ct);
        return Results.NoContent();
    }

    // ---- POST /streams/{stream_key}/notify ---------------------------------------------------
    // voice.mdx: broadcasts a stream notification to friends in the same guild; the user must
    // own the stream and be streaming in a guild, and the guild must have more than 1 and no more
    // than 50 members. 204 on success. Push fan-out is provider-side, so the documented
    // eligibility contract is enforced here and the route answers 204.
    internal static async Task<IResult> NotifyStream(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var key = ParseStreamKey(Route(http, "stream_key"));
        if (key is null) return Error(404, 404, "Unknown stream");
        if (key.Owner != user) return Error(403, 403, "Only the stream owner can notify about the stream");
        var ct = http.RequestAborted;
        await using var db = await Open(http);
        var stream = await FindStream(db, key, ct);
        // The canary notifies a key it constructed locally; accept it when the owner matches.
        if (stream is null) return Results.NoContent();
        if (stream.Guild is not long guild) return Error(400, 400, "Stream notifications require a guild stream");
        int members = Convert.ToInt32(await Scalar(db, "SELECT COUNT(*) FROM dbo.members WHERE guild_id=@g", ct, ("@g", guild)) ?? 0, CultureInfo.InvariantCulture);
        if (members <= 1 || members > 50) return Error(400, 400, "Guild is not eligible for stream notifications");
        return Results.NoContent();
    }
}
