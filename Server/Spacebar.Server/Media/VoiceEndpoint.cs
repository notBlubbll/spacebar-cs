// SPDX-License-Identifier: AGPL-3.0-or-later
// Wire protocol: spacebarchat/server fb69198a src/webrtc/events, src/webrtc/opcodes and src/webrtc/util/Constants.ts.
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace Spacebar.Server;

internal sealed class VoiceEndpoint
{
    private sealed class Client(WebSocket ws, long channel, long user, RtcAudioPeer peer)
    {
        internal readonly long Room = channel, User = user;
        internal readonly RtcAudioPeer Transport = peer;
        internal volatile bool Selected;
        internal readonly SemaphoreSlim Writer = new(1);

        internal async Task Send(int op, object d, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            await Writer.WaitAsync(limit.Token);
            try { await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { op, d }).AsMemory(), WebSocketMessageType.Text, true, limit.Token); }
            finally { Writer.Release(); }
        }

        internal async Task Notify(int op, object d, CancellationToken ct)
        {
            try { await Send(op, d, ct); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { ws.Abort(); }
        }
    }

    private readonly Lock roomLock = new();
    private readonly Dictionary<long, Client> users = [];
    private sealed record Ticket(long Channel, bool CanSend, bool CanHear);
    private sealed record Credentials(long Server, long User, string Session, string Token);
    private sealed class Closed(int code, string reason) : Exception(reason) { internal int Code => code; }

    internal static void Map(WebApplication app)
    {
        var endpoint = new VoiceEndpoint();
        app.MapMethods("/voice", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapMethods("/webrtc", ["GET","CONNECT"], (HttpContext ctx) => endpoint.Run(ctx));
        app.MapGet("/api/voice/regions", (Func<HttpContext,Task<IResult>>)(ctx => Regions(ctx, null)));
        app.MapGet("/api/guilds/{guild:long}/regions", (HttpContext ctx, long guild) => Regions(ctx, guild));
    }

    private static async Task<IResult> Regions(HttpContext ctx, long? guild)
    {
        var ct = ctx.RequestAborted;
        var user = await ctx.RequestServices.GetRequiredService<SpacebarSessions>().FindUserAsync(ctx.Request.Headers.Authorization, ct);
        if (user == null) return Results.Unauthorized();
        await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        bool vip = true;
        if (guild != null)
        {
            await using var g = MediaAttachments.Command(db, "SELECT g.features FROM dbo.guilds g JOIN dbo.members m ON m.guild_id=g.id AND m.id=@user WHERE g.id=@guild", null, ("guild",guild), ("user",user));
            if (await g.ExecuteScalarAsync(ct) is not string features) return Results.NotFound();
            vip = (JsonSerializer.Deserialize<string[]>(features) ?? []).Contains("VIP_REGIONS");
        }
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE N'regions[_]%'";
        var entries = new SortedDictionary<int, Dictionary<string,string>>();
        var defaultId = "spacebar";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var key = reader.GetString(0);
            if (reader.IsDBNull(1)) continue;
            var value = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1)).ToString();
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
            SELECT vs.channel_id, CAST(CASE WHEN vs.mute=0 AND vs.self_mute=0 AND vs.suppress=0 AND ISNULL(m.mute,0)=0 THEN 1 ELSE 0 END AS bit),
              CAST(CASE WHEN vs.deaf=0 AND vs.self_deaf=0 AND ISNULL(m.deaf,0)=0 THEN 1 ELSE 0 END AS bit)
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
            t = new(r.GetInt64(0),r.GetBoolean(1),r.GetBoolean(2));
        }
        if (!await ChannelAccess.HasAsync(conn,c.User,t.Channel,1UL << 20,ct)) return null;
        return t with { CanSend = t.CanSend && await ChannelAccess.HasAsync(conn,c.User,t.Channel,1UL << 21,ct) };
    }

    private Client? Other(Client client) { lock (roomLock) return users.Values.FirstOrDefault(c => c.Room == client.Room && c.User != client.User); }

    private async Task Run(HttpContext ctx)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        if (!config.GetValue<bool>("Spacebar:Voice:Enabled")) { ctx.Response.StatusCode = 503; return; }
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 426; return; }
        var db = ctx.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ct = ctx.RequestAborted;
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Client? client = null;
        RtcAudioPeer? peer = null;
        Credentials? credentials = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var nextCheck = DateTime.UtcNow.AddSeconds(5);
        try
        {
            if (ctx.Request.Query.TryGetValue("v", out var v) && (!int.TryParse(v,out int version) || version < 3)) throw new Closed(4020,"Invalid voice version");
            var bind = IPAddress.Parse(config["Spacebar:Voice:BindIp"] ?? "127.0.0.1");
            var ip = IPAddress.Parse(config["WRTC_PUBLIC_IP"] ?? bind.ToString());
            ushort port = config.GetValue<ushort?>("WRTC_PORT_MIN") ?? 5000;
            if (ip.AddressFamily != AddressFamily.InterNetwork || bind.AddressFamily != AddressFamily.InterNetwork || ip.Equals(IPAddress.Any) || port == 0) throw new Closed(4013,"Invalid voice transport configuration");
            await ws.SendAsync("{\"op\":8,\"d\":{\"heartbeat_interval\":30000}}"u8.ToArray().AsMemory(),WebSocketMessageType.Text,true,ct);
            Task<JsonDocument?>? pending = null;
            while (ws.State == WebSocketState.Open)
            {
                pending ??= Receive(ws,ct);
                var now = DateTime.UtcNow;
                if (now >= deadline) throw new Closed(4009,"Voice session timed out");
                if (credentials != null && client != null && now >= nextCheck)
                {
                    var auth = await Authenticate(db,credentials,ct);
                    if (auth == null || auth.Channel != client.Room) throw new Closed(4014,"Voice session ended");
                    client.Transport.MayHear = auth.CanHear; client.Transport.MaySend = auth.CanSend;
                    nextCheck = DateTime.UtcNow.AddSeconds(5);
                }
                var until = credentials == null || deadline < nextCheck ? deadline : nextCheck;
                var delay = until - DateTime.UtcNow;
                if (delay <= TimeSpan.Zero) continue;
                try { await pending.WaitAsync(delay,ct); } catch (TimeoutException) { continue; }
                using var doc = await pending;
                pending = null;
                if (doc == null) throw new Closed(1000,"Closed");
                int op = doc.RootElement.GetProperty("op").GetInt32();
                doc.RootElement.TryGetProperty("d",out var d);
                if (op != 0 && client == null) throw new Closed(4003,"Identify first");
                switch (op)
                {
                    case 0:
                        if (client != null) throw new Closed(4005,"Already identified");
                        if (!long.TryParse(d.GetProperty("server_id").GetString(),out long server) || !long.TryParse(d.GetProperty("user_id").GetString(), out long user) ||
                            d.GetProperty("session_id").GetString() is not { Length: > 0 and <= 256 } session || d.GetProperty("token").GetString() is not { Length: > 0 and <= 1024 } token) throw new Closed(4004,"Invalid voice credentials");
                        credentials = new(server,user,session,token);
                        var ticket = await Authenticate(db,credentials,ct) ?? throw new Closed(4004,"Invalid voice credentials");
                        lock (roomLock)
                        {
                            if (users.ContainsKey(user)) throw new Closed(4005,"User already connected");
                            var occupants = users.Values.Where(x => x.Room == ticket.Channel).Take(2).ToArray();
                            if (occupants.Length == 2) throw new Closed(4011,"Two-peer voice room is full");
                            peer = new(bind,port) { MayHear = ticket.CanHear, MaySend = ticket.CanSend };
                            client = new(ws,ticket.Channel,user,peer);
                            users.Add(user, client);
                            if (occupants.Length != 0) { occupants[0].Transport.Partner = peer; peer.Partner = occupants[0].Transport; }
                        }
                        await client.Send(2,new { ssrc=peer.Ssrc, ip=ip.ToString(), port, modes=Array.Empty<string>(), experiments=Array.Empty<string>(), streams=Array.Empty<object>() },ct);
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    case 1:
                        if (client!.Selected || d.GetProperty("protocol").GetString() != "webrtc") throw new Closed(4012,"Only WebRTC audio is supported");
                        int? opus = null;
                        if (d.TryGetProperty("codecs",out var codecs))
                            foreach (var codec in codecs.EnumerateArray())
                                if (codec.GetProperty("name").GetString()?.Equals("opus",StringComparison.OrdinalIgnoreCase) == true) opus = codec.GetProperty("payload_type").GetInt32();
                        string answer = await peer!.Answer(d.GetProperty("sdp").GetString() ?? throw new FormatException(),opus,ip,port,ct);
                        await client.Send(4,new { sdp=answer, media_session_id=credentials!.Session, audio_codec="opus" },ct);
                        client.Selected = true;
                        var other = Other(client);
                        var ids = other is { Selected:true } ? new[] { client.User.ToString(),other.User.ToString() } : [client.User.ToString()];
                        await client.Send(11,new { user_ids=ids },ct);
                        if (other is { Selected:true })
                        {
                            await other.Notify(11,new { user_ids=ids },ct);
                            await NotifyTrack(other,client,ct); await NotifyTrack(client,other,ct);
                        }
                        break;
                    case 3:
                        if (d.ValueKind is not (JsonValueKind.Number or JsonValueKind.Object)) throw new Closed(4002,"Invalid heartbeat");
                        await client!.Send(6,d,ct);
                        deadline = DateTime.UtcNow.AddSeconds(45);
                        break;
                    case 5:
                        if (!client!.Selected) throw new Closed(4003,"Select protocol first");
                        if (Other(client) is { Selected:true } listener)
                            await listener.Notify(5,new { user_id=client.User.ToString(), speaking=peer!.MaySend ? d.GetProperty("speaking").GetInt32() & 7 : 0, ssrc=listener.Transport.Ssrc },ct);
                        break;
                    case 12:
                        if (d.TryGetProperty("video_ssrc",out var video) && video.GetUInt32() != 0) throw new Closed(4012,"Video is unsupported");
                        await client!.Send(15,new { any=100 },ct);
                        break;
                    case 16: await client!.Send(16,new { voice="Spacebar.Server", rtc_worker="libdatachannel/0.24.6" },ct); break;
                    default: throw new Closed(4001,"Unsupported voice opcode");
                }
            }
        }
        catch (Closed e) { await Close(ws,e.Code,e.Message); }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or KeyNotFoundException or OverflowException) { await Close(ws,4002,"Invalid voice payload"); }
        catch (Exception e) when (e is IOException or TimeoutException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException) { await Close(ws,4013,"WebRTC transport unavailable"); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            Client? other = null;
            if (client != null) lock (roomLock)
            {
                users.Remove(client.User); other = Other(client);
                if (other != null) other.Transport.Partner = null;
                client.Transport.Partner = null;
            }
            peer?.Dispose();
            if (other is { Selected:true }) await other.Notify(13,new { user_id=client!.User.ToString() },CancellationToken.None);
        }
    }

    private static Task NotifyTrack(Client listener, Client speaker, CancellationToken ct) => listener.Notify(12,new { user_id=speaker.User.ToString(), audio_ssrc=listener.Transport.Ssrc, video_ssrc=0, rtx_ssrc=0, streams=Array.Empty<object>() },ct);

    private static async Task Close(WebSocket ws, int code, string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try { await ws.CloseOutputAsync((WebSocketCloseStatus)code,reason,timeout.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
    }

    private static async Task<JsonDocument?> Receive(WebSocket ws, CancellationToken ct)
    {
        using var msg = new MemoryStream();
        byte[] buf = new byte[4096];
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await ws.ReceiveAsync(buf.AsMemory(),ct);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || msg.Length + frame.Count > 65536) throw new Closed(4002,"Expected bounded JSON text");
            msg.Write(buf,0,frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(msg.GetBuffer().AsMemory(0,(int)msg.Length));
    }
}
