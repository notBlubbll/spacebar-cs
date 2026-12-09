// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 1798806573 guild living rooms:
//   src/api/routes/guilds/#guild_id/rooms/#room_id/index.ts
//   src/database/voice/GuildRooms.ts
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const int RoomDisabledFlag = 1 << 30; // ChannelFlags.LIVING_ROOM_DISABLED
    private const ulong RoomConnect = 1UL << 20;

    private sealed class RoomState
    {
        internal int Background = 1;
        internal readonly Dictionary<long, Seat> Users = [];
        internal readonly Dictionary<string, Prop> Props = new() { ["duck"] = new(), ["water"] = new() };
        internal readonly Dictionary<long, List<Letter>> Inbox = [];
        internal readonly Dictionary<long, long> LastLetter = [];
        internal long Touched = Environment.TickCount64;
    }

    private readonly record struct Seat(double X, double Y, int SeatNumber);
    private sealed class Prop { internal int Count; internal long At; }
    private readonly record struct Letter(string Id, long SenderId, string Text, long At);

    private static readonly ConcurrentDictionary<long, RoomState> Rooms = new();
    private static readonly ConcurrentDictionary<long, long> RoomGuild = new();
    private static readonly Lock RoomGate = new();
    private static readonly TimeSpan RoomLifetime = TimeSpan.FromHours(1);
    private const int LetterLifetimeMs = 30 * 60 * 1000;

    private static void MapRooms(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/rooms/{roomId:long}", RoomSnapshot);
        Map(app, "POST", GuildPath + "/rooms/{roomId:long}/connect", RoomRoute(RoomConnectUser));
        Map(app, "POST", GuildPath + "/rooms/{roomId:long}/update", RoomRoute(RoomUpdate));
        Map(app, "GET", GuildPath + "/rooms/{roomId:long}/interactions", RoomInteractions);
        Map(app, "POST", GuildPath + "/rooms/{roomId:long}/interactions", RoomInteract);
        Map(app, "POST", GuildPath + "/rooms/{roomId:long}/letters", RoomLetter);
    }

    private static async Task<(long GuildId, long RoomId, List<long> Connected)> RoomAccess(GuildRequest r)
    {
        long gid = r.Guild, roomId = r.Id("roomId");
        int? flags;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            if (!await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == gid && m.Id == r.User, r.Http.RequestAborted))
                throw GuildError.Channel();
            flags = await ctx.Channels.AsNoTracking()
                .Where(c => c.Id == roomId && c.GuildId == gid && c.Type == 2)
                .Select(c => (int?)c.Flags).SingleOrDefaultAsync(r.Http.RequestAborted);
        }
        if (flags == null) throw GuildError.Channel();
        if ((flags.Value & RoomDisabledFlag) != 0) throw GuildError.Channel();
        ulong bits = await ChannelAccess.BitsAsync(r.Db, r.User, roomId);
        if ((bits & (GuildPerm.View | RoomConnect)) != (GuildPerm.View | RoomConnect)) throw GuildError.Denied();
        List<long> connected;
        await using (var ctx = GuildEfWrites.Bound(r))
            connected = await ctx.VoiceStates.AsNoTracking()
                .Where(v => v.GuildId == gid && v.ChannelId == roomId && v.UserId != null)
                .OrderBy(v => v.UserId).Select(v => v.UserId!.Value).ToListAsync(r.Http.RequestAborted);
        return (gid, roomId, connected);
    }

    private static RoomState RoomFor(long roomId)
    {
        var now = Environment.TickCount64;
        var room = Rooms.GetOrAdd(roomId, _ => new RoomState());
        lock (RoomGate)
        {
            if (room.Touched < now - (long)RoomLifetime.TotalMilliseconds)
            {
                room.Background = 1;
                room.Users.Clear();
                room.Props["duck"] = new Prop();
                room.Props["water"] = new Prop();
                room.Inbox.Clear();
                room.LastLetter.Clear();
            }
            room.Touched = now;
        }
        return room;
    }

    private static object RoomSnapshotJson(long roomId, IReadOnlyList<long> connected, long? joining = null)
    {
        RoomFor(roomId);
        lock (RoomGate) return RoomSnapshotLocked(roomId, connected, joining);
    }

    // Caller holds RoomGate. System.Threading.Lock is not re-entrant, so connect/update must not
    // call RoomSnapshotJson (which takes the same lock) while they already hold it.
    private static object RoomSnapshotLocked(long roomId, IReadOnlyList<long> connected, long? joining)
    {
        var room = Rooms.GetOrAdd(roomId, _ => new RoomState());
        var users = new HashSet<long>(connected);
        if (joining is long id) users.Add(id);
        return new
        {
            room_id = Snow(roomId),
            background = room.Background,
            users = users.Select(user => new
            {
                user_id = Snow(user),
                position = room.Users.TryGetValue(user, out var seat) ? new { x = seat.X, y = seat.Y } : new { x = 50.0, y = 50.0 },
                seat = room.Users.TryGetValue(user, out var seat2) ? seat2.SeatNumber : 0
            }).ToArray(),
            objects = new Dictionary<string, object> { ["1"] = Array.Empty<object>(), ["2"] = Array.Empty<object>() }
        };
    }

    // GuildRooms.update drops seats for anyone no longer in the voice channel before writing the caller.
    private static void PruneLocked(RoomState room, IReadOnlyList<long> connected, long userId)
    {
        var allowed = new HashSet<long>(connected) { userId };
        foreach (long id in room.Users.Keys.ToArray())
            if (!allowed.Contains(id)) room.Users.Remove(id);
    }

    // REST stays the upstream snapshot. The gateway copy also carries guild_id because native resume
    // re-derives audience from `d` (RemoteAccess.FromDispatch), unlike upstream opts.guild_id.
    private static JsonObject RoomGateway(long guildId, object snapshot)
    {
        var node = JsonSerializer.SerializeToNode(snapshot)!.AsObject();
        node["guild_id"] = Snow(guildId);
        if (node["room_id"] != null) node["channel_id"] = node["room_id"]!.DeepClone();
        return node;
    }

    // discord-oss rooms/#room_id/index.ts readPosition/readSeat throw FieldErrors, whose body is
    // nested under errors.<field>._errors rather than GuildError's flat message.
    private sealed class RoomFieldException(string field, string message) : Exception(message)
    {
        internal string Field { get; } = field;
    }

    private static IResult RoomFieldError(GuildRequest r, RoomFieldException error) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object>
        {
            [error.Field] = new { _errors = new[] { new { code = "BASE_TYPE_CHOICES", message = error.Message } } }
        },
        _ajvErrors = Array.Empty<object>(),
        request = SpacebarHttp.RequestLine(r.Http.Request)
    }, statusCode: 400);

    private static Func<GuildRequest, Task<IResult>> RoomRoute(Func<GuildRequest, Task<IResult>> handler) => async r =>
    {
        try { return await handler(r); }
        catch (RoomFieldException error) { return RoomFieldError(r, error); }
    };

    private static (double X, double Y)? ReadPosition(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("x", out var x) || !value.TryGetProperty("y", out var y) ||
            x.ValueKind != JsonValueKind.Number || y.ValueKind != JsonValueKind.Number ||
            !x.TryGetDouble(out double dx) || !y.TryGetDouble(out double dy) || dx < 0 || dx > 100 || dy < 0 || dy > 100)
            throw new RoomFieldException(field, "Choose a position within the room.");
        return (dx, dy);
    }

    private static int? ReadSeat(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int seat) || seat < 0 || seat > 22)
            throw new RoomFieldException(field, "Choose a seat in the room.");
        return seat;
    }

    private static async Task<IResult> RoomSnapshot(GuildRequest r)
    {
        var (_, roomId, connected) = await RoomAccess(r);
        return Results.Json(RoomSnapshotJson(roomId, connected));
    }

    private static async Task<IResult> RoomConnectUser(GuildRequest r)
    {
        var (gid, roomId, connected) = await RoomAccess(r);
        var body = await r.Body();
        Only(body, "position", "seat");
        var position = ReadPosition(body, "position");
        int? seatNumber = ReadSeat(body, "seat");
        if (!connected.Contains(r.User)) return Results.Json(RoomSnapshotJson(roomId, connected, r.User));
        object data;
        var room = RoomFor(roomId);
        lock (RoomGate)
        {
            PruneLocked(room, connected, r.User);
            var previous = room.Users.TryGetValue(r.User, out var old) ? old : new Seat(50, 50, 0);
            room.Users[r.User] = new Seat(position?.X ?? previous.X, position?.Y ?? previous.Y, seatNumber ?? previous.SeatNumber);
            RoomGuild[roomId] = gid;
            data = RoomSnapshotLocked(roomId, connected, null);
        }
        r.Emit(await r.Audience(gid, roomId), "GUILD_ROOM_UPDATE", RoomGateway(gid, data));
        return Results.Json(data);
    }

    private static async Task<IResult> RoomUpdate(GuildRequest r)
    {
        var (gid, roomId, connected) = await RoomAccess(r);
        if (!connected.Contains(r.User)) throw new GuildError(400, 40032, "Target user is not connected to voice.");
        var body = await r.Body();
        Only(body, "user_position", "user_seat", "background");
        var position = ReadPosition(body, "user_position");
        int? seatNumber = ReadSeat(body, "user_seat");
        int? background = null;
        if (body.TryGetProperty("background", out var backgroundValue))
        {
            // discord-oss checks MANAGE_CHANNELS before the layout value, so a non-manager
            // sending an invalid background is 403, not a field error.
            if ((await ChannelAccess.BitsAsync(r.Db, r.User, roomId) & GuildPerm.Channels) == 0) throw GuildError.Denied();
            if (backgroundValue.ValueKind != JsonValueKind.Number || !backgroundValue.TryGetInt32(out int b) || b is not (0 or 1)) throw GuildError.Invalid("background");
            background = b;
        }
        object data;
        var room = RoomFor(roomId);
        lock (RoomGate)
        {
            PruneLocked(room, connected, r.User);
            if (background is int nextBackground && nextBackground != room.Background)
            {
                room.Background = nextBackground;
                room.Users.Clear();
            }
            var previous = room.Users.TryGetValue(r.User, out var old) ? old : new Seat(50, 50, 0);
            room.Users[r.User] = new Seat(position?.X ?? previous.X, position?.Y ?? previous.Y, seatNumber ?? previous.SeatNumber);
            RoomGuild[roomId] = gid;
            data = RoomSnapshotLocked(roomId, connected, null);
        }
        r.Emit(await r.Audience(gid, roomId), "GUILD_ROOM_UPDATE", RoomGateway(gid, data));
        return Results.Json(data);
    }

    private static async Task<IResult> RoomInteractions(GuildRequest r)
    {
        var (_, roomId, connected) = await RoomAccess(r);
        if (!connected.Contains(r.User)) throw new GuildError(400, 40032, "Target user is not connected to voice.");
        var room = RoomFor(roomId);
        long now = UnixNow();
        long[] senders;
        lock (RoomGate)
            senders = room.Inbox.TryGetValue(r.User, out var pending)
                ? pending.Select(letter => letter.SenderId).Distinct().ToArray() : [];
        // A letter sender who has left voice is still hidden when either side blocked the other.
        var blocked = await BlockedAmong(r, connected.Concat(senders));
        r.Http.Response.Headers.CacheControl = "no-store";
        lock (RoomGate)
        {
            var letters = room.Inbox.TryGetValue(r.User, out var inbox)
                ? inbox.Where(letter => letter.At > now - LetterLifetimeMs && !blocked.Contains(letter.SenderId)).ToArray()
                : [];
            return Results.Json(new
            {
                props = new
                {
                    duck = new { count = room.Props["duck"].Count, at = room.Props["duck"].At },
                    water = new { count = room.Props["water"].Count, at = room.Props["water"].At }
                },
                recipients = connected.Where(id => id != r.User && !blocked.Contains(id)).Select(Snow).ToArray(),
                letters = letters.Select(letter => new { id = letter.Id, sender_id = Snow(letter.SenderId), text = letter.Text, at = letter.At }).ToArray()
            });
        }
    }

    private static async Task<HashSet<long>> BlockedAmong(GuildRequest r, IEnumerable<long> candidates)
    {
        var ids = candidates.Distinct().ToArray();
        if (ids.Length == 0) return [];
        await using var ctx = GuildEfWrites.Bound(r);
        var rows = await ctx.Relationships.AsNoTracking()
            .Where(rel => rel.Type == 2 && (rel.FromId == r.User || rel.ToId == r.User))
            .Select(rel => rel.FromId == r.User ? rel.ToId : rel.FromId)
            .ToListAsync(r.Http.RequestAborted);
        return rows.Where(ids.Contains).ToHashSet();
    }

    private static async Task<IResult> RoomInteract(GuildRequest r)
    {
        var (_, roomId, connected) = await RoomAccess(r);
        if (!connected.Contains(r.User)) throw new GuildError(400, 40032, "Target user is not connected to voice.");
        var body = await r.Body();
        Only(body, "action");
        string action = body.TryGetProperty("action", out var actionValue) && actionValue.ValueKind == JsonValueKind.String
            ? actionValue.GetString()! : throw GuildError.Invalid("action");
        if (action is not ("duck" or "water")) throw GuildError.Invalid("action");
        var room = RoomFor(roomId);
        long now = UnixNow();
        lock (RoomGate)
        {
            var prop = room.Props[action];
            // Upstream throws a bare HTTPError(429); lambert exposes the status as the body code.
            if (prop.At + (action == "duck" ? 2000 : 5000) > now) throw new GuildError(429, 429, "This object was just used. Try again in a moment.");
            room.Props[action] = new Prop { Count = prop.Count + 1, At = now };
        }
        return Results.NoContent();
    }

    private static async Task<IResult> RoomLetter(GuildRequest r)
    {
        var (_, roomId, connected) = await RoomAccess(r);
        if (!connected.Contains(r.User)) throw new GuildError(400, 40032, "Target user is not connected to voice.");
        var body = await r.Body();
        Only(body, "recipient_id", "text");
        long recipient = body.TryGetProperty("recipient_id", out var recipientValue) ? Id(recipientValue, "recipient_id") : throw GuildError.Invalid("recipient_id");
        // discord-oss checks the recipient/relationship first, then trims and length-checks the note.
        if (recipient == r.User || !connected.Contains(recipient) || (await BlockedAmong(r, [recipient])).Contains(recipient))
            throw new GuildError(400, 50009, "Cannot message this user.");
        if (!body.TryGetProperty("text", out var textValue) || textValue.ValueKind != JsonValueKind.String) throw GuildError.Invalid("text");
        string text = textValue.GetString()!.Trim();
        if (text.Length is < 1 or > 1000) throw GuildError.Invalid("text");
        long now = UnixNow();
        var room = RoomFor(roomId);
        lock (RoomGate)
        {
            foreach (var stale in room.LastLetter.Where(pair => pair.Value + 5000 <= now).Select(pair => pair.Key).ToArray()) room.LastLetter.Remove(stale);
            if (room.LastLetter.ContainsKey(r.User)) throw new GuildError(429, 429, "Could not send right now. Try again in a moment.");
            foreach (var stale in room.Inbox.Where(pair => pair.Value.All(letter => letter.At <= now - LetterLifetimeMs)).Select(pair => pair.Key).ToArray())
                room.Inbox.Remove(stale);
            if (room.Inbox.Count >= 100 && !room.Inbox.ContainsKey(recipient)) throw new GuildError(429, 429, "Could not send right now. Try again in a moment.");
            var inbox = room.Inbox.TryGetValue(recipient, out var existing) ? existing : [];
            inbox.Add(new Letter(Snow(r.Next()), r.User, text, now));
            if (inbox.Count > 20) inbox.RemoveAt(0);
            room.Inbox[recipient] = inbox;
            room.LastLetter[r.User] = now;
        }
        return Results.NoContent();
    }

    // VoiceChannels.occupancyChanged emits GUILD_ROOM_DISCONNECT only when GuildRooms.leave removes a seat.
    internal readonly record struct RoomLeave(long GuildId, long RoomId, long UserId);

    private static bool Fresh(RoomState room) => room.Touched >= Environment.TickCount64 - (long)RoomLifetime.TotalMilliseconds;

    internal static bool TakeRoomLeave(long roomId, long userId)
    {
        if (!Rooms.TryGetValue(roomId, out var room)) return false;
        lock (RoomGate)
        {
            if (!Fresh(room)) return false;
            return room.Users.Remove(userId);
        }
    }

    private static List<long> Seated(long roomId)
    {
        if (!Rooms.TryGetValue(roomId, out var room)) return [];
        lock (RoomGate) return Fresh(room) ? room.Users.Keys.ToList() : [];
    }

    private static List<RoomLeave> LeaveGuildUser(long guildId, long userId)
    {
        var leaves = new List<RoomLeave>();
        foreach (var (roomId, guild) in RoomGuild)
            if (guild == guildId && TakeRoomLeave(roomId, userId)) leaves.Add(new(guildId, roomId, userId));
        return leaves;
    }

    private static void ClearRoom(long roomId)
    {
        if (!Rooms.TryGetValue(roomId, out var room)) return;
        lock (RoomGate) room.Users.Clear();
    }

    // Prop and letter `at` values are client-visible. TickCount64 is process-relative;
    // discord-oss Date.now() is unix milliseconds. Room expiry stays on TickCount64.
    private static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // VoiceChannels.evict emits GUILD_ROOM_DISCONNECT while the channel row still exists, so
    // canSee still has an audience. Native delete must do the same before the row is gone.
    private static void EmitRoomEvict(GuildRequest r, long guildId, long roomId, IReadOnlyList<long> viewers)
    {
        foreach (long user in Seated(roomId))
            if (TakeRoomLeave(roomId, user))
                r.Emit(viewers, "GUILD_ROOM_DISCONNECT", DisconnectData(new(guildId, roomId, user)));
    }

    private static long? SnowOf(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    // Upstream data is { user_id, room_id }. guild_id and channel_id are the listener envelope
    // (opts.guild_id / opts.channel_id); native dispatch has no separate opts object.
    private static object DisconnectData(RoomLeave leave) => new
    {
        user_id = Snow(leave.UserId),
        room_id = Snow(leave.RoomId),
        guild_id = Snow(leave.GuildId),
        channel_id = Snow(leave.RoomId)
    };

    internal static async Task PublishRoomDisconnects(SpacebarEvents events, IReadOnlyList<RoomLeave> leaves)
    {
        if (leaves.Count == 0 || events.GuildStoreFactory is not { } open) return;
        await using var db = await open(CancellationToken.None);
        var store = new GuildStore(db, null, CancellationToken.None);
        foreach (var leave in leaves)
        {
            int? flags;
            await using (var ctx = GuildEfWrites.Bound(store))
                flags = await ctx.Channels.AsNoTracking()
                    .Where(c => c.Id == leave.RoomId && c.GuildId == leave.GuildId && c.Type == 2)
                    .Select(c => (int?)c.Flags).SingleOrDefaultAsync();
            if (flags != null && (flags.Value & RoomDisabledFlag) != 0) continue;
            object data = DisconnectData(leave);
            foreach (long viewer in await Viewers(store, leave.GuildId, leave.RoomId))
                events.PublishToUser(viewer, "GUILD_ROOM_DISCONNECT", data);
        }
    }

    // canSee(socket, guild_id, opts.channel_id): members who can currently view the room.
    private static async Task<List<long>> Viewers(GuildStore db, long guildId, long roomId)
    {
        List<long> members;
        await using (var ctx = GuildEfWrites.Bound(db))
            members = await ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync();
        var result = new List<long>(members.Count);
        var memo = new ChannelAccess.LoopCache();
        foreach (var member in members)
            if ((await ChannelAccess.BitsAsync(db, member, roomId, memo) & GuildPerm.View) != 0)
                result.Add(member);
        return result;
    }

    // Voice leave, channel hide/delete and guild removal do not all pass through GuildRooms routes.
    // Those publishers already emit VOICE_STATE_UPDATE / CHANNEL_UPDATE / CHANNEL_DELETE / GUILD_MEMBER_REMOVE.
    internal static void ObserveRoomTransition(SpacebarEvents events, string name, object data)
    {
        if (events.GuildStoreFactory == null || name is not ("VOICE_STATE_UPDATE" or "GUILD_MEMBER_REMOVE" or "CHANNEL_UPDATE" or "CHANNEL_DELETE")) return;
        JsonElement element;
        try { element = JsonSerializer.SerializeToElement(data); }
        catch (NotSupportedException) { return; }
        if (name is "CHANNEL_UPDATE" or "CHANNEL_DELETE")
        {
            ObserveChannel(events, element).GetAwaiter().GetResult();
            return;
        }
        List<RoomLeave> leaves;
        if (name == "VOICE_STATE_UPDATE")
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("channel_id", out var channel) ||
                channel.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return;
            if (SnowOf(element, "guild_id") is not long guild || SnowOf(element, "user_id") is not long user) return;
            leaves = LeaveGuildUser(guild, user);
        }
        else
        {
            if (SnowOf(element, "guild_id") is not long guild) return;
            if (!element.TryGetProperty("user", out var user) || SnowOf(user, "id") is not long member) return;
            leaves = LeaveGuildUser(guild, member);
        }
        PublishRoomDisconnects(events, leaves).GetAwaiter().GetResult();
    }

    private static async Task ObserveChannel(SpacebarEvents events, JsonElement element)
    {
        if (SnowOf(element, "id") is not long roomId || SnowOf(element, "guild_id") is not long guildId) return;
        if (!RoomGuild.ContainsKey(roomId) && !Rooms.ContainsKey(roomId)) return;
        if (events.GuildStoreFactory is not { } open) return;
        if (element.TryGetProperty("type", out var typeValue) && typeValue.TryGetInt32(out int parsed) && parsed != 2) return;
        var seated = Seated(roomId);
        if (seated.Count == 0) return;
        await using var db = await open(CancellationToken.None);
        var store = new GuildStore(db, null, CancellationToken.None);
        int? flags;
        await using (var ctx = GuildEfWrites.Bound(store))
            flags = await ctx.Channels.AsNoTracking()
                .Where(c => c.Id == roomId && c.GuildId == guildId && c.Type == 2)
                .Select(c => (int?)c.Flags).SingleOrDefaultAsync();
        // Setting LIVING_ROOM_DISABLED hides the room (routes 404) and must not emit a disconnect.
        if (flags != null && (flags.Value & RoomDisabledFlag) != 0)
        {
            ClearRoom(roomId);
            return;
        }
        var leaves = new List<RoomLeave>();
        foreach (long user in seated)
        {
            bool member;
            await using (var ctx = GuildEfWrites.Bound(store))
                member = await ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == user);
            ulong bits = member ? await ChannelAccess.BitsAsync(store, user, roomId) : 0;
            if (member && (bits & (GuildPerm.View | RoomConnect)) == (GuildPerm.View | RoomConnect)) continue;
            if (TakeRoomLeave(roomId, user)) leaves.Add(new(guildId, roomId, user));
        }
        await PublishRoomDisconnects(events, leaves);
    }
}
