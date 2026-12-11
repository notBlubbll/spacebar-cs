// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text;
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// Op dispatch and the global peer/room registries. Implements the Go IPC surface plus the
/// C#-owned <c>moderate</c>, <c>native</c> and <c>keyframe</c> extensions that
/// <c>PionSignalingAdapter</c> already sends.
/// </summary>
public sealed class SfuEngine : IAsyncDisposable
{
    private const string ImplicitRoomId = "default";
    private readonly object gate = new();
    private readonly SfuOptions options;
    private readonly SipsorceryMedia media;
    private readonly SfuRtcpHandler rtcp;
    private readonly SfuRtpForwarder forwarder = new();
    private readonly Dictionary<string, SfuPeer> peers = [];
    private readonly Dictionary<string, SfuRoom> rooms = [];
    private readonly Dictionary<string, string> voicePeerByUser = [];

    public SfuEngine(SfuOptions options)
    {
        this.options = options;
        media = new SipsorceryMedia(options);
        rtcp = new SfuRtcpHandler(options);
        rtcp.TrackResolver = FindTrackBySsrc;
    }

    /// <summary>Set by the active IPC connection; used for the unsolicited <c>connected</c> frame.</summary>
    public Func<SfuIpcPayload, Task>? SendUnsolicited { get; set; }

    public SfuRtcpHandler Rtcp => rtcp;
    public SfuRtpForwarder Forwarder => forwarder;

    public async Task<SfuIpcResult> HandleAsync(SfuIpcEnvelope request, CancellationToken ct)
    {
        try
        {
            var payload = request.Payload;
            return payload.Type switch
            {
                "ping" => SfuIpcResult.Ok(new SfuIpcPayload { Type = "pong", ClientId = payload.ClientId }),
                "join" => await JoinAsync(payload, ct),
                "leave" => await LeaveAsync(payload),
                "offer" => await OfferAsync(payload, ct),
                "publish" => Publish(payload),
                "stop-publish" => StopPublish(payload),
                "subscribe" => await SubscribeAsync(payload, ct),
                "unsubscribe" => Unsubscribe(payload),
                "moderate" => Moderate(payload),
                "keyframe" => Keyframe(payload),
                "native" => Native(payload),
                "drop" => Drop(payload),
                "stats" => Stats(payload),
                _ => SfuIpcResult.Fail($"unknown message type: {payload.Type}"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return SfuIpcResult.Fail(e.Message);
        }
    }

    private async Task<SfuIpcResult> JoinAsync(SfuIpcPayload p, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(p.ClientId)) return SfuIpcResult.Silence();

        SfuPeer? evicted = null;
        List<SfuSubscription> detached = [];
        SfuPeer peer;
        lock (gate)
        {
            if (peers.ContainsKey(p.ClientId)) return SfuIpcResult.Fail("peer already exists");

            var roomId = string.IsNullOrEmpty(p.RoomId) ? ImplicitRoomId : p.RoomId;
            var roomType = ParseRoomType(p.RoomType);
            if (!options.AllowedRoomTypes.Contains(roomType))
                return SfuIpcResult.Fail($"room type '{roomType}' is not enabled");

            var userId = string.IsNullOrEmpty(p.UserId) ? p.ClientId : p.UserId;

            // One guild/DM voice room per user; stream rooms are exempt.
            if (roomType != SfuRoomType.Stream && voicePeerByUser.TryGetValue(userId, out var existingId) &&
                existingId != p.ClientId && peers.TryGetValue(existingId, out var existing))
            {
                detached = RemovePeerLocked(existing);
                evicted = existing;
            }

            if (!rooms.TryGetValue(roomId, out var room))
                rooms[roomId] = room = new SfuRoom(roomId, roomType);

            peer = new SfuPeer(p.ClientId, userId, roomId, roomType) { Rtcp = rtcp, Encrypted = p.Encrypted ?? false };
            peer.Connection = media.CreatePeerConnection();
            peer.Connection.onconnectionstatechange += state => OnConnectionState(peer, state);
            room.TryAdd(peer);
            peers[p.ClientId] = peer;
            if (roomType != SfuRoomType.Stream) voicePeerByUser[userId] = p.ClientId;
        }

        foreach (var subscription in detached) Detach(subscription);
        if (evicted is not null) await evicted.DisposeAsync();
        return SfuIpcResult.Ok(new SfuIpcPayload { Type = "joined", ClientId = p.ClientId });
    }

    private async Task<SfuIpcResult> LeaveAsync(SfuIpcPayload p)
    {
        SfuPeer? peer = null;
        List<SfuSubscription> detached = [];
        lock (gate)
        {
            if (p.ClientId is not null && peers.TryGetValue(p.ClientId, out var found))
            {
                detached = RemovePeerLocked(found);
                peer = found;
            }
        }
        foreach (var subscription in detached) Detach(subscription);
        if (peer is null) return SfuIpcResult.Fail("peer not found");
        await peer.DisposeAsync();
        return SfuIpcResult.Ok(new SfuIpcPayload { Type = "left", ClientId = p.ClientId ?? "" });
    }

    private async Task<SfuIpcResult> OfferAsync(SfuIpcPayload p, CancellationToken ct)
    {
        SfuPeer? peer;
        lock (gate) peers.TryGetValue(p.ClientId, out peer);
        if (peer is null) return SfuIpcResult.Fail("peer not found");
        if (string.IsNullOrEmpty(p.Sdp)) return SfuIpcResult.Fail("offer sdp is required");

        var answer = await media.CreateAnswerAsync(peer, p.Sdp, ct);
        AttachMediaHandlers(peer);
        return SfuIpcResult.Ok(new SfuIpcPayload
        {
            Type = "answer",
            ClientId = p.ClientId,
            Sdp = answer,
            VideoCodec = peer.SelectedVideoCodec,
        });
    }

    private SfuIpcResult Publish(SfuIpcPayload p)
    {
        SfuPeer? peer;
        lock (gate) peers.TryGetValue(p.ClientId, out peer);
        if (peer is null) return SfuIpcResult.Fail("peer not found");
        var kind = ParseTrackKind(p.TrackType);
        if (kind is null) return SfuIpcResult.Fail("trackType must be 'audio' or 'video'");

        lock (gate)
        {
            var ssrc = p.Ssrc ?? 0;
            var rtx = p.RtxSsrc ?? 0;
            if (peer.PublishedTracks.TryGetValue(kind.Value, out var existing))
            {
                if (!existing.Paused && ssrc == 0) return SfuIpcResult.Fail($"{p.TrackType} track already published");
                existing.Paused = false;
                if (p.Encrypted.HasValue) existing.Encrypted = p.Encrypted.Value;
                if (ssrc != 0) existing.UpdateSsrc(ssrc, rtx);
                SeedLayers(peer, existing, kind.Value);
                peer.IncomingSsrcs = kind == SfuTrackKind.Audio
                    ? peer.IncomingSsrcs with { Audio = existing.SourceSsrc }
                    : peer.IncomingSsrcs with { Video = existing.SourceSsrc, Rtx = existing.RtxSsrc };
                return SfuIpcResult.Silence();
            }

            var track = new SfuTrack(peer, kind.Value, ssrc, rtx)
            {
                Codec = kind == SfuTrackKind.Audio ? "opus" : peer.SelectedVideoCodec ?? "H264",
                PayloadType = kind == SfuTrackKind.Audio ? peer.AudioPayloadType : peer.VideoPayloadType,
                RtxPayloadType = kind == SfuTrackKind.Video ? peer.RtxPayloadType : 0,
                Encrypted = p.Encrypted ?? peer.Encrypted,
                Forward = forwarder.FanOut,
            };
            peer.PublishedTracks[kind.Value] = track;
            peer.IncomingSsrcs = kind == SfuTrackKind.Audio
                ? peer.IncomingSsrcs with { Audio = ssrc }
                : peer.IncomingSsrcs with { Video = ssrc, Rtx = rtx };
            if (ssrc != 0) track.UpdateSsrc(ssrc, rtx);
            SeedLayers(peer, track, kind.Value);
        }
        return SfuIpcResult.Silence();
    }

    private SfuIpcResult StopPublish(SfuIpcPayload p)
    {
        SfuPeer? peer;
        lock (gate) peers.TryGetValue(p.ClientId, out peer);
        if (peer is null) return SfuIpcResult.Fail("peer not found");
        var kind = ParseTrackKind(p.TrackType);
        if (kind is null) return SfuIpcResult.Fail("trackType must be 'audio' or 'video'");

        lock (gate)
        {
            if (!peer.PublishedTracks.TryGetValue(kind.Value, out var track))
                return SfuIpcResult.Fail($"{p.TrackType} track is not published");
            track.Paused = true;
            peer.IncomingSsrcs = kind == SfuTrackKind.Audio
                ? peer.IncomingSsrcs with { Audio = 0 }
                : peer.IncomingSsrcs with { Video = 0, Rtx = 0 };
        }
        return SfuIpcResult.Silence();
    }

    private async Task<SfuIpcResult> SubscribeAsync(SfuIpcPayload p, CancellationToken ct)
    {
        SfuPeer? subscriber;
        SfuPeer? publisher;
        lock (gate)
        {
            peers.TryGetValue(p.ClientId, out subscriber);
            peers.TryGetValue(p.PublisherId ?? "", out publisher);
        }
        if (subscriber is null) return SfuIpcResult.Fail("peer not found");
        if (publisher is null) return SfuIpcResult.Fail("publisher not found");
        var kind = ParseTrackKind(p.TrackType);
        if (kind is null) return SfuIpcResult.Fail("trackType must be 'audio' or 'video'");

        SfuTrack? track = null;
        var deadline = DateTime.UtcNow + options.SubscribeTimeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (gate) publisher.PublishedTracks.TryGetValue(kind.Value, out track);
            if (track is { MediaReady: true, SourceSsrc: not 0 }) break;
            await Task.Delay(50, ct);
        }

        if (track is null) return SfuIpcResult.Fail("publisher track not found");
        if (!track.MediaReady || track.SourceSsrc == 0)
            return SfuIpcResult.Fail("timed out waiting for publisher track");

        SfuSubscription? subscription;
        var switched = false;
        SfuLayer? selected;
        lock (gate)
        {
            var key = publisher.UniqueId + "_" + p.TrackType;
            if (p.Encrypted.HasValue) track.Encrypted = p.Encrypted.Value;
            selected = track.HasLayers ? track.FindLayer(p.Rid, p.Quality) : null;
            if (subscriber.Subscriptions.TryGetValue(key, out var existing))
            {
                // A subscribe with a RID/quality on an existing subscription is a layer switch.
                if ((string.IsNullOrEmpty(p.Rid) && !p.Quality.HasValue) || selected is null || existing.SelectedLayer == selected)
                    return SfuIpcResult.Fail("already subscribed");
                existing.SelectLayer(selected, options.TranslateSequenceNumbers);
                switched = true;
                subscription = existing;
            }
            else
            {
                var payloadType = kind == SfuTrackKind.Audio ? subscriber.AudioPayloadType : subscriber.VideoPayloadType;
                var rtxPayloadType = kind == SfuTrackKind.Video ? subscriber.RtxPayloadType : subscriber.AudioRtxPayloadType;
                subscription = new SfuSubscription(subscriber, track, payloadType, rtxPayloadType)
                {
                    Stream = subscriber.NextEgressStream(kind.Value),
                    RtxSsrc = subscriber.RtxSsrc,
                };
                subscription.SelectLayer(selected, options.TranslateSequenceNumbers);
                if (subscription.Stream is not null)
                    subscription.StreamMid = subscriber.MidFor(kind.Value == SfuTrackKind.Audio, subscription.Stream.Index);
                subscriber.Subscriptions[key] = subscription;
                var current = subscriber.OutgoingSsrcs.GetValueOrDefault(publisher.UserId);
                var forwarded = selected?.Ssrc ?? track.SourceSsrc;
                subscriber.OutgoingSsrcs[publisher.UserId] = kind == SfuTrackKind.Audio
                    ? current with { Audio = forwarded }
                    : current with { Video = forwarded, Rtx = subscriber.RtxSsrc };
            }
            // NACK demux: register every SSRC this subscriber may be sent (source, RTX and all
            // simulcast layers) so SIPSorcery delivers its RTCP feedback to OnRtcp instead of
            // discarding it by LocalTrack.Ssrc mismatch.
            var demuxSsrcs = new List<uint> { track.SourceSsrc, track.RtxSsrc };
            foreach (var layer in track.SnapshotLayers())
            {
                demuxSsrcs.Add(layer.Ssrc);
                demuxSsrcs.Add(layer.RtxSsrc);
            }
            subscriber.RegisterEgressDemuxSsrcs(kind.Value, demuxSsrcs);
        }

        if (subscription is null) return SfuIpcResult.Fail("subscription was not created");
        var ssrcOut = selected?.Ssrc ?? track.SourceSsrc;
        if (!switched)
        {
            subscription.Start(SfuPacer.For(kind.Value));
            lock (track.Subscribers) track.Subscribers.Add(subscription);
        }
        if (track.Encrypted)
        {
            // DAVE/E2EE: the SFU cannot identify, cache or recover a keyframe from opaque
            // ciphertext, so it does not replay one or ask the publisher for one. The
            // publisher is responsible for its own keyframe cadence and late-subscriber
            // recovery; RID/layer selection and RTX still work normally.
            options.WriteLog($"DAVE-encrypted track {track.Id}: skipping cached keyframe and PLI on subscribe.");
        }
        else
        {
            // A cached keyframe lets a late subscriber decode immediately; the PLI is still sent
            // as a safety net (and is the only recovery path when no keyframe was cached).
            if (selected is not null && selected.TryGetKeyframe(out var keyframe)) subscription.EnqueueRange(keyframe);
            rtcp.RequestKeyframe(track, ssrcOut);
        }
        return SfuIpcResult.Ok(new SfuIpcPayload
        {
            Type = "subscribed",
            ClientId = p.ClientId,
            PublisherId = p.PublisherId,
            TrackType = p.TrackType,
            Ssrc = ssrcOut,
            Rid = selected?.Rid,
            Quality = selected?.Quality,
        });
    }

    private SfuIpcResult Unsubscribe(SfuIpcPayload p)
    {
        SfuPeer? subscriber;
        lock (gate) peers.TryGetValue(p.ClientId, out subscriber);
        if (subscriber is null) return SfuIpcResult.Fail("peer not found");
        var kind = ParseTrackKind(p.TrackType);
        if (kind is null) return SfuIpcResult.Fail("trackType must be 'audio' or 'video'");

        SfuSubscription? removed;
        lock (gate)
        {
            var key = (p.PublisherId ?? "") + "_" + p.TrackType;
            if (!subscriber.Subscriptions.Remove(key, out removed))
                return SfuIpcResult.Fail("not subscribed");
            var current = subscriber.OutgoingSsrcs.GetValueOrDefault(p.PublisherId ?? "");
            subscriber.OutgoingSsrcs[p.PublisherId ?? ""] = kind == SfuTrackKind.Audio
                ? current with { Audio = 0 }
                : current with { Video = 0, Rtx = 0 };
        }
        Detach(removed);
        return SfuIpcResult.Silence();
    }

    private SfuIpcResult Moderate(SfuIpcPayload p)
    {
        lock (gate)
        {
            if (!peers.TryGetValue(p.ClientId, out var peer)) return SfuIpcResult.Fail("peer not found");
            if (rooms.TryGetValue(peer.RoomId, out var room))
            {
                // An omitted field keeps its current value, so a deaf-only moderate does not
                // silently unblock audio or video.
                room.ApplyModeration(peer.UniqueId,
                    p.BlockAudio ?? peer.BlockAudio,
                    p.BlockVideo ?? peer.BlockVideo,
                    p.Deaf ?? peer.Deaf);
            }
        }
        return SfuIpcResult.Silence();
    }

    private SfuIpcResult Keyframe(SfuIpcPayload p)
    {
        SfuTrack? track = null;
        lock (gate)
        {
            if (!peers.TryGetValue(p.ClientId, out var peer)) return SfuIpcResult.Fail("peer not found");
            peer.PublishedTracks.TryGetValue(SfuTrackKind.Video, out track);
        }
        if (track is { Encrypted: true })
            options.WriteLog($"DAVE-encrypted track {track.Id}: keyframe request ignored (SFU cannot verify or serve one).");
        else if (track is not null) rtcp.RequestKeyframe(track);
        return SfuIpcResult.Silence();
    }

    /// <summary>Test hook: drop the next N packets of one subscription without pausing the track.</summary>
    private SfuIpcResult Drop(SfuIpcPayload p)
    {
        if (!options.TestHooks) return SfuIpcResult.Fail("test hooks are not enabled");
        lock (gate)
        {
            if (!peers.TryGetValue(p.ClientId, out var subscriber)) return SfuIpcResult.Fail("peer not found");
            if (!peers.TryGetValue(p.PublisherId ?? "", out var publisher)) return SfuIpcResult.Fail("publisher not found");
            var key = publisher.UniqueId + "_" + p.TrackType;
            if (!subscriber.Subscriptions.TryGetValue(key, out var subscription))
                return SfuIpcResult.Fail("not subscribed");
            subscription.DropNext(p.Count ?? 1);
            return SfuIpcResult.Ok(new SfuIpcPayload
            {
                Type = "dropped",
                ClientId = p.ClientId,
                TrackType = p.TrackType,
                Count = p.Count ?? 1,
            });
        }
    }

    /// <summary>RTCP and per-subscription counters, for the harness and for operators.</summary>
    private SfuIpcResult Stats(SfuIpcPayload p)
    {
        long forwarded = 0, dropped = 0;
        var kindFilter = ParseTrackKind(p.TrackType);
        lock (gate)
        {
            var scope = string.IsNullOrEmpty(p.ClientId)
                ? peers.Values
                : peers.Values.Where(peer => peer.UniqueId == p.ClientId);
            foreach (var peer in scope)
                foreach (var subscription in peer.Subscriptions.Values)
                {
                    if (kindFilter is not null && subscription.Track.Kind != kindFilter) continue;
                    forwarded += subscription.ForwardedCount;
                    dropped += subscription.DroppedCount;
                }
        }
        return SfuIpcResult.Ok(new SfuIpcPayload
        {
            Type = "stats",
            ClientId = p.ClientId,
            Nacks = rtcp.Nacks,
            Resends = rtcp.Resends,
            ResendMisses = rtcp.ResendMisses,
            Keyframes = rtcp.KeyframesRelayed,
            PublisherNacks = rtcp.PublisherNacks,
            Forwarded = forwarded,
            Dropped = dropped,
        });
    }

    private SfuIpcResult Native(SfuIpcPayload p)
    {
        lock (gate)
        {
            if (!peers.TryGetValue(p.ClientId, out var peer)) return SfuIpcResult.Fail("peer not found");
            if (p.Encrypted.HasValue) peer.Encrypted = p.Encrypted.Value;
            peer.NativeMode = p.Mode;
            peer.NativeSsrc = p.Ssrc;
        }
        return SfuIpcResult.Ok(new SfuIpcPayload
        {
            Type = "native",
            ClientId = p.ClientId,
            Ssrc = p.Ssrc,
            Mode = p.Mode,
            AudioPayloadType = p.AudioPayloadType,
            VideoPayloadType = p.VideoPayloadType,
            RtxPayloadType = p.RtxPayloadType,
        });
    }

    private void AttachMediaHandlers(SfuPeer peer)
    {
        if (peer.MediaHandlersAttached || peer.Connection is null) return;
        peer.MediaHandlersAttached = true;
        foreach (var stream in peer.AudioStreams)
        {
            var index = stream.Index;
            stream.OnRtpPacketReceivedByIndex += (_, _, _, packet) => OnRtpReceived(peer, SfuTrackKind.Audio, index, packet);
            stream.OnReceiveReportByIndex += (_, _, _, report) => rtcp.OnRtcp(peer, report);
            stream.OnNackReceived += (lost, unsent) => rtcp.OnNackReceived(peer, lost, unsent);
        }
        foreach (var stream in peer.VideoStreams)
        {
            var index = stream.Index;
            stream.OnRtpPacketReceivedByIndex += (_, _, _, packet) => OnRtpReceived(peer, SfuTrackKind.Video, index, packet);
            stream.OnReceiveReportByIndex += (_, _, _, report) => rtcp.OnRtcp(peer, report);
            stream.OnNackReceived += (lost, unsent) => rtcp.OnNackReceived(peer, lost, unsent);
        }
        options.WriteLog($"Media handlers attached for {peer.UniqueId}: {peer.AudioIngressStreams.Count} audio in, " +
                         $"{peer.AudioEgressStreams.Count} audio out, {peer.VideoIngressStreams.Count} video in, " +
                         $"{peer.VideoEgressStreams.Count} video out.");
    }

    private void OnRtpReceived(SfuPeer peer, SfuTrackKind kind, int index, RTPPacket packet)
    {
        var ssrc = packet.Header.SyncSource;
        var rid = ReadRid(peer, packet);
        SfuTrack? track;
        SfuLayer? layer = null;
        lock (gate)
        {
            if (!peer.PublishedTracks.TryGetValue(kind, out track))
            {
                track = new SfuTrack(peer, kind, ssrc)
                {
                    Codec = kind == SfuTrackKind.Audio ? "opus" : peer.SelectedVideoCodec ?? "H264",
                    PayloadType = packet.Header.PayloadType,
                    Encrypted = peer.Encrypted,
                    Forward = forwarder.FanOut,
                };
                peer.PublishedTracks[kind] = track;
                SeedLayers(peer, track, kind);
            }

            if (track.RtxSsrc != 0 && ssrc == track.RtxSsrc)
            {
                track.MarkMediaReady();
                var recovered = RecoverRtxPacket(track, packet);
                if (recovered is null) return; // no matching original; nothing to forward
                packet = recovered;
                ssrc = packet.Header.SyncSource;
            }

            if (track.HasLayers)
            {
                layer = track.GetOrAddLayer(ssrc, rid, QualityFor(peer, kind, rid, ssrc));
            }
            else if (!track.AdoptSsrc(ssrc))
            {
                options.WriteLog($"Dropping RTP from {peer.UniqueId} {kind} ssrc={ssrc:X8}; track already bound to {track.SourceSsrc:X8}.");
                return;
            }
        }
        track.WriteRtp(packet, layer);
    }

    private static void SeedLayers(SfuPeer peer, SfuTrack track, SfuTrackKind kind)
    {
        if (kind == SfuTrackKind.Rtx) return;
        var specs = kind == SfuTrackKind.Audio ? peer.AudioSimulcast : peer.VideoSimulcast;
        foreach (var spec in specs)
        {
            var layer = track.GetOrAddLayer(spec.Ssrc, spec.Rid, spec.Quality);
            if (spec.MaxWidth.HasValue) layer.MaxWidth = spec.MaxWidth;
            if (spec.MaxHeight.HasValue) layer.MaxHeight = spec.MaxHeight;
            if (spec.MaxFramerate.HasValue) layer.MaxFramerate = spec.MaxFramerate;
        }
    }

    private static int QualityFor(SfuPeer peer, SfuTrackKind kind, string? rid, uint ssrc)
    {
        var specs = kind == SfuTrackKind.Audio ? peer.AudioSimulcast : peer.VideoSimulcast;
        foreach (var spec in specs)
        {
            if (!string.IsNullOrEmpty(rid) && string.Equals(spec.Rid, rid, StringComparison.OrdinalIgnoreCase))
                return spec.Quality;
            if (ssrc != 0 && spec.Ssrc == ssrc) return spec.Quality;
        }
        return -1; // let the track assign the next rank
    }

    private static string? ReadRid(SfuPeer peer, RTPPacket packet)
    {
        if (peer.RidExtensionId <= 0 || packet.Header.ExtensionPayload is not { Length: > 0 } payload) return null;
        foreach (var (id, data) in SfuRtpRewriter.ParseExtensions(packet.Header.ExtensionProfile, payload))
            if (id == peer.RidExtensionId && data.Length > 0) return Encoding.ASCII.GetString(data);
        return null;
    }

    /// <summary>RFC 4588 depacketisation: the RTX payload starts with the original sequence number.</summary>
    private static RTPPacket? RecoverRtxPacket(SfuTrack track, RTPPacket packet)
    {
        var payload = packet.GetPayloadBytes();
        if (payload.Length < 2) return null;
        var originalSequence = (ushort)((payload[0] << 8) | payload[1]);
        if (track.ResendBuffer.TryGet(originalSequence, out var original)) return new RTPPacket(original);
        foreach (var candidate in track.SnapshotLayers())
            if (candidate.ResendBuffer.TryGet(originalSequence, out original)) return new RTPPacket(original);
        return null;
    }

    private SfuTrack? FindTrackBySsrc(uint ssrc)
    {
        if (ssrc == 0) return null;
        lock (gate)
        {
            foreach (var peer in peers.Values)
                foreach (var track in peer.PublishedTracks.Values)
                    if (track.SourceSsrc == ssrc || (track.RtxSsrc != 0 && track.RtxSsrc == ssrc) ||
                        track.LayerBySsrc(ssrc) is not null)
                        return track;
        }
        return null;
    }

    private void OnConnectionState(SfuPeer peer, RTCPeerConnectionState state)
    {
        if (state != RTCPeerConnectionState.connected) return;
        peer.MarkConnected();
        var send = SendUnsolicited;
        if (send is not null) _ = SendConnectedAsync(peer, send);
    }

    private async Task SendConnectedAsync(SfuPeer peer, Func<SfuIpcPayload, Task> send)
    {
        try { await send(new SfuIpcPayload { Type = "connected", ClientId = peer.UniqueId }); }
        catch { /* the IPC connection may already be gone */ }
    }

    /// <summary>
    /// Removes a peer from the registries. Caller holds <see cref="gate"/>; the returned
    /// subscriptions must be detached after the gate is released, never while holding it.
    /// </summary>
    private List<SfuSubscription> RemovePeerLocked(SfuPeer peer)
    {
        var detached = new List<SfuSubscription>();
        peers.Remove(peer.UniqueId);
        if (rooms.TryGetValue(peer.RoomId, out var room))
        {
            room.Remove(peer.UniqueId, out _);
            if (room.Count == 0) rooms.Remove(room.Id);
        }
        if (voicePeerByUser.TryGetValue(peer.UserId, out var id) && id == peer.UniqueId)
            voicePeerByUser.Remove(peer.UserId);
        foreach (var other in peers.Values)
        {
            foreach (var key in other.Subscriptions
                         .Where(kv => kv.Value.Track.Publisher.UniqueId == peer.UniqueId)
                         .Select(kv => kv.Key).ToList())
            {
                detached.Add(other.Subscriptions[key]);
                other.Subscriptions.Remove(key);
            }
        }
        foreach (var subscription in peer.Subscriptions.Values) detached.Add(subscription);
        peer.Subscriptions.Clear();
        return detached;
    }

    /// <summary>Stops a subscription and unlinks it from its publisher track. Never called under gate.</summary>
    private static void Detach(SfuSubscription subscription)
    {
        subscription.Stop();
        lock (subscription.Track.Subscribers) subscription.Track.Subscribers.Remove(subscription);
    }

    public async Task RemoveAllPeersAsync()
    {
        List<SfuPeer> all;
        lock (gate)
        {
            all = [.. peers.Values];
            peers.Clear();
            rooms.Clear();
            voicePeerByUser.Clear();
        }
        foreach (var peer in all) await peer.DisposeAsync();
    }

    private static SfuRoomType ParseRoomType(string? value) => value?.ToLowerInvariant() switch
    {
        "dm-voice" or "dmvoice" or "dm" => SfuRoomType.DmVoice,
        "stream" => SfuRoomType.Stream,
        _ => SfuRoomType.GuildVoice,
    };

    private static SfuTrackKind? ParseTrackKind(string? value) => value?.ToLowerInvariant() switch
    {
        "audio" => SfuTrackKind.Audio,
        "video" => SfuTrackKind.Video,
        "rtx" => SfuTrackKind.Rtx,
        _ => null,
    };

    public async ValueTask DisposeAsync()
    {
        await RemoveAllPeersAsync();
        media.Dispose();
    }
}
