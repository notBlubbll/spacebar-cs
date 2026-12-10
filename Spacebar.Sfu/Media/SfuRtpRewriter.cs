// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Builds the subscriber's copy of a publisher RTP packet. The publisher SSRC, sequence
/// number, timestamp and marker bit are preserved (the Go SFU's multiplex-track behaviour);
/// only the payload type and header-extension ids are rewritten for the subscriber.
/// </summary>
public static class SfuRtpRewriter
{
    public const string MidUri = "urn:ietf:params:rtp-hdrext:sdes:mid";
    private const ushort OneByteProfile = 0xBEDE;
    private const ushort TwoByteProfileBase = 0x1000;

    public static RTPPacket Rewrite(SfuSubscription subscription, RTPPacket source)
    {
        // DAVE/E2EE: the authenticated header is part of the ciphertext's associated data.
        // Rewriting the payload type or header-extension ids/MID would invalidate it, so an
        // encrypted track is forwarded with its publisher header byte-for-byte unchanged.
        // Tradeoff: the subscriber must accept the publisher's payload type and extension
        // ids (Discord negotiates one codec/PT layout per DAVE session). RTX still wraps the
        // original payload in a fresh header that the receiver depacketises before decrypting.
        if (subscription.Track.Encrypted) return CopyUnchanged(source);

        var src = source.Header;
        var payload = source.GetPayloadBytes();
        var header = new RTPHeader
        {
            Version = src.Version == 0 ? 2 : src.Version,
            PaddingFlag = 0,
            PaddingCount = 0,
            MarkerBit = src.MarkerBit,
            PayloadType = subscription.PayloadType != 0 ? subscription.PayloadType : src.PayloadType,
            SequenceNumber = src.SequenceNumber,
            Timestamp = src.Timestamp,
            SyncSource = src.SyncSource,
            CSRCList = src.CSRCList ?? [],
            CSRCCount = src.CSRCCount,
            PayloadSize = payload.Length,
        };

        var extensions = MapExtensions(subscription, src);
        if (extensions.Count > 0)
        {
            var (profile, extensionPayload) = BuildExtensions(extensions);
            header.ExtensionProfile = profile;
            header.ExtensionPayload = extensionPayload;
            header.ExtensionLength = (ushort)Math.Max(0, (extensionPayload.Length + 3) / 4 - 1);
            header.HeaderExtensionFlag = 1;
        }

        var packet = new RTPPacket(payload.Length);
        packet.Header = header;
        packet.Payload = payload;
        return packet;
    }

    /// <summary>
    /// Exact copy of one RTP packet for a DAVE/E2EE track: every header field, header
    /// extension and payload byte is kept, so the authenticated header is unchanged.
    /// </summary>
    private static RTPPacket CopyUnchanged(RTPPacket source)
    {
        var src = source.Header;
        var payload = source.GetPayloadBytes();
        var header = new RTPHeader
        {
            Version = src.Version,
            PaddingFlag = src.PaddingFlag,
            PaddingCount = src.PaddingCount,
            MarkerBit = src.MarkerBit,
            PayloadType = src.PayloadType,
            SequenceNumber = src.SequenceNumber,
            Timestamp = src.Timestamp,
            SyncSource = src.SyncSource,
            CSRCList = src.CSRCList ?? [],
            CSRCCount = src.CSRCCount,
            ExtensionProfile = src.ExtensionProfile,
            ExtensionLength = src.ExtensionLength,
            ExtensionPayload = src.ExtensionPayload,
            HeaderExtensionFlag = src.HeaderExtensionFlag,
            PayloadSize = payload.Length,
        };
        var packet = new RTPPacket(payload.Length) { Header = header, Payload = payload };
        return packet;
    }

    private static List<(int Id, byte[] Data)> MapExtensions(SfuSubscription subscription, RTPHeader source)
    {
        var result = new List<(int Id, byte[] Data)>();
        if (source.ExtensionPayload is null || source.ExtensionPayload.Length == 0)
        {
            AddMid(subscription, subscription.Subscriber.MidExtensionId, result);
            return result;
        }

        var publisherExtensions = subscription.Track.Publisher.IngressStream(subscription.Track.Kind)
            ?.RemoteTrack?.HeaderExtensions;
        var subscriberExtensions = subscription.Stream?.LocalTrack?.HeaderExtensions;
        var publisherMidId = subscription.Track.Publisher.MidExtensionId;
        var subscriberMidId = subscription.Subscriber.MidExtensionId;

        foreach (var (id, data) in ParseExtensions(source.ExtensionProfile, source.ExtensionPayload))
        {
            if (id == publisherMidId || id == 15)
            {
                AddMid(subscription, subscriberMidId, result);
                continue;
            }
            // SIPSorcery only models a fixed set of extension URIs, so RID/repaired-RID are
            // tracked by the SFU itself rather than through RemoteTrack.HeaderExtensions.
            var publisher = subscription.Track.Publisher;
            if (publisher.RidExtensionId > 0 && id == publisher.RidExtensionId)
            {
                AddExtension(subscription.Subscriber.RidExtensionId, data, result);
                continue;
            }
            if (publisher.RepairedRidExtensionId > 0 && id == publisher.RepairedRidExtensionId)
            {
                AddExtension(subscription.Subscriber.RepairedRidExtensionId, data, result);
                continue;
            }
            if (publisherExtensions is null || !publisherExtensions.TryGetValue(id, out var extension)) continue;
            if (extension.Uri == MidUri)
            {
                AddMid(subscription, subscriberMidId, result);
                continue;
            }
            if (subscriberExtensions is null) continue;
            var target = subscriberExtensions.FirstOrDefault(kv => kv.Value.Uri == extension.Uri);
            if (target.Value is null) continue;
            if (result.All(e => e.Id != target.Key)) result.Add((target.Key, data));
        }

        if (result.All(e => e.Id != subscriberMidId)) AddMid(subscription, subscriberMidId, result);
        return result;
    }

    private static void AddMid(SfuSubscription subscription, int midId, List<(int Id, byte[] Data)> result)
    {
        if (midId <= 0 || subscription.StreamMid is null) return;
        if (result.Any(e => e.Id == midId)) return;
        result.Add((midId, Encoding.ASCII.GetBytes(subscription.StreamMid)));
    }

    private static void AddExtension(int id, byte[] data, List<(int Id, byte[] Data)> result)
    {
        if (id <= 0 || data.Length == 0) return;
        if (result.Any(e => e.Id == id)) return;
        result.Add((id, data));
    }

    /// <summary>Parses one-byte (RFC 8285) and two-byte RTP header extension blocks.</summary>
    public static List<(int Id, byte[] Data)> ParseExtensions(ushort profile, byte[]? payload)
    {
        var result = new List<(int Id, byte[] Data)>();
        if (payload is null || payload.Length == 0) return result;
        if (profile == OneByteProfile)
        {
            var offset = 0;
            while (offset < payload.Length)
            {
                var b = payload[offset++];
                if (b == 0) continue;
                var id = b >> 4;
                if (id == 15) break;
                var length = (b & 0x0F) + 1;
                if (offset + length > payload.Length) break;
                result.Add((id, payload[offset..(offset + length)]));
                offset += length;
            }
        }
        else if ((profile & 0xFFF0) == TwoByteProfileBase)
        {
            var offset = 0;
            while (offset + 1 < payload.Length)
            {
                var id = payload[offset++];
                if (id == 0) continue;
                var length = payload[offset++];
                if (offset + length > payload.Length) break;
                result.Add((id, payload[offset..(offset + length)]));
                offset += length;
            }
        }
        return result;
    }

    /// <summary>Serialises extensions, preferring the compact one-byte form.</summary>
    public static (ushort Profile, byte[] Payload) BuildExtensions(IReadOnlyList<(int Id, byte[] Data)> extensions)
    {
        var oneByte = extensions.All(e => e.Id is > 0 and < 15 && e.Data.Length is > 0 and <= 16);
        if (oneByte)
        {
            var buffer = new List<byte>();
            foreach (var (id, data) in extensions)
            {
                buffer.Add((byte)((id << 4) | (data.Length - 1)));
                buffer.AddRange(data);
            }
            while (buffer.Count % 4 != 0) buffer.Add(0);
            return (OneByteProfile, buffer.ToArray());
        }

        var twoByte = new List<byte>();
        foreach (var (id, data) in extensions)
        {
            if (id is <= 0 or > 255 || data.Length > 255) continue;
            twoByte.Add((byte)id);
            twoByte.Add((byte)data.Length);
            twoByte.AddRange(data);
        }
        while (twoByte.Count % 4 != 0) twoByte.Add(0);
        return ((ushort)TwoByteProfileBase, twoByte.ToArray());
    }
}
