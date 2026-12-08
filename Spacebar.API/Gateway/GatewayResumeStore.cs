// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

/// <summary>Short-lived, process-local gateway resume state. All operations are protected by SpacebarEvents' gate.</summary>
internal sealed class GatewayResumeStore
{
    internal const int ReplayFramesPerSession = 250;
    internal const int PendingEventsPerSession = 256;
    internal const int MaxSessions = 4096;
    internal const long MaxBytesPerSession = 2 * 1024 * 1024;
    internal const long MaxBytes = 64 * 1024 * 1024;
    internal static readonly TimeSpan ResumeWindow = TimeSpan.FromSeconds(90);

    internal sealed record Frame(long Sequence, string Name, JsonElement Data, RemoteAccess? Access,
        long? PresenceUser, long? PresenceGuild, int Bytes);

    internal sealed class State(long user, string session, string device, SpacebarEvents.Subscription subscription,
        GatewayDeviceLocks.Lease? lease, Func<bool, Task> cleanup, object owner)
    {
        internal long User { get; } = user;
        internal string Session { get; } = session;
        internal string Device { get; } = device;
        internal SpacebarEvents.Subscription Subscription { get; } = subscription;
        internal GatewayDeviceLocks.Lease? Lease { get; } = lease;
        internal Func<bool, Task> Cleanup { get; set; } = cleanup;
        internal object Owner { get; set; } = owner;
        internal List<Frame> Replay { get; } = [];
        internal Queue<SpacebarEvents.Dispatch> Pending { get; } = [];
        internal long NextSequence;
        internal long DroppedThrough = -1;
        internal long Bytes;
        internal bool Detached;
        internal bool Resuming;
        internal bool Overflowed;
        internal bool Terminal;
        internal bool LastLocal;
        internal DateTimeOffset ExpiresAt;
        internal Timer? Expiry;
    }

    internal sealed record Resumed(State State, Frame[] Replay, SpacebarEvents.Dispatch[] Pending);
    internal sealed record Closed(bool Owned, bool Detached, bool LastLocal);
    private readonly Dictionary<string, State> sessions = new(StringComparer.Ordinal);
    private long bytes;

    // Caller holds SpacebarEvents.gate.
    internal State? Create(long user, string session, string device, SpacebarEvents.Subscription subscription,
        GatewayDeviceLocks.Lease? lease, Func<bool, Task> cleanup, object owner)
    {
        if (sessions.Count >= MaxSessions || sessions.ContainsKey(session)) return null;
        var state = new State(user, session, device, subscription, lease, cleanup, owner);
        sessions.Add(session, state);
        return state;
    }

    internal bool Record(State? state, long sequence, string name, JsonElement data, RemoteAccess? access = null,
        long? presenceUser = null, long? presenceGuild = null)
    {
        if (state == null || !sessions.TryGetValue(state.Session, out var current) || current != state || state.Terminal || state.Overflowed) return false;
        int size = Measure(name, data);
        if (size > MaxBytesPerSession || state.Bytes + size > MaxBytesPerSession || bytes + size > MaxBytes)
        {
            Overflow(state);
            return false;
        }
        var frame = new Frame(sequence, name, data.Clone(), access, presenceUser, presenceGuild, size);
        state.Replay.Add(frame);
        state.Bytes += size;
        bytes += size;
        while (state.Replay.Count > ReplayFramesPerSession)
        {
            var removed = state.Replay[0];
            state.Replay.RemoveAt(0);
            state.DroppedThrough = Math.Max(state.DroppedThrough, removed.Sequence);
            ReleaseBytes(state, removed.Bytes);
        }
        return true;
    }

    // Caller holds SpacebarEvents.gate.
    internal bool QueueDetached(State? state, SpacebarEvents.Dispatch message)
    {
        if (state == null || !sessions.TryGetValue(state.Session, out var current) || current != state || !state.Detached || state.Terminal || state.Overflowed)
            return false;
        if (message.Name is "SB_SESSION_REMOVE" or "SB_SESSION_CLOSE")
        {
            state.Terminal = true;
            return false;
        }
        int size = Measure(message.Name, message.Data);
        if (state.Pending.Count >= PendingEventsPerSession || size > MaxBytesPerSession || state.Bytes + size > MaxBytesPerSession || bytes + size > MaxBytes)
        {
            Overflow(state);
            return false;
        }
        state.Pending.Enqueue(message with { Data = message.Data.Clone() });
        state.Bytes += size;
        bytes += size;
        return true;
    }

    // Caller holds SpacebarEvents.gate. Authentication is checked by the gateway before this is called.
    internal Resumed? TryResume(string session, long user, string device, long sequence, bool resync)
    {
        if (!sessions.TryGetValue(session, out var state) || !state.Detached || state.Resuming || state.User != user || state.Device != device ||
            state.Terminal || state.Overflowed || resync || sequence < state.DroppedThrough || sequence < 0 || sequence >= state.NextSequence)
            return null;
        state.Resuming = true;
        state.Expiry?.Dispose();
        state.Expiry = null;
        var frames = state.Replay.Where(frame => frame.Sequence > sequence).ToArray();
        return new(state, frames, []);
    }

    // Pops exactly one pending item (oldest first). Deliberately NOT a snapshot-and-clear: if the
    // caller fails to deliver a later item (send/permission-check throws, or the connection drops
    // again mid-resume), every item not yet popped is still sitting here, intact, for the next
    // resume attempt instead of being silently destroyed by an eager upfront drain.
    internal SpacebarEvents.Dispatch? Dequeue(State state)
    {
        if (!state.Pending.TryDequeue(out var item)) return null;
        ReleaseBytes(state, Measure(item.Name, item.Data));
        return item;
    }

    internal bool Detach(State? state, Action<string> expire)
    {
        if (state == null || !sessions.TryGetValue(state.Session, out var current) || current != state || state.Terminal || state.Overflowed)
            return false;
        state.Detached = true;
        state.Resuming = false;
        state.ExpiresAt = DateTimeOffset.UtcNow + ResumeWindow;
        state.Expiry?.Dispose();
        state.Expiry = new Timer(_ => expire(state.Session), null, ResumeWindow, Timeout.InfiniteTimeSpan);
        return true;
    }

    internal Closed Close(State state, object owner, bool resumable, Func<bool, Task> cleanup, Action<string> expire, Func<bool> removeSubscription)
    {
        if (sessions.GetValueOrDefault(state.Session) != state || state.Owner != owner) return new(false, false, false);
        state.Cleanup = cleanup;
        if (resumable && Detach(state, expire)) return new(true, true, false);
        Remove(state.Session);
        state.LastLocal = removeSubscription();
        return new(true, false, state.LastLocal);
    }

    internal bool Transfer(State state, object owner, Func<bool, Task> cleanup)
    {
        if (sessions.GetValueOrDefault(state.Session) != state || !state.Resuming || state.Terminal || state.Overflowed) return false;
        state.Owner = owner;
        state.Cleanup = cleanup;
        state.Detached = true;
        return true;
    }

    internal void AbortResume(State state, Action<string> expire)
    {
        if (sessions.GetValueOrDefault(state.Session) != state || !state.Resuming) return;
        state.Resuming = false;
        state.Detached = true;
        state.ExpiresAt = DateTimeOffset.UtcNow + ResumeWindow;
        state.Expiry?.Dispose();
        state.Expiry = new Timer(_ => expire(state.Session), null, ResumeWindow, Timeout.InfiniteTimeSpan);
    }

    internal State? Remove(string session)
    {
        if (!sessions.Remove(session, out var state)) return null;
        state.Expiry?.Dispose();
        state.Expiry = null;
        bytes -= state.Bytes;
        state.Bytes = 0;
        state.Replay.Clear();
        state.Pending.Clear();
        return state;
    }

    internal State? Find(string session) => sessions.GetValueOrDefault(session);

    // Snapshot (not a live view) of sessions that are resumable right now with no connection
    // currently attached or contesting them - used only to drain the store cleanly on shutdown.
    internal State[] AllDetached() => sessions.Values.Where(s => s.Detached && !s.Resuming).ToArray();

    internal State? Expire(string session)
    {
        if (!sessions.TryGetValue(session, out var state) || !state.Terminal && (!state.Detached || state.ExpiresAt > DateTimeOffset.UtcNow)) return null;
        return Remove(session);
    }

    private void Overflow(State state)
    {
        state.Overflowed = true;
        foreach (var frame in state.Replay) ReleaseBytes(state, frame.Bytes);
        state.Replay.Clear();
        foreach (var item in state.Pending) ReleaseBytes(state, Measure(item.Name, item.Data));
        state.Pending.Clear();
    }

    private void ReleaseBytes(State state, int amount)
    {
        state.Bytes -= amount;
        bytes -= amount;
    }

    private static int Measure(string name, JsonElement data) => checked(name.Length * 2 + JsonSerializer.SerializeToUtf8Bytes(data).Length + 64);
}
