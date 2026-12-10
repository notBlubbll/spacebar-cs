// SPDX-License-Identifier: AGPL-3.0-or-later
// Native port of @spacebarchat/pion-webrtc (f5ec90bd9a16e324fb910605e0864f639d9f82ad):
// pion-signaling/src/{PionSignalingDelegate,PionWebRtcClient,VoiceRoom}.ts. This is the
// SignalingDelegate for the *operator-run* Go SFU (pion-sfu/*.go); it replaces only that
// delegate. It performs no authentication itself: callers must authenticate the user,
// session and room (guild/DM voice ticket or Go Live stream ticket) exactly as the existing
// two-party path in Media/VoiceEndpoint.cs does, and pass only that already-authorized
// (roomId, userId, type) triple in. See README.md for the exact registration hook.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Spacebar.Server.Pion;

public enum PionRoomType { GuildVoice, DmVoice, Stream }
public enum PionTrackType { Audio, Video }

public sealed record PionCodec(string Name, int PayloadType, int? RtxPayloadType = null);

public sealed record PionSsrcs(uint? Audio = null, uint? Video = null, uint? Rtx = null);

/// <summary>Port of VoiceModeration (webrtc/util/WebRtcWebSocket.ts): what the SFU enforces for one
/// participant. Sent as the IPC <c>moderate</c> message (blockAudio, blockVideo, deaf).</summary>
public sealed record PionModeration(bool BlockAudio, bool BlockVideo, bool Deaf);

/// <summary>Native (UDP) payload types negotiated at SELECT_PROTOCOL; the Go SFU falls back to its
/// own defaults where a value is null (native.go payloadTypeOr).</summary>
public sealed record PionNativePayloadTypes(int? Audio, int? Video, int? Rtx);

/// <summary>Port of spacebar-webrtc-types VideoStream: the publisher's active video layer, relayed to
/// subscribers inside the VIDEO (12) announcement.</summary>
public sealed record PionVideoStream(string? Rid, int? Quality, int? MaxBitrate, int? MaxFramerate, object? MaxResolution);

/// <summary>Port of PionWebRtcClient.ts. One per joined participant (a user may hold several
/// simultaneously only for <see cref="PionRoomType.Stream"/> rooms, matching upstream).</summary>
public sealed class PionClient(string uniqueId, string userId, string roomId, PionRoomType type)
{
    public string UniqueId { get; } = uniqueId;
    public string UserId { get; } = userId;
    public string RoomId { get; } = roomId;
    public PionRoomType Type { get; } = type;
    public volatile bool WebrtcConnected;
    public bool Stopped;
    /// <summary>The stream description the publisher last announced (Video.ts sets it before publishing).</summary>
    public PionVideoStream? VideoStream;
    /// <summary>SSRCs this peer *receives from* its own client (upstream getIncomingStreamSSRCs).</summary>
    public PionSsrcs Incoming { get; internal set; } = new();
    /// <summary>DAVE/E2EE negotiated for this voice session (dave_protocol_version &gt; 0). The
    /// SFU then treats this peer's RTP payloads as opaque: no keyframe sniffing or cache, but
    /// RTX/NACK and simulcast layer selection still apply.</summary>
    public bool Encrypted { get; set; }
    internal readonly Dictionary<string, PionSsrcs> Outgoing = []; // keyed by the other participant's userId
    private TaskCompletionSource? connected;

    /// <summary>The server-generated audio ssrc handed out at READY; native (UDP) clients send on it.</summary>
    public uint IncomingSsrc => Incoming.Audio ?? 0;

    /// <summary>Port of getOutgoingStreamSSRCsForUser: what this peer is sent for another user's tracks.</summary>
    public PionSsrcs OutgoingSsrcs(string userId) { lock (Outgoing) return Outgoing.GetValueOrDefault(userId, new PionSsrcs()); }

    internal Task WhenConnectedAsync()
    {
        lock (this)
        {
            if (WebrtcConnected) return Task.CompletedTask;
            return (connected ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal void MarkConnected()
    {
        lock (this) { WebrtcConnected = true; connected?.TrySetResult(); }
    }
}

internal sealed class PionRoom(string id, PionRoomType type)
{
    internal string Id { get; } = id;
    internal PionRoomType Type { get; } = type;
    internal readonly Dictionary<string, PionClient> ByUser = []; // userId -> client; one per user except Stream rooms' separate room instances
}

public sealed class PionSignalingAdapter : IAsyncDisposable
{
    private readonly PionIpcClient ipc;
    private readonly PionLogger log;
    private readonly string publicIp;
    private readonly int port;
    private readonly TimeSpan requestTimeout;
    private readonly Lock gate = new();
    private readonly Dictionary<string, PionRoom> rooms = []; // roomId -> room
    private readonly Dictionary<string, PionClient> byUniqueId = []; // uniqueId -> client, across all rooms

    public PionSignalingAdapter(PionIpcClient ipc, string publicIp, int port, PionLogger? log = null, TimeSpan? requestTimeout = null)
    {
        this.ipc = ipc;
        this.publicIp = publicIp;
        this.port = port;
        this.log = log ?? PionLog.None;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
        ipc.ClientConnected += OnIpcClientConnected;
    }

    private void OnIpcClientConnected(string uniqueId)
    {
        PionClient? client;
        lock (gate) byUniqueId.TryGetValue(uniqueId, out client);
        client?.MarkConnected();
    }

    /// <summary>Port of <c>join()</c>. Disconnects any prior guild-voice/dm-voice session for
    /// this user before creating the new one, exactly like upstream (a user may be in many
    /// simultaneous <see cref="PionRoomType.Stream"/> rooms, but only one live voice room).</summary>
    public async Task<PionClient> JoinAsync(string roomId, string userId, PionRoomType type, CancellationToken ct)
    {
        using var connectWait = new CancellationTokenSource(requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, connectWait.Token);
        try { await ipc.WaitConnectedAsync(linked.Token); }
        catch (OperationCanceledException) when (connectWait.IsCancellationRequested)
        { throw new PionIpcDisconnectedException(); }
        PionClient? toDisconnect = null;
        PionClient client;
        lock (gate)
        {
            if (type != PionRoomType.Stream)
                foreach (var room in rooms.Values)
                    if (room.Type is PionRoomType.GuildVoice or PionRoomType.DmVoice && room.ByUser.TryGetValue(userId, out var existing))
                    { toDisconnect = existing; break; }

            if (!rooms.TryGetValue(roomId, out var target)) rooms[roomId] = target = new PionRoom(roomId, type);
            client = new PionClient(Guid.NewGuid().ToString("N"), userId, roomId, type);
            target.ByUser[userId] = client;
            byUniqueId[client.UniqueId] = client;
        }
        if (toDisconnect is not null)
        {
            log(PionLogLevel.Information, $"Pion: user {userId} already connected elsewhere; disconnecting prior session");
            await OnClientCloseAsync(toDisconnect, ct);
        }
        // Awaited (unlike upstream's fire-and-forget `ipc.send`) so join failures surface to the
        // caller instead of silently leaving a phantom room entry; see README "porting notes".
        await ipc.RequestAsync(new() { Type = "join", ClientId = client.UniqueId }, requestTimeout, ct);
        return client;
    }

    /// <summary>Port of <c>onClientClose</c> + <c>VoiceRoom.onClientLeave</c>.</summary>
    public async Task OnClientCloseAsync(PionClient client, CancellationToken ct)
    {
        lock (gate)
        {
            if (client.Stopped) return;
            client.Stopped = true;
            if (rooms.TryGetValue(client.RoomId, out var room))
            {
                foreach (var other in room.ByUser.Values) other.Outgoing.Remove(client.UserId);
                room.ByUser.Remove(client.UserId);
                if (room.ByUser.Count == 0) rooms.Remove(client.RoomId);
            }
            byUniqueId.Remove(client.UniqueId);
        }
        try { await ipc.SendAsync(new() { Type = "leave", ClientId = client.UniqueId }, ct); }
        catch (PionIpcDisconnectedException) { /* the SFU already dropped this peer with it */ }
    }

    public IReadOnlyCollection<PionClient> ClientsInRoom(string roomId)
    {
        lock (gate) return rooms.TryGetValue(roomId, out var room) ? room.ByUser.Values.ToArray() : [];
    }

    /// <summary>Port of <c>publishTrack</c>. Audio carries only the ssrc; video carries the media and
    /// retransmission ssrcs so the Go SFU's native transport can demultiplex them (ipc.go SignalMessage).</summary>
    public async Task PublishTrackAsync(PionClient client, PionTrackType type, PionSsrcs ssrcs, CancellationToken ct)
    {
        client.Incoming = type == PionTrackType.Audio
            ? client.Incoming with { Audio = ssrcs.Audio }
            : ssrcs with { Audio = client.Incoming.Audio };
        await ipc.SendAsync(new()
        {
            Type = "publish", ClientId = client.UniqueId, TrackType = Wire(type),
            Ssrc = type == PionTrackType.Video ? ssrcs.Video : null, RtxSsrc = type == PionTrackType.Video ? ssrcs.Rtx : null,
            Encrypted = client.Encrypted ? true : null,
        }, ct);
    }

    /// <summary>Port of <c>moderate</c>: server mute / stage suppression blocks the publisher's audio and
    /// video inside the SFU, server deafen stops audio reaching that subscriber (peer.go moderate).</summary>
    public async Task ModerateAsync(PionClient client, PionModeration moderation, CancellationToken ct) =>
        await ipc.SendAsync(new()
        {
            Type = "moderate", ClientId = client.UniqueId, BlockAudio = moderation.BlockAudio, BlockVideo = moderation.BlockVideo, Deaf = moderation.Deaf,
        }, ct);

    /// <summary>Port of <c>useNativeTransport</c>: switch this peer from WebRTC to native UDP voice with
    /// a fresh secret key and the given encryption mode (main.go handleNative). Awaited, as upstream awaits it.</summary>
    public async Task<byte[]> UseNativeTransportAsync(PionClient client, uint ssrc, string mode, PionNativePayloadTypes payloadTypes, CancellationToken ct)
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await ipc.RequestAsync(new()
        {
            Type = "native", ClientId = client.UniqueId, Ssrc = ssrc, Mode = mode, Key = Convert.ToBase64String(key),
            AudioPayloadType = payloadTypes.Audio, VideoPayloadType = payloadTypes.Video, RtxPayloadType = payloadTypes.Rtx,
            Encrypted = client.Encrypted ? true : null,
        }, requestTimeout, ct);
                return key;
    }

    /// <summary>Port of <c>requestKeyframe</c>: a PLI to the publisher, only while it is publishing video.
    /// The Go side rate-limits these to one per 500 ms (recovery.go requestKeyframe).</summary>
    public async Task RequestKeyframeAsync(PionClient publisher, CancellationToken ct)
    {
        if (!IsProducing(publisher, PionTrackType.Video)) return;
        try { await ipc.SendAsync(new() { Type = "keyframe", ClientId = publisher.UniqueId }, ct); }
        catch (PionIpcDisconnectedException) { }
    }

    public async Task StopPublishingTrackAsync(PionClient client, PionTrackType type, CancellationToken ct)
    {
        client.Incoming = type == PionTrackType.Audio ? client.Incoming with { Audio = null } : client.Incoming with { Video = null, Rtx = null };
        await ipc.SendAsync(new() { Type = "stop-publish", ClientId = client.UniqueId, TrackType = Wire(type) }, ct);
    }

    public bool IsProducing(PionClient client, PionTrackType type) => type == PionTrackType.Audio ? client.Incoming.Audio is not null : client.Incoming.Video is not null;
    public bool IsSubscribed(PionClient subscriber, string publisherUserId, PionTrackType type)
    {
        lock (gate)
        {
            if (!subscriber.Outgoing.TryGetValue(publisherUserId, out var s)) return false;
            return type == PionTrackType.Audio ? s.Audio is not null : s.Video is not null;
        }
    }

    /// <summary>Port of <c>subscribeToTrack</c>. Returns null exactly where upstream logs and
    /// returns without throwing: an unknown publisher, or a Go-side subscribe failure.</summary>
    public async Task<uint?> SubscribeToTrackAsync(PionClient subscriber, string publisherUserId, PionTrackType type, CancellationToken ct)
    {
        PionClient? publisher;
        lock (gate)
        {
            rooms.TryGetValue(subscriber.RoomId, out var room);
            publisher = room?.ByUser.GetValueOrDefault(publisherUserId);
        }
        if (publisher is null)
        {
            log(PionLogLevel.Information, $"Pion: cannot subscribe, user {publisherUserId} not found in the current voice room");
            return null;
        }
        PionIpcPayload result;
        try { result = await ipc.RequestAsync(new() { Type = "subscribe", ClientId = subscriber.UniqueId, PublisherId = publisher.UniqueId, TrackType = Wire(type), Encrypted = publisher.Encrypted ? true : null }, requestTimeout, ct); }
        catch (Exception e) when (e is PionIpcRemoteException or TimeoutException)
        {
            log(PionLogLevel.Warning, $"Pion: unable to subscribe {subscriber.UserId} to {publisherUserId}/{type}", e);
            return null;
        }
        uint? ssrc = result.Ssrc;
        if (ssrc is null or 0)
        {
            // PionMediaServer.ts: when the SFU subscribed before the publisher's first packet it
            // reports no ssrc; fall back to the ssrc the publisher declared at READY.
            ssrc = type == PionTrackType.Audio ? publisher.Incoming.Audio : publisher.Incoming.Video;
            if (ssrc is null or 0) { log(PionLogLevel.Information, "Pion: unable to subscribe"); return null; }
        }
        lock (gate)
        {
            var current = subscriber.Outgoing.GetValueOrDefault(publisherUserId, new PionSsrcs());
            // Upstream: video's rtx is the ssrc + 1 as seen by this subscriber.
            subscriber.Outgoing[publisherUserId] = type == PionTrackType.Audio
                ? current with { Audio = ssrc }
                : current with { Video = ssrc, Rtx = (ssrc.Value + 1) & 0xffff_ffffu };
        }
        if (type == PionTrackType.Video)
        {
            // PionMediaServer.ts:116: ask the publisher for keyframes shortly after subscribing, since a
            // screenshare encoder may not send another for a long time.
            _ = KeyframeAfter(publisher, TimeSpan.FromMilliseconds(250));
            _ = KeyframeAfter(publisher, TimeSpan.FromMilliseconds(1000));
        }
        return ssrc;
    }

    private async Task KeyframeAfter(PionClient publisher, TimeSpan delay)
    {
        try { await Task.Delay(delay); } catch { return; }
        await RequestKeyframeAsync(publisher, CancellationToken.None);
    }

    /// <summary>Port of <c>unSubscribeFromTrack</c>. Note upstream only calls the SFU when the
    /// publisher is still present; a vanished publisher just clears local bookkeeping.</summary>
    public async Task UnsubscribeFromTrackAsync(PionClient subscriber, string publisherUserId, PionTrackType type, CancellationToken ct)
    {
        PionClient? publisher;
        lock (gate)
        {
            if (subscriber.Outgoing.TryGetValue(publisherUserId, out var current))
                subscriber.Outgoing[publisherUserId] = type == PionTrackType.Audio ? current with { Audio = null } : current with { Video = null, Rtx = null };
            rooms.TryGetValue(subscriber.RoomId, out var room);
            publisher = room?.ByUser.GetValueOrDefault(publisherUserId);
        }
        if (publisher is null) { log(PionLogLevel.Information, $"Pion: cannot unsubscribe, user {publisherUserId} not found"); return; }
        await ipc.SendAsync(new() { Type = "unsubscribe", ClientId = subscriber.UniqueId, PublisherId = publisher.UniqueId, TrackType = Wire(type) }, ct);
    }

    private static string Wire(PionTrackType type) => type == PionTrackType.Audio ? "audio" : "video";

    /// <summary>First supported video codec in the answer's video m-line (VP8/VP9/H264), or
    /// null when the answer has no video rtpmap. rtx and other encodings are skipped.</summary>
    private static string? ParseVideoCodec(IReadOnlyList<string> sdpLines)
    {
        var inVideo = false;
        foreach (var line in sdpLines)
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                inVideo = line.StartsWith("m=video", StringComparison.Ordinal);
                continue;
            }
            if (!inVideo || !line.StartsWith("a=rtpmap:", StringComparison.Ordinal)) continue;
            var value = line["a=rtpmap:".Length..];
            var space = value.IndexOf(' ');
            if (space <= 0) continue;
            var encoding = value[(space + 1)..].Split('/')[0];
            if (encoding.Equals("H264", StringComparison.OrdinalIgnoreCase)) return "H264";
            if (encoding.Equals("VP8", StringComparison.OrdinalIgnoreCase)) return "VP8";
            if (encoding.Equals("VP9", StringComparison.OrdinalIgnoreCase)) return "VP9";
        }
        return null;
    }

    // ---- SDP relay (port of PionSignalingDelegate.onOffer) -----------------------------------
    // The Node/C# adapter never terminates DTLS/SRTP. The real participant's own ICE
    // ufrag/pwd/DTLS fingerprint are forwarded to the Go SFU unchanged; the SFU's own ICE/DTLS
    // material comes back to that same participant. Media and keys never pass through this process.
    private static readonly Regex ExtMap = new(@"^a=extmap:(\d+)\s+(\S+)", RegexOptions.Compiled | RegexOptions.Multiline);

    public async Task<(string Sdp, string SelectedVideoCodec)> OnOfferAsync(PionClient client, string sdpOffer, IReadOnlyList<PionCodec> codecs, CancellationToken ct)
    {
        bool roomExists;
        lock (gate) roomExists = rooms.ContainsKey(client.RoomId);
        if (!roomExists) throw new InvalidOperationException("Pion: client sent an offer but has not authenticated.");

        if (sdpOffer.Length > 65536 || sdpOffer.Contains('\0')) throw new FormatException("Offer too large.");
        string Field(string name, string pattern, string? fallback = null)
        {
            var lines = sdpOffer.Replace("\r\n", "\n").Split('\n');
            var values = lines.Where(l => l.StartsWith(name, StringComparison.Ordinal)).Select(l => l[name.Length..]).Distinct().ToArray();
            if (values.Length == 0 && fallback is not null) return fallback;
            if (values.Length == 0 || !Regex.IsMatch(values[0], "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant))
                throw new FormatException($"Invalid or missing {name} in offer.");
            return values[0];
        }
        string ufrag = Field("a=ice-ufrag:", "[A-Za-z0-9+/]{4,256}");
        string pwd = Field("a=ice-pwd:", "[A-Za-z0-9+/]{22,256}");
        string fingerprint = sdpOffer.Replace("\r\n", "\n").Split('\n')
            .Where(l => l.StartsWith("a=fingerprint:sha-256 ", StringComparison.Ordinal)).Select(l => l[14..]).Distinct().FirstOrDefault()
            ?? throw new FormatException("Missing a sha-256 a=fingerprint in offer.");
        string role = Field("a=setup:", "active|passive|actpass", "actpass");
        if (role == "actpass") role = "active"; // we offer; force the SFU to answer passive, matching upstream's literal :actpass -> :active rewrite.

        var firstMediaStart = sdpOffer.IndexOf("m=", StringComparison.Ordinal);
        var extentFirstMedia = firstMediaStart < 0 ? sdpOffer :
            sdpOffer[firstMediaStart..(sdpOffer.IndexOf("\nm=", firstMediaStart + 1, StringComparison.Ordinal) is var next && next >= 0 ? next : sdpOffer.Length)];
        var extensions = ExtMap.Matches(extentFirstMedia).Select(m => (Id: int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Uri: m.Groups[2].Value))
            .ToDictionary(x => x.Uri, x => x.Id);

        bool isChromium = codecs.FirstOrDefault(c => string.Equals(c.Name, "opus", StringComparison.OrdinalIgnoreCase))?.PayloadType == 111;
        int opusPt = codecs.FirstOrDefault(c => string.Equals(c.Name, "opus", StringComparison.OrdinalIgnoreCase))?.PayloadType ?? 111;
        int h264Pt = codecs.FirstOrDefault(c => string.Equals(c.Name, "H264", StringComparison.OrdinalIgnoreCase))?.PayloadType ?? 102;
        int rtxPt = codecs.FirstOrDefault(c => string.Equals(c.Name, "H264", StringComparison.OrdinalIgnoreCase))?.RtxPayloadType ?? 103;
        if (opusPt is < 96 or > 127 || h264Pt is < 96 or > 127 || rtxPt is < 96 or > 127 || h264Pt == rtxPt) throw new FormatException("Invalid negotiated payload type.");

        const string AudioLevel = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";
        const string Twcc = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";
        const string AbsSendTime = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";
        const string Toffset = "urn:ietf:params:rtp-hdrext:toffset";
        const string PlayoutDelay = "http://www.webrtc.org/experiments/rtp-hdrext/playout-delay";
        const string VideoOrientation = "urn:3gpp:video-orientation";

        var sb = new StringBuilder();
        void Line(string text) => sb.Append(text).Append("\r\n");
        void Ext(string uri) { if (extensions.TryGetValue(uri, out int id)) Line($"a=extmap:{id} {uri}"); }

        Line("v=0");
        Line($"o=- {DateTimeOffset.UtcNow.ToUnixTimeSeconds()} 1 IN IP4 0.0.0.0");
        Line("s=-"); Line("t=0 0"); Line("a=group:BUNDLE 0 1");
        Line($"a=ice-ufrag:{ufrag}"); Line($"a=ice-pwd:{pwd}"); Line($"a=fingerprint:{fingerprint}"); Line($"a=setup:{role}");

        Line($"m=audio 9 UDP/TLS/RTP/SAVPF {opusPt}");
        Line("c=IN IP4 0.0.0.0"); Line("a=mid:0"); Line("a=sendrecv"); Line("a=rtcp-mux");
        Ext(AudioLevel); if (isChromium) Ext(Twcc);
        Line($"a=rtpmap:{opusPt} opus/48000/2"); Line($"a=fmtp:{opusPt} minptime=10;usedtx=1;useinbandfec=1");

        Line($"m=video 9 UDP/TLS/RTP/SAVPF {h264Pt} {rtxPt}");
        Line("c=IN IP4 0.0.0.0"); Line("a=mid:1"); Line("a=sendrecv"); Line("a=rtcp-mux");
        Ext(AbsSendTime); Ext(Toffset); Ext(PlayoutDelay); Ext(Twcc); if (isChromium) Ext(VideoOrientation);
        Line($"a=rtpmap:{h264Pt} H264/90000"); Line($"a=fmtp:{h264Pt} level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f;x-google-max-bitrate=2500");
        Line($"a=rtpmap:{rtxPt} rtx/90000"); Line($"a=fmtp:{rtxPt} apt={h264Pt}");

        var response = await ipc.RequestAsync(new() { Type = "offer", ClientId = client.UniqueId, Sdp = sb.ToString() }, requestTimeout, ct);
        var answer = response.Sdp ?? throw new PionIpcRemoteException("Pion SFU returned no answer SDP.");
        var answerLines = answer.Replace("\r\n", "\n").Split('\n');
        var answerFingerprint = answerLines.First(l => l.StartsWith("a=fingerprint:", StringComparison.Ordinal))[14..];
        var answerUfrag = answerLines.First(l => l.StartsWith("a=ice-ufrag:", StringComparison.Ordinal))[12..];
        var answerPwd = answerLines.First(l => l.StartsWith("a=ice-pwd:", StringComparison.Ordinal))[10..];
        // The DTLS role is part of the answer contract: the Go SFU answers with a=setup:active,
        // so a client that assumes passive would also become the DTLS client and the handshake
        // fails with UnexpectedMessage. Keep the SFU's chosen role in the compact answer.
        var answerSetup = answerLines.FirstOrDefault(l => l.StartsWith("a=setup:", StringComparison.Ordinal))?[8..];
        // Verified against the real, unmodified pion-sfu/main.go (ICE-lite + a single custom
        // UDP mux, no SetNAT1To1IPs): its SDP answers carry zero "a=candidate" lines even once
        // gathering is complete ("a=end-of-candidates" only). Upstream's literal
        // `answerSdp.candidates[0]` would be undefined in this exact configuration — a latent
        // bug in the pinned TS, not something to port faithfully. The real reachable address
        // *is* known regardless: it is exactly the operator's configured publicIp/port, the
        // single bound mux every peer connection shares. Prefer a real emitted candidate's
        // fields when present (a future/differently configured SFU build may emit one) and
        // fall back to a synthesized host candidate at that known address otherwise.
        var candidateLine = answerLines.FirstOrDefault(l => l.StartsWith("a=candidate:", StringComparison.Ordinal));
        string candidate;
        var answerPort = port;
        if (candidateLine is not null)
        {
            var parts = candidateLine[12..].Split(' ');
            candidate = $"{parts[0]} {parts[1]} {parts[2]} {parts[3]} {parts[4]} {parts[5]} typ host";
            // The SFU's real per-peer port is on the candidate; use it for the compact
            // answer's m-line and rtcp attribute. The Go ICE-lite answer has no candidate,
            // so it keeps the configured port (unchanged Pion behavior).
            if (int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) && parsedPort is >= 1 and <= 65535)
                answerPort = parsedPort;
        }
        else
        {
            log(PionLogLevel.Information, "Pion SFU answer had no a=candidate line (expected for the pinned ICE-lite configuration); synthesizing one from the configured public endpoint.");
            candidate = $"{Convert.ToHexStringLower(BitConverter.GetBytes(client.UniqueId.GetHashCode()))[..8]} 1 udp 2130706431 {publicIp} {port} typ host";
        }

        // The media worker may report the selected codec explicitly; otherwise read it from
        // the answer's video a=rtpmap. Fall back to H264, the only video codec the adapter's
        // offer negotiates today.
        var selectedVideoCodec = response.VideoCodec ?? response.VideoCodecSnake ?? ParseVideoCodec(answerLines) ?? "H264";

        // Matches PionSignalingDelegate.onOffer's compact answer template exactly (upstream
        // returns this same compact fragment regardless of whether the offer was compact or
        // a full v=0 SDP; see README "porting notes").
        var compact = $"m=audio {answerPort} ICE/SDP\n" +
            $"a=fingerprint:{answerFingerprint}\n" +
            $"c=IN IP4 {publicIp}\n" +
            $"a=rtcp:{answerPort}\n" +
            $"a=ice-ufrag:{answerUfrag}\n" +
            $"a=ice-pwd:{answerPwd}\n" +
            $"a=fingerprint:{answerFingerprint}\n" +
            (answerSetup is null ? "" : $"a=setup:{answerSetup}\n") +
            $"a=candidate:{candidate}\n";
        return (compact, selectedVideoCodec);
    }

    public async ValueTask DisposeAsync()
    {
        ipc.ClientConnected -= OnIpcClientConnected;
        List<PionClient> all;
        lock (gate) { all = byUniqueId.Values.ToList(); rooms.Clear(); byUniqueId.Clear(); }
        foreach (var client in all) client.Stopped = true;
        await Task.CompletedTask;
    }
}
