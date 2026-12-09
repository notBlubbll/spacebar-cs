// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Data.SqlClient;
using System.Text.Json;
using System.Threading.Channels;

namespace Spacebar.Server;

/// <summary>Local delivery of committed events to sockets identified as a specific recipient.</summary>
public sealed class SpacebarEvents
{
    private readonly Lock gate = new();
    private readonly Dictionary<long, HashSet<Subscription>> byUser = [];
    private readonly GatewayResumeStore resumes = new();

    // No separate hosted-service registration needed: SpacebarEvents is already a DI singleton
    // (AddSingleton<SpacebarEvents>() in Program.cs), so constructor injection of
    // IHostApplicationLifetime - always registered by the generic host - needs no further wiring.
    // A session still owned by a live connection does not need this: that connection's own Run()
    // loop already observes ApplicationStopping and exits through its normal, non-resumable close
    // path. Only a DETACHED session (no connection attached, just waiting out its resume window)
    // would otherwise be silently abandoned - its Timer simply stops existing with the process,
    // with its "mark offline if this was the user's last session" cleanup never run.
    // The parameter stays optional/nullable so Previews/Tests/Program.cs's own `new SpacebarEvents()`
    // (outside a DI container, no host lifetime to observe) keeps compiling unchanged.
    public SpacebarEvents(Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null)
    {
        lifetime?.ApplicationStopping.Register(() =>
        {
            try { DrainResumeStates().GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or OperationCanceledException or Microsoft.Data.SqlClient.SqlException or ObjectDisposedException) { }
        });
    }

    private async Task DrainResumeStates()
    {
        List<(GatewayResumeStore.State State, bool LastLocal)> drained;
        lock (gate)
        {
            drained = [];
            foreach (var state in resumes.AllDetached())
            {
                var removed = resumes.Remove(state.Session);
                if (removed != null) drained.Add((removed, RemoveSubscription(removed.Subscription)));
            }
        }
        foreach (var (state, lastLocal) in drained)
        {
            try { await state.Cleanup(lastLocal); }
            catch (Exception e) when (e is IOException or OperationCanceledException or Microsoft.Data.SqlClient.SqlException or ObjectDisposedException) { }
        }
    }

    internal sealed record Dispatch(string Name, JsonElement Data, long? PresenceUser = null, long? PresenceGuild = null,
        RemoteAccess? Access = null, string? Transaction = null, bool SessionControl = false);
    internal Action<NativePublication>? Replicate { get; set; }
    internal GatewayDeviceLocks? DeviceLocks { get; set; }

    internal sealed class Subscription(long user, string session)
    {
        internal long User { get; } = user;
        internal string Session { get; } = session;
        // Identify.ts:151-152 values, kept so a RESUMEd socket filters exactly like the original
        // connection (Resume.ts:44 restores both from the previous socket).
        internal bool IsBot;
        internal long Intents;
        // Identify's large_threshold, restored by Resume.ts:44 so a later op 8 filters the same way.
        internal int Threshold = 250;
        // guild id -> this socket's member-list subscription (ranges, list key and per-socket views).
        internal Dictionary<long, MemberListSubscription> MemberLists { get; } = [];
        // LazyRequest.ts syncThreadList's per-socket WeakMap<socket, Set<guild>>, persisted with the
        // subscription so a resumed socket does not receive its thread list twice.
        internal HashSet<long> SyncedThreadGuilds { get; } = [];
        internal HashSet<(long Guild, long User)> PresenceWatches { get; } = [];
        internal Channel<Dispatch> Queue { get; } = Channel.CreateBounded<Dispatch>(new BoundedChannelOptions(256) { SingleReader = true });
        internal volatile bool Overflow;
        internal volatile bool Resync;
        internal volatile bool Detached;
        internal GatewayResumeStore.State? ResumeState;
        // Opcode 8 (RequestGuildMembers) moderator rate window: guild id -> Environment.TickCount64
        // of this socket's last full-list request that was answered with chunks (RequestGuildMembers.ts).
        // Touched only from this subscription's own connection loop, exactly as upstream keeps the
        // per-socket map.
        internal Dictionary<long, long> MemberListRequests { get; } = [];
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
            if (Detached && ResumeState is { } state)
            {
                if (Owner!.resumes.QueueDetached(state, message)) return;
                if (state.Terminal) { Owner.ExpireResume(state.Session); return; }
                Overflow = true;
                return;
            }
            if (Queue.Writer.TryWrite(message)) return;
            Overflow = true;
            Queue.Writer.TryComplete();
        }

        internal SpacebarEvents? Owner { get; set; }
    }

    /// <summary>The publisher selects the recipient after its resource authorization checks.</summary>
    public void PublishToUser(long userId, string name, object data)
    {
        PublishExcept(userId, name, data, null);
        // Living-room disconnect is not a route: upstream emits it from voice occupancy changes.
        // Channel hide/delete and guild removal publish the events below without a voice opcode.
        if (name is "VOICE_STATE_UPDATE" or "GUILD_MEMBER_REMOVE" or "CHANNEL_UPDATE" or "CHANNEL_DELETE")
            GuildEndpoints.ObserveRoomTransition(this, name, data);
    }

    /// <summary>Publish to every connected user who is a member of the guild, on every process that
    /// shares this database. The event is addressed to the guild and replicated as such; each process
    /// resolves its own connected members and applies the event's audience rule (Gateway/Replication/
    /// GuildAudience.cs) per receiver, so a member lacking the right a given event demands (for example
    /// MANAGE_GUILD for GUILD_INTEGRATIONS_UPDATE) does not receive it.</summary>
    public void PublishToGuild(long guildId, string name, object data) => PublishGuild(guildId, name, data, null);

    // Overload that can keep one socket out of the local fan-out (identify's own presence echo).
    internal void PublishGuild(long guildId, string name, object data, Subscription? exclude)
    {
        var value = JsonSerializer.SerializeToElement(data);
        lock (gate) Replicate?.Invoke(new("guild", guildId, null, name, value));
        // Local fan-out to this process's own connected members. In local mode (no transport) this is
        // the only delivery; with a transport the frame is not echoed back (same-source discard), so
        // this is never a duplicate of what the router delivers.
        if (GuildStoreFactory is { } resolver) _ = DeliverToGuildMembers(resolver, guildId, name, value, exclude);
    }

    // Opens a connection for one guild-audience lookup. Set by GatewayReplication in every mode (it
    // always holds SpacebarDatabase). The connection, not a GuildStore, is created per call because
    // GuildStore does not own/dispose its connection and the store is used read-only for the
    // audience sweep. Optional and unset-safe: Previews/Tests construct SpacebarEvents without a
    // database and simply have no guild audience to deliver to.
    internal Func<CancellationToken, Task<SqlConnection>>? GuildStoreFactory { get; set; }

    private async Task DeliverToGuildMembers(Func<CancellationToken, Task<SqlConnection>> factory, long guildId, string name, JsonElement value, Subscription? exclude = null)
    {
        // The address is the publishing process's guild; the audience rule comes from the ported
        // upstream switch and is applied per receiver from current SQL state.
        var access = RemoteAccess.From(new ReplicationEnvelope(AccountSql.Id(guildId), name, value, guildId, null, null, null, null, null, "guild", null, 0));
        if (access == null) return;
        List<(long User, RemoteAccess Access)> receivers;
        try
        {
            await using var db = await factory(CancellationToken.None);
            var store = new GuildStore(db, null, CancellationToken.None);
            var rule = new AudienceRule(access.Kind, access.Guild, access.Channel, access.Required);
            long[] connected;
            lock (gate) connected = byUser.Keys.ToArray();
            var allowed = await AudienceRule.Receivers(store, rule, connected);
            receivers = allowed.Select(user => (user, access)).ToList();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or Microsoft.Data.SqlClient.SqlException or ObjectDisposedException) { return; }
        if (receivers.Count == 0) return;
        var transaction = Guid.NewGuid().ToString("N");
        lock (gate)
            foreach (var (user, itemAccess) in receivers)
                if (byUser.TryGetValue(user, out var sockets))
                    foreach (var socket in sockets) if (socket != exclude) socket.Enqueue(new(name, value, Access: itemAccess, Transaction: transaction));
    }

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
            // A locally removed/closed session must close its socket with the session-control path
            // (op 9 + 4006 for SB_SESSION_REMOVE, op 7 reconnect for SB_SESSION_CLOSE) exactly as
            // the replicated path does (ReplicationRouter.cs), not be delivered as a normal dispatch.
            bool control = name is "SB_SESSION_CLOSE" or "SB_SESSION_REMOVE";
            if (byUser.TryGetValue(user, out var subscribers)) foreach (var socket in subscribers)
                if (socket.Session == session) socket.Enqueue(new(name, value, SessionControl: control));
        }
    }

    internal readonly record struct GatewaySessionView(long UserId, string SessionId, int ReadyState, bool Detached, int Queued);

    // OPERATOR introspect. byUser is the live registry, including resume-window sockets that are
    // detached. A subscription still attached to Run is ws readyState 1; a detached resume window
    // has no socket, so it is 3. Queued is the detached pending list, or the live channel depth.
    internal GatewaySessionView[] GatewaySessions()
    {
        lock (gate)
        {
            var list = new List<GatewaySessionView>();
            foreach (var group in byUser.Values)
                foreach (var socket in group)
                {
                    int queued = socket.Detached && socket.ResumeState is { } waiting
                        ? waiting.Pending.Count
                        : socket.Queue.Reader.CanCount ? socket.Queue.Reader.Count : 0;
                    list.Add(new(socket.User, socket.ResumeState?.Session ?? socket.Session, socket.Detached ? 3 : 1, socket.Detached, queued));
                }
            return list.ToArray();
        }
    }

    internal Subscription Subscribe(long user, string session)
    {
        lock (gate)
        {
            if (!byUser.TryGetValue(user, out var group)) byUser.Add(user, group = []);
            var subscription = new Subscription(user, session);
            subscription.Owner = this;
            group.Add(subscription);
            return subscription;
        }
    }

    // "session" is the gateway-level resume token advertised to the client as READY's session_id
    // (and echoed back on RESUME) - NOT subscription.Session, which is the stable auth device/session
    // row id used for presence/device routing. Keying the resume store by the device id would make
    // TryResume's lookup by the client's actual session_id miss every time, and would collide if the
    // same device/session ever opened two concurrent gateway connections.
    internal GatewayResumeStore.State? CreateResume(Subscription subscription, string session, string device, GatewayDeviceLocks.Lease? lease, Func<bool, Task> cleanup, object owner)
    {
        lock (gate)
        {
            var state = resumes.Create(subscription.User, session, device, subscription, lease, cleanup, owner);
            subscription.ResumeState = state;
            return state;
        }
    }

    internal GatewayResumeStore.Resumed? TryResume(string session, long user, string device, long sequence, bool resync)
    {
        lock (gate)
        {
            var result = resumes.TryResume(session, user, device, sequence, resync);
            if (result == null) return null;
            var sub = result.State.Subscription;
            if (!byUser.TryGetValue(sub.User, out var group) || !group.Contains(sub)) { resumes.Remove(result.State.Session); return null; }
            return result;
        }
    }

    // Pops exactly one pending (detached-window) event, if any, keeping the state Resuming/Detached
    // throughout so a newly-arriving live event is still safely folded into the same queue instead of
    // racing the drain. Call in a loop until it returns null, then call FinishResume. If the caller's
    // own delivery of a popped item throws (send failure, permission-check exception), everything
    // still unpopped remains intact in the store for a future resume attempt - nothing is discarded
    // up front the way a single eager snapshot-and-clear would discard it.
    internal SpacebarEvents.Dispatch? DequeueResumePending(GatewayResumeStore.State state)
    {
        lock (gate)
        {
            if (resumes.Find(state.Session) != state || !state.Resuming) return null;
            return resumes.Dequeue(state);
        }
    }

    // Only call once DequeueResumePending has drained to null. Returns false (not an exception) if the
    // state was invalidated while still mid-delivery (overflowed/terminated concurrently) so the
    // caller can reject the resume instead of sending RESUMED over a state that no longer exists.
    internal bool FinishResume(GatewayResumeStore.State state)
    {
        lock (gate)
        {
            if (resumes.Find(state.Session) != state || !state.Resuming || state.Terminal || state.Overflowed) return false;
            state.Resuming = false;
            state.Detached = false;
            state.Subscription.Detached = false;
            state.Subscription.Overflow = false;
            state.Subscription.Resync = false;
            return true;
        }
    }

    internal void MarkTerminal(GatewayResumeStore.State? state)
    {
        lock (gate)
        {
            if (state == null || resumes.Find(state.Session) != state) return;
            state.Terminal = true;
            if (state.Detached) ExpireResume(state.Session);
        }
    }

    internal bool TransferResume(GatewayResumeStore.State state, object owner, Func<bool, Task> cleanup)
    {
        lock (gate)
        {
            if (!resumes.Transfer(state, owner, cleanup)) return false;
            return true;
        }
    }

    internal GatewayResumeStore.Closed CloseResume(GatewayResumeStore.State state, object owner, bool resumable, Func<bool, Task> cleanup)
    {
        lock (gate)
        {
            var result = resumes.Close(state, owner, resumable, cleanup, ExpireResume,
                () => RemoveSubscription(state.Subscription));
            if (!result.Detached) return result;
            var subscription = state.Subscription;
            subscription.Detached = true;
            while (subscription.Queue.Reader.TryRead(out var item))
                if (!resumes.QueueDetached(state, item)) { state.Overflowed = true; break; }
            if (!state.Overflowed) return result;
            resumes.Remove(state.Session);
            bool last = RemoveSubscription(subscription);
            return new(result.Owned, false, last);
        }
    }

    internal void AbortResume(GatewayResumeStore.State state)
    {
        lock (gate) resumes.AbortResume(state, ExpireResume);
    }

    internal async Task TerminateResume(GatewayResumeStore.State? state)
    {
        GatewayResumeStore.State? removed;
        lock (gate)
        {
            if (state == null || resumes.Find(state.Session) != state) return;
            removed = resumes.Remove(state.Session);
            if (removed != null) removed.LastLocal = RemoveSubscription(removed.Subscription);
        }
        if (removed != null) await removed.Cleanup(removed.LastLocal);
    }

    private void ExpireResume(string session) => _ = ExpireResumeAsync(session);

    private async Task ExpireResumeAsync(string session)
    {
        GatewayResumeStore.State? removed;
        lock (gate)
        {
            removed = resumes.Expire(session);
            if (removed != null) removed.LastLocal = RemoveSubscription(removed.Subscription);
        }
        if (removed != null)
        {
            try { await removed.Cleanup(removed.LastLocal); }
            catch (Exception e) when (e is IOException or OperationCanceledException or Microsoft.Data.SqlClient.SqlException or ObjectDisposedException) { }
        }
    }

    private bool RemoveSubscription(Subscription subscription)
    {
        if (!byUser.TryGetValue(subscription.User, out var group)) return true;
        group.Remove(subscription);
        if (group.Count == 0) byUser.Remove(subscription.User);
        subscription.Detached = false;
        subscription.Queue.Writer.TryComplete();
        return !group.Any(s => s.Session == subscription.Session);
    }

    internal bool Unsubscribe(Subscription subscription)
    {
        lock (gate)
        {
            return RemoveSubscription(subscription);
        }
    }

    internal bool RecordDispatch(GatewayResumeStore.State? state, long sequence, string name, object data,
        RemoteAccess? access = null, long? presenceUser = null, long? presenceGuild = null)
    {
        lock (gate)
        {
            if (state == null || resumes.Find(state.Session) != state) return false;
            state.NextSequence = Math.Max(state.NextSequence, sequence + 1);
            if (name == "READY") return true;
            return resumes.Record(state, sequence, name, JsonSerializer.SerializeToElement(data), access, presenceUser, presenceGuild);
        }
    }

    // A null/absent resume state (always true before IDENTIFY/RESUME has created one) means "no
    // resync needed yet", not "resync needed": the main receive loop checks this on every iteration,
    // including the very first one on a fresh, unauthenticated connection, and must not bounce it
    // before it ever gets a chance to send IDENTIFY or RESUME.
    internal bool IsResumeResync(GatewayResumeStore.State? state)
    {
        lock (gate) return state != null && (state.Overflowed || state.Terminal || state.Subscription.Resync);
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
