// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Spacebar.Server;

/// <summary>
/// Per-publisher ring of recently forwarded RTP packets, used to answer generic NACK.
/// SIPSorcery's own buffer is tied to its send path (and is internal), while the SFU sends
/// publisher packets on subscriber streams, so it needs its own copy keyed by sequence number.
/// </summary>
public sealed class SfuResendBuffer
{
    private readonly record struct Entry(byte[] Packet, DateTime At);

    private readonly object gate = new();
    private readonly int capacity;
    private readonly TimeSpan maxAge;
    private readonly Dictionary<ushort, Entry> entries = [];
    private readonly Queue<ushort> order = [];

    public SfuResendBuffer(int capacity = 512, TimeSpan? maxAge = null)
    {
        this.capacity = Math.Max(1, capacity);
        this.maxAge = maxAge ?? TimeSpan.FromSeconds(2);
    }

    public int Count { get { lock (gate) return entries.Count; } }

    public void Add(ushort sequenceNumber, byte[] packet, DateTime? at = null)
    {
        var timestamp = at ?? DateTime.UtcNow;
        lock (gate)
        {
            if (entries.ContainsKey(sequenceNumber))
            {
                entries[sequenceNumber] = new Entry(packet, timestamp);
                return;
            }
            entries[sequenceNumber] = new Entry(packet, timestamp);
            order.Enqueue(sequenceNumber);
            while (entries.Count > capacity && order.TryDequeue(out var oldest))
                entries.Remove(oldest);
        }
    }

    public bool Contains(ushort sequenceNumber)
    {
        lock (gate) return entries.ContainsKey(sequenceNumber);
    }

    public bool TryGet(ushort sequenceNumber, out byte[] packet, DateTime? now = null)
    {
        var timestamp = now ?? DateTime.UtcNow;
        lock (gate)
        {
            if (entries.TryGetValue(sequenceNumber, out var entry) && timestamp - entry.At <= maxAge)
            {
                packet = entry.Packet;
                return true;
            }
            if (entry.Packet is not null) entries.Remove(sequenceNumber);
        }
        packet = [];
        return false;
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            order.Clear();
        }
    }
}
