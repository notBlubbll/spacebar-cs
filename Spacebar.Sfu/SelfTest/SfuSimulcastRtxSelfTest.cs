// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Deterministic simulcast/RID and RTX checks with no network: three layers of one video
/// track flow through SfuTrack.WriteRtp -> SfuRtpForwarder -> SfuSubscription, with the
/// SIPSorcery send replaced by a capturing sink. Covers layer selection, layer switching,
/// the per-layer keyframe cache for a late subscriber, and RFC 4588 RTX on NACK.
/// </summary>
public static class SfuSimulcastRtxSelfTest
{
    private sealed record Captured(SfuSubscription Subscription, RTPPacket Packet);

    public static async Task RunAsync()
    {
        var options = new SfuOptions { Log = message => Console.WriteLine("[simulcast-test] " + message) };
        var forwarder = new SfuRtpForwarder();
        var rtcp = new SfuRtcpHandler(options);
        var publisher = new SfuPeer("pub", "pub", "room", SfuRoomType.GuildVoice) { MidExtensionId = 1, RidExtensionId = 4 };
        var subscriber = new SfuPeer("sub", "sub", "room", SfuRoomType.GuildVoice)
        {
            MidExtensionId = 2,
            RidExtensionId = 5,
            VideoPayloadType = 103,
            RtxPayloadType = 104,
            RtxSsrc = 0x5555,
        };
        // Fake egress stream: its LocalTrack.Ssrc (0x9999) is the SFU-advertised SSRC, which
        // intentionally differs from every publisher SSRC. FanOut must register the publisher
        // SSRCs in its SdpSsrc so SIPSorcery's GetMediaStream demux matches receiver NACKs.
        var egressTrack = new MediaStreamTrack(SDPMediaTypesEnum.video, false, [], MediaStreamStatusEnum.SendOnly) { Ssrc = 0x9999 };
        subscriber.VideoEgressStreams.Add(new MediaStream(new RtpSessionConfig(), 0)
        {
            MediaType = SDPMediaTypesEnum.video,
            LocalTrack = egressTrack,
        });

        var track = new SfuTrack(publisher, SfuTrackKind.Video, 0x1001)
        {
            Codec = "VP8",
            PayloadType = 103,
            RtxPayloadType = 104,
            Forward = forwarder.FanOut,
        };
        var low = track.GetOrAddLayer(0x1001, "low", 0);
        var mid = track.GetOrAddLayer(0x1002, "mid", 1);
        var high = track.GetOrAddLayer(0x1003, "high", 2);
        track.MarkMediaReady();
        publisher.PublishedTracks[SfuTrackKind.Video] = track;

        var captures = new List<Captured>();
        var captureGate = new object();
        SfuSubscription BindTo(SfuTrack target, string mid, int payloadType, int rtxPayloadType = 0)
        {
            var subscription = new SfuSubscription(subscriber, target, payloadType, rtxPayloadType)
            {
                StreamMid = mid,
                RtxSsrc = subscriber.RtxSsrc,
            };
            subscription.SendOverride = (s, packet, _) =>
            {
                lock (captureGate) captures.Add(new Captured(s, packet));
                return Task.CompletedTask;
            };
            subscription.Start();
            lock (target.Subscribers) target.Subscribers.Add(subscription);
            // Mirror the engine: peer-level RTCP routing looks the subscription up here.
            subscriber.Subscriptions[target.Id + ":" + mid] = subscription;
            return subscription;
        }
        SfuSubscription Bind(string mid, int payloadType, int rtxPayloadType = 0) =>
            BindTo(track, mid, payloadType, rtxPayloadType);

        var first = Bind("mid-sub", 103, 104);
        first.SelectLayer(high);

        WriteVideo(track, high, sequence: 30, timestamp: 3000, keyframe: true, tone: 3);
        WriteVideo(track, low, sequence: 10, timestamp: 1000, keyframe: true, tone: 1);
        WriteVideo(track, mid, sequence: 20, timestamp: 2000, keyframe: true, tone: 2);
        WriteVideo(track, high, sequence: 31, timestamp: 3120, keyframe: false, tone: 3);

        await WaitUntilAsync(() => CountFor(first, captures, captureGate) >= 2, "selected-layer packets fanned out");
        var firstPackets = Snapshot(captures, captureGate).Where(c => c.Subscription == first).ToList();
        Assert(firstPackets.All(c => c.Packet.Header.SyncSource == high.Ssrc),
            "subscriber receives only the selected (highest) layer");
        Assert(firstPackets.Select(c => c.Packet.Header.SyncSource).Distinct().Count() == 1,
            "no packet from another layer leaked through");
        Assert(egressTrack.Ssrc == 0x9999 && egressTrack.Ssrc != high.Ssrc,
            "egress advertised SSRC is the SFU's own, not the publisher's");
        Assert(egressTrack.IsSsrcMatch(high.Ssrc),
            "egress LocalTrack demux matches the preserved publisher SSRC (NACK routing fix)");
        Assert(!egressTrack.IsSsrcMatch(0xDEAD), "unknown SSRC is not registered for demux");

        // Switch down to mid; only mid packets should arrive afterwards.
        first.SelectLayer(mid);
        var beforeSwitch = CountFor(first, captures, captureGate);
        WriteVideo(track, high, sequence: 31, timestamp: 3100, keyframe: false, tone: 3);
        WriteVideo(track, mid, sequence: 21, timestamp: 2100, keyframe: false, tone: 2);
        await WaitUntilAsync(() => CountFor(first, captures, captureGate) > beforeSwitch, "packet after layer switch");
        await Task.Delay(100);
        var afterSwitch = Snapshot(captures, captureGate).Where(c => c.Subscription == first).Skip(beforeSwitch).ToList();
        Assert(afterSwitch.Count == 1 && afterSwitch[0].Packet.Header.SyncSource == mid.Ssrc,
            "layer switch forwards only the new layer");

        // Late subscriber: the mid keyframe was cached, so it starts with no new media.
        var late = Bind("mid-late", 103, 104);
        late.SelectLayer(mid);
        Assert(mid.TryGetKeyframe(out var cached) && cached.Count > 0, "keyframe cached per layer");
        late.EnqueueRange(cached);
        await WaitUntilAsync(() => CountFor(late, captures, captureGate) >= cached.Count,
            "late subscriber receives the cached keyframe immediately");
        Assert(Snapshot(captures, captureGate).Where(c => c.Subscription == late)
                .All(c => c.Packet.Header.SyncSource == mid.Ssrc),
            "cached keyframe belongs to the selected layer");

        // RTX: NACK sequence 20 (the mid keyframe) and inspect the wrapped retransmission.
        var beforeRtx = CountFor(late, captures, captureGate);
        rtcp.HandleNack(late, new RTCPFeedback(0, mid.Ssrc, RTCPFeedbackTypesEnum.NACK) { PID = 20 });
        await WaitUntilAsync(() => CountFor(late, captures, captureGate) > beforeRtx, "RTX retransmission delivered");
        var rtx = Snapshot(captures, captureGate).Where(c => c.Subscription == late).Last().Packet;
        Assert(rtx.Header.PayloadType == 104, "RTX packet uses the negotiated RTX payload type");
        Assert(rtx.Header.SyncSource == subscriber.RtxSsrc, "RTX packet uses the negotiated RTX SSRC");
        var rtxPayload = rtx.GetPayloadBytes();
        var osn = (ushort)((rtxPayload[0] << 8) | rtxPayload[1]);
        Assert(osn == 20, "RTX payload carries the original sequence number");
        Assert(rtxPayload.Skip(2).SequenceEqual(BuildVp8(keyframe: true, tone: 2, sequence: 20)),
            "RTX payload carries the original media payload");

        // Peer-level routing (the live aiortc path): a compound RTCP packet whose NACK
        // MediaSSRC is the preserved publisher SSRC must resolve through TrackResolver to
        // this peer's subscription and produce an RTX retransmission. This is the mapping
        // SIPSorcery's LocalTrack.Ssrc filter used to discard before OnRtcp ever ran.
        rtcp.TrackResolver = ssrc => ssrc is 0x1001 or 0x1002 or 0x1003 ? track : null;
        // Peer-level routing picks the peer's (single, per-track) subscription for the resolved
        // track; both bindings here subscribe the same track, so count either resend.
        var beforePeerNack = CountFor(first, captures, captureGate) + CountFor(late, captures, captureGate);
        var nackBytes = new RTCPFeedback(subscriber.RtxSsrc, mid.Ssrc, RTCPFeedbackTypesEnum.NACK, 20, 0).GetBytes();
        var compound = new RTCPCompoundPacket(nackBytes);
        Assert(compound.FeedbackMessages.Count == 1, "parsed compound carries the peer NACK feedback");
        rtcp.OnRtcp(subscriber, compound);
        await WaitUntilAsync(() => CountFor(first, captures, captureGate) + CountFor(late, captures, captureGate) > beforePeerNack,
            "peer-level NACK (MediaSSRC=publisher SSRC) retransmitted");
        var peerRtx = Snapshot(captures, captureGate).Where(c => c.Subscription == first || c.Subscription == late).Last().Packet;
        Assert(peerRtx.Header.PayloadType == 104, "peer-level NACK answered with the RTX payload type");
        var peerRtxPayload = peerRtx.GetPayloadBytes();
        Assert(((peerRtxPayload[0] << 8) | peerRtxPayload[1]) == 20,
            "peer-level NACK retransmission carries the original sequence number");

        // DAVE/E2EE: opaque payloads (codec-looking bytes + the 0xFAFA trailer) must never be
        // sniffed or cached, but every forwarded packet stays in the resend buffer and NACK
        // still produces RFC 4588 RTX with the payload byte-identical.
        var davePublisher = new SfuPeer("dave-pub", "dave-pub", "room", SfuRoomType.GuildVoice) { RidExtensionId = 6 };
        var daveTrack = new SfuTrack(davePublisher, SfuTrackKind.Video, 0x2001)
        {
            Codec = "VP8",
            PayloadType = 103,
            RtxPayloadType = 104,
            Encrypted = true,
            Forward = forwarder.FanOut,
        };
        var daveLow = daveTrack.GetOrAddLayer(0x2001, "low", 0);
        var daveHigh = daveTrack.GetOrAddLayer(0x2002, "high", 2);
        daveTrack.MarkMediaReady();
        davePublisher.PublishedTracks[SfuTrackKind.Video] = daveTrack;

        var daveSubscription = BindTo(daveTrack, "mid-dave", 103, 104);
        daveSubscription.SelectLayer(daveHigh);

        var pliCalls = 0;
        rtcp.FeedbackSender = (_, _) => Interlocked.Increment(ref pliCalls);

        // The first bytes are a valid VP8 keyframe header; the trailer makes it DAVE ciphertext.
        // A real libdave frame can be injected by the Python contract (SFU_DAVE_SAMPLE_FRAME) so the
        // opaque-forwarding and RTX assertions run on actual DAVE ciphertext, not a synthetic pattern.
        var injectedDaveFrame = Environment.GetEnvironmentVariable("SFU_DAVE_SAMPLE_FRAME");
        var opaque = string.IsNullOrEmpty(injectedDaveFrame)
            ? BuildDavePayload(keyframe: true, tone: 7, sequence: 40)
            : Convert.FromHexString(injectedDaveFrame);
        WriteVideo(daveTrack, daveHigh, sequence: 40, timestamp: 4000, payload: opaque);
        await WaitUntilAsync(() => CountFor(daveSubscription, captures, captureGate) >= 1,
            "encrypted packet forwarded");
        Assert(!daveHigh.TryGetKeyframe(out _), "encrypted layer caches no keyframe");
        rtcp.RequestKeyframe(daveTrack, daveHigh.Ssrc);
        Assert(pliCalls == 0, "no PLI is sent for an encrypted track");

        var beforeDaveRtx = CountFor(daveSubscription, captures, captureGate);
        rtcp.HandleNack(daveSubscription, new RTCPFeedback(0, daveHigh.Ssrc, RTCPFeedbackTypesEnum.NACK) { PID = 40 });
        await WaitUntilAsync(() => CountFor(daveSubscription, captures, captureGate) > beforeDaveRtx,
            "encrypted RTX retransmission delivered");
        var daveRtx = Snapshot(captures, captureGate).Where(c => c.Subscription == daveSubscription).Last().Packet;
        Assert(daveRtx.Header.PayloadType == 104, "encrypted RTX uses the negotiated RTX payload type");
        Assert(daveRtx.Header.SyncSource == subscriber.RtxSsrc, "encrypted RTX uses the negotiated RTX SSRC");
        var daveRtxPayload = daveRtx.GetPayloadBytes();
        var daveOsn = (ushort)((daveRtxPayload[0] << 8) | daveRtxPayload[1]);
        Assert(daveOsn == 40, "encrypted RTX carries the original sequence number");
        Assert(daveRtxPayload.Skip(2).SequenceEqual(opaque),
            "encrypted RTX payload is byte-identical, DAVE trailer included");

        // RID switching still works: only the newly selected layer is forwarded.
        daveSubscription.SelectLayer(daveLow);
        var beforeDaveSwitch = CountFor(daveSubscription, captures, captureGate);
        WriteVideo(daveTrack, daveHigh, sequence: 41, timestamp: 4120, payload: BuildDavePayload(false, 7, 41));
        WriteVideo(daveTrack, daveLow, sequence: 10, timestamp: 1000, payload: BuildDavePayload(true, 1, 10));
        await WaitUntilAsync(() => CountFor(daveSubscription, captures, captureGate) > beforeDaveSwitch,
            "encrypted packet after RID switch");
        await Task.Delay(100);
        var afterDaveSwitch = Snapshot(captures, captureGate).Where(c => c.Subscription == daveSubscription)
            .Skip(beforeDaveSwitch).ToList();
        Assert(afterDaveSwitch.Count == 1 && afterDaveSwitch[0].Packet.Header.SyncSource == daveLow.Ssrc,
            "encrypted RID switch forwards only the new layer");

        // SDP: parse a simulcast offer and post-process an answer with the receive-side lines.
        var info = SipsorceryMedia.ParseOffer(SimulcastOffer);
        Assert(info.RidExtensionId == 4, "offer RID extmap id parsed");
        Assert(info.RepairedRidExtensionId == 5, "offer repaired-RID extmap id parsed");
        Assert(info.SimulcastRids.SequenceEqual(["low", "mid", "high"]), "offer simulcast send rids parsed");
        Assert(info.SimSsrcs is { Count: 3 }, "offer SIM SSRC group parsed");
        Assert(info.RtxPayloadType == 104, "offer RTX payload type parsed");
        Assert(info.RidLimits is not null && info.RidLimits["low"] == new RidStreamLimits(320, 180, 15),
            "a=rid low restrictions parsed (maxwidth/maxheight/max-fps)");
        Assert(info.RidLimits is not null && info.RidLimits["high"] == new RidStreamLimits(1280, 720, 30),
            "a=rid high restrictions parsed (maxwidth/maxheight/max-fps)");
        Assert(info.VideoMaxFramerate == 30, "video fmtp max-framerate parsed");
        Assert(info.VideoMaxResolutionDescription == "1280x720", "video fmtp max-resolution parsed");
        Assert(info.VideoFmtpParameters is not null && info.VideoFmtpParameters["max-framerate"] == "30",
            "video fmtp parameter dictionary parsed");

        var answerPeer = new SfuPeer("answer", "answer", "room", SfuRoomType.GuildVoice)
        {
            RtxSsrc = 0x2222,
            VideoMasterTrack = new MediaStreamTrack(SDPMediaTypesEnum.video, false, [], MediaStreamStatusEnum.SendOnly) { Ssrc = 0x1111 },
        };
        var answer = SipsorceryMedia.PostProcessAnswer(AudioVideoAnswer, "127.0.0.1", info, answerPeer);
        Assert(answer.Contains("a=simulcast:recv low;mid;high", StringComparison.Ordinal), "answer has simulcast recv");
        Assert(answer.Contains("a=rid:low recv", StringComparison.Ordinal), "answer has rid recv");
        Assert(answer.Contains("a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id", StringComparison.Ordinal), "answer has RID extmap");
        Assert(answer.Contains("a=ssrc-group:SIM 111 222 333", StringComparison.Ordinal), "answer has SIM group");
        Assert(answer.Contains("a=rtpmap:104 rtx/90000", StringComparison.Ordinal), "answer negotiates RTX");
        Assert(answer.Contains("a=fmtp:104 apt=103", StringComparison.Ordinal), "answer maps RTX to the media PT");
        Assert(answer.Contains("a=ssrc-group:FID 4369 8738", StringComparison.Ordinal), "answer has FID group");

        foreach (var subscription in new[] { first, late, daveSubscription }) subscription.Dispose();
        Console.WriteLine("  ok: simulcast layer selection, switch, keyframe cache, RTX and DAVE-opaque RTX");
    }

    private static void WriteVideo(SfuTrack track, SfuLayer layer, ushort sequence, uint timestamp, bool keyframe, int tone)
    {
        var payload = BuildVp8(keyframe, tone, sequence);
        var header = new RTPHeader
        {
            Version = 2,
            PayloadType = track.PayloadType,
            SequenceNumber = sequence,
            Timestamp = timestamp,
            SyncSource = layer.Ssrc,
            MarkerBit = 1,
            PayloadSize = payload.Length,
        };
        var packet = new RTPPacket(payload.Length) { Header = header, Payload = payload };
        track.WriteRtp(packet, layer);
    }

    private static void WriteVideo(SfuTrack track, SfuLayer layer, ushort sequence, uint timestamp, byte[] payload)
    {
        var header = new RTPHeader
        {
            Version = 2,
            PayloadType = track.PayloadType,
            SequenceNumber = sequence,
            Timestamp = timestamp,
            SyncSource = layer.Ssrc,
            MarkerBit = 1,
            PayloadSize = payload.Length,
        };
        track.WriteRtp(new RTPPacket(payload.Length) { Header = header, Payload = payload }, layer);
    }

    private static byte[] BuildVp8(bool keyframe, int tone, ushort sequence) =>
        [0x10, keyframe ? (byte)0x00 : (byte)0x01, (byte)tone, (byte)(sequence >> 8), (byte)sequence];

    /// <summary>A VP8-looking payload followed by the DAVE frame trailer marker (0xFAFA).</summary>
    private static byte[] BuildDavePayload(bool keyframe, int tone, ushort sequence)
    {
        var vp8 = BuildVp8(keyframe, tone, sequence);
        var payload = new byte[vp8.Length + 4];
        vp8.CopyTo(payload, 0);
        payload[^4] = 0xFA;
        payload[^3] = 0xFA;
        payload[^2] = 0x01; // fake nonce byte
        payload[^1] = 0x02; // fake tag byte
        return payload;
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("simulcast/RTX assertion failed: " + what);
        Console.WriteLine("  ok: " + what);
    }

    private static int CountFor(SfuSubscription subscription, List<Captured> captures, object gate)
    {
        lock (gate) return captures.Count(c => c.Subscription == subscription);
    }

    private static List<Captured> Snapshot(List<Captured> captures, object gate)
    {
        lock (gate) return [.. captures];
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("timed out waiting for: " + what);
    }

    private const string SimulcastOffer =
        "v=0\r\no=- 1 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 103 104\r\n" +
        "a=mid:1\r\n" +
        "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id\r\n" +
        "a=extmap:5 urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id\r\n" +
        "a=rid:low send;maxwidth=320;maxheight=180;max-fps=15\r\n" +
        "a=rid:mid send;maxwidth=640;maxheight=360;max-fps=30\r\n" +
        "a=rid:high send;maxwidth=1280;maxheight=720;max-fps=30\r\n" +
        "a=simulcast:send low;mid;high\r\n" +
        "a=ssrc-group:SIM 111 222 333\r\n" +
        "a=rtpmap:103 VP8/90000\r\n" +
        "a=fmtp:103 max-framerate=30;max-resolution=1280x720\r\n" +
        "a=rtpmap:104 rtx/90000\r\n" +
        "a=fmtp:104 apt=103\r\n";

    private const string AudioVideoAnswer =
        "v=0\r\no=- 3 4 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n" +
        "m=audio 5000 UDP/TLS/RTP/SAVPF 111\r\n" +
        "a=mid:0\r\na=rtpmap:111 opus/48000/2\r\n" +
        "m=video 5000 UDP/TLS/RTP/SAVPF 103\r\n" +
        "a=mid:1\r\na=rtpmap:103 VP8/90000\r\n";
}
