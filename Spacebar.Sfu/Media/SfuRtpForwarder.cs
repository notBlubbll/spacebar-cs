// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Fan-out from one publisher track to every subscriber binding. Serialisation happens once
/// per packet; each subscription then rewrites it independently in its own drain loop.
/// </summary>
public sealed class SfuRtpForwarder
{
    public Task RunAsync(CancellationToken ct) => Task.CompletedTask;

    public void FanOut(SfuTrack track, RTPPacket packet)
    {
        SfuSubscription[] subscribers;
        lock (track.Subscribers) subscribers = [.. track.Subscribers];
        if (subscribers.Length == 0) return;

        var ssrc = packet.Header.SyncSource;
        foreach (var subscription in subscribers)
        {
            if (track.IsPaused || subscription.Paused) continue;
            if (track.Kind == SfuTrackKind.Audio && subscription.Subscriber.Deaf) continue;
            // Simulcast: only the selected layer is forwarded. A subscription that has not
            // resolved a layer yet accepts everything, as a single-layer track does.
            if (track.HasLayers && !subscription.AcceptsSsrc(ssrc)) continue;
            // Ensure SIPSorcery's RTCP demux can match this peer's future NACK/PLI for the
            // forwarded SSRC (see SfuPeer.RegisterEgressDemuxSsrcs). Cheap no-op once registered.
            subscription.Subscriber.RegisterEgressDemuxSsrc(track.Kind, ssrc);
            subscription.Enqueue(packet);
        }
    }

    public void Enqueue(SfuSubscription subscription, RTPPacket packet) =>
        subscription.Enqueue(packet);
}
