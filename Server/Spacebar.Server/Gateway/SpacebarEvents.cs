// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Threading.Channels;

namespace Spacebar.Server;

/// <summary>Local delivery of committed events to sockets identified as a specific recipient.</summary>
public sealed class SpacebarEvents
{
    private readonly Lock gate = new();
    private readonly Dictionary<long, HashSet<Subscription>> byUser = [];

    internal sealed record Dispatch(string Name, JsonElement Data, long? PresenceUser = null, long? PresenceGuild = null,
        RemoteAccess? Access = null, string? Transaction = null, bool SessionControl = false);
    internal Action<NativePublication>? Replicate { get; set; }
    internal GatewayDeviceLocks? DeviceLocks { get; set; }

    internal sealed class Subscription(long user, string session)
    {
        internal long User { get; } = user;
        internal string Session { get; } = session;
        internal HashSet<(long Guild, long User)> PresenceWatches { get; } = [];
        internal Channel<Dispatch> Queue { get; } = Channel.CreateBounded<Dispatch>(new BoundedChannelOptions(256) { SingleReader = true });
        internal volatile bool Overflow;
        internal volatile bool Resync;
        private readonly HashSet<string> transactions = new(StringComparer.Ordinal);
        private readonly Queue<string> history = new();

        internal void Enqueue(Dispatch message)
        {
            // All callers hold the owner's gate. One transaction can arrive via different upstream routing keys.
            if (message.Transaction is { } tx)
            {
                if (!transactions.Add(tx)) return;
                history.Enqueue(tx);
                if (history.Count > 512) transactions.Remove(history.Dequeue());
            }
            if (Queue.Writer.TryWrite(message)) return;
            Overflow = true;
            Queue.Writer.TryComplete();
        }
    }

    /// <summary>The publisher selects the recipient after its resource authorization checks.</summary>
    public void PublishToUser(long userId, string name, object data) => PublishExcept(userId, name, data, null);

    internal void PublishExcept(long userId, string name, object data, Subscription? exclude)
    {
        lock (gate)
        {
            byUser.TryGetValue(userId, out var subscribers);
            if (subscribers == null && Replicate == null) return;
            var value = JsonSerializer.SerializeToElement(data);
            Replicate?.Invoke(new("recipient", userId, null, name, value));
            if (subscribers != null) foreach (var socket in subscribers) if (socket != exclude) socket.Enqueue(new(name, value));
        }
    }

    internal void PublishToSession(long user, string session, string name, object data)
    {
        lock (gate)
        {
            var value = JsonSerializer.SerializeToElement(data);
            Replicate?.Invoke(new("device", user, session, name, value));
            if (byUser.TryGetValue(user, out var subscribers)) foreach (var socket in subscribers)
                if (socket.Session == session) socket.Enqueue(new(name, value));
        }
    }

    internal Subscription Subscribe(long user, string session)
    {
        lock (gate)
        {
            if (!byUser.TryGetValue(user, out var group)) byUser.Add(user, group = []);
            var subscription = new Subscription(user, session);
            group.Add(subscription);
            return subscription;
        }
    }

    internal bool Unsubscribe(Subscription subscription)
    {
        lock (gate)
        {
            var group = byUser[subscription.User];
            group.Remove(subscription);
            if (group.Count == 0) byUser.Remove(subscription.User);
            subscription.Queue.Writer.TryComplete();
            return !group.Any(s => s.Session == subscription.Session);
        }
    }

    internal bool Watch(Subscription subscription, long guild, long user)
    {
        lock (gate)
        {
            if (subscription.PresenceWatches.Contains((guild, user))) return false;
            if (subscription.PresenceWatches.Count >= 10000) throw new GatewayError(4008, "Too many presence subscriptions");
            return subscription.PresenceWatches.Add((guild, user));
        }
    }

    // A presence watch can deliver only a server-built public presence, never another user's event queue.
    // The reader re-checks friendship or guild membership before delivering it.
    internal void PublishPresence(long subject, object data, HashSet<long> audience, Subscription? exclude)
    {
        var presence = JsonSerializer.SerializeToElement(data);
        Replicate?.Invoke(new("presence", subject, null, "PRESENCE_UPDATE", presence));
        DeliverPresence(subject, presence, audience, exclude, null);
    }

    internal void DeliverPresence(long subject, JsonElement presence, HashSet<long> audience, Subscription? exclude, string? transaction)
    {
        lock (gate)
        {
            foreach (var (recipient, group) in byUser)
            foreach (var socket in group)
            {
                if (socket == exclude) continue;
                if (subject == recipient || audience.Contains(recipient))
                    socket.Enqueue(new("PRESENCE_UPDATE", presence, subject, Transaction: transaction));
                else foreach (var watch in socket.PresenceWatches)
                    if (watch.User == subject) socket.Enqueue(new("PRESENCE_UPDATE", presence, subject, watch.Guild, Transaction: transaction));
            }
        }
    }

    internal long[] ConnectedUsers() { lock (gate) return byUser.Keys.ToArray(); }

    internal void Deliver(long user, string? session, Dispatch message)
    {
        lock (gate) if (byUser.TryGetValue(user, out var sockets))
            foreach (var socket in sockets) if (session == null || session == socket.Session) socket.Enqueue(message);
    }

    internal void SignalGap()
    {
        lock (gate) foreach (var group in byUser.Values) foreach (var socket in group)
        {
            socket.Resync = true;
            socket.Queue.Writer.TryComplete();
        }
    }
}
