// SPDX-License-Identifier: AGPL-3.0-or-later
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// One participant: its <see cref="RTCPeerConnection"/>, the master send tracks added at offer
/// time, the published tracks it has announced and the subscriptions it has requested.
/// </summary>
public sealed class SfuPeer : IAsyncDisposable
{
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SfuPeer(string uniqueId, string userId, string roomId, SfuRoomType roomType)
    {
        UniqueId = uniqueId;
        UserId = userId;
        RoomId = roomId;
        RoomType = roomType;
    }

    public string UniqueId { get; }
    public string UserId { get; set; }
    public string RoomId { get; set; }
    public SfuRoomType RoomType { get; set; }

    public RTCPeerConnection? Connection { get; internal set; }
    public MediaStreamTrack? AudioMasterTrack { get; internal set; }
    public MediaStreamTrack? VideoMasterTrack { get; internal set; }
    public string? SelectedVideoCodec { get; internal set; }
    public int AudioPayloadType { get; internal set; }
    public int VideoPayloadType { get; internal set; }
    public int RtxPayloadType { get; internal set; }
    public int AudioRtxPayloadType { get; internal set; }

    /// <summary>RTX SSRC advertised in this peer's answer (0 when RTX was not offered).</summary>
    public uint RtxSsrc { get; internal set; }
    public int RidExtensionId { get; internal set; }
    public int RepairedRidExtensionId { get; internal set; }
    public List<SimulcastLayer> VideoSimulcast { get; } = [];
    public List<SimulcastLayer> AudioSimulcast { get; } = [];

    public SfuSsrcs IncomingSsrcs { get; set; }
    public Dictionary<string, SfuSsrcs> OutgoingSsrcs { get; } = [];
    public Dictionary<SfuTrackKind, SfuTrack> PublishedTracks { get; } = [];
    public Dictionary<string, SfuSubscription> Subscriptions { get; } = [];

    public List<MediaStream> AudioStreams { get; } = [];
    public List<MediaStream> VideoStreams { get; } = [];
    public List<MediaStream> AudioIngressStreams { get; } = [];
    public List<MediaStream> VideoIngressStreams { get; } = [];
    public List<MediaStream> AudioEgressStreams { get; } = [];
    public List<MediaStream> VideoEgressStreams { get; } = [];
    public Dictionary<(bool Audio, int Index), string> StreamMids { get; } = [];
    public int MidExtensionId { get; set; } = 1;
    public bool MediaHandlersAttached { get; set; }

    public bool BlockAudio { get; set; }
    public bool BlockVideo { get; set; }
    public bool Deaf { get; set; }

    /// <summary>DAVE/E2EE negotiated for this peer; inherited by tracks created without an explicit flag.</summary>
    public bool Encrypted { get; set; }

    private readonly Dictionary<SfuTrackKind, int> egressCursor = [];

    public MediaStream? IngressStream(SfuTrackKind kind) =>
        (kind == SfuTrackKind.Audio ? AudioIngressStreams : VideoIngressStreams).FirstOrDefault();

    /// <summary>Round-robins subscriptions over the negotiated receive m-lines.</summary>
    public MediaStream? NextEgressStream(SfuTrackKind kind)
    {
        var streams = kind == SfuTrackKind.Audio ? AudioEgressStreams : VideoEgressStreams;
        if (streams.Count == 0) return null;
        egressCursor.TryGetValue(kind, out var cursor);
        var stream = streams[cursor % streams.Count];
        egressCursor[kind] = (cursor + 1) % streams.Count;
        return stream;
    }

    public string? MidFor(bool audio, int index) =>
        StreamMids.GetValueOrDefault((audio, index));

    /// <summary>
    /// Registers publisher SSRCs in every egress LocalTrack's SdpSsrc dictionary. SIPSorcery's
    /// RTPSession demux (GetMediaStream(ssrc) via MediaStreamTrack.IsSsrcMatch) accepts a track
    /// whose Ssrc matches OR whose SdpSsrc contains the SSRC. Egress preserves the publisher
    /// SSRC while LocalTrack.Ssrc is the SFU's own advertised SSRC, so without this registration
    /// a receiver NACK/PLI (MediaSSRC = publisher SSRC) matches no stream, GetMediaStream(compound)
    /// returns null, and RaiseOnReceiveReportByIndex never fires. SDP generation uses
    /// LocalTrack.Ssrc only, so this adds no a=ssrc lines to answers. Called at subscribe/switch
    /// and lazily on first fan-out of a (new) SSRC.
    /// </summary>
    public void RegisterEgressDemuxSsrcs(SfuTrackKind kind, IEnumerable<uint> ssrcs)
    {
        var egress = kind == SfuTrackKind.Audio ? AudioEgressStreams : VideoEgressStreams;
        var all = kind == SfuTrackKind.Audio ? AudioStreams : VideoStreams;
        var streams = egress.Count > 0 ? egress : all;
        foreach (var stream in streams)
        {
            var local = stream.LocalTrack;
            if (local is null) continue;
            foreach (var ssrc in ssrcs)
            {
                if (ssrc == 0 || local.SdpSsrc.ContainsKey(ssrc)) continue;
                local.SdpSsrc[ssrc] = new SDPSsrcAttribute(ssrc, null, null);
            }
        }
    }

    public void RegisterEgressDemuxSsrc(SfuTrackKind kind, uint ssrc) =>
        RegisterEgressDemuxSsrcs(kind, [ssrc]);

    public void ClearStreams()
    {
        AudioStreams.Clear();
        VideoStreams.Clear();
        AudioIngressStreams.Clear();
        VideoIngressStreams.Clear();
        AudioEgressStreams.Clear();
        VideoEgressStreams.Clear();
        StreamMids.Clear();
        egressCursor.Clear();
    }

    public bool Connected => connected.Task.IsCompletedSuccessfully;
    public Task ConnectedTask => connected.Task;

    public void MarkConnected() => connected.TrySetResult();

    public async Task WhenConnectedAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (Connected) return;
        await connected.Task.WaitAsync(timeout, ct);
    }

    public SfuRtcpHandler? Rtcp { get; internal set; }
    public string? NativeMode { get; set; }
    public uint? NativeSsrc { get; set; }

    public void RequestKeyframe()
    {
        if (PublishedTracks.TryGetValue(SfuTrackKind.Video, out var video))
            Rtcp?.RequestKeyframe(video);
    }

    public async ValueTask DisposeAsync()
    {
        try { Connection?.close(); } catch { /* best effort */ }
        try { Connection?.Dispose(); } catch { /* best effort */ }
        Connection = null;
        connected.TrySetCanceled();
        foreach (var subscription in Subscriptions.Values)
        {
            subscription.Stop();
            lock (subscription.Track.Subscribers) subscription.Track.Subscribers.Remove(subscription);
        }
        foreach (var track in PublishedTracks.Values)
        {
            lock (track.Subscribers) track.Subscribers.Clear();
        }
        PublishedTracks.Clear();
        Subscriptions.Clear();
        OutgoingSsrcs.Clear();
        ClearStreams();
        await ValueTask.CompletedTask;
    }
}

/// <summary>One simulcast encoding announced in an offer: RID, SSRC (may be 0) and quality rank.
/// MaxWidth/MaxHeight/MaxFramerate carry the a=rid restriction parameters when the offer
/// declares them (RFC 8858); they are advisory publisher declarations, parsed and stored
/// but not enforced by the SFU (see README "Known limitations").</summary>
public readonly record struct SimulcastLayer(string Rid, uint Ssrc, int Quality, int? MaxWidth = null, int? MaxHeight = null, double? MaxFramerate = null);
