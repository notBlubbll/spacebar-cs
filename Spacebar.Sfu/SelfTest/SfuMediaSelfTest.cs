// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Synthetic three-peer publish/subscribe check that needs no network, DTLS or aiortc:
/// packets go through SfuTrack.WriteRtp -> SfuRtpForwarder -> SfuSubscription.SendRtpAsync,
/// with the SIPSorcery send replaced by a capturing sink. It verifies SSRC/seq/timestamp/marker
/// preservation, per-subscriber payload-type rewrite, MID extension mapping, moderation,
/// the resend buffer, NACK resend and keyframe rate limiting.
/// </summary>
public static class SfuMediaSelfTest
{
    private sealed record Captured(SfuSubscription Subscription, RTPPacket Packet);

    public static async Task RunAsync()
    {
        var options = new SfuOptions { Log = message => Console.WriteLine("[media-test] " + message) };
        var forwarder = new SfuRtpForwarder();
        var rtcp = new SfuRtcpHandler(options);
        var room = new SfuRoom("room", SfuRoomType.GuildVoice);
        var a = new SfuPeer("a", "a", "room", SfuRoomType.GuildVoice) { MidExtensionId = 1 };
        var b = new SfuPeer("b", "b", "room", SfuRoomType.GuildVoice) { MidExtensionId = 2 };
        var c = new SfuPeer("c", "c", "room", SfuRoomType.GuildVoice) { MidExtensionId = 3 };
        foreach (var peer in new[] { a, b, c }) room.TryAdd(peer);

        var aAudio = new SfuTrack(a, SfuTrackKind.Audio, 0xA001) { PayloadType = 96, Forward = forwarder.FanOut };
        var bAudio = new SfuTrack(b, SfuTrackKind.Audio, 0xB001) { PayloadType = 96, Forward = forwarder.FanOut };
        aAudio.MarkMediaReady();
        bAudio.MarkMediaReady();
        var aVideo = new SfuTrack(a, SfuTrackKind.Video, 0xA002) { PayloadType = 103, Forward = forwarder.FanOut };
        aVideo.MarkMediaReady();
        a.PublishedTracks[SfuTrackKind.Audio] = aAudio;
        a.PublishedTracks[SfuTrackKind.Video] = aVideo;
        b.PublishedTracks[SfuTrackKind.Audio] = bAudio;

        var captures = new List<Captured>();
        var captureGate = new object();
        SfuSubscription Bind(SfuPeer subscriber, SfuTrack track, int payloadType, string mid)
        {
            var subscription = new SfuSubscription(subscriber, track, payloadType) { StreamMid = mid };
            subscription.SendOverride = (s, packet, _) =>
            {
                lock (captureGate) captures.Add(new Captured(s, packet));
                return Task.CompletedTask;
            };
            subscription.Start();
            lock (track.Subscribers) track.Subscribers.Add(subscription);
            return subscription;
        }

        var bToA = Bind(b, aAudio, 100, "mid-b0");
        var cToA = Bind(c, aAudio, 110, "mid-c0");
        var cToB = Bind(c, bAudio, 111, "mid-c1");
        var bToAVideo = Bind(b, aVideo, 103, "mid-bv");

        aAudio.WritePacket( sequenceNumber: 1000, timestamp: 123456, marker: 1, extensionId: 1,
            extensionData: Encoding.ASCII.GetBytes("pub-mid"), extraExtensionId: 7,
            extraExtensionData: [1, 2, 3, 4]);

        await WaitUntilAsync(() => Count(captures, captureGate) >= 2, "fan-out to both subscribers");
        var fanOut = Snapshot(captures, captureGate);
        Assert(fanOut.Count == 2, "two subscribers received the packet");
        foreach (var captured in fanOut)
        {
            var header = captured.Packet.Header;
            Assert(header.SyncSource == 0xA001, "publisher SSRC preserved");
            Assert(header.SequenceNumber == 1000, "publisher sequence preserved");
            Assert(header.Timestamp == 123456, "publisher timestamp preserved");
            Assert(header.MarkerBit == 1, "publisher marker preserved");
            Assert(header.PayloadType == captured.Subscription.PayloadType, "payload type rewritten per subscriber");
            var extensions = SfuRtpRewriter.ParseExtensions(header.ExtensionProfile, header.ExtensionPayload);
            Assert(extensions.Any(e => e.Id == captured.Subscription.Subscriber.MidExtensionId &&
                                       Encoding.ASCII.GetString(e.Data) == captured.Subscription.StreamMid),
                "MID extension remapped to subscriber id");
            Assert(extensions.All(e => e.Id != 7),
                "unknown publisher extension dropped (saw " + string.Join(",", extensions.Select(e => e.Id)) + ")");
        }

        // Moderation: deafening B stops delivery only to B.
        var beforeB = CountFor(bToA, captures, captureGate);
        var beforeC = CountFor(cToA, captures, captureGate);
        room.ApplyModeration("b", blockAudio: false, blockVideo: false, deaf: true);
        aAudio.WritePacket( sequenceNumber: 1001, timestamp: 124416, marker: 0);
        await WaitUntilAsync(() => CountFor(cToA, captures, captureGate) > beforeC, "C still receives after B is deaf");
        Assert(CountFor(bToA, captures, captureGate) == beforeB, "deaf subscriber receives no audio");

        // Deaf affects audio only: video keeps flowing to the same subscriber.
        var beforeDeafVideo = CountFor(bToAVideo, captures, captureGate);
        aVideo.WritePacket( sequenceNumber: 2000, timestamp: 200000, marker: 1);
        await WaitUntilAsync(() => CountFor(bToAVideo, captures, captureGate) > beforeDeafVideo,
            "deaf subscriber still receives video");

        // Undeafen restores audio.
        room.ApplyModeration("b", blockAudio: false, blockVideo: false, deaf: false);
        var beforeUndeaf = CountFor(bToA, captures, captureGate);
        aAudio.WritePacket( sequenceNumber: 1002, timestamp: 125376, marker: 0);
        await WaitUntilAsync(() => CountFor(bToA, captures, captureGate) > beforeUndeaf,
            "audio resumes after undeaf");

        // blockVideo stops only video; audio keeps flowing; unblock restores video.
        room.ApplyModeration("a", blockAudio: false, blockVideo: true, deaf: false);
        var beforeBlockVideo = CountFor(bToAVideo, captures, captureGate);
        var beforeAudioWhileVideoBlocked = CountFor(bToA, captures, captureGate);
        aVideo.WritePacket( sequenceNumber: 2001, timestamp: 201000, marker: 1);
        aAudio.WritePacket( sequenceNumber: 1003, timestamp: 126336, marker: 0);
        await WaitUntilAsync(() => CountFor(bToA, captures, captureGate) > beforeAudioWhileVideoBlocked,
            "audio still flows while video is blocked");
        await Task.Delay(100);
        Assert(CountFor(bToAVideo, captures, captureGate) == beforeBlockVideo, "blockVideo stops video");
        room.ApplyModeration("a", blockAudio: false, blockVideo: false, deaf: false);
        var beforeVideoResume = CountFor(bToAVideo, captures, captureGate);
        aVideo.WritePacket( sequenceNumber: 2002, timestamp: 202000, marker: 1);
        await WaitUntilAsync(() => CountFor(bToAVideo, captures, captureGate) > beforeVideoResume,
            "video resumes after unblock");

        // Resend buffer keeps the packet and NACK resends it to the asking subscriber.
        Assert(aAudio.ResendBuffer.TryGet(1003, out var stored), "resend buffer keeps the last packet");
        Assert(stored.Length > 0, "resend buffer stores packet bytes");
        var nack = new RTCPFeedback(0, aAudio.SourceSsrc, RTCPFeedbackTypesEnum.NACK)
        {
            PID = 1003,
        };
        var beforeNack = CountFor(cToA, captures, captureGate);
        rtcp.HandleNack(cToA, nack);
        await WaitUntilAsync(() => CountFor(cToA, captures, captureGate) > beforeNack, "NACK resend delivered");

        // Keyframe requests are rate limited to one per 500 ms per track.
        var keyframes = 0;
        rtcp.FeedbackSender = (_, _) => keyframes++;
        rtcp.RequestKeyframe(aAudio);
        rtcp.RequestKeyframe(aAudio);
        Assert(keyframes == 1, "keyframe request rate limited");

        // Publisher moderation stops forwarding entirely, and unblocking resumes it.
        room.ApplyModeration("a", blockAudio: true, blockVideo: false, deaf: false);
        var beforeBlocked = Count(captures, captureGate);
        aAudio.WritePacket( sequenceNumber: 1004, timestamp: 127296, marker: 0);
        await Task.Delay(150);
        Assert(Count(captures, captureGate) == beforeBlocked, "blocked publisher stops forwarding");
        room.ApplyModeration("a", blockAudio: false, blockVideo: false, deaf: false);
        var beforeUnblock = Count(captures, captureGate);
        aAudio.WritePacket( sequenceNumber: 1005, timestamp: 128256, marker: 0);
        await WaitUntilAsync(() => Count(captures, captureGate) > beforeUnblock,
            "forwarding resumes after unblock");

        // DAVE/E2EE header preservation: an encrypted track keeps the publisher's payload
        // type, extension ids and MID even when the subscriber negotiated different ones.
        var daveTrack = new SfuTrack(a, SfuTrackKind.Video, 0xA003)
        {
            PayloadType = 103,
            Encrypted = true,
            Forward = forwarder.FanOut,
        };
        daveTrack.MarkMediaReady();
        var daveSub = Bind(c, daveTrack, 100, "mid-c-dave");
        daveSub.SelectLayer(null, translateSequenceNumbers: true);
        daveTrack.WritePacket( sequenceNumber: 3000, timestamp: 300000, marker: 1, extensionId: 1,
            extensionData: Encoding.ASCII.GetBytes("pub-mid"), extraExtensionId: 7, extraExtensionData: [9, 9, 9, 9]);
        await WaitUntilAsync(() => CountFor(daveSub, captures, captureGate) >= 1, "encrypted packet forwarded");
        daveSub.SelectLayer(null, translateSequenceNumbers: true); // arm translation after the first send
        daveTrack.WritePacket( sequenceNumber: 3005, timestamp: 300960, marker: 1, extensionId: 1,
            extensionData: Encoding.ASCII.GetBytes("pub-mid"));
        await WaitUntilAsync(() => CountFor(daveSub, captures, captureGate) >= 2, "second encrypted packet forwarded");
        var davePackets = Snapshot(captures, captureGate).Where(c => c.Subscription == daveSub).ToList();
        Assert(davePackets.All(c => c.Packet.Header.PayloadType == 103),
            "encrypted track keeps the publisher payload type (no per-subscriber rewrite)");
        var daveExtensions = SfuRtpRewriter.ParseExtensions(
            davePackets[0].Packet.Header.ExtensionProfile, davePackets[0].Packet.Header.ExtensionPayload);
        Assert(daveExtensions.Any(e => e.Id == 1 && Encoding.ASCII.GetString(e.Data) == "pub-mid"),
            "encrypted track keeps the publisher MID extension id/value");
        Assert(daveExtensions.Any(e => e.Id == 7), "encrypted track keeps other publisher extensions");
        Assert(daveExtensions.All(e => e.Id != 3), "encrypted track does not inject the subscriber MID");
        Assert(davePackets[1].Packet.Header.SequenceNumber == 3005,
            "sequence translation is skipped for an encrypted track");

        foreach (var subscription in new[] { bToA, bToAVideo, cToA, cToB, daveSub }) subscription.Dispose();
        Console.WriteLine("  ok: synthetic 3-peer RTP publish/subscribe");
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("media assertion failed: " + what);
        Console.WriteLine("  ok: " + what);
    }

    private static int Count(List<Captured> captures, object gate)
    {
        lock (gate) return captures.Count;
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
}

internal static class SfuTrackTestExtensions
{
    public static void WritePacket(this SfuTrack track, ushort sequenceNumber, uint timestamp, int marker,
        int extensionId = 0, byte[]? extensionData = null, int extraExtensionId = 0, byte[]? extraExtensionData = null)
    {
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var header = new RTPHeader
        {
            Version = 2,
            PayloadType = track.PayloadType,
            SequenceNumber = sequenceNumber,
            Timestamp = timestamp,
            SyncSource = track.SourceSsrc,
            MarkerBit = marker,
            PayloadSize = payload.Length,
        };
        var extensions = new List<(int Id, byte[] Data)>();
        if (extensionId > 0 && extensionData is not null) extensions.Add((extensionId, extensionData));
        if (extraExtensionId > 0 && extraExtensionData is not null) extensions.Add((extraExtensionId, extraExtensionData));
        if (extensions.Count > 0)
        {
            var (profile, data) = SfuRtpRewriter.BuildExtensions(extensions);
            header.ExtensionProfile = profile;
            header.ExtensionPayload = data;
            header.HeaderExtensionFlag = 1;
        }
        var packet = new RTPPacket(payload.Length);
        packet.Header = header;
        packet.Payload = payload;
        track.WriteRtp(packet);
    }
}
