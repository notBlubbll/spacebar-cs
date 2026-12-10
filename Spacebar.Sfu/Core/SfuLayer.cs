// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// One simulcast encoding of a publisher track: a RID (may be empty for SSRC-only
/// simulcast), the SSRC that carries it, a quality rank and its own NACK buffer and
/// last-keyframe cache. A track without layers is simply a track with no <see cref="SfuLayer"/>.
/// </summary>
public sealed class SfuLayer
{
    private const int MaxKeyframePackets = 512;
    private const int MaxKeyframeBytes = 1024 * 1024;

    private readonly object gate = new();
    private readonly List<byte[]> keyframe = [];
    private bool caching;
    private uint cachingTimestamp;
    private int cachedBytes;

    public SfuLayer(string rid, uint ssrc, int quality)
    {
        Rid = rid ?? "";
        Ssrc = ssrc;
        Quality = quality;
    }

    public string Rid { get; }
    public uint Ssrc { get; internal set; }
    public uint RtxSsrc { get; set; }
    /// <summary>DAVE/E2EE track: the payload is opaque, so it is never sniffed for keyframes.</summary>
    public bool Encrypted { get => encrypted; set => encrypted = value; }
    private volatile bool encrypted;
    /// <summary>Higher is better. The default subscription layer is the highest one.</summary>
    public int Quality { get; }
    public SfuResendBuffer ResendBuffer { get; } = new();
    public long PacketCount;
    public long KeyframeCount;

    public string Label => string.IsNullOrEmpty(Rid) ? "ssrc-" + Ssrc.ToString("X8") : Rid;

    /// <summary>
    /// Records a packet and keeps the most recent complete keyframe. Multi-packet frames
    /// share one RTP timestamp, so a keyframe stays open until its marker bit or a new
    /// timestamp arrives.
    /// </summary>
    public void OnPacket(RTPPacket packet, string? codec)
    {
        Interlocked.Increment(ref PacketCount);
        // DAVE/E2EE: the payload is ciphertext plus the 0xFAFA trailer. A codec sniff could
        // false-positive on it, and a cached "keyframe" would be undecodable for a late
        // subscriber, so encrypted layers never inspect or cache payloads. The resend buffer
        // is filled by SfuTrack.WriteRtp regardless, so NACK/RTX still works.
        if (Encrypted) return;
        var payload = packet.GetPayloadBytes();
        var isKeyframe = SfuKeyframeDetector.IsKeyframe(codec, payload, packet.Header.MarkerBit);
        lock (gate)
        {
            if (isKeyframe)
            {
                caching = true;
                cachingTimestamp = packet.Header.Timestamp;
                keyframe.Clear();
                cachedBytes = 0;
                Interlocked.Increment(ref KeyframeCount);
            }
            if (!caching) return;
            if (packet.Header.Timestamp != cachingTimestamp && !isKeyframe)
            {
                caching = false;
                return;
            }
            var bytes = packet.GetBytes();
            if (keyframe.Count >= MaxKeyframePackets || cachedBytes + bytes.Length > MaxKeyframeBytes)
            {
                caching = false;
                keyframe.Clear();
                cachedBytes = 0;
                return;
            }
            keyframe.Add(bytes);
            cachedBytes += bytes.Length;
            if (packet.Header.MarkerBit == 1) caching = false;
        }
    }

    public bool TryGetKeyframe(out IReadOnlyList<byte[]> packets)
    {
        if (Encrypted)
        {
            packets = Array.Empty<byte[]>();
            return false;
        }
        lock (gate)
        {
            packets = keyframe.Count == 0 ? Array.Empty<byte[]>() : keyframe.ToArray();
            return packets.Count > 0;
        }
    }
}
