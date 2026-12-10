// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// RTCP side of the SFU: relays PLI/FIR to the publisher (rate limited per track+SSRC),
/// answers generic NACK from the per-layer <see cref="SfuResendBuffer"/> using RFC 4588 RTX
/// when the subscriber negotiated it, falls back to a NACK-to-publisher when the packet is
/// gone, and records receiver reports.
/// </summary>
public sealed class SfuRtcpHandler
{
    private readonly SfuOptions options;
    private readonly object gate = new();
    private readonly Dictionary<string, DateTime> lastKeyframe = [];
    private readonly Dictionary<uint, DateTime> lastReceiverReport = [];
    private long nacks, resends, resendMisses, keyframesRelayed, publisherNacks;

    public SfuRtcpHandler(SfuOptions options) => this.options = options;

    /// <summary>Resolves a media SSRC to the publisher track that owns it.</summary>
    public Func<uint, SfuTrack?>? TrackResolver { get; set; }

    /// <summary>Test hook: replaces the SIPSorcery PLI send.</summary>
    internal Action<SfuTrack, RTCPFeedback>? FeedbackSender { get; set; }

    public long Nacks => Interlocked.Read(ref nacks);
    public long Resends => Interlocked.Read(ref resends);
    public long ResendMisses => Interlocked.Read(ref resendMisses);
    public long KeyframesRelayed => Interlocked.Read(ref keyframesRelayed);
    public long PublisherNacks => Interlocked.Read(ref publisherNacks);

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

    public void RequestKeyframe(SfuTrack track) => RequestKeyframe(track, null);

    /// <summary>Rate-limited to one request per 500 ms per (track, layer SSRC).</summary>
    public void RequestKeyframe(SfuTrack track, uint? mediaSsrc)
    {
        // DAVE/E2EE: the payload is opaque, so a PLI cannot be tied to a verifiable keyframe
        // and the publisher owns its keyframe cadence. NACK-to-publisher and RTX still run.
        if (track.Encrypted) return;
        var ssrc = mediaSsrc is > 0 ? mediaSsrc.Value : track.SourceSsrc;
        if (ssrc == 0) return;
        var key = track.Id + ":" + ssrc.ToString("X8");
        lock (gate)
        {
            if (lastKeyframe.TryGetValue(key, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(500)) return;
            lastKeyframe[key] = DateTime.UtcNow;
        }

        var stream = track.Publisher.IngressStream(track.Kind);
        var senderSsrc = stream?.LocalTrack?.Ssrc ?? 0;
        var feedback = new RTCPFeedback(senderSsrc, ssrc, PSFBFeedbackTypesEnum.PLI);
        SendKeyframe(track, feedback);
    }

    private void RelayKeyframe(uint targetSsrc)
    {
        var track = TrackResolver?.Invoke(targetSsrc);
        if (track is null) return;
        RequestKeyframe(track, targetSsrc);
    }

    private void SendKeyframe(SfuTrack track, RTCPFeedback feedback)
    {
        if (track.Encrypted) return;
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
            options.WriteLog($"PLI relayed to {track.Publisher.UniqueId} for {track.Id} ssrc={feedback.MediaSSRC:X8}.");
        }
        catch (Exception e)
        {
            ReportError($"PLI send failed for {track.Id}: {e.Message}");
        }
    }

    public void HandleNack(SfuSubscription subscription, RTCPFeedback feedback)
    {
        var lost = feedback.LostSequenceNumbers;
        if (lost is null || lost.Count == 0) lost = ExpandNack(feedback.PID, feedback.BLP);
        HandleNackSequences(subscription, lost);
    }

    /// <summary>
    /// SIPSorcery raises <c>MediaStream.OnNackReceived</c> after it has tried to resend from its
    /// own buffer (which is empty for our raw-send path). <paramref name="unsent"/> are the
    /// packets it could not recover; those are exactly the ones our resend buffer must serve.
    /// </summary>
    public void OnNackReceived(SfuPeer peer, IReadOnlyList<ushort> lost, IReadOnlyList<ushort> unsent)
    {
        var sequences = (unsent.Count > 0 ? unsent : lost).Distinct().ToList();
        if (sequences.Count == 0) return;
        foreach (var subscription in peer.Subscriptions.Values.ToArray())
        {
            var buffer = subscription.SelectedLayer?.ResendBuffer ?? subscription.Track.ResendBuffer;
            var owned = sequences
                .Where(s => buffer.Contains(s) || subscription.Track.ResendBuffer.Contains(s))
                .ToList();
            if (owned.Count == 0) continue;
            HandleNackSequences(subscription, owned);
            sequences.RemoveAll(owned.Contains);
        }
        if (sequences.Count == 0) return;
        var first = peer.Subscriptions.Values.FirstOrDefault();
        if (first is null) return;
        var mediaSsrc = first.SelectedLayer?.Ssrc ?? first.Track.SourceSsrc;
        Interlocked.Increment(ref resendMisses);
        SendNackToPublisher(first.Track, mediaSsrc, sequences);
        RequestKeyframe(first.Track, mediaSsrc);
    }

    public void HandleNackSequences(SfuSubscription subscription, IReadOnlyList<ushort> lost)
    {
        Interlocked.Increment(ref nacks);
        var track = subscription.Track;
        var layer = subscription.SelectedLayer;
        var buffer = layer?.ResendBuffer ?? track.ResendBuffer;
        var mediaSsrc = layer?.Ssrc ?? track.SourceSsrc;
        var missing = new List<ushort>();
        foreach (var sequenceNumber in lost)
        {
            if (!buffer.TryGet(sequenceNumber, out var packet) &&
                !track.ResendBuffer.TryGet(sequenceNumber, out packet))
            {
                missing.Add(sequenceNumber);
                continue;
            }
            _ = ResendAsync(subscription, packet);
        }
        if (missing.Count > 0)
        {
            Interlocked.Increment(ref resendMisses);
            SendNackToPublisher(track, mediaSsrc, missing);
            RequestKeyframe(track, mediaSsrc);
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
            await subscription.SendRtxAsync(packet, CancellationToken.None);
            Interlocked.Increment(ref resends);
        }
        catch (Exception e)
        {
            ReportError($"NACK resend failed for {subscription.Track.Id}: {e.Message}");
        }
    }

    /// <summary>RFC 4585 generic NACK upstream: ask the publisher for the packets we no longer have.</summary>
    private void SendNackToPublisher(SfuTrack track, uint mediaSsrc, IReadOnlyList<ushort> missing)
    {
        var stream = track.Publisher.IngressStream(track.Kind);
        if (stream is null || mediaSsrc == 0) return;
        var senderSsrc = stream.LocalTrack?.Ssrc ?? 0;
        foreach (var sequence in missing)
        {
            try
            {
                stream.SendRtcpFeedback(new RTCPFeedback(senderSsrc, mediaSsrc, RTCPFeedbackTypesEnum.NACK, sequence, 0));
                Interlocked.Increment(ref publisherNacks);
            }
            catch (Exception e)
            {
                ReportError($"NACK to publisher failed for {track.Id}: {e.Message}");
            }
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
