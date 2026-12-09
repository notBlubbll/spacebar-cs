// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss-full 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   src/api/routes/channels/#channel_id/{call/index,call/ring,call/stop-ringing,voice-status}.ts
//   src/api/routes/channels/#channel_id/pins.ts (the "/ack" route only -- pin/unpin/list already
//     live in Chat/ReactionsAndPins.cs, owned by another slice)
//   src/api/routes/guilds/#guild_id/voice-states/#user_id/index.ts (the GET route only -- PATCH
//     already lives in Guilds/**, owned by another slice)
//   src/database/voice/PrivateCalls.ts (ring/stop-ringing semantics; no upstream SQL table -- see
//     Data/Entities/PrivateCall.cs)
//   src/gateway/opcodes/{CallConnect,StreamSetPaused}.ts (called from the dispatch site in
//     Gateway/GatewayEndpoints.cs; kept here because this file is the one place this slice may add
//     code without touching another feature's existing file)
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    // CallConnect.ts/StreamSetPaused.ts have no configurable limits upstream; these mirror the only
    // two upstream constants that matter here (PrivateCalls.ts RING_TIMEOUT, call/index.ts's reuse of
    // limits.channel.maxGroupDmRecipients -- the latter is read through ChatPolicy's own fixed
    // whitelist in Chat/ChatPolicy.cs, which this slice may not extend, so it is a local constant here).
    private const int RingTimeoutSeconds = 60;
    private const int DefaultMaxRingRecipients = 25; // limits.channel.maxGroupDmRecipients default
    private const ulong SetVoiceChannelStatus = 1UL << 48; // Permissions.ts SET_VOICE_CHANNEL_STATUS
    // PrivateCalls.ts:39-42 uses the configured default region, not a literal. Resolved from the
    // same Spacebar:regions:default configuration key the admin system page reads (IConfiguration
    // via the root resolved in MapCalls); "spacebar" is only the fallback when it is unset.
    private static string DefaultCallRegion =>
        callsRoot?.GetService(typeof(IConfiguration)) is IConfiguration config
            ? config["Spacebar:regions:default"] ?? "spacebar"
            : "spacebar";

    public static void MapCalls(this WebApplication app)
    {
        // Resolved per request, never held: hosted providers are fine to capture, scoped ones are not.
        callsRoot = app.Services;
        const string channel = "/api/channels/{channelId}";
        void Map(string verb, string path, Func<Request, Task<IResult>> handle) =>
            app.MapMethods(path, [verb], (Func<HttpContext, Task<IResult>>)(http => Run(http, handle)));

        Map("GET", channel + "/call", GetCall);
        Map("PATCH", channel + "/call", PatchCall);
        Map("POST", channel + "/call/ring", PostRing);
        Map("POST", channel + "/call/stop-ringing", PostStopRinging);
        Map("PUT", channel + "/voice-status", PutVoiceStatus);
        Map("POST", channel + "/pins/ack", PostPinsAck);
        Map("GET", "/api/guilds/{guildId}/voice-states/{userId}", GetGuildVoiceState);
    }

    // ---- shared DM-call helpers -------------------------------------------------------------

    // call/index.ts assertRecipient: a DM/group-DM channel AND the caller is one of its recipients.
    // Deliberately independent of the generic View-permission probe GetChannel() uses: a user who left
    // a group DM (closed=1 row still present) must get the same 404 upstream gives, not a 403.
    private static async Task<Channel> GetCallChannel(Request r)
    {
        var channel = await r.FindChannel(r.ChannelId) ?? throw new ChatError(404, 10003, "Unknown Channel");
        if (!channel.Dm) throw new ChatError(404, 10003, "Unknown Channel");
        // Plain recipient probe on the request's own connection (inside the ambient scope).
        bool callRecipient;
        await using (var gate = EfChatReads.Bound(r.Db))
            callRecipient = await EfChatReads.IsRecipient(gate, r.Ct, channel.Id, r.User);
        if (!callRecipient)
            throw new ChatError(404, 10003, "Unknown Channel");
        return channel;
    }

    private static List<long>? RingRecipients(JsonObject body, int limit)
    {
        if (body["recipients"] is not JsonArray array) return null;
        var ids = array.Select(x => Snowflake(x?.ToString(), "recipients")).Distinct().ToList();
        if (ids.Count > limit) throw Invalid($"Must be {limit} or fewer in length.");
        return ids;
    }

    private static async Task<int> MaxRingRecipients(Request r) =>
        (await ChatPolicy.Load(r)).Number("limits_channel_maxGroupDmRecipients", DefaultMaxRingRecipients);

    // dbo.private_calls.ringing is a JSON object of {user_id: ring-timeout-utc}; expired entries are
    // dropped lazily on every touch (ParseRinging) AND actively at the timeout (RingTimers, below),
    // which is what upstream's setTimeout-driven stopRinging does (PrivateCalls.ts RING_TIMEOUT).
    private static Dictionary<string, DateTime> ParseRinging(string? raw)
    {
        var state = string.IsNullOrEmpty(raw) ? null : JsonSerializer.Deserialize<Dictionary<string, DateTime>>(raw);
        state ??= new Dictionary<string, DateTime>();
        var now = DateTime.UtcNow;
        foreach (var key in state.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) state.Remove(key);
        return state;
    }

    private static async Task PublishCallUpdate(Request r, long channelId, Dictionary<string, DateTime> ringing)
    {
        // Use the request's own connection/transaction: opening a second connection inside the
        // request's ambient TransactionScope promotes to MSDTC / fails with a pending transaction.
        List<long> memberIds;
        await using (var ef = EfChatReads.Bound(r.Db))
            memberIds = await EfChatReads.RecipientIds(ef, r.Ct, channelId);
        var payload = CallUpdatePayload(channelId, ringing);
        var events = r.Services.GetRequiredService<SpacebarEvents>();
        foreach (var user in memberIds) events.PublishToUser(user, "CALL_UPDATE", payload);
    }

    // CallUpdateEvent to every recipient of the channel. Shared by the request paths (which pass their
    // request's services) and by the ring-expiry timer (which has no request).
    private static async Task PublishCallUpdateTo(IServiceProvider services, long channelId, Dictionary<string, DateTime> ringing)
    {
        await using var conn = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(CancellationToken.None);
        // Plain recipient read on this background connection (no ambient transaction).
        List<long> memberIds;
        await using (var ef = EfChatReads.Bound(conn))
            memberIds = await EfChatReads.RecipientIds(ef, CancellationToken.None, channelId);
        var payload = CallUpdatePayload(channelId, ringing);
        var events = services.GetRequiredService<SpacebarEvents>();
        foreach (var user in memberIds) events.PublishToUser(user, "CALL_UPDATE", payload);
    }

    // PrivateCalls.ts `rings`: one in-process timer per (channel, recipient) that ends an unanswered
    // ring after RING_TIMEOUT and pushes CALL_UPDATE with the emptied ring list. Timers are per
    // process like upstream's Map (a second instance simply finds nothing left to prune lazily).
    private static IServiceProvider? callsRoot;
    private static readonly ConcurrentDictionary<(long Channel, string User), Timer> RingTimers = new();

    private static void ArmRingTimers(long channelId, Dictionary<string, DateTime> ringing, Dictionary<string, DateTime> before)
    {
        foreach (var id in ringing.Keys.Where(k => !before.ContainsKey(k)))
        {
            var key = (channelId, id);
            if (RingTimers.TryGetValue(key, out var existing)) existing.Dispose();
            RingTimers[key] = new Timer(_ => _ = RingExpired(channelId, id), null, TimeSpan.FromSeconds(RingTimeoutSeconds), Timeout.InfiniteTimeSpan);
        }
    }

    private static async Task RingExpired(long channelId, string userId)
    {
        RingTimers.TryRemove((channelId, userId), out var timer);
        timer?.Dispose();
        var services = callsRoot;
        if (services is null) return;
        try
        {
            await using var db = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(CancellationToken.None);
            var store = new GuildStore(db, null, CancellationToken.None);
            var raw = (await store.Rows("SELECT ringing FROM dbo.private_calls WITH (UPDLOCK,HOLDLOCK) WHERE channel_id=@c", ("c", channelId))).SingleOrDefault()?["ringing"] as string;
            // ParseRinging drops timestamps that have already passed. The timer fires at that same
            // instant, so the user is often gone before Remove and the emptied CALL_UPDATE is skipped.
            var original = string.IsNullOrEmpty(raw) ? [] : JsonSerializer.Deserialize<Dictionary<string, DateTime>>(raw) ?? [];
            if (!original.ContainsKey(userId)) return;
            var state = ParseRinging(raw);
            state.Remove(userId);
            await store.Write("UPDATE dbo.private_calls SET ringing=@r,updated_at=SYSUTCDATETIME() WHERE channel_id=@c",
                ("c", channelId), ("r", JsonSerializer.Serialize(state)));
            await PublishCallUpdateTo(services, channelId, state);
        }
        catch (Exception e) { Console.Error.WriteLine("[Calls] ring expiry failed: " + e.Message); }
    }

    private static async Task<Dictionary<string, DateTime>> MutateRing(Request r, long channelId, Action<Dictionary<string, DateTime>> mutate)
    {
        var raw = (await r.Rows("SELECT ringing FROM dbo.private_calls WITH (UPDLOCK,HOLDLOCK) WHERE channel_id=@c",
            row => row.GetString(0), ("@c", channelId))).SingleOrDefault();
        var state = ParseRinging(raw);
        mutate(state);
        var json = JsonSerializer.Serialize(state);
        await r.Execute("""
            UPDATE dbo.private_calls SET ringing=@r,updated_at=SYSUTCDATETIME() WHERE channel_id=@c;
            IF @@ROWCOUNT=0 INSERT dbo.private_calls(channel_id,region,ringing,updated_at) VALUES(@c,@region,@r,SYSUTCDATETIME());
            """, ("@c", channelId), ("@r", json), ("@region", DefaultCallRegion));
        return state;
    }

    private static async Task<HashSet<long>> BlockedAmong(Request r, long userId, List<long> others)
    {
        if (others.Count == 0) return [];
        await using var ef = EfChatReads.Bound(r.Db);
        var blocked = await ef.Relationships.Where(rel => rel.Type == 2 &&
                ((rel.FromId == userId && others.Contains(rel.ToId)) || (rel.ToId == userId && others.Contains(rel.FromId))))
            .Select(rel => rel.FromId == userId ? rel.ToId : rel.FromId)
            .ToListAsync(r.Ct);
        return blocked.ToHashSet();
    }

    private static JsonObject CallUpdatePayload(long channelId, Dictionary<string, DateTime> ringing) => new()
    {
        ["channel_id"] = Id(channelId),
        ["message_id"] = null,
        ["region"] = DefaultCallRegion,
        ["ringing"] = new JsonArray(ringing.Keys.Select(id => (JsonNode)id).ToArray()),
        ["ongoing_rings"] = new JsonObject(ringing.Keys.Select(id => new KeyValuePair<string, JsonNode?>(id, new JsonObject()))),
    };

    // call/ring.ts: ring every recipient (or the requested subset), excluding the ringer, anyone
    // already connected to the channel's voice state, and anyone in a blocked relationship with the
    // ringer either direction. Each new ring gets its RING_TIMEOUT timer (PrivateCalls.ts rings map).
    private static async Task Ring(Request r, long channelId, long ringerId, List<long>? recipients)
    {
        // Two plain reads on the request's own connection, inside the ambient scope.
        List<long> members;
        HashSet<long> inCall;
        await using (var ef = EfChatReads.Bound(r.Db))
        {
            members = await EfChatReads.RecipientIds(ef, r.Ct, channelId);
            inCall = (await EfChatReads.DmVoiceUsers(ef, r.Ct, channelId)).ToHashSet();
        }
        var candidates = members.Where(id => id != ringerId && (recipients == null || recipients.Count == 0 || recipients.Contains(id))).ToList();
        if (candidates.Count == 0) return;
        var blocked = await BlockedAmong(r, ringerId, candidates);
        var targets = candidates.Where(id => !inCall.Contains(id) && !blocked.Contains(id)).ToList();
        if (targets.Count == 0) return;
        var timeout = DateTime.UtcNow.AddSeconds(RingTimeoutSeconds);
        var before = await CurrentRinging(r, channelId);
        var state = await MutateRing(r, channelId, s => { foreach (var id in targets) s[Id(id)] = timeout; });
        ArmRingTimers(channelId, state, before);
        var payload = CallUpdatePayload(channelId, state);
        foreach (var user in members) r.NotifyUser(user, "CALL_UPDATE", payload);
    }

    private static async Task<Dictionary<string, DateTime>> CurrentRinging(Request r, long channelId)
    {
        var raw = (await r.Rows("SELECT ringing FROM dbo.private_calls WITH (UPDLOCK,HOLDLOCK) WHERE channel_id=@c",
            row => row.GetString(0), ("@c", channelId))).SingleOrDefault();
        return ParseRinging(raw);
    }

    private static void CancelRingTimers(long channelId, IEnumerable<string> userIds)
    {
        foreach (var id in userIds)
            if (RingTimers.TryRemove((channelId, id), out var timer)) timer.Dispose();
    }

    // call/stop-ringing.ts: defaults to "just me" when no explicit recipient list is given (answering
    // or declining your own ring), but accepts an explicit subset the same as ring.ts.
    private static async Task StopRinging(Request r, long channelId, List<long> recipients)
    {
        bool changed = false;
        var state = await MutateRing(r, channelId, s => { foreach (var id in recipients) changed |= s.Remove(Id(id)); });
        if (changed)
        {
            CancelRingTimers(channelId, recipients.Select(Id));
            await PublishCallUpdate(r, channelId, state);
        }
    }

    private static async Task<IResult> GetCall(Request r)
    {
        await GetCallChannel(r);
        return Results.Json(new { ringable = true });
    }

    private static async Task<IResult> PatchCall(Request r)
    {
        await GetCallChannel(r);
        return Results.NoContent();
    }

    private static async Task<IResult> PostRing(Request r)
    {
        var ch = await GetCallChannel(r);
        var body = await r.Body();
        await Ring(r, ch.Id, r.User, RingRecipients(body, await MaxRingRecipients(r)));
        return Results.NoContent();
    }

    private static async Task<IResult> PostStopRinging(Request r)
    {
        var ch = await GetCallChannel(r);
        var body = await r.Body();
        await StopRinging(r, ch.Id, RingRecipients(body, await MaxRingRecipients(r)) ?? [r.User]);
        return Results.NoContent();
    }

    // ---- voice-status.ts ---------------------------------------------------------------------

    private static async Task<IResult> PutVoiceStatus(Request r)
    {
        var ch = await r.FindChannel(r.ChannelId) ?? throw new ChatError(404, 10003, "Unknown Channel");
        if (ch.Guild == null || ch.Type != 2) throw new ChatError(404, 10003, "Unknown Channel");
        var body = await r.Body();
        var raw = Text(body, "status");
        var status = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        if (status is { Length: > 500 }) status = status[..500];

        var manage = await ChannelAccess.HasAsync(r.Db, r.User, ch.Id, GuildPerm.Channels, r.Ct);
        var setStatus = await ChannelAccess.HasAsync(r.Db, r.User, ch.Id, SetVoiceChannelStatus, r.Ct);
        // Plain voice-state probe on the request's own connection.
        bool connected;
        await using (var voice = EfChatReads.Bound(r.Db))
            connected = await EfChatReads.InVoice(voice, r.Ct, r.User, ch.Id);
        // Faithful to voice-status.ts's permission gate; its additional permissions.assertMfa("MANAGE_CHANNELS")
        // step (elevated-session re-check) has no equivalent hook reachable from this slice's owned files
        // and is skipped -- see .opencode-findings/calls-search-implementation.md.
        if (!manage && !(connected && setStatus)) throw Denied();

        // Single-statement status write on the request's own connection.
        await using (var ef = EfChatReads.Bound(r.Db))
            await EfChatReads.SetChannelStatus(ef, r.Ct, ch.Id, status);
        r.Notify(ch, "VOICE_CHANNEL_STATUS_UPDATE", new { id = Id(ch.Id), guild_id = Id(ch.Guild!.Value), status });
        return Results.NoContent();
    }

    // ---- pins.ts "/ack" only -------------------------------------------------------------------

    private static async Task<IResult> PostPinsAck(Request r)
    {
        var ch = await r.GetChannel();
        // Plain TOP(1) read, newest pin first, on the request's own connection. A missing pin is null.
        DateTime? latest;
        await using (var ef = EfChatReads.Bound(r.Db))
            latest = await EfChatReads.LatestPin(ef, r.Ct, ch.Id);
        if (latest is DateTime stamped) latest = DateTime.SpecifyKind(stamped, DateTimeKind.Utc);
        var stamp = latest ?? DateTime.UtcNow;
        await r.Execute("""
            UPDATE dbo.read_states WITH (UPDLOCK,HOLDLOCK) SET last_pin_timestamp=@p WHERE channel_id=@c AND user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.read_states(id,user_id,channel_id,last_pin_timestamp,mention_count,read_state_type,badge_count,flags)
                VALUES(@id,@u,@c,@p,0,0,0,0);
            """, ("@c", ch.Id), ("@u", r.User), ("@p", stamp), ("@id", r.Next()));
        return Results.NoContent();
    }

    // ---- guilds/#guild_id/voice-states/#user_id (GET only; PATCH lives in Guilds/**) -------------

    private static async Task<IResult> GetGuildVoiceState(Request r)
    {
        long guild = r.RouteId("guildId");
        var param = r.Route("userId");
        long target = param == "@me" ? r.User : Snowflake(param, "userId");
        var ef = EfChatReads.Context(r.Services);
        if (!await ef.Members.AnyAsync(m => m.GuildId == guild && m.Id == r.User, r.Ct)) throw new ChatError(404, 10004, "Unknown Guild");

        // Plain single-row voice-state read on the request's own connection. Cells mirror the raw
        // reader: ids stringify, booleans box, the timestamp is an ISO string (null stays null).
        var voice = await ef.VoiceStates.AsNoTracking()
            .Where(v => v.GuildId == guild && v.UserId == target).FirstOrDefaultAsync(r.Ct);
        static string? Stamp(DateTime? value) => value is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O") : null;
        var state = voice is null ? null : new JsonObject
        {
            ["guild_id"] = Id(guild),
            ["channel_id"] = voice.ChannelId?.ToString(CultureInfo.InvariantCulture),
            ["user_id"] = Id(target),
            ["session_id"] = voice.SessionId,
            ["deaf"] = voice.Deaf,
            ["mute"] = voice.Mute,
            ["self_deaf"] = voice.SelfDeaf,
            ["self_mute"] = voice.SelfMute,
            ["self_video"] = voice.SelfVideo,
            ["self_stream"] = voice.SelfStream ?? false,
            ["suppress"] = voice.Suppress,
            ["request_to_speak_timestamp"] = Stamp(voice.RequestToSpeakTimestamp),
        };
        if (state?["channel_id"]?.ToString() is not { } channelText) throw new ChatError(404, 10065, "Unknown Voice State");
        long channelId = Snowflake(channelText, "channel_id");
        if (target != r.User && !await ChannelAccess.HasAsync(r.Db, r.User, channelId, GuildPerm.View, r.Ct))
            throw new ChatError(404, 10065, "Unknown Voice State");

        var member = (await r.Rows($"""
            SELECT {PartialUserFields},m.nick,m.avatar,m.joined_at,m.premium_since,m.deaf,m.mute,m.pending,m.communication_disabled_until,
                (SELECT STRING_AGG(CONVERT(varchar(20),mr.role_id),',') FROM dbo.member_roles mr WHERE mr.[index]=m.[index])
            FROM dbo.members m JOIN dbo.users u ON u.id=m.id WHERE m.id=@t AND m.guild_id=@g
            """, row => new JsonObject
            {
                ["user"] = new JsonObject
                {
                    ["id"] = Str(row, 0), ["username"] = Str(row, 1), ["discriminator"] = Str(row, 2), ["avatar"] = Str(row, 3),
                    ["bot"] = !row.IsDBNull(4) && Convert.ToBoolean(row.GetValue(4)), ["public_flags"] = Long(row, 5) ?? 0,
                    ["system"] = !row.IsDBNull(6) && Convert.ToBoolean(row.GetValue(6)), ["banner"] = Str(row, 7),
                    ["accent_color"] = row.IsDBNull(8) ? null : Convert.ToInt32(row.GetValue(8)), ["avatar_decoration_data"] = Node(row, 9),
                },
                ["nick"] = Str(row, 10),
                ["avatar"] = Str(row, 11),
                ["joined_at"] = Utc(row, 12),
                ["premium_since"] = Long(row, 13),
                ["deaf"] = Convert.ToBoolean(row.GetValue(14)),
                ["mute"] = Convert.ToBoolean(row.GetValue(15)),
                ["pending"] = Convert.ToBoolean(row.GetValue(16)),
                ["communication_disabled_until"] = Utc(row, 17),
                ["roles"] = new JsonArray((Str(row, 18) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => (JsonNode)x).ToArray()),
            }, ("@t", target), ("@g", guild))).SingleOrDefault();
        state["member"] = member;
        return Results.Json(state);
    }

    // =============================================================================================
    // Gateway side: opcodes 13 (CALL_CONNECT) and 22 (STREAM_SET_PAUSED). Called directly from the
    // dispatch site in Gateway/GatewayEndpoints.cs, which is the only existing file this slice may
    // touch; everything these two opcodes need lives here instead of a new Gateway/*.cs partial.
    // =============================================================================================

    // CallConnect.ts: answering/joining a DM call stops your own ring and (if the channel currently
    // has anyone connected -- this port's proxy for upstream's "there is an active call message")
    // sends CALL_CREATE back to the connecting user only, carrying the current ring/voice-state snapshot.
    internal static async Task HandleCallConnect(SqlConnection db, long userId, JsonElement data, Func<string, object, Task> dispatch, CancellationToken ct)
    {
        if (GatewayInput.Property(data, "channel_id") is not { ValueKind: JsonValueKind.String } channelProp) return;
        long channelId;
        try { channelId = GatewayInput.Id(channelProp.GetString()!); }
        catch (GatewayError) { return; }

        var store = new GuildStore(db, null, ct);
        // Plain recipient probe on the gateway connection (no ambient transaction).
        bool callMember;
        await using (var gate = EfChatReads.Bound(db))
            callMember = await EfChatReads.IsRecipient(gate, ct, channelId, userId);
        if (!callMember) return;

        var raw = (await store.Rows("SELECT ringing FROM dbo.private_calls WITH (UPDLOCK,HOLDLOCK) WHERE channel_id=@c", ("c", channelId)))
            .SingleOrDefault()?["ringing"] as string;
        var ringState = ParseRinging(raw);
        ringState.Remove(userId.ToString(CultureInfo.InvariantCulture));
        CancelRingTimers(channelId, [userId.ToString(CultureInfo.InvariantCulture)]);
        var json = JsonSerializer.Serialize(ringState);
        await store.Write("""
            UPDATE dbo.private_calls SET ringing=@r,updated_at=SYSUTCDATETIME() WHERE channel_id=@c;
            IF @@ROWCOUNT=0 INSERT dbo.private_calls(channel_id,region,ringing,updated_at) VALUES(@c,@region,@r,SYSUTCDATETIME());
            """, ("c", channelId), ("r", json), ("region", DefaultCallRegion));

        // Plain guild-less voice-state snapshot on the gateway connection. Cells mirror GuildStore.Rows:
        // *_id columns stringify, booleans box, the timestamp is stamped UTC.
        List<Data.Entities.VoiceState> voiceRows;
        await using (var ef = EfChatReads.Bound(db))
            voiceRows = await EfChatReads.DmVoiceStates(ef, ct, channelId);
        var voiceStates = voiceRows.Select(v => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["guild_id"] = v.GuildId?.ToString(CultureInfo.InvariantCulture),
            ["channel_id"] = v.ChannelId?.ToString(CultureInfo.InvariantCulture),
            ["user_id"] = v.UserId?.ToString(CultureInfo.InvariantCulture),
            ["session_id"] = v.SessionId,
            ["deaf"] = v.Deaf, ["mute"] = v.Mute, ["self_deaf"] = v.SelfDeaf, ["self_mute"] = v.SelfMute,
            ["self_video"] = v.SelfVideo, ["self_stream"] = v.SelfStream ?? false, ["suppress"] = v.Suppress,
            ["request_to_speak_timestamp"] = v.RequestToSpeakTimestamp is DateTime at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        }).Cast<object>().ToList();
        // Proxy for PrivateCalls.ts's activeMessage() gate: nobody is connected yet, so there is
        // nothing to answer into.
        if (voiceStates.Count == 0) return;

        var payload = new
        {
            channel_id = Id(channelId),
            message_id = (string?)null,
            region = DefaultCallRegion,
            ringing = ringState.Keys.ToArray(),
            ongoing_rings = ringState.Keys.ToDictionary(id => id, _ => (object)new { }),
            voice_states = voiceStates.Cast<object>().ToArray(),
            embedded_activities = Array.Empty<object>(),
        };
        await dispatch("CALL_CREATE", payload);
    }

    // StreamSetPaused.ts / StreamPreviews.ts GoLiveStreams.publishUpdate: pause state is in-memory
    // only upstream too (a module-level Set<streamId>), never persisted to dbo.streams.
    private static readonly ConcurrentDictionary<long, bool> PausedStreams = new();

    internal static async Task HandleStreamSetPaused(SqlConnection db, long userId, JsonElement data, SpacebarEvents events, CancellationToken ct)
    {
        if (GatewayInput.Text(data, "stream_key") is not { } key) return;
        var parts = key.Split(':');
        long owner, channelId;
        if (parts is ["guild", _, var ch, var own]) { channelId = GatewayInput.Id(ch); owner = GatewayInput.Id(own); }
        else if (parts is ["call", var ch2, var own2]) { channelId = GatewayInput.Id(ch2); owner = GatewayInput.Id(own2); }
        else return;
        if (owner != userId) return;

        var store = new GuildStore(db, null, ct);
        // Two plain reads on the gateway connection: the owner's stream row, then its distinct viewers.
        long? streamId;
        List<long> viewers;
        await using (var ef = EfChatReads.Bound(db))
        {
            streamId = await EfChatReads.StreamId(ef, ct, owner, channelId);
            if (streamId is null) return;
            viewers = await EfChatReads.StreamViewers(ef, ct, streamId.Value, owner);
        }

        bool paused = GatewayInput.Property(data, "paused").ValueKind == JsonValueKind.True;
        if (paused) PausedStreams[streamId.Value] = true; else PausedStreams.TryRemove(streamId.Value, out _);
        var payload = new { stream_key = key, region = DefaultCallRegion, viewer_ids = viewers.Select(Id).ToArray(), paused = PausedStreams.ContainsKey(streamId!.Value) };
        foreach (long recipient in viewers.Append(owner).Distinct()) events.PublishToUser(recipient, "STREAM_UPDATE", payload);
    }
}
