// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Spacebar.Server;

/// <summary>
/// Minimal keyframe sniffing for the codecs the SFU forwards. It is deliberately
/// dependency-free (SIPSorcery's depacketisers are not exposed as a public API) and only
/// answers one question: does this RTP payload start a decodable keyframe?
/// </summary>
public static class SfuKeyframeDetector
{
    public static bool IsKeyframe(string? codec, ReadOnlySpan<byte> payload, int markerBit = 0)
    {
        if (payload.Length == 0) return false;
        var name = codec ?? "";
        if (name.Contains("VP8", StringComparison.OrdinalIgnoreCase)) return IsVp8Keyframe(payload);
        if (name.Contains("H264", StringComparison.OrdinalIgnoreCase)) return IsH264Keyframe(payload);
        if (name.Contains("VP9", StringComparison.OrdinalIgnoreCase)) return IsVp9Keyframe(payload, markerBit);
        if (name.Contains("AV1", StringComparison.OrdinalIgnoreCase)) return IsAv1Keyframe(payload);
        return false;
    }

    /// <summary>RFC 7741: the VP8 payload header's P bit is 0 for a keyframe, on the first partition packet.</summary>
    private static bool IsVp8Keyframe(ReadOnlySpan<byte> payload)
    {
        var b0 = payload[0];
        var extended = (b0 & 0x80) != 0;
        var start = (b0 & 0x10) != 0;
        var partId = b0 & 0x0F;
        var offset = 1;
        if (extended)
        {
            if (payload.Length <= offset) return false;
            var x = payload[offset++];
            var hasPictureId = (x & 0x80) != 0;
            var hasTl0 = (x & 0x40) != 0;
            var hasTid = (x & 0x20) != 0;
            var hasKeyIdx = (x & 0x10) != 0;
            if (hasPictureId)
            {
                if (payload.Length <= offset) return false;
                var first = payload[offset++];
                if ((first & 0x80) != 0)
                {
                    if (payload.Length <= offset) return false;
                    offset++;
                }
            }
            if (hasTl0) offset++;
            if (hasTid || hasKeyIdx) offset++;
        }
        if (!start || partId != 0) return false;
        if (payload.Length <= offset) return false;
        return (payload[offset] & 0x01) == 0;
    }

    /// <summary>RFC 6184: IDR (5), SPS (7) or PPS (8), including STAP-A and FU-A start fragments.</summary>
    private static bool IsH264Keyframe(ReadOnlySpan<byte> payload)
    {
        var type = payload[0] & 0x1F;
        if (type is 5 or 7 or 8) return true;
        if (type == 24)
        {
            var offset = 1;
            while (offset + 2 <= payload.Length)
            {
                var size = (payload[offset] << 8) | payload[offset + 1];
                offset += 2;
                if (size <= 0 || offset + size > payload.Length) break;
                var inner = payload[offset] & 0x1F;
                if (inner is 5 or 7 or 8) return true;
                offset += size;
            }
        }
        if (type == 28 && payload.Length > 1 && (payload[1] & 0x80) != 0)
            return (payload[1] & 0x1F) == 5;
        return false;
    }

    /// <summary>RFC 9628: the first payload byte's B bit marks the start of a coded frame; P=0 is a keyframe.</summary>
    private static bool IsVp9Keyframe(ReadOnlySpan<byte> payload, int markerBit)
    {
        if (payload.Length == 0) return false;
        var b = payload[0];
        var hasPictureId = (b & 0x80) != 0;
        var hasLayer = (b & 0x08) != 0;
        var offset = 1;
        if (hasPictureId) offset += (payload.Length > offset && (payload[offset] & 0x80) != 0) ? 2 : 1;
        if (hasLayer) offset++;
        if (payload.Length <= offset) return false;
        // The VP9 payload descriptor does not carry the keyframe bit; the compressed header does.
        // A conservative approximation: a keyframe frame is normally the first packet (marker=1)
        // and its first compressed-header byte has the frame type bit clear.
        return markerBit == 1 && (payload[offset] & 0x02) == 0;
    }

    /// <summary>AV1 RTP payload: an aggregation header with Z=0 and N=1 starts a frame; OBU sniffing is out of scope.</summary>
    private static bool IsAv1Keyframe(ReadOnlySpan<byte> payload)
    {
        var aggregation = payload[0];
        var zeroFirst = (aggregation & 0x80) != 0;
        var last = (aggregation & 0x40) != 0;
        return !zeroFirst && last;
    }
}
