// SPDX-License-Identifier: AGPL-3.0-or-later
// Signalling port: spacebar/server fb69198a gateway/opcodes/{VoiceStateUpdate,StreamCreate,StreamWatch,StreamDelete}.
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal sealed partial class GatewayState
{
    private sealed record VoiceNotification(long Recipient, string Event, object Body, string? Session = null);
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
        await state.store.Write("UPDATE dbo.sessions SET status='offline',activities='[]',client_status='{}' WHERE user_id=@u AND session_id=@s", ("u",User), ("s",identity.DeviceId));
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
            if (item.Session != null) events.PublishToSession(item.Recipient, item.Session, item.Event, item.Body);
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
        foreach (var row in await store.Rows("SELECT [key],[value] FROM dbo.config WHERE [key] LIKE 'regions[_]%'"))
        {
            string key = (string)row["key"]!;
            if (row["value"] is not string raw) continue;
            var value = JsonSerializer.Deserialize<JsonElement>(raw);
            if (key == "regions_default") defaultId = value.ToString();
            var keys = key.Split('_');
            if (keys.Length != 4 || keys[1] != "available" || !int.TryParse(keys[2], out int index)) continue;
            if (!entries.TryGetValue(index, out var entry)) entries[index] = entry = [];
            entry[keys[3]] = value.ToString();
        }
        string? preferred = guild.HasValue ? await store.Scalar("SELECT region FROM dbo.guilds WHERE id=@id", ("id", guild)) as string : null;
        var configured = match != null ? entries.Values.FirstOrDefault(r => r.GetValueOrDefault("endpoint") == match) :
            entries.Values.FirstOrDefault(r => r.GetValueOrDefault("id") == preferred) ?? entries.Values.FirstOrDefault(r => r.GetValueOrDefault("id") == defaultId);
        if (configured?.GetValueOrDefault("endpoint") is { Length: > 0 } endpoint)
            return new(configured.GetValueOrDefault("name", defaultId), endpoint, false);
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        if (!config.GetValue<bool>("Spacebar:Voice:Enabled") || match != null) throw new GatewayError(4000, "No suitable voice region");
        var origin = new Uri(http.RequestServices.GetRequiredService<InstanceSettings>().PublicOrigin);
        return new("spacebar", origin.Authority + origin.AbsolutePath.TrimEnd('/') + "/voice", true);
    }

    private async Task RequireVoice(long channel, long? guild, ulong extra = 0)
    {
        var row = (await store.Rows("SELECT guild_id,type FROM dbo.channels WHERE id=@c", ("c", channel))).SingleOrDefault();
        if (row == null || (row["guild_id"] == null ? (long?)null : row.Id("guild_id")) != guild ||
            (guild == null ? row.Int("type") is not (1 or 3) : row.Int("type") is not (2 or 13))) throw new GatewayError(4000, "Voice channel unavailable");
        ulong required = GuildPerm.View | Connect | extra;
        if ((await ChannelAccess.BitsAsync(store, User, channel) & required) != required) throw new GatewayError(4000, "Voice channel unavailable");
    }

    // Explicit-store form so a server-initiated move (MoveToAfk, which has no gateway connection)
    // reaches exactly the audience an opcode-4 move reaches.
    private static async Task<List<long>> VoiceAudience(GuildStore store, long channel, long? guild)
    {
        var candidates = guild == null
            ? await store.Rows("SELECT user_id id FROM dbo.recipients WHERE channel_id=@c", ("c", channel))
            : await store.Rows("SELECT id FROM dbo.members WHERE guild_id=@g", ("g", guild));
        var allowed = new List<long>(candidates.Count);
        // One channel swept for the whole audience: the identical dbo.channels row repeats per member.
        var memo = new ChannelAccess.LoopCache();
        foreach (var candidate in candidates)
            if ((await ChannelAccess.BitsAsync(store, candidate.Id(), channel, memo) & GuildPerm.View) != 0) allowed.Add(candidate.Id());
        return allowed;
    }

    private async Task VoiceEvent(long channel, long? guild, JsonObject state, List<VoiceNotification> changes)
    {
        if (guild is long g) state["member"] = (await Members(g, [User], null, 0, 1)).FirstOrDefault()?.Member;
        await VoiceEvent(store, channel, guild, state, changes);
    }

    // Audience fan-out only; the member projection is attached by the caller.
    private static async Task VoiceEvent(GuildStore store, long channel, long? guild, JsonObject state, List<VoiceNotification> changes)
    {
        foreach (long user in await VoiceAudience(store, channel, guild)) changes.Add(new(user, "VOICE_STATE_UPDATE", state));
    }

    private async Task UpdateVoice(JsonElement data, List<VoiceNotification> changes)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("channel_id", out _)) throw GatewayInput.Invalid();
        var channel = NullableId(data, "channel_id");
        var guild = NullableId(data, "guild_id");
        var previous = (await Rows($"SELECT {VoiceFields} FROM dbo.voice_states WITH (UPDLOCK,HOLDLOCK) WHERE user_id=@u", [], ("u", User))).SingleOrDefault();
        long? previousChannel = previous?["channel_id"] is { } c ? GatewayInput.Id(c.ToString()) : null;
        long? previousGuild = previous?["guild_id"] is { } g ? GatewayInput.Id(g.ToString()) : null;
        if (channel == null && (previousChannel == null || previous?["session_id"]?.ToString() != identity.DeviceId)) return;
        bool moved = channel != previousChannel || previous?["session_id"]?.ToString() != identity.DeviceId;
        if (channel != null) await RequireVoice(channel.Value, guild);
        else guild = null;
        if (previousChannel != null && moved)
        {
            var left = previous!.DeepClone().AsObject();
            left["channel_id"] = null; left["self_video"] = false; left["self_stream"] = false;
            await VoiceEvent(previousChannel.Value, previousGuild, left, changes);
            await store.Write("DELETE FROM dbo.streams WHERE owner_id=@u AND channel_id=@c; DELETE FROM dbo.stream_sessions WHERE user_id=@u AND session_id=@s", ("u", User), ("c", previousChannel), ("s", identity.DeviceId));
        }
        if (channel == null)
        {
            await store.Write("UPDATE dbo.voice_states SET channel_id=NULL,guild_id=NULL,token=NULL,self_stream=0,self_video=0 WHERE user_id=@u AND session_id=@s", ("u", User), ("s", identity.DeviceId));
            return;
        }

        bool Flag(string key) => GatewayInput.Property(data, key) switch { { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.Undefined } => !moved && (previous?[key]?.GetValue<bool>() ?? false), _ => throw GatewayInput.Invalid() };
        var video = Flag("self_video");
        var region = await RtcRegion(guild);
        if (video && region.Internal) throw new GatewayError(4000, "Video transport unavailable");
        if (video) await RequireVoice(channel.Value, guild, Video);
        string? ticket = moved ? Ticket() : null;
        await store.Write("""
            UPDATE dbo.voice_states SET channel_id=@c,guild_id=@g,session_id=@s,token=COALESCE(@token,token),self_mute=@mute,self_deaf=@deaf,self_video=@video,
                self_stream=CASE WHEN @moved=1 THEN 0 ELSE self_stream END WHERE user_id=@u;
            IF @@ROWCOUNT=0 INSERT dbo.voice_states(id,user_id,channel_id,guild_id,session_id,token,self_mute,self_deaf,self_video,deaf,mute,self_stream,suppress)
                VALUES(@id,@u,@c,@g,@s,@token,@mute,@deaf,@video,0,0,0,0)
            """, ("c", channel), ("g", guild), ("s", identity.DeviceId), ("u", User), ("id", NextId()), ("token", ticket),
            ("mute", Flag("self_mute")), ("deaf", Flag("self_deaf")), ("video", video), ("moved", moved));
        var current = (await Rows($"SELECT {VoiceFields} FROM dbo.voice_states WHERE user_id=@u", [], ("u", User))).Single();
        await VoiceEvent(channel.Value, guild, current, changes);
        if (ticket != null)
        {
            var server = new Dictionary<string,object?> { ["guild_id"] = guild == null ? null : AccountSql.Id(guild.Value), ["token"] = ticket, ["endpoint"] = region.Endpoint };
            if (guild == null) server["channel_id"] = AccountSql.Id(channel.Value);
            changes.Add(new(User, "VOICE_SERVER_UPDATE", server, identity.DeviceId));
        }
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
        // VoiceChannels.move: the target must be a guild voice/stage channel of this guild.
        var target = (await store.Rows("SELECT type FROM dbo.channels WHERE id=@c AND guild_id=@g", ("c", channelId), ("g", guildId))).SingleOrDefault();
        if (target is null || Convert.ToInt32(target["type"]!, System.Globalization.CultureInfo.InvariantCulture) is not (2 or 13)) { await transaction.CommitAsync(ct); return false; }
        bool stage = Convert.ToInt32(target["type"]!, System.Globalization.CultureInfo.InvariantCulture) == 13;
        string token = Ticket();
        await store.Write("UPDATE dbo.voice_states SET channel_id=@c,token=@token,self_stream=0,suppress=@suppress WHERE user_id=@u AND guild_id=@g",
            ("c", channelId), ("token", token), ("u", userId), ("g", guildId), ("suppress", stage));
        var voice = (await store.Rows($"SELECT {VoiceFields} FROM dbo.voice_states WHERE user_id=@u AND guild_id=@g", ("u", userId), ("g", guildId))).Single();

        // Same packets an opcode-4 move produces: the public voice state to everyone who can see the
        // channel, and VOICE_SERVER_UPDATE with the fresh token to the member's own gateway session.
        var state = new JsonObject
        {
            ["guild_id"] = AccountSql.Id(guildId), ["channel_id"] = AccountSql.Id(channelId), ["user_id"] = AccountSql.Id(userId),
            ["session_id"] = voice["session_id"]!.ToString(), ["deaf"] = Convert.ToBoolean(voice["deaf"]!), ["mute"] = Convert.ToBoolean(voice["mute"]!),
            ["self_deaf"] = Convert.ToBoolean(voice["self_deaf"]!), ["self_mute"] = Convert.ToBoolean(voice["self_mute"]!),
            ["self_video"] = Convert.ToBoolean(voice["self_video"]!), ["self_stream"] = false, ["suppress"] = Convert.ToBoolean(voice["suppress"]!),
            ["request_to_speak_timestamp"] = null,
        };
        var changes = new List<VoiceNotification>();
        await VoiceEvent(store, channelId, guildId, state, changes);
        // VoiceChannels.publish attaches the member projection exactly as an opcode-4 move does.
        // Members() needs only the connection/transaction and the caller's id, never the HttpContext.
        string sessionId = voice["session_id"]!.ToString();
        var memberState = new GatewayState(db, transaction, null!, new SpacebarSessions.Identity(userId, sessionId, DateTimeOffset.UtcNow, 0, 0), ct);
        state["member"] = (await memberState.Members(guildId, [userId], null, 0, 1)).FirstOrDefault()?.Member;
        // VoiceChannels.move emits the default region's endpoint for the new channel.
        string endpoint = (await store.Scalar("SELECT [value] FROM dbo.config WHERE [key]=N'regions_default'"))?.ToString() is { Length: > 0 } defaultRegion
            && (await store.Rows("SELECT [value] FROM dbo.config WHERE [key]=N'regions_available_0_endpoint'")).SingleOrDefault()?["value"] is string configured
            ? JsonSerializer.Deserialize<string>(configured) ?? "" : "";
        var config = services.GetRequiredService<IConfiguration>();
        if (endpoint.Length == 0)
        {
            var origin = new Uri(services.GetRequiredService<InstanceSettings>().PublicOrigin);
            endpoint = origin.Authority + origin.AbsolutePath.TrimEnd('/') + "/voice";
        }
        changes.Add(new(userId, "VOICE_SERVER_UPDATE", new Dictionary<string, object?> { ["guild_id"] = AccountSql.Id(guildId), ["token"] = token, ["endpoint"] = endpoint }, sessionId));
        await transaction.CommitAsync(ct);
        PublishVoiceEvents(services.GetRequiredService<SpacebarEvents>(), changes);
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
        if (op != 19 && await store.Scalar("SELECT 1 FROM dbo.voice_states WHERE user_id=@u AND channel_id=@c AND session_id=@s", ("u", User), ("c", channel), ("s", identity.DeviceId)) == null)
            throw new GatewayError(4000, "Join the voice channel first");
        if (op == 19 && owner != User)
        {
            int deleted = await store.Write("DELETE dbo.stream_sessions WHERE stream_id=@stream AND user_id=@u AND session_id=@s", ("stream", stream!.Id()), ("u", User), ("s", identity.DeviceId));
            if (deleted > 0) changes.Add(new(User, "STREAM_DELETE", new { stream_key = key }, identity.DeviceId));
            return;
        }
        if (op == 19)
        {
            await store.Write("DELETE dbo.streams WHERE id=@id; UPDATE dbo.voice_states SET self_stream=0 WHERE user_id=@u AND channel_id=@c", ("id", stream!.Id()), ("u", User), ("c", channel));
            foreach (long recipient in await VoiceAudience(store, channel, guild)) changes.Add(new(recipient, "STREAM_DELETE", new { stream_key = key }));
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
            if (op == 18) await store.Write("UPDATE dbo.voice_states SET self_stream=1 WHERE user_id=@u AND channel_id=@c", ("u", User), ("c", channel));
            var viewers = await store.Rows("SELECT DISTINCT user_id id FROM dbo.stream_sessions WHERE stream_id=@id AND used=1 AND user_id<>@owner", ("id", streamId), ("owner", owner));
            var created = new { stream_key = key, rtc_server_id = AccountSql.Id(streamId), viewer_ids = viewers.Select(v => v["id"]), region = region.Name, paused = false };
            var audience = op == 20 ? await VoiceAudience(store, channel, guild) : [User];
            foreach (long recipient in audience) changes.Add(new(recipient, "STREAM_CREATE", created));
            changes.Add(new(User, "STREAM_SERVER_UPDATE", new { token, stream_key = key, guild_id = (string?)null, endpoint = region.Endpoint }, identity.DeviceId));
        }
        if (op != 20)
        {
            var voice = (await Rows($"SELECT {VoiceFields} FROM dbo.voice_states WHERE user_id=@u AND channel_id=@c", [], ("u", User), ("c", channel))).SingleOrDefault();
            if (voice != null) await VoiceEvent(channel, guild, voice, changes);
        }
    }
}
