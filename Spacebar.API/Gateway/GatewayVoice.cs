// SPDX-License-Identifier: AGPL-3.0-or-later
// Signalling port: spacebar/server fb69198a gateway/opcodes/{VoiceStateUpdate,StreamCreate,StreamWatch,StreamDelete}.
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal sealed partial class GatewayState
{
    private sealed record VoiceNotification(long Recipient, string Event, object Body, string? Session = null)
    {
        // A guild-addressed event (start time, cleared status). Recipient 0 is not a user.
        internal long? Guild { get; init; }
    }
    private sealed record Region(string Name, string Endpoint, bool Internal);
    private const string VoiceFields = "guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,self_stream,suppress,request_to_speak_timestamp";
    private const ulong Connect = 1UL << 20, Video = 1UL << 9;

    internal async Task HandleVoice(int op, JsonElement data, SpacebarEvents events)
    {
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var state = new GatewayState(db, transaction, http, identity, ct);
        var changes = new List<VoiceNotification>();
        if (op == 4) await state.UpdateVoice(data, changes);
        else await state.UpdateStream(op, data, changes);
        await transaction.CommitAsync(ct);
        PublishVoiceEvents(events, changes);
    }

    internal async Task Disconnect(DateTime closed, SpacebarEvents events)
    {
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var state = new GatewayState(db, transaction, http, identity, ct);
        if (await state.store.Scalar("SELECT 1 FROM dbo.sessions WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND session_id=@s AND last_seen>@closed",
            ("u",User), ("s",identity.DeviceId), ("closed",closed)) != null) return;
        await using (var ef = EfGatewayReads.Bound(db, transaction))
            await EfGatewayReads.MarkSessionOffline(ef, ct, User, identity.DeviceId);
        var changes = new List<VoiceNotification>();
        // A logout may already have deleted the auth session. Its voice ticket must still be revoked.
        await state.UpdateVoice(JsonSerializer.SerializeToElement(new { channel_id = (string?)null }), changes);
        await transaction.CommitAsync(ct);
        PublishVoiceEvents(events, changes);
        await DistributePresence(events);
        events.PublishToUser(User, "SESSIONS_REPLACE", await Sessions());
    }

    private static void PublishVoiceEvents(SpacebarEvents events, List<VoiceNotification> changes)
    {
        foreach (var item in changes)
        {
            if (item.Guild is long guild) events.PublishToGuild(guild, item.Event, item.Body);
            else if (item.Session != null) events.PublishToSession(item.Recipient, item.Session, item.Event, item.Body);
            else events.PublishToUser(item.Recipient, item.Event, item.Body);
        }
    }

    private long NextId() => http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
    private static string Ticket() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private static long? NullableId(JsonElement data, string field) => GatewayInput.Property(data, field) switch {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } v when v.GetString() == "" => null,
        var v => GatewayInput.Id(v.ToString()) };

    private async Task<Region> RtcRegion(long? guild, string? match = null)
    {
        var entries = new SortedDictionary<int, Dictionary<string,string>>();
        string defaultId = "spacebar";
        await using var ef = EfGatewayReads.Bound(db, tx);
        foreach (var row in await EfGatewayReads.RegionConfig(ef, ct))
        {
            string key = row.Key;
            if (row.Value is not string raw) continue;
            var value = JsonSerializer.Deserialize<JsonElement>(raw);
            if (key == "regions_default") defaultId = value.ToString();
            var keys = key.Split('_');
            if (keys.Length != 4 || keys[1] != "available" || !int.TryParse(keys[2], out int index)) continue;
            if (!entries.TryGetValue(index, out var entry)) entries[index] = entry = [];
            entry[keys[3]] = value.ToString();
        }
        string? preferred = guild.HasValue ? await EfGatewayReads.GuildRegion(ef, ct, guild.Value) : null;
        var configured = match != null ? entries.Values.FirstOrDefault(r => r.GetValueOrDefault("endpoint") == match) :
            entries.Values.FirstOrDefault(r => r.GetValueOrDefault("id") == preferred) ?? entries.Values.FirstOrDefault(r => r.GetValueOrDefault("id") == defaultId);
        if (configured?.GetValueOrDefault("endpoint") is { Length: > 0 } endpoint)
            return new(configured.GetValueOrDefault("name", defaultId), endpoint, false);
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        if (!config.GetValue<bool>("Spacebar:Voice:Enabled") || match != null) throw new GatewayError(4000, "No suitable voice region");
        var origin = new Uri(http.RequestServices.GetRequiredService<InstanceSettings>().PublicOrigin);
        return new("spacebar", origin.Authority + origin.AbsolutePath.TrimEnd('/') + "/voice", true);
    }

    private async Task RequireVoice(long channel, long? guild, ulong extra = 0, long? previous = null)
    {
        await using var ef = EfGatewayReads.Bound(db, tx);
        var row = await EfGatewayReads.ChannelGuildAndType(ef, ct, channel);
        if (row == null || row.Value.GuildId != guild ||
            (guild == null ? row.Value.Type is not (1 or 3) : row.Value.Type is not (2 or 13))) throw new GatewayError(4000, "Voice channel unavailable");
        // VoiceStateUpdate.ts canJoin: a DM call is only joinable by its recipients and not while
        // either side of a one-to-one DM has blocked the other.
        if (guild == null && row.Value.Type == 1)
        {
            var recipients = await EfGatewayReads.RecipientIds(ef, ct, channel);
            long other = recipients.FirstOrDefault(id => id != User);
            if (other != 0 && await store.Scalar(
                "SELECT 1 FROM dbo.relationships WHERE type=2 AND ((from_id=@u AND to_id=@o) OR (from_id=@o AND to_id=@u))",
                ("u", User), ("o", other)) != null) throw new GatewayError(4000, "Voice channel unavailable");
        }
        ulong required = GuildPerm.View | Connect | extra;
        ulong bits = await ChannelAccess.BitsAsync(store, User, channel);
        if ((bits & required) != required) throw new GatewayError(4000, "Voice channel unavailable");
        // VoiceStateUpdate.ts canJoin: a full guild voice channel rejects a new occupant unless the
        // caller may move members (MOVE_MEMBERS); staying in the same channel is always allowed.
        if (guild is long && previous != channel)
        {
            long limit = Convert.ToInt64(await store.Scalar("SELECT user_limit FROM dbo.channels WHERE id=@c", ("c", channel)) ?? 0);
            if (limit > 0 && (bits & (1UL << 4)) == 0)
            {
                int occupied = Convert.ToInt32(await store.Scalar("SELECT COUNT(*) FROM dbo.voice_states WHERE channel_id=@c", ("c", channel)) ?? 0);
                if (occupied >= limit) throw new GatewayError(4000, "Voice channel unavailable");
            }
        }
    }

    // UpdateStream admission (was SELECT 1 FROM dbo.voice_states WHERE user_id=@u AND
    // channel_id=@c AND session_id=@s), on this opcode's own transaction.
    private async Task<bool> VoiceStateInChannel(long channel)
    {
        await using var ef = EfGatewayReads.Bound(db, tx);
        return await EfGatewayReads.VoiceStateInChannel(ef, ct, User, channel, identity.DeviceId);
    }

    // Explicit-store form so a server-initiated move (MoveToAfk, which has no gateway connection)
    // reaches exactly the audience an opcode-4 move reaches.
    private static async Task<List<long>> VoiceAudience(GuildStore store, SqlConnection db, SqlTransaction? tx, CancellationToken ct, long channel, long? guild)
    {
        // ChannelAccess.BitsAsync reads the channel row through this same store, so the candidate
        // list is bound to that connection too: a second one would not see this transaction.
        List<long> candidates;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            candidates = guild == null
                ? await EfGatewayReads.RecipientIds(ef, ct, channel)
                : await EfGatewayReads.MemberIds(ef, ct, guild.Value);
        var allowed = new List<long>(candidates.Count);
        // One channel swept for the whole audience: the identical dbo.channels row repeats per member.
        var memo = new ChannelAccess.LoopCache();
        foreach (var candidate in candidates)
            if ((await ChannelAccess.BitsAsync(store, candidate, channel, memo) & GuildPerm.View) != 0) allowed.Add(candidate);
        return allowed;
    }

    private async Task VoiceEvent(long channel, long? guild, JsonObject state, List<VoiceNotification> changes)
    {
        if (guild is long g) state["member"] = (await Members(g, [User], null, 0, 1)).FirstOrDefault()?.Member;
        await VoiceEvent(store, db, tx, ct, channel, guild, state, changes);
    }

    // Audience fan-out only; the member projection is attached by the caller.
    private static async Task VoiceEvent(GuildStore store, SqlConnection db, SqlTransaction? tx, CancellationToken ct, long channel, long? guild, JsonObject state, List<VoiceNotification> changes)
    {
        foreach (long user in await VoiceAudience(store, db, tx, ct, channel, guild)) changes.Add(new(user, "VOICE_STATE_UPDATE", state));
    }

    private async Task UpdateVoice(JsonElement data, List<VoiceNotification> changes)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("channel_id", out _)) throw GatewayInput.Invalid();
        var channel = NullableId(data, "channel_id");
        var guild = NullableId(data, "guild_id");
        var previous = (await Rows($"SELECT {VoiceFields},connected_at FROM dbo.voice_states WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u", [], ("u", User))).SingleOrDefault();
        long? previousChannel = previous?["channel_id"] is { } c ? GatewayInput.Id(c.ToString()) : null;
        long? previousGuild = previous?["guild_id"] is { } g ? GatewayInput.Id(g.ToString()) : null;
        long? previousConnected = previous?["connected_at"] is JsonValue stamp && stamp.TryGetValue<long>(out var seconds) ? seconds : null;
        if (channel == null && (previousChannel == null || previous?["session_id"]?.ToString() != identity.DeviceId)) return;
        bool moved = channel != previousChannel || previous?["session_id"]?.ToString() != identity.DeviceId;
        if (channel != null) await RequireVoice(channel.Value, guild, previous: previousChannel);
        else guild = null;
        if (previousChannel != null && moved)
        {
            var left = previous!.DeepClone().AsObject();
            left["channel_id"] = null; left["self_video"] = false; left["self_stream"] = false;
            // VoiceStateUpdate.ts:76-90: the leave payload is still the OLD state (so connected_at
            // keeps its value) with the previous guild's member projection, or no member for a DM.
            if (previousGuild is long leftGuild)
            {
                var leftMemberState = new GatewayState(db, tx, null!, new SpacebarSessions.Identity(User, identity.DeviceId, DateTimeOffset.UtcNow, 0, 0), ct);
                if ((await leftMemberState.Members(leftGuild, [User], null, 0, 1)).FirstOrDefault()?.Member is { } previousMember)
                    left["member"] = previousMember;
            }
            await VoiceEvent(previousChannel.Value, previousGuild, left, changes);
            await using (var ef = EfGatewayReads.Bound(db, tx))
            {
                await EfGatewayReads.DeleteOwnedStreams(ef, ct, User, previousChannel.Value);
                await EfGatewayReads.DeleteStreamSessions(ef, ct, User, identity.DeviceId);
            }
        }
        if (channel == null)
        {
            await using (var ef = EfGatewayReads.Bound(db, tx))
                await EfGatewayReads.ClearVoiceState(ef, ct, User, identity.DeviceId);
            if (moved && previousChannel != null)
                await OccupancyChanged(previousGuild, previousChannel.Value, changes);
            return;
        }

        bool Flag(string key) => GatewayInput.Property(data, key) switch { { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.Undefined } => !moved && (previous?[key]?.GetValue<bool>() ?? false), _ => throw GatewayInput.Invalid() };
        var video = Flag("self_video");
        var region = await RtcRegion(guild);
        if (video && region.Internal) throw new GatewayError(4000, "Video transport unavailable");
        if (video) await RequireVoice(channel.Value, guild, Video);
        string? ticket = moved ? Ticket() : null;
        long connectedAt = moved ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : previousConnected ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await store.Write("""
            UPDATE dbo.voice_states SET channel_id=@c,guild_id=@g,session_id=@s,token=COALESCE(@token,token),self_mute=@mute,self_deaf=@deaf,self_video=@video,
                self_stream=CASE WHEN @moved=1 THEN 0 ELSE self_stream END,
                mute=CASE WHEN @moved=1 THEN ISNULL((SELECT mute FROM dbo.members WHERE guild_id=@g AND id=@u),0) ELSE mute END,
                deaf=CASE WHEN @moved=1 THEN ISNULL((SELECT deaf FROM dbo.members WHERE guild_id=@g AND id=@u),0) ELSE deaf END,
                suppress=CASE WHEN @moved=1 THEN ISNULL((SELECT CASE WHEN type=13 THEN 1 ELSE 0 END FROM dbo.channels WHERE id=@c),0) ELSE suppress END,
                request_to_speak_timestamp=CASE WHEN @moved=1 THEN NULL ELSE request_to_speak_timestamp END,
                connected_at=CASE WHEN @moved=1 THEN @connected ELSE connected_at END WHERE user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.voice_states(id,user_id,channel_id,guild_id,session_id,token,self_mute,self_deaf,self_video,deaf,mute,self_stream,suppress,connected_at)
                VALUES(@id,@u,@c,@g,@s,@token,@mute,@deaf,@video,
                    ISNULL((SELECT deaf FROM dbo.members WHERE guild_id=@g AND id=@u),0),
                    ISNULL((SELECT mute FROM dbo.members WHERE guild_id=@g AND id=@u),0),
                    0, ISNULL((SELECT CASE WHEN type=13 THEN 1 ELSE 0 END FROM dbo.channels WHERE id=@c),0), @connected)
            """, ("c", channel), ("g", guild), ("s", identity.DeviceId), ("u", User), ("id", NextId()), ("token", ticket),
            ("mute", Flag("self_mute")), ("deaf", Flag("self_deaf")), ("video", video), ("moved", moved), ("connected", connectedAt));
        JsonObject current;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            current = (await EfGatewayReads.VoiceRows(ef, ct, User)).Single();
        // VoiceStateUpdate.ts:135-137: the public voice state keeps connected_at and carries the
        // member projection for a guild channel (absent for a DM).
        if (guild is long currentGuild)
        {
            var memberState = new GatewayState(db, tx, null!, new SpacebarSessions.Identity(User, identity.DeviceId, DateTimeOffset.UtcNow, 0, 0), ct);
            if ((await memberState.Members(currentGuild, [User], null, 0, 1)).FirstOrDefault()?.Member is { } currentMember)
                current["member"] = currentMember;
        }
        await VoiceEvent(channel.Value, guild, current, changes);
        if (moved)
        {
            if (previousChannel != null) await OccupancyChanged(previousGuild, previousChannel.Value, changes);
            await OccupancyChanged(guild, channel.Value, changes);
        }
        if (ticket != null)
        {
            var server = new Dictionary<string,object?> { ["guild_id"] = guild == null ? null : AccountSql.Id(guild.Value), ["token"] = ticket, ["endpoint"] = region.Endpoint };
            if (guild == null) server["channel_id"] = AccountSql.Id(channel.Value);
            changes.Add(new(User, "VOICE_SERVER_UPDATE", server, identity.DeviceId));
        }
    }

    // VoiceChannels.occupancyChanged: a guild channel's start time is MIN(connected_at). An empty
    // channel also drops a leftover voice status. Private calls have no guild audience for this event.
    private static async Task PublishOccupancy(SqlConnection db, SqlTransaction? tx, CancellationToken ct, long guild, long channel, List<VoiceNotification> changes)
    {
        var state = new GatewayState(db, tx, null!, new SpacebarSessions.Identity(0, "", DateTimeOffset.UtcNow, 0, 0), ct);
        await state.OccupancyChanged(guild, channel, changes);
    }

    private async Task OccupancyChanged(long? guild, long channel, List<VoiceNotification> changes)
    {
        if (guild is not long guildId) return;
        long? start;
        string? status = null;
        await using (var ef = EfGatewayReads.Bound(db, tx))
        {
            var occupancy = await EfGatewayReads.VoiceStart(ef, ct, channel);
            start = occupancy.Count == 0 ? null : occupancy.Start;
            if (occupancy.Count == 0)
            {
                status = await ef.Channels.Where(c => c.Id == channel).Select(c => c.Status).FirstOrDefaultAsync(ct);
                if (status != null)
                    await ef.Channels.Where(c => c.Id == channel).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, (string?)null), ct);
            }
        }
        changes.Add(new(0, "VOICE_CHANNEL_START_TIME_UPDATE", new { id = AccountSql.Id(channel), guild_id = AccountSql.Id(guildId), voice_start_time = start }) { Guild = guildId });
        if (status != null)
            changes.Add(new(0, "VOICE_CHANNEL_STATUS_UPDATE", new { id = AccountSql.Id(channel), guild_id = AccountSql.Id(guildId), status = (string?)null }) { Guild = guildId });
    }

    // =============================================================================================
    // AFK mover entry point (src/database/voice/VoiceChannels.ts move, called by webrtc/util/AfkMover).
    // A server-initiated move behaves exactly like the member sending opcode 4 for the AFK channel:
    // the voice state row moves, a fresh voice token is minted, VOICE_STATE_UPDATE reaches everyone who
    // can see the channel and the member's own gateway session gets VOICE_SERVER_UPDATE so the client
    // reconnects to voice in the new channel.
    // =============================================================================================
    internal static async Task<bool> MoveToAfk(SqlConnection db, IServiceProvider services, long userId, long guildId, long channelId, CancellationToken ct)
    {
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var store = new GuildStore(db, transaction, ct);
        var current = (await store.Rows("SELECT channel_id FROM dbo.voice_states WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u AND guild_id=@g", ("u", userId), ("g", guildId))).SingleOrDefault();
        if (current is null || current["channel_id"] is null || GatewayInput.Id(current["channel_id"]!.ToString()!) == channelId) { await transaction.CommitAsync(ct); return false; }
        long previousChannel = GatewayInput.Id(current["channel_id"]!.ToString()!);
        // VoiceChannels.move: the target must be a guild voice/stage channel of this guild.
        int? targetType;
        string token;
        long connectedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using (var ef = EfGatewayReads.Bound(db, transaction))
        {
            targetType = await EfGatewayReads.ChannelTypeInGuild(ef, ct, channelId, guildId);
            if (targetType is not (2 or 13)) { await transaction.CommitAsync(ct); return false; }
            token = Ticket();
            await EfGatewayReads.MoveVoiceState(ef, ct, userId, guildId, channelId, token, targetType == 13, connectedAt);
        }
        JsonObject voice;
        await using (var voiceEf = EfGatewayReads.Bound(db, transaction))
            voice = (await EfGatewayReads.VoiceRows(voiceEf, ct, userId, guildId: guildId)).Single();

        // Same packets an opcode-4 move produces: the public voice state to everyone who can see the
        // channel, and VOICE_SERVER_UPDATE with the fresh token to the member's own gateway session.
        var state = new JsonObject
        {
            ["guild_id"] = AccountSql.Id(guildId), ["channel_id"] = AccountSql.Id(channelId), ["user_id"] = AccountSql.Id(userId),
            ["session_id"] = voice["session_id"]!.ToString(), ["deaf"] = voice["deaf"]!.GetValue<bool>(), ["mute"] = voice["mute"]!.GetValue<bool>(),
            ["self_deaf"] = voice["self_deaf"]!.GetValue<bool>(), ["self_mute"] = voice["self_mute"]!.GetValue<bool>(),
            ["self_video"] = voice["self_video"]!.GetValue<bool>(), ["self_stream"] = false, ["suppress"] = voice["suppress"]!.GetValue<bool>(),
            ["request_to_speak_timestamp"] = null, ["connected_at"] = connectedAt,
        };
        var changes = new List<VoiceNotification>();
        await VoiceEvent(store, db, transaction, ct, channelId, guildId, state, changes);
        // VoiceChannels.publish attaches the member projection exactly as an opcode-4 move does.
        // Members() needs only the connection/transaction and the caller's id, never the HttpContext.
        string sessionId = voice["session_id"]!.ToString();
        var memberState = new GatewayState(db, transaction, null!, new SpacebarSessions.Identity(userId, sessionId, DateTimeOffset.UtcNow, 0, 0), ct);
        state["member"] = (await memberState.Members(guildId, [userId], null, 0, 1)).FirstOrDefault()?.Member;
        // VoiceChannels.move emits the default region's endpoint for the new channel.
        string endpoint;
        await using (var ef = EfGatewayReads.Bound(db, transaction))
            endpoint = await EfGatewayReads.ConfigValue(ef, ct, "regions_default") is { Length: > 0 }
                && await EfGatewayReads.ConfigValue(ef, ct, "regions_available_0_endpoint") is { } configured
                ? JsonSerializer.Deserialize<string>(configured) ?? "" : "";
        var config = services.GetRequiredService<IConfiguration>();
        if (endpoint.Length == 0)
        {
            var origin = new Uri(services.GetRequiredService<InstanceSettings>().PublicOrigin);
            endpoint = origin.Authority + origin.AbsolutePath.TrimEnd('/') + "/voice";
        }
        changes.Add(new(userId, "VOICE_SERVER_UPDATE", new Dictionary<string, object?> { ["guild_id"] = AccountSql.Id(guildId), ["token"] = token, ["endpoint"] = endpoint }, sessionId));
        // VoiceChannels.move publishes the start time of the channel left and of the channel joined.
        await PublishOccupancy(db, transaction, ct, guildId, previousChannel, changes);
        await PublishOccupancy(db, transaction, ct, guildId, channelId, changes);
        await transaction.CommitAsync(ct);
        var gateway = services.GetRequiredService<SpacebarEvents>();
        // VoiceChannels.move leaves the previous channel before joining the AFK channel, which is the
        // only upstream producer of GUILD_ROOM_DISCONNECT. This move does not emit a null voice state.
        GuildEndpoints.ObserveRoomTransition(gateway, "VOICE_STATE_UPDATE", new { guild_id = AccountSql.Id(guildId), channel_id = (string?)null, user_id = AccountSql.Id(userId) });
        PublishVoiceEvents(gateway, changes);
        return true;
    }

    private async Task UpdateStream(int op, JsonElement data, List<VoiceNotification> changes)
    {        string key;
        long channel, owner;
        long? guild;
        if (op == 18)
        {
            channel = NullableId(data, "channel_id") ?? throw GatewayInput.Invalid();
            guild = NullableId(data, "guild_id"); owner = User;
            if (GatewayInput.Text(data,"type") != (guild.HasValue ? "guild" : "call")) throw GatewayInput.Invalid();
            key = guild.HasValue ? $"guild:{guild}:{channel}:{owner}" : $"call:{channel}:{owner}";
        }
        else
        {
            key = GatewayInput.Text(data, "stream_key") ?? throw GatewayInput.Invalid();
            var parts = key.Split(':');
            if (parts is ["guild", _, _, _]) guild = GatewayInput.Id(parts[1]);
            else if (parts is ["call", _, _]) guild = null;
            else throw GatewayInput.Invalid();
            owner = GatewayInput.Id(parts[^1]); channel = GatewayInput.Id(parts[^2]);
        }

        await RequireVoice(channel, guild, op == 18 ? Video : 0);
        var stream = (await store.Rows("SELECT id,endpoint FROM dbo.streams WITH (UPDLOCK,HOLDLOCK) WHERE owner_id=@u AND channel_id=@c", ("u", owner), ("c", channel))).SingleOrDefault();
        if (op == 19 && stream == null) return;
        if (op != 19 && !await VoiceStateInChannel(channel))
            throw new GatewayError(4000, "Join the voice channel first");
        if (op == 19 && owner != User)
        {
            int deleted;
            await using (var ef = EfGatewayReads.Bound(db, tx))
                deleted = await EfGatewayReads.DeleteStreamSession(ef, ct, stream!.Id(), User, identity.DeviceId);
            if (deleted > 0) changes.Add(new(User, "STREAM_DELETE", new { stream_key = key }, identity.DeviceId));
            return;
        }
        if (op == 19)
        {
            await using (var ef = EfGatewayReads.Bound(db, tx))
            {
                await EfGatewayReads.DeleteStream(ef, ct, stream!.Id());
                await EfGatewayReads.ClearSelfStream(ef, ct, User, channel);
            }
            foreach (long recipient in await VoiceAudience(store, db, tx, ct, channel, guild)) changes.Add(new(recipient, "STREAM_DELETE", new { stream_key = key }));
        }
        else
        {
            if (op == 20 && stream == null) throw new GatewayError(4000, "Stream unavailable");
            var region = await RtcRegion(guild, stream?["endpoint"] as string);
            if (region.Internal) throw new GatewayError(4000, "Go Live requires a streaming voice region");
            long streamId = stream?.Id() ?? NextId();
            if (stream == null) await store.Write("INSERT dbo.streams(id,owner_id,channel_id,endpoint) VALUES(@id,@u,@c,@endpoint)", ("id", streamId), ("u", owner), ("c", channel), ("endpoint", region.Endpoint));
            string token = Ticket();
            await store.Write("""
                DELETE dbo.stream_sessions WHERE stream_id=@stream AND user_id=@u AND session_id=@s;
                INSERT dbo.stream_sessions(id,stream_id,user_id,session_id,token,used) VALUES(@id,@stream,@u,@s,@token,0)
                """, ("stream", streamId), ("u", User), ("s", identity.DeviceId), ("token", token), ("id", NextId()));
            List<long> viewers;
            await using (var ef = EfGatewayReads.Bound(db, tx))
            {
                if (op == 18) await EfGatewayReads.SetSelfStream(ef, ct, User, channel);
                viewers = await EfGatewayReads.StreamViewerIds(ef, ct, streamId, owner);
            }
            // StreamCreate.ts: rtc_channel_id is the stream id minus one, alongside the server id.
            var created = new { stream_key = key, rtc_server_id = AccountSql.Id(streamId), rtc_channel_id = AccountSql.Id(streamId - 1), viewer_ids = viewers.Select(AccountSql.Id), region = region.Name, paused = false };
            var audience = op == 20 ? await VoiceAudience(store, db, tx, ct, channel, guild) : [User];
            foreach (long recipient in audience) changes.Add(new(recipient, "STREAM_CREATE", created));
            changes.Add(new(User, "STREAM_SERVER_UPDATE", new { token, stream_key = key, guild_id = (string?)null, endpoint = region.Endpoint }, identity.DeviceId));
        }
        if (op != 20)
        {
            JsonObject? voice;
            await using (var ef = EfGatewayReads.Bound(db, tx))
                voice = (await EfGatewayReads.VoiceRows(ef, ct, User, channel)).SingleOrDefault();
            if (voice != null)
            {
                // StreamCreate.ts emits the public voice state (connected_at kept) with the member
                // projection for a guild channel.
                if (guild is long streamGuild)
                {
                    var streamMemberState = new GatewayState(db, tx, null!, new SpacebarSessions.Identity(User, identity.DeviceId, DateTimeOffset.UtcNow, 0, 0), ct);
                    if ((await streamMemberState.Members(streamGuild, [User], null, 0, 1)).FirstOrDefault()?.Member is { } streamMember)
                        voice["member"] = streamMember;
                }
                await VoiceEvent(channel, guild, voice, changes);
            }
        }
    }
}
