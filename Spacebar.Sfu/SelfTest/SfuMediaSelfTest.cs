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
        a.PublishedTracks[SfuTrackKind.Audio] = aAudio;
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
        Assert(CountFor(bToA, captures, captureGate) == beforeB, "deaf subscriber receives nothing");

        // Resend buffer keeps the packet and NACK resends it to the asking subscriber.
        Assert(aAudio.ResendBuffer.TryGet(1001, out var stored), "resend buffer keeps the last packet");
        Assert(stored.Length > 0, "resend buffer stores packet bytes");
        var nack = new RTCPFeedback(0, aAudio.SourceSsrc, RTCPFeedbackTypesEnum.NACK)
        {
            PID = 1001,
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

        // Publisher moderation stops forwarding entirely.
        room.ApplyModeration("a", blockAudio: true, blockVideo: false, deaf: false);
        var beforeBlocked = Count(captures, captureGate);
        aAudio.WritePacket( sequenceNumber: 1002, timestamp: 125376, marker: 0);
        await Task.Delay(150);
        Assert(Count(captures, captureGate) == beforeBlocked, "blocked publisher stops forwarding");

        foreach (var subscription in new[] { bToA, cToA, cToB }) subscription.Dispose();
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
