// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

public readonly record struct SfuSsrcs(uint Audio, uint Video, uint Rtx)
{
    public uint For(SfuTrackKind kind) => kind switch
    {
        SfuTrackKind.Audio => Audio,
        SfuTrackKind.Video => Video,
        _ => Rtx,
    };
}

/// <summary>
/// One publisher media track (audio, video or RTX). The Go SFU has one PublishedTrack per
/// (peer, kind) with an SSRC and a stop channel; this carries the same identity plus the
/// negotiated codec/payload type, an optional set of simulcast <see cref="SfuLayer"/>s and
/// the list of downstream subscriptions.
/// </summary>
public sealed class SfuTrack
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object layerGate = new();
    private readonly List<SfuLayer> layers = [];

    public SfuTrack(SfuPeer publisher, SfuTrackKind kind, uint sourceSsrc, uint rtxSsrc = 0)
    {
        Publisher = publisher;
        Kind = kind;
        SourceSsrc = sourceSsrc;
        RtxSsrc = rtxSsrc;
        Id = publisher.UniqueId + ":" + kind.ToString().ToLowerInvariant();
    }

    public string Id { get; }
    public SfuPeer Publisher { get; }
    public SfuTrackKind Kind { get; }
    public uint SourceSsrc { get; private set; }
    public uint RtxSsrc { get; private set; }
    public string Codec { get; set; } = "";
    public int PayloadType { get; set; }
    public int RtxPayloadType { get; set; }
    /// <summary>Stopped by <c>stop-publish</c>.</summary>
    public bool Paused { get; set; }

    /// <summary>Moderation block (<c>moderate</c> blockAudio/blockVideo); independent of <see cref="Paused"/>.</summary>
    public bool Blocked { get; set; }

    /// <summary>True when either a publisher stop or moderation suppresses forwarding.</summary>
    public bool IsPaused => Paused || Blocked;

    private volatile bool encrypted;
    /// <summary>
    /// DAVE/E2EE track: the payload is opaque ciphertext. The track still forwards, keeps its
    /// resend buffer and answers NACK with RFC 4588 RTX, but never sniffs or caches keyframes.
    /// Setting it propagates to every simulcast layer, including layers created later.
    /// </summary>
    public bool Encrypted
    {
        get => encrypted;
        set
        {
            encrypted = value;
            lock (layerGate)
                foreach (var layer in layers) layer.Encrypted = value;
        }
    }

    public bool MediaReady => ready.Task.IsCompletedSuccessfully;
    public Task ReadyTask => ready.Task;
    public List<SfuSubscription> Subscribers { get; } = [];
    public SfuResendBuffer ResendBuffer { get; } = new();

    /// <summary>Set by the engine; the forwarder fans a received packet out to subscribers.</summary>
    public Action<SfuTrack, RTPPacket>? Forward { get; set; }

    public long PacketCount;
    public long ByteCount;

    public bool HasLayers { get { lock (layerGate) return layers.Count > 0; } }

    public IReadOnlyList<SfuLayer> SnapshotLayers()
    {
        lock (layerGate) return layers.ToArray();
    }

    public SfuLayer? HighestLayer()
    {
        lock (layerGate) return layers.OrderByDescending(l => l.Quality).FirstOrDefault();
    }

    public SfuLayer? LayerBySsrc(uint ssrc)
    {
        if (ssrc == 0) return null;
        lock (layerGate) return layers.FirstOrDefault(l => l.Ssrc == ssrc);
    }

    public SfuLayer? FindLayer(string? rid, int? quality)
    {
        lock (layerGate)
        {
            if (!string.IsNullOrEmpty(rid))
            {
                var byRid = layers.FirstOrDefault(l => string.Equals(l.Rid, rid, StringComparison.OrdinalIgnoreCase));
                if (byRid is not null) return byRid;
            }
            if (quality.HasValue && layers.Count > 0)
                return layers.OrderBy(l => Math.Abs(l.Quality - quality.Value)).First();
            return layers.OrderByDescending(l => l.Quality).FirstOrDefault();
        }
    }

    /// <summary>
    /// Finds a layer by RID first, then by SSRC, and creates one when neither matches.
    /// A RID observed on a new SSRC (publisher restart) re-points the existing layer.
    /// </summary>
    public SfuLayer GetOrAddLayer(uint ssrc, string? rid, int quality = -1)
    {
        lock (layerGate)
        {
            SfuLayer? layer = null;
            if (!string.IsNullOrEmpty(rid))
                layer = layers.FirstOrDefault(l => string.Equals(l.Rid, rid, StringComparison.OrdinalIgnoreCase));
            if (layer is null && ssrc != 0) layer = layers.FirstOrDefault(l => l.Ssrc == ssrc);
            if (layer is null)
            {
                if (quality < 0) quality = layers.Count == 0 ? 0 : layers.Max(l => l.Quality) + 1;
                layer = new SfuLayer(rid ?? "", ssrc, quality) { Encrypted = encrypted };
                layers.Add(layer);
            }
            else
            {
                if (ssrc != 0) layer.Ssrc = ssrc;
            }
            if (SourceSsrc == 0 && ssrc != 0) SourceSsrc = ssrc;
            var best = layers.OrderByDescending(l => l.Quality).First();
            if (best.Ssrc != 0) SourceSsrc = best.Ssrc;
            return layer;
        }
    }

    public void UpdateSsrc(uint sourceSsrc, uint rtxSsrc)
    {
        SourceSsrc = sourceSsrc;
        RtxSsrc = rtxSsrc;
        if (sourceSsrc != 0) ready.TrySetResult();
    }

    public void MarkMediaReady() => ready.TrySetResult();

    public void WriteRtp(RTPPacket packet) => WriteRtp(packet, null);

    /// <summary>
    /// Ingress entry point. The publisher's SSRC/sequence/timestamp/marker stay untouched:
    /// the track records readiness, keeps a resend copy (and a per-layer copy when the
    /// packet belongs to a simulcast layer) and hands the packet to the forwarder, which
    /// builds each subscriber's copy.
    /// </summary>
    public void WriteRtp(RTPPacket packet, SfuLayer? layer)
    {
        var ssrc = packet.Header.SyncSource;
        if (SourceSsrc == 0) UpdateSsrc(ssrc, RtxSsrc);
        MarkMediaReady();
        if (IsPaused) return;
        Interlocked.Increment(ref PacketCount);
        Interlocked.Add(ref ByteCount, packet.Header.PayloadSize);
        var bytes = packet.GetBytes();
        ResendBuffer.Add(packet.Header.SequenceNumber, bytes);
        if (layer is not null)
        {
            layer.ResendBuffer.Add(packet.Header.SequenceNumber, bytes);
            layer.OnPacket(packet, Codec);
        }
        Forward?.Invoke(this, packet);
    }

    /// <summary>Adopts the SSRC learned from the first RTP packet when IPC did not supply one.</summary>
    public bool AdoptSsrc(uint ssrc)
    {
        if (HasLayers) return true;
        if (ssrc == 0 || SourceSsrc == ssrc) return true;
        if (SourceSsrc != 0 && MediaReady) return false;
        SourceSsrc = ssrc;
        MarkMediaReady();
        return true;
    }
}
