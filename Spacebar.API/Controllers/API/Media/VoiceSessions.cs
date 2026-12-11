// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac src/webrtc/util/VoiceSessions.ts and util/Send.ts (sequence + replay
// buffer). Part of the VoiceEndpoint partial split: VoiceEndpoint.cs owns the socket loop and the
// media calls; this file owns the session object, the registry, the resume window and replay.
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Spacebar.Server;

internal enum VoiceSessionType { GuildVoice, DmVoice, Stream }

/// <summary>Port of VoiceModeration (WebRtcWebSocket.ts): what the media server enforces for one
/// participant regardless of what its client claims to send.</summary>
internal sealed record VoiceModeration(bool Mute, bool Deaf, bool Video);

/// <summary>One element of VoiceVideoSchema.streams[] as the client describes it (Video.ts).</summary>
internal sealed record VideoStreamState(string? Rid, uint Ssrc, bool Active, int? Quality, uint? RtxSsrc,
    int? MaxBitrate, int? MaxFramerate, JsonElement? MaxResolution)
{
    internal static VideoStreamState? From(JsonElement e) => e.ValueKind != JsonValueKind.Object ? null : new(
        e.TryGetProperty("rid", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString() : null,
        e.TryGetProperty("ssrc", out var ssrc) && ssrc.TryGetUInt32(out var s) ? s : 0u,
        e.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True,
        e.TryGetProperty("quality", out var q) && q.TryGetInt32(out int qi) ? qi : null,
        e.TryGetProperty("rtx_ssrc", out var rtx) && rtx.TryGetUInt32(out var r) ? r : null,
        e.TryGetProperty("max_bitrate", out var mb) && mb.TryGetInt32(out int mbi) ? mbi : null,
        e.TryGetProperty("max_framerate", out var mf) && mf.TryGetInt32(out int mfi) ? mfi : null,
        e.TryGetProperty("max_resolution", out var mr) && mr.ValueKind == JsonValueKind.Object ? mr.Clone() : null);

    internal object ToJson(uint ssrc, uint rtxSsrc) => new
    {
        rid = Rid, ssrc = ssrc, rtx_ssrc = rtxSsrc, active = Active, quality = Quality,
        max_bitrate = MaxBitrate, max_framerate = MaxFramerate, max_resolution = MaxResolution, type = "video",
    };
}

/// <summary>The socket currently carrying a session (Send.ts currentSocket). Resume leaves the old
/// session object in place and points it at the new socket, so a room broadcast reaches a resumed
/// client on its new connection without every caller tracking the swap.</summary>
internal sealed class VoiceSocket(WebSocket ws)
{
    internal WebSocket Ws { get; } = ws;
    internal volatile bool Open = true;
    internal readonly SemaphoreSlim Writer = new(1);
}

/// <summary>Port of WebRtcWebSocket's session fields (SESSION_FIELDS) plus the media client.
/// Holds EITHER a RtcAudioPeer (two-party fallback) OR a PionClient (multi-party SFU).</summary>
internal sealed class VoiceSession
{
    internal long UserId;
    internal string SessionId = "";
    internal VoiceSessionType Type;
    internal long ServerId;               // guild id, DM channel id, or Go Live stream id
    internal long ChannelId;
    internal string Token = "";
    internal Pion.PionClient? PionClient;
    internal RtcAudioPeer? TwoPeer;
    internal int MaxDaveVersion;          // max_dave_protocol_version ?? max_secure_frames_version ?? 0
    internal int DaveVersion;              // min(MaxDaveVersion, DAVE_PROTOCOL_VERSION), set at SELECT_PROTOCOL
    internal int VoiceSequence;            // wraps at 0xffff (Send.ts nextSequence)
    internal List<(int Seq, byte[] Data)> SentMessages = []; // replay buffer, capped below (rebound on resume)
    internal List<Func<Task>> SessionCleanups = [];
    internal long LastActivity = Environment.TickCount64; // ms
    internal int Speaking;
    internal VoiceModeration? Moderation;
    internal int Version = 3;              // negotiated ?v=, clamped to 3..9 (Connection.ts)
    internal string VoiceProtocol = "webrtc";
    internal bool SessionEnded;
    internal VoiceSocket? Socket;
    internal VoiceSession? ResumedBy;
    internal DateTime ResumeDeadline;
    internal VideoStreamState? VideoStream; // upstream PionClient.videoStream: the publisher's active stream descriptor
    /// <summary>The audio ssrc this client sends on (server-generated for UDP, the peer's own otherwise).</summary>
    internal uint IncomingSsrc;
    // Native UDP voice: the client's advertised media endpoint, its SRTP key/mode and the
    // per-receiver nonce counter used when the relay re-encrypts another speaker's RTP.
    internal System.Net.IPEndPoint? UdpEndpoint;
    internal byte[]? UdpKey;
    internal string UdpMode = "";
    internal uint UdpCounter;
    internal long LastUdpPacket;
    internal const int ReplayBufferSize = 256;

    internal bool IsStream => Type == VoiceSessionType.Stream;
    internal bool IsPion => PionClient is not null;
    internal bool Selected { get; set; }

    /// <summary>Follows the resume chain to the live socket, or null when it has gone.</summary>
    internal VoiceSocket? LiveSocket
    {
        get { var s = this; while (s.ResumedBy is { } next) s = next; return s.Socket is { Open: true } w ? w : null; }
    }
}

internal sealed partial class VoiceEndpoint
{
    internal const int ResumeWindowMs = 30_000, FirstValidityCheckMs = 300, ValidityCheckIntervalMs = 1000;
    // VoiceSessions.ts FINAL_CLOSE_CODES: these end the session at once, with no resume window.
    private static readonly int[] FinalCloseCodes = [1000, 4004, 4006, 4011, 4014, 4015];
    // Send.ts unsequenced: never stamped with a sequence number.
    private static readonly int[] Unsequenced = [8, 6, 9];

    // Sessions by user: the one live voice session per connected user (a Go Live watcher also
    // sits here, keyed by its own user id). Guarded by roomLock.
    private readonly Dictionary<long, VoiceSession> usersByUser = [];
    // Resume index: `${server_id}:${session_id}` -> session, kept for RESUME_WINDOW after a socket drops.
    private readonly ConcurrentDictionary<string, VoiceSession> resumeIndex = new();
    private static string SessionKey(long server, string session) => server + ":" + session;

    private VoiceSession? FindSession(long serverId, string? sessionId) =>
        sessionId is null ? null : resumeIndex.TryGetValue(SessionKey(serverId, sessionId), out var s) ? s : null;

    /// <summary>Sessions that are live and not superseded by a resume: what the AFK mover and the
    /// stream time sampler see (VoiceSessions.all(), filtered the same way by AfkMover.check).</summary>
    internal VoiceSession[] LiveSessions() =>
        [.. resumeIndex.Values.Where(s => !s.SessionEnded && s.ResumedBy is null && !string.IsNullOrEmpty(s.Token))];

    private VoiceSession? SessionByPion(Pion.PionClient client) =>
        resumeIndex.Values.FirstOrDefault(s => ReferenceEquals(s.PionClient, client) && !s.SessionEnded);

    /// <summary>Port of VoiceSessions.register: an Identify for an existing (server, session) key
    /// ends the previous session and closes its socket with 4006 "Session replaced". The index
    /// swap is published before <see cref="EndSession"/> so the previous session's cleanup sees
    /// the successor and does not delete it (upstream <c>sessions.set</c> then <c>end</c>, and
    /// <c>end</c> only deletes when <c>sessions.get(key) === socket</c>).</summary>
    private async Task RegisterSession(VoiceSession socket)
    {
        VoiceSession? previous;
        lock (roomLock)
        {
            var key = SessionKey(socket.ServerId, socket.SessionId);
            resumeIndex.TryGetValue(key, out previous);
            resumeIndex[key] = socket;
        }
        if (previous is not null && !ReferenceEquals(previous, socket))
        {
            await EndSession(previous, notify: previous.ChannelId != socket.ChannelId);
            if (previous.LiveSocket is { } live) await Close(live.Ws, 4006, "Session replaced");
        }
    }

    /// <summary>Port of VoiceSessions.isValid: the database row backing the session still exists.
    /// A stream ticket stays valid while its (already-used) StreamSession row has not been released.</summary>
    private async Task<bool> SessionIsValid(VoiceSession socket, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var ef = EfMediaReads.Bound(conn);
        return socket.Type == VoiceSessionType.Stream
            ? await EfMediaReads.StreamSessionExists(ef, ct, socket.ServerId, socket.UserId, socket.Token, socket.SessionId)
            : await EfMediaReads.VoiceSessionExists(ef, ct, socket.UserId, socket.SessionId, socket.Token, socket.ChannelId);
    }

    /// <summary>Port of VoiceSessions.end: detach the media client, run the cleanups (ticket release)
    /// and, with notify, tell the remaining room that this user left. A successor already published
    /// under the same key (replacement identify, or resume) keeps the index entry, and cleanups or
    /// media objects it adopted are left alone — otherwise the old session's teardown deletes the
    /// new session and its row.</summary>
    private async Task EndSession(VoiceSession socket, bool notify)
    {
        Pion.PionClient? client;
        RtcAudioPeer? peer;
        List<Func<Task>> cleanups;
        VoiceSession? partner = null;
        lock (roomLock)
        {
            if (socket.SessionEnded || socket.ResumedBy is not null) return;
            socket.SessionEnded = true;
            var key = SessionKey(socket.ServerId, socket.SessionId);
            // Upstream: if (sessions.get(key) === socket) sessions.delete(key).
            var replaced = resumeIndex.TryGetValue(key, out var indexed) && !ReferenceEquals(indexed, socket);
            if (!replaced) resumeIndex.TryRemove(key, out _);
            if (usersByUser.TryGetValue(socket.UserId, out var current) && ReferenceEquals(current, socket)) usersByUser.Remove(socket.UserId);
            client = socket.PionClient;
            peer = socket.TwoPeer;
            cleanups = socket.SessionCleanups;
            if (replaced && indexed is not null)
            {
                if (ReferenceEquals(indexed.PionClient, client)) client = null;
                if (ReferenceEquals(indexed.TwoPeer, peer)) peer = null;
                if (ReferenceEquals(indexed.SessionCleanups, cleanups)) cleanups = [];
            }
            if (peer is { } leaving)
            {
                partner = usersByUser.Values.FirstOrDefault(c => c.TwoPeer is { } p && ReferenceEquals(p.Partner, leaving));
                leaving.Partner = null;
                if (partner?.TwoPeer is { } mate) mate.Partner = null;
            }
        }
        if (client is not null && pion is not null)
        {
            try { await pion.OnClientCloseAsync(client, CancellationToken.None); } catch { }
            if (notify)
            {
                var remaining = pion.ClientsInRoom(client.RoomId).Select(c => c.UserId).ToArray();
                foreach (var other in pion.ClientsInRoom(client.RoomId))
                {
                    if (other.UserId == client.UserId || SessionByPion(other) is not { } target) continue;
                    await Notify(target, 13, new { user_id = client.UserId }, CancellationToken.None);
                    await Notify(target, 11, new { user_ids = remaining }, CancellationToken.None);
                }
            }
        }
        else peer?.Dispose();
        await voiceDave.Leave(socket);
        if (notify && partner is { } mateSession) await Notify(mateSession, 13, new { user_id = socket.UserId.ToString() }, CancellationToken.None);
        foreach (var cleanup in cleanups)
            try { await cleanup(); }
            catch (Exception e) { Console.Error.WriteLine("[WebRTC] session cleanup failed: " + e.Message); }
    }

    /// <summary>Port of VoiceSessions.onSocketClosed: a non-final close keeps the session in the
    /// registry for RESUME_WINDOW, re-checking validity every second, then ends it.</summary>
    private void OnSocketClosed(VoiceSession socket, int code)
    {
        if (socket.ResumedBy is not null || socket.SessionEnded) return;
        if (FinalCloseCodes.Contains(code)) { _ = EndSession(socket, true); return; }
        socket.ResumeDeadline = DateTime.UtcNow.AddMilliseconds(ResumeWindowMs);
        _ = ResumeWatch(socket, FirstValidityCheckMs);
    }

    private async Task ResumeWatch(VoiceSession socket, int firstDelay)
    {
        try { await Task.Delay(firstDelay); } catch { return; }
        while (!socket.SessionEnded && socket.ResumedBy is null && DateTime.UtcNow <= socket.ResumeDeadline)
        {
            bool valid;
            try { valid = await SessionIsValid(socket, CancellationToken.None); }
            catch (Exception e) { Console.Error.WriteLine("[WebRTC] resume validity check failed: " + e.Message); valid = false; }
            if (!valid) break;
            try { await Task.Delay(ValidityCheckIntervalMs); } catch { return; }
        }
        if (!socket.SessionEnded && socket.ResumedBy is null) await EndSession(socket, true);
    }

    /// <summary>Port of VoiceSessions.resume. Copies SESSION_FIELDS onto the new socket, repoints the
    /// DAVE binding, closes the old socket with 4000 and answers RESUMED. Returns null when the
    /// previous session is not resumable; otherwise the number of messages replayed after seqAck.</summary>
    private async Task<int?> ResumeSession(VoiceSession socket, VoiceSession previous, int seqAck)
    {
        if (previous.SessionEnded || previous.ResumedBy is not null) return null;
        previous.ResumedBy = socket;
        socket.UserId = previous.UserId; socket.SessionId = previous.SessionId; socket.Type = previous.Type;
        socket.ServerId = previous.ServerId; socket.Token = previous.Token; socket.ChannelId = previous.ChannelId;
        socket.PionClient = previous.PionClient; socket.TwoPeer = previous.TwoPeer;
        socket.MaxDaveVersion = previous.MaxDaveVersion; socket.DaveVersion = previous.DaveVersion;
        if (socket.PionClient is { } resumed) resumed.Encrypted = socket.DaveVersion > 0;
        socket.VoiceSequence = previous.VoiceSequence;
        socket.SentMessages = previous.SentMessages; socket.SessionCleanups = previous.SessionCleanups;
        socket.LastActivity = previous.LastActivity; socket.Speaking = previous.Speaking;
        socket.Moderation = previous.Moderation; socket.Version = previous.Version;
        socket.VoiceProtocol = previous.VoiceProtocol; socket.VideoStream = previous.VideoStream;
        socket.IncomingSsrc = previous.IncomingSsrc; socket.Selected = previous.Selected;
        resumeIndex[SessionKey(socket.ServerId, socket.SessionId)] = socket;
        lock (roomLock) usersByUser[socket.UserId] = socket;
        // Upstream closes `previous` when its socket is still open (readyState === 1). Do not use
        // LiveSocket here: ResumedBy already points at the new session, so that walk closes the
        // connection that is trying to resume.
        if (previous.Socket is { Open: true } old && !ReferenceEquals(old, socket.Socket)) await Close(old.Ws, 4000, "Session resumed elsewhere");
        voiceDave.Rebind(previous, socket);
        await Send(socket, 9, null!, CancellationToken.None); // RESUMED d is null (upstream Send RESUMED)
        return await Replay(socket, seqAck);
    }

    /// <summary>Replays what the client has not acknowledged: `(seq - seqAck) &amp; 0xffff` strictly ahead
    /// and below 0x8000; a negative seqAck replays everything (VoiceSessions.resume).</summary>
    private async Task<int> Replay(VoiceSession socket, int seqAck)
    {
        if (socket.Version < 8) return 0;
        int replayed = 0;
        foreach (var (seq, data) in socket.SentMessages)
        {
            int ahead = (seq - seqAck) & 0xffff;
            if (seqAck >= 0 && (ahead == 0 || ahead >= 0x8000)) continue;
            // Remembered frames keep their original stamp; a binary frame starts with the 2-byte sequence
            // (not '{'), which is how Send.ts distinguishes the two on replay.
            if (socket.LiveSocket is { } live) await WriteFrame(live, data, data.Length > 0 && data[0] != (byte)'{', CancellationToken.None);
            replayed++;
        }
        return replayed;
    }

    // ---- Send.ts ----------------------------------------------------------------------------------------

    /// <summary>Serialises <c>{"op":N,"d":...}</c> to the session's live socket, stamping and remembering a
    /// sequence number for v &gt;= 8 unless the opcode is unsequenced (Send.ts sendJson).</summary>
    private async Task Send(VoiceSession target, int op, object d, CancellationToken ct)
    {
        var socket = target.LiveSocket;
        if (socket is null) return;
        string json = JsonSerializer.Serialize(new { op, d });
        byte[] frame = System.Text.Encoding.UTF8.GetBytes(json);
        if (target.Version >= 8 && !Unsequenced.Contains(op))
        {
            int seq = Remember(target);
            frame = System.Text.Encoding.UTF8.GetBytes(json[..^1] + ",\"seq\":" + seq + "}");
            Remember(target, seq, frame);
        }
        await WriteFrame(socket, frame, false, ct);
    }

    private async Task Notify(VoiceSession target, int op, object d, CancellationToken ct)
    {
        try { await Send(target, op, d, ct); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        { if (target.LiveSocket is { } s) s.Ws.Abort(); }
    }

    /// <summary>Send.ts nextSequence: one increment per sent message.</summary>
    private static int Remember(VoiceSession s) => s.VoiceSequence = (s.VoiceSequence + 1) & 0xffff;

    /// <summary>Send.ts remember: keep the frame for replay, capped at REPLAY_BUFFER_SIZE.</summary>
    private static void Remember(VoiceSession s, int seq, byte[] frame)
    {
        s.SentMessages.Add((seq, frame));
        if (s.SentMessages.Count > VoiceSession.ReplayBufferSize) s.SentMessages.RemoveAt(0);
    }

    /// <summary>SendBinary. v &lt; 8 frames are <c>[op][payload]</c> (unsequenced); v &gt;= 8 frames are
    /// <c>[seq:u16be][op:u8][payload]</c>, stamped and remembered for replay.</summary>
    private async Task SendBinary(VoiceSession target, int op, byte[] payload, CancellationToken ct)
    {
        var socket = target.LiveSocket;
        if (socket is null) return;
        byte[] frame;
        if (target.Version < 8) { frame = new byte[payload.Length + 1]; frame[0] = (byte)op; payload.CopyTo(frame, 1); }
        else
        {
            int seq = Remember(target);
            frame = new byte[payload.Length + 3];
            frame[0] = (byte)(seq >> 8); frame[1] = (byte)seq; frame[2] = (byte)op;
            payload.CopyTo(frame, 3);
            Remember(target, seq, frame);
        }
        await WriteFrame(socket, frame, true, ct);
    }

    private static async Task WriteFrame(VoiceSocket socket, byte[] frame, bool binary, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        await socket.Writer.WaitAsync(limit.Token);
        try { await socket.Ws.SendAsync(frame, binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, limit.Token); }
        finally { socket.Writer.Release(); }
    }
}
