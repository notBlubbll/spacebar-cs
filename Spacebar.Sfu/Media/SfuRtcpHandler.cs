// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// RTCP side of the SFU: relays PLI/FIR to the publisher (rate limited to 500 ms per track),
/// answers generic NACK from the per-publisher <see cref="SfuResendBuffer"/>, and records
/// receiver reports. RTX is not negotiated by SIPSorcery 10.0.21, so retransmissions reuse
/// the original media payload type and SSRC.
/// </summary>
public sealed class SfuRtcpHandler
{
    private readonly SfuOptions options;
    private readonly object gate = new();
    private readonly Dictionary<string, DateTime> lastKeyframe = [];
    private readonly Dictionary<uint, DateTime> lastReceiverReport = [];
    private long nacks, resends, resendMisses, keyframesRelayed;

    public SfuRtcpHandler(SfuOptions options) => this.options = options;

    /// <summary>Resolves a media SSRC to the publisher track that owns it.</summary>
    public Func<uint, SfuTrack?>? TrackResolver { get; set; }

    /// <summary>Test hook: replaces the SIPSorcery PLI send.</summary>
    internal Action<SfuTrack, RTCPFeedback>? FeedbackSender { get; set; }

    public long Nacks => Interlocked.Read(ref nacks);
    public long Resends => Interlocked.Read(ref resends);
    public long ResendMisses => Interlocked.Read(ref resendMisses);
    public long KeyframesRelayed => Interlocked.Read(ref keyframesRelayed);

    public void ReportError(string message) => options.WriteLog("RTCP: " + message);

    public void OnRtcp(SfuPeer peer, RTCPCompoundPacket packet)
    {
        if (packet is null) return;
        try
        {
            if (packet.ReceiverReport is { } receiverReport) HandleReceiverReport(peer, receiverReport);
            if (packet.SenderReport is { ReceptionReports: { } senderReports })
                foreach (var report in senderReports)
                    lastReceiverReport[report.SSRC] = DateTime.UtcNow;

            var feedbackMessages = packet.FeedbackMessages;
            if (feedbackMessages is { Count: > 0 })
            {
                foreach (var feedback in feedbackMessages) HandleFeedback(peer, feedback);
            }
            else if (packet.Feedback is { } feedback)
            {
                HandleFeedback(peer, feedback);
            }
        }
        catch (Exception e)
        {
            ReportError($"failed to handle packet from {peer.UniqueId}: {e.Message}");
        }
    }

    private void HandleFeedback(SfuPeer peer, RTCPFeedback feedback)
    {
        switch (feedback.Header.PacketType)
        {
            case RTCPReportTypesEnum.PSFB:
                if (feedback.Header.PayloadFeedbackMessageType == PSFBFeedbackTypesEnum.PLI)
                {
                    RelayKeyframe(feedback.MediaSSRC);
                }
                else if (feedback.Header.PayloadFeedbackMessageType == PSFBFeedbackTypesEnum.FIR)
                {
                    var targets = feedback.FeedbackSSRCs is { Length: > 0 }
                        ? feedback.FeedbackSSRCs
                        : [feedback.MediaSSRC];
                    foreach (var target in targets) RelayKeyframe(target);
                }
                break;
            case RTCPReportTypesEnum.RTPFB:
                if (feedback.Header.FeedbackMessageType == RTCPFeedbackTypesEnum.NACK)
                    HandleNack(peer, feedback);
                break;
        }
    }

    /// <summary>Rate-limited to one request per 500 ms per track, matching the Go recovery path.</summary>
    public void RequestKeyframe(SfuTrack track)
    {
        if (track.SourceSsrc == 0) return;
        lock (gate)
        {
            if (lastKeyframe.TryGetValue(track.Id, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(500)) return;
            lastKeyframe[track.Id] = DateTime.UtcNow;
        }

        var stream = track.Publisher.IngressStream(track.Kind);
        var senderSsrc = stream?.LocalTrack?.Ssrc ?? 0;
        var feedback = new RTCPFeedback(senderSsrc, track.SourceSsrc, PSFBFeedbackTypesEnum.PLI);
        SendKeyframe(track, feedback);
    }

    private void RelayKeyframe(uint targetSsrc)
    {
        var track = TrackResolver?.Invoke(targetSsrc);
        if (track is null) return;
        RequestKeyframe(track);
    }

    private void SendKeyframe(SfuTrack track, RTCPFeedback feedback)
    {
        Interlocked.Increment(ref keyframesRelayed);
        if (FeedbackSender is not null)
        {
            FeedbackSender(track, feedback);
            return;
        }
        var stream = track.Publisher.IngressStream(track.Kind);
        if (stream is null)
        {
            options.WriteLog($"Keyframe requested for {track.Id}; no ingress stream to send PLI on.");
            return;
        }
        try
        {
            stream.SendRtcpFeedback(feedback);
            options.WriteLog($"PLI relayed to {track.Publisher.UniqueId} for {track.Id} ssrc={track.SourceSsrc}.");
        }
        catch (Exception e)
        {
            ReportError($"PLI send failed for {track.Id}: {e.Message}");
        }
    }

    public void HandleNack(SfuSubscription subscription, RTCPFeedback feedback)
    {
        Interlocked.Increment(ref nacks);
        var track = subscription.Track;
        var missing = false;
        var lost = feedback.LostSequenceNumbers;
        if (lost is null || lost.Count == 0) lost = ExpandNack(feedback.PID, feedback.BLP);
        foreach (var sequenceNumber in lost)
        {
            if (!track.ResendBuffer.TryGet(sequenceNumber, out var packet))
            {
                missing = true;
                continue;
            }
            _ = ResendAsync(subscription, packet);
        }
        if (missing)
        {
            Interlocked.Increment(ref resendMisses);
            RequestKeyframe(track);
        }
    }

    private static List<ushort> ExpandNack(ushort pid, ushort blp)
    {
        var lost = new List<ushort> { pid };
        for (var bit = 0; bit < 16; bit++)
            if ((blp & (1 << bit)) != 0) lost.Add((ushort)(pid + bit + 1));
        return lost;
    }

    private async Task ResendAsync(SfuSubscription subscription, byte[] packet)
    {
        try
        {
            await subscription.SendRtpAsync(packet, CancellationToken.None);
            Interlocked.Increment(ref resends);
        }
        catch (Exception e)
        {
            ReportError($"NACK resend failed for {subscription.Track.Id}: {e.Message}");
        }
    }

    private void HandleNack(SfuPeer peer, RTCPFeedback feedback)
    {
        var track = TrackResolver?.Invoke(feedback.MediaSSRC);
        if (track is null) return;
        var subscription = peer.Subscriptions.Values.FirstOrDefault(s => s.Track == track);
        if (subscription is null) return;
        HandleNack(subscription, feedback);
    }

    private void HandleReceiverReport(SfuPeer peer, RTCPReceiverReport report)
    {
        var reports = report.ReceptionReports;
        if (reports is null)
        {
            options.WriteLog($"RTCP RR from {peer.UniqueId}: no reception reports.");
            return;
        }
        foreach (var reception in reports) lastReceiverReport[reception.SSRC] = DateTime.UtcNow;
        options.WriteLog($"RTCP RR from {peer.UniqueId}: {reports.Count} report(s).");
    }
}
