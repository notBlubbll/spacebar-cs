// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

/// <summary>
/// Room registry and membership. Enforces the Spacebar policy: a user may be in only one
/// guild-voice or DM-voice room, but in any number of stream rooms. In plain IPC mode (join
/// carries only clientId) every peer lands in one implicit room, matching the Go SFU, which
/// has no room concept at all.
/// </summary>
public sealed class SfuRoom
{
    private readonly Dictionary<string, SfuPeer> peers = [];

    public SfuRoom(string id, SfuRoomType type)
    {
        Id = id;
        Type = type;
    }

    public string Id { get; }
    public SfuRoomType Type { get; }
    public IReadOnlyCollection<SfuPeer> Peers => peers.Values;
    public int Count => peers.Count;

    public bool TryGet(string clientId, out SfuPeer peer) => peers.TryGetValue(clientId, out peer!);
    public bool Contains(string clientId) => peers.ContainsKey(clientId);

    public bool TryAdd(SfuPeer peer)
    {
        peer.RoomId = Id;
        peer.RoomType = Type;
        return peers.TryAdd(peer.UniqueId, peer);
    }

    public bool Remove(string clientId, out SfuPeer? peer) => peers.Remove(clientId, out peer);

    public void ApplyModeration(string clientId, bool blockAudio, bool blockVideo, bool deaf)
    {
        if (!peers.TryGetValue(clientId, out var peer)) return;
        peer.BlockAudio = blockAudio;
        peer.BlockVideo = blockVideo;
        peer.Deaf = deaf;
        // Moderation uses its own flag so unblocking never resumes a track that stop-publish
        // stopped (and vice versa). The forwarder drops a blocked publisher's packets.
        foreach (var track in peer.PublishedTracks.Values)
        {
            track.Blocked = (track.Kind == SfuTrackKind.Audio && blockAudio) ||
                            (track.Kind == SfuTrackKind.Video && blockVideo);
        }
        // Deaf stops inbound audio only. Video subscriptions keep flowing; the forwarder also
        // checks Subscriber.Deaf for audio, this pause just discards what is already queued.
        foreach (var subscription in peer.Subscriptions.Values)
            if (subscription.Track.Kind == SfuTrackKind.Audio) subscription.Paused = deaf;
    }

    public SfuPeer[] Snapshot()
    {
        lock (peers) return [.. peers.Values];
    }
}
