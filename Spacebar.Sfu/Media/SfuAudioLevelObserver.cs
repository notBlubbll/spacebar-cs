// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Optional RFC 6464 audio-level observer. The gateway's SPEAKING opcode stays authoritative;
/// this only exposes what the RTP header extension says, for diagnostics or a future
/// server-side speaking indicator. Opaque DAVE payloads do not hide the header extension.
/// </summary>
public sealed class SfuAudioLevelObserver
{
    public const string Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";

    public event Action<SfuPeer, int>? LevelChanged;

    private int lastLevel = -1;

    public void Observe(SfuPeer peer, RTPHeader header, IReadOnlyDictionary<int, RTPHeaderExtension>? extensions)
    {
        if (extensions is null || header.ExtensionPayload is null) return;
        var id = extensions.FirstOrDefault(kv => kv.Value.Uri == Uri).Key;
        if (id == 0) return;
        foreach (var (extensionId, data) in SfuRtpRewriter.ParseExtensions(header.ExtensionProfile, header.ExtensionPayload))
        {
            if (extensionId != id || data.Length == 0) continue;
            var level = data[0] & 0x7F;
            if (level == lastLevel) continue;
            lastLevel = level;
            LevelChanged?.Invoke(peer, level);
        }
    }
}
