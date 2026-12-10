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
        SfuSubscription Bind(string mid, int payloadType, int rtxPayloadType = 0)
        {
            var subscription = new SfuSubscription(subscriber, track, payloadType, rtxPayloadType)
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
            lock (track.Subscribers) track.Subscribers.Add(subscription);
            return subscription;
        }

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

        // SDP: parse a simulcast offer and post-process an answer with the receive-side lines.
        var info = SipsorceryMedia.ParseOffer(SimulcastOffer);
        Assert(info.RidExtensionId == 4, "offer RID extmap id parsed");
        Assert(info.RepairedRidExtensionId == 5, "offer repaired-RID extmap id parsed");
        Assert(info.SimulcastRids.SequenceEqual(["low", "mid", "high"]), "offer simulcast send rids parsed");
        Assert(info.SimSsrcs is { Count: 3 }, "offer SIM SSRC group parsed");
        Assert(info.RtxPayloadType == 104, "offer RTX payload type parsed");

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

        foreach (var subscription in new[] { first, late }) subscription.Dispose();
        Console.WriteLine("  ok: simulcast layer selection, switch, keyframe cache and RTX");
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

    private static byte[] BuildVp8(bool keyframe, int tone, ushort sequence) =>
        [0x10, keyframe ? (byte)0x00 : (byte)0x01, (byte)tone, (byte)(sequence >> 8), (byte)sequence];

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
        "a=rid:low send\r\na=rid:mid send\r\na=rid:high send\r\n" +
        "a=simulcast:send low;mid;high\r\n" +
        "a=ssrc-group:SIM 111 222 333\r\n" +
        "a=rtpmap:103 VP8/90000\r\n" +
        "a=rtpmap:104 rtx/90000\r\n" +
        "a=fmtp:104 apt=103\r\n";

    private const string AudioVideoAnswer =
        "v=0\r\no=- 3 4 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n" +
        "m=audio 5000 UDP/TLS/RTP/SAVPF 111\r\n" +
        "a=mid:0\r\na=rtpmap:111 opus/48000/2\r\n" +
        "m=video 5000 UDP/TLS/RTP/SAVPF 103\r\n" +
        "a=mid:1\r\na=rtpmap:103 VP8/90000\r\n";
}
