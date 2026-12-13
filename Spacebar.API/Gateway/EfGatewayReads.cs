// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core read probes for the Gateway module. Only pure autocommit reads on paths
// without a transaction use them (READY hydration, guild-op handling): everything the
// Serializable voice/disconnect transactions touch, every FOR JSON/OPENJSON/OUTER APPLY
// projection, dbo.recipients and dbo.user_settings_protos (no entity) stay on the raw
// layer. Row conversions mirror AccountSql.Row (id/*_id longs to invariant strings,
// timestamps to UTC DateTimeOffset, named JSON columns to JsonElements) so READY and
// guild-op payloads stay byte-identical.
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfGatewayReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // Transient context over a caller-owned connection. Voice, disconnect, AFK and replication
    // paths already hold a SqlConnection (and often a Serializable transaction); binding EF to it
    // keeps the read/write inside that transaction instead of opening a second one. A null
    // transaction (autocommit probes) attaches implicitly.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // Mirror of GatewayState.Rows/AccountSql.Row for exactly the columns these probes
    // select: "id"/"*._id" longs become invariant strings, DateTimes become UTC
    // DateTimeOffset, JSON-named string columns deserialize into JsonElements.
    private static JsonObject Node(string[] json, params (string key, object? value)[] cells)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in cells)
        {
            if (value == null) { row[key] = null; continue; }
            if (value is long id && (key == "id" || key.EndsWith("_id", StringComparison.Ordinal))) { row[key] = AccountSql.Id(id); continue; }
            if (value is DateTime timestamp) { row[key] = AccountSql.Utc(timestamp); continue; }
            if (value is string text && json.Contains(key)) { row[key] = JsonSerializer.Deserialize<JsonElement>(text); continue; }
            row[key] = value;
        }
        return JsonSerializer.SerializeToNode(row)!.AsObject();
    }

    // GatewayState.Ready membership settings (was SELECT guild_id,settings FROM
    // dbo.members WHERE id=@u ORDER BY [index]). "settings" parses exactly like the
    // raw json-columns argument did.
    internal static async Task<List<JsonObject>> Memberships(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        (await ctx.Members.Where(m => m.Id == userId).OrderBy(m => m.Index)
            .Select(m => new { m.GuildId, m.Settings }).ToListAsync(ct))
        .Select(m => Node(["settings"], ("guild_id", (object?)m.GuildId), ("settings", (object?)m.Settings))).ToList();

    // GatewayState.Ready per-guild voice states (was SELECT {VoiceFields} FROM
    // dbo.voice_states WHERE guild_id=@g AND channel_id IS NOT NULL). Column order
    // matches VoiceFields; no ORDER BY (the raw query had none either).
    internal static async Task<List<JsonObject>> VoiceStates(SpacebarDbContext ctx, CancellationToken ct, long guildId)
    {
        var rows = await ctx.VoiceStates
            .Where(v => v.GuildId == guildId && v.ChannelId != null)
            .Select(v => new
            {
                v.GuildId, v.ChannelId, v.UserId, v.SessionId, v.Deaf, v.Mute, v.SelfDeaf,
                v.SelfMute, v.SelfVideo, v.SelfStream, v.Suppress, v.RequestToSpeakTimestamp
            })
            .ToListAsync(ct);
        return rows.Select(v => Node([],
            ("guild_id", (object?)v.GuildId), ("channel_id", (object?)v.ChannelId), ("user_id", (object?)v.UserId),
            ("session_id", (object?)v.SessionId), ("deaf", (object?)v.Deaf), ("mute", (object?)v.Mute),
            ("self_deaf", (object?)v.SelfDeaf), ("self_mute", (object?)v.SelfMute), ("self_video", (object?)v.SelfVideo),
            ("self_stream", (object?)v.SelfStream), ("suppress", (object?)v.Suppress),
            ("request_to_speak_timestamp", (object?)v.RequestToSpeakTimestamp))).ToList();
    }

    // GatewayState.Ready bot application probe (was SELECT id,flags FROM
    // dbo.applications WHERE id=@u). Same key/column set as the raw row.
    internal static async Task<JsonObject?> Application(SpacebarDbContext ctx, CancellationToken ct, long userId)
    {
        var row = await ctx.Applications.Where(a => a.Id == userId)
            .Select(a => new { a.Id, a.Flags }).FirstOrDefaultAsync(ct);
        return row == null ? null : Node([], ("id", (object?)row.Id), ("flags", (object?)row.Flags));
    }

    // GatewayMembers.CanReceivePresence guild probe (was SELECT 1 FROM dbo.members
    // WHERE guild_id=@g AND id=@s).
    internal static Task<bool> MemberExists(SpacebarDbContext ctx, CancellationToken ct, long guildId, long userId) =>
        ctx.Members.AnyAsync(m => m.GuildId == guildId && m.Id == userId, ct);

    // GatewayMembers.RequestMembers population threshold (was SELECT COUNT(*) FROM
    // dbo.members WHERE guild_id=@g).
    internal static Task<int> MemberCount(SpacebarDbContext ctx, CancellationToken ct, long guildId) =>
        ctx.Members.CountAsync(m => m.GuildId == guildId, ct);

    // Opcode 36 (RequestChannelStatuses.ts): any guild channel whose status is not null.
    internal static async Task<List<GuildRow>> ChannelsWithStatus(SpacebarDbContext ctx, CancellationToken ct, long guildId)
    {
        var rows = await ctx.Channels.AsNoTracking()
            .Where(c => c.GuildId == guildId && c.Status != null)
            .Select(c => new { c.Id, c.Status }).ToListAsync(ct);
        return rows.Select(c => new GuildRow { ["id"] = AccountSql.Id(c.Id), ["status"] = c.Status }).ToList();
    }

    // Opcode 43 (RequestChannelInfo.ts): occupied guild voice (2) and stage (13) channels.
    internal static async Task<List<GuildRow>> VoiceChannels(SpacebarDbContext ctx, CancellationToken ct, long guildId)
    {
        var rows = await ctx.Channels.AsNoTracking()
            .Where(c => c.GuildId == guildId && (c.Type == 2 || c.Type == 13) && ctx.VoiceStates.Any(v => v.ChannelId == c.Id))
            .Select(c => new { c.Id, c.Status }).ToListAsync(ct);
        return rows.Select(c => new GuildRow { ["id"] = AccountSql.Id(c.Id), ["status"] = c.Status }).ToList();
    }

    // VoiceChannels.startTime. Empty is (0, null). Occupied is (count, MIN(connected_at)).
    // A null stamp on an occupied channel stays null: inventing "now" on every poll would move
    // the reported start. Joins write connected_at, so a live channel has a real minimum.
    internal readonly record struct VoiceOccupancy(int Count, long? Start);
    internal static async Task<VoiceOccupancy> VoiceStart(SpacebarDbContext ctx, CancellationToken ct, long channelId)
    {
        var stamps = await ctx.VoiceStates.AsNoTracking().Where(v => v.ChannelId == channelId).Select(v => v.ConnectedAt).ToListAsync(ct);
        var known = stamps.Where(s => s != null).Select(s => s!.Value).ToArray();
        return new(stamps.Count, known.Length == 0 ? null : known.Min());
    }

    // GatewayMembers.Lazy channel probe (was SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static Task<bool> ChannelInGuild(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId) =>
        ctx.Channels.AnyAsync(c => c.Id == channelId && c.GuildId == guildId, ct);

    // GatewayMembers.Lazy list-identity input (was SELECT permission_overwrites FROM
    // dbo.channels WHERE id=@c). Null keeps ListId's "everyone" branch identical.
    internal static async Task<string?> ChannelOverwrites(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        await ctx.Channels.Where(c => c.Id == channelId).Select(c => c.PermissionOverwrites).FirstOrDefaultAsync(ct);

    // ---- GatewayVoice -----------------------------------------------------------
    // Region config for RtcRegion (was SELECT [key],[value] FROM dbo.config WHERE
    // [key] LIKE 'regions[_]%'). Same literal-underscore character class as the raw LIKE.
    internal static Task<List<ConfigEntry>> RegionConfig(SpacebarDbContext ctx, CancellationToken ct) =>
        ctx.ConfigEntries.AsNoTracking().Where(c => EF.Functions.Like(c.Key, "regions[_]%")).ToListAsync(ct);

    // Preferred voice region of a guild (was SELECT region FROM dbo.guilds WHERE id=@id).
    internal static async Task<string?> GuildRegion(SpacebarDbContext ctx, CancellationToken ct, long guildId) =>
        await ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => g.Region).FirstOrDefaultAsync(ct);

    // RequireVoice channel probe (was SELECT guild_id,type FROM dbo.channels WHERE id=@c).
    // A missing channel returns null, matching Rows().SingleOrDefault().
    internal static async Task<(long? GuildId, int Type)?> ChannelGuildAndType(SpacebarDbContext ctx, CancellationToken ct, long channelId)
    {
        var row = await ctx.Channels.AsNoTracking().Where(c => c.Id == channelId)
            .Select(c => new { c.GuildId, c.Type }).FirstOrDefaultAsync(ct);
        return row == null ? null : (row.GuildId, row.Type);
    }

    // VoiceAudience recipients of a DM/group channel (was SELECT user_id id FROM
    // dbo.recipients WHERE channel_id=@c). No ordering: the raw query had none.
    internal static Task<List<long>> RecipientIds(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Recipients.AsNoTracking().Where(r => r.ChannelId == channelId).Select(r => r.UserId).ToListAsync(ct);

    // VoiceAudience guild members (was SELECT id FROM dbo.members WHERE guild_id=@g).
    internal static Task<List<long>> MemberIds(SpacebarDbContext ctx, CancellationToken ct, long guildId) =>
        ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync(ct);

    // UpdateStream viewer list (was SELECT DISTINCT user_id id FROM dbo.stream_sessions
    // WHERE stream_id=@id AND used=1 AND user_id<>@owner).
    internal static Task<List<long>> StreamViewerIds(SpacebarDbContext ctx, CancellationToken ct, long streamId, long ownerId) =>
        ctx.StreamSessions.AsNoTracking()
            .Where(s => s.StreamId == streamId && s.Used && s.UserId != ownerId)
            .Select(s => s.UserId).Distinct().ToListAsync(ct);

    // UpdateStream admission (was SELECT 1 FROM dbo.voice_states WHERE user_id=@u AND
    // channel_id=@c AND session_id=@s).
    internal static Task<bool> VoiceStateInChannel(SpacebarDbContext ctx, CancellationToken ct, long userId, long channelId, string sessionId) =>
        ctx.VoiceStates.AsNoTracking().AnyAsync(v => v.UserId == userId && v.ChannelId == channelId && v.SessionId == sessionId, ct);

    // Disconnect: mark the device offline (was UPDATE dbo.sessions SET status='offline',
    // activities='[]',client_status='{}' WHERE user_id=@u AND session_id=@s).
    internal static Task<int> MarkSessionOffline(SpacebarDbContext ctx, CancellationToken ct, long userId, string sessionId) =>
        ctx.Sessions.Where(s => s.UserId == userId && s.SessionId == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Status, "offline").SetProperty(v => v.Activities, "[]").SetProperty(v => v.ClientStatus, "{}"), ct);

    // Leaving a voice channel drops the user's Go Live rows (was DELETE FROM dbo.streams
    // WHERE owner_id=@u AND channel_id=@c).
    internal static Task<int> DeleteOwnedStreams(SpacebarDbContext ctx, CancellationToken ct, long ownerId, long channelId) =>
        ctx.VoiceStreams.Where(s => s.OwnerId == ownerId && s.ChannelId == channelId).ExecuteDeleteAsync(ct);

    // ...and the watcher's ticket for that device (was DELETE FROM dbo.stream_sessions
    // WHERE user_id=@u AND session_id=@s).
    internal static Task<int> DeleteStreamSessions(SpacebarDbContext ctx, CancellationToken ct, long userId, string sessionId) =>
        ctx.StreamSessions.Where(s => s.UserId == userId && s.SessionId == sessionId).ExecuteDeleteAsync(ct);

    // Clearing voice (was UPDATE dbo.voice_states SET channel_id=NULL,guild_id=NULL,
    // token=NULL,self_stream=0,self_video=0,connected_at=NULL WHERE user_id=@u AND session_id=@s).
    internal static Task<int> ClearVoiceState(SpacebarDbContext ctx, CancellationToken ct, long userId, string sessionId) =>
        ctx.VoiceStates.Where(v => v.UserId == userId && v.SessionId == sessionId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.ChannelId, (long?)null).SetProperty(v => v.GuildId, (long?)null)
                .SetProperty(v => v.Token, (string?)null).SetProperty(v => v.SelfStream, false).SetProperty(v => v.SelfVideo, false)
                .SetProperty(v => v.ConnectedAt, (long?)null), ct);

    // A viewer stops watching one stream (was DELETE dbo.stream_sessions WHERE stream_id=@stream
    // AND user_id=@u AND session_id=@s). The affected-row count decides STREAM_DELETE.
    internal static Task<int> DeleteStreamSession(SpacebarDbContext ctx, CancellationToken ct, long streamId, long userId, string sessionId) =>
        ctx.StreamSessions.Where(s => s.StreamId == streamId && s.UserId == userId && s.SessionId == sessionId).ExecuteDeleteAsync(ct);

    // The owner stops streaming (was DELETE dbo.streams WHERE id=@id).
    internal static Task<int> DeleteStream(SpacebarDbContext ctx, CancellationToken ct, long streamId) =>
        ctx.VoiceStreams.Where(s => s.Id == streamId).ExecuteDeleteAsync(ct);

    // ...and clears the self_stream flag (was UPDATE dbo.voice_states SET self_stream=0
    // WHERE user_id=@u AND channel_id=@c).
    internal static Task<int> ClearSelfStream(SpacebarDbContext ctx, CancellationToken ct, long userId, long channelId) =>
        ctx.VoiceStates.Where(v => v.UserId == userId && v.ChannelId == channelId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.SelfStream, false), ct);

    // Go Live starts (was UPDATE dbo.voice_states SET self_stream=1 WHERE user_id=@u AND channel_id=@c).
    internal static Task<int> SetSelfStream(SpacebarDbContext ctx, CancellationToken ct, long userId, long channelId) =>
        ctx.VoiceStates.Where(v => v.UserId == userId && v.ChannelId == channelId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.SelfStream, true), ct);

    // MoveToAfk target probe (was SELECT type FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static async Task<int?> ChannelTypeInGuild(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId) =>
        await ctx.Channels.AsNoTracking().Where(c => c.Id == channelId && c.GuildId == guildId).Select(c => (int?)c.Type).FirstOrDefaultAsync(ct);

    // MoveToAfk move (was UPDATE dbo.voice_states SET channel_id=@c,token=@token,self_stream=0,
    // suppress=@suppress,connected_at=@now WHERE user_id=@u AND guild_id=@g). A channel change
    // restarts the clock (VoiceStateUpdate.ts channelChanged).
    internal static Task<int> MoveVoiceState(SpacebarDbContext ctx, CancellationToken ct, long userId, long guildId, long channelId, string token, bool suppress, long connectedAt) =>
        ctx.VoiceStates.Where(v => v.UserId == userId && v.GuildId == guildId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.ChannelId, (long?)channelId).SetProperty(v => v.Token, (string?)token)
                .SetProperty(v => v.SelfStream, false).SetProperty(v => v.Suppress, suppress).SetProperty(v => v.ConnectedAt, (long?)connectedAt), ct);

    // One config value (was SELECT [value] FROM dbo.config WHERE [key]=...).
    internal static async Task<string?> ConfigValue(SpacebarDbContext ctx, CancellationToken ct, string key) =>
        await ctx.ConfigEntries.AsNoTracking().Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct);

    // VoiceFields projection (guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,
    // self_video,self_stream,suppress,request_to_speak_timestamp) as the JsonObject AccountSql.Row
    // produced. Optional channel/guild filters match the raw WHERE clauses; no ORDER BY.
    internal static async Task<List<JsonObject>> VoiceRows(SpacebarDbContext ctx, CancellationToken ct, long userId, long? channelId = null, long? guildId = null)
    {
        var query = ctx.VoiceStates.AsNoTracking().Where(v => v.UserId == userId);
        if (channelId != null) query = query.Where(v => v.ChannelId == channelId);
        if (guildId != null) query = query.Where(v => v.GuildId == guildId);
        var rows = await query.Select(v => new
        {
            v.GuildId, v.ChannelId, v.UserId, v.SessionId, v.Deaf, v.Mute, v.SelfDeaf,
            v.SelfMute, v.SelfVideo, v.SelfStream, v.Suppress, v.RequestToSpeakTimestamp, v.ConnectedAt
        }).ToListAsync(ct);
        return rows.Select(v => Node([],
            ("guild_id", (object?)v.GuildId), ("channel_id", (object?)v.ChannelId), ("user_id", (object?)v.UserId),
            ("session_id", (object?)v.SessionId), ("deaf", (object?)v.Deaf), ("mute", (object?)v.Mute),
            ("self_deaf", (object?)v.SelfDeaf), ("self_mute", (object?)v.SelfMute), ("self_video", (object?)v.SelfVideo),
            ("self_stream", (object?)v.SelfStream), ("suppress", (object?)v.Suppress),
            ("request_to_speak_timestamp", (object?)v.RequestToSpeakTimestamp), ("connected_at", (object?)v.ConnectedAt))).ToList();
    }


    // Open DMs and group DMs (was SELECT c.id,... FROM dbo.channels c JOIN dbo.recipients mine
    // ON mine.channel_id=c.id AND mine.user_id=@u AND mine.closed=0 WHERE c.guild_id IS NULL
    // AND c.type IN (1,3) ORDER BY c.id).
    internal static async Task<List<JsonObject>> PrivateChannels(SpacebarDbContext ctx, CancellationToken ct, long userId)
    {
        var rows = await ctx.Channels.AsNoTracking()
            .Where(c => c.GuildId == null && (c.Type == 1 || c.Type == 3)
                && ctx.Recipients.Any(r => r.ChannelId == c.Id && r.UserId == userId && !r.Closed))
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.Type, c.Flags, c.LastMessageId, c.Icon, c.Name, c.OwnerId }).ToListAsync(ct);
        return rows.Select(c => Node([],
            ("id", (object?)c.Id), ("type", (object?)c.Type), ("flags", (object?)c.Flags),
            ("last_message_id", (object?)c.LastMessageId), ("icon", (object?)c.Icon),
            ("name", (object?)c.Name), ("owner_id", (object?)c.OwnerId))).ToList();
    }

    // Read-state entries (READY read_state.entries; read-state.mdx Read State Object). A channel row
    // carries channel_id; a non-channel row (read_state_type other than 0) keeps its resource in
    // resource_id and has channel_id NULL (0088_read_state_resources.sql), so the entry's id is the
    // resource id the client keys it by and channel_id is left out. No ordering, matching the raw query.
    internal static async Task<List<JsonObject>> ReadStates(SpacebarDbContext ctx, CancellationToken ct, long userId)
    {
        var rows = await ctx.ReadStates.AsNoTracking().Where(r => r.UserId == userId)
            .Select(r => new {
                r.Id, r.ChannelId, r.ResourceId, r.LastMessageId, r.LastPinTimestamp, r.MentionCount,
                r.BadgeCount, r.ReadStateType, r.Flags, r.LastAckedId
            }).ToListAsync(ct);
        return rows.Select(r =>
        {
            List<(string Key, object? Value)> cells =
            [
                ("id", r.ChannelId ?? r.ResourceId ?? r.Id),
                ("last_message_id", r.LastMessageId), ("last_pin_timestamp", r.LastPinTimestamp),
                ("mention_count", r.MentionCount), ("badge_count", r.BadgeCount),
                ("read_state_type", r.ReadStateType), ("flags", r.Flags), ("last_acked_id", r.LastAckedId)
            ];
            if (r.ChannelId is long channel) cells.Insert(1, ("channel_id", channel));
            return Node([], cells.ToArray());
        }).ToList();
    }

    // Stored settings proto (was SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u).
    internal static async Task<string?> UserSettingsProto(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        await ctx.UserSettingsProtos.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.UserSettings).FirstOrDefaultAsync(ct);


    // UpdatePresence (was UPDATE dbo.sessions SET status=COALESCE(@status,status), activities=@activities,
    // last_seen=SYSUTCDATETIME(), client_info=CASE WHEN @ident=1 THEN @info ELSE client_info END
    // WHERE session_id=@s AND user_id=@u AND is_admin_session=0). The affected-row count is the
    // caller's authentication check (exactly one row).
    internal static Task<int> UpdatePresence(SpacebarDbContext ctx, CancellationToken ct, long userId, string sessionId, string? status, string activities, bool identify, string info) =>
        ctx.Sessions.Where(s => s.SessionId == sessionId && s.UserId == userId && !s.IsAdminSession)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.Status, v => status ?? v.Status)
                .SetProperty(v => v.Activities, activities)
                .SetProperty(v => v.LastSeen, DateTime.UtcNow)
                .SetProperty(v => v.ClientInfo, v => identify ? info : v.ClientInfo), ct);

    // ---- replication ------------------------------------------------------------
    // RemoteAccess.Allows guild-channel probe (was SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static Task<bool> ChannelBelongsToGuild(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId) =>
        ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == channelId && c.GuildId == guildId, ct);

    // RemoteAccess.Allows DM probe: true when the channel is a DM the user has closed or left
    // (was SELECT 1 FROM dbo.channels c WHERE c.id=@c AND c.guild_id IS NULL AND NOT EXISTS
    // (SELECT 1 FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id=@u AND r.closed=0)).
    internal static Task<bool> DmClosedToUser(SpacebarDbContext ctx, CancellationToken ct, long channelId, long userId) =>
        ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == channelId && c.GuildId == null
            && !ctx.Recipients.Any(r => r.ChannelId == c.Id && r.UserId == userId && !r.Closed), ct);

    // Session owner of a device id (was SELECT user_id FROM dbo.sessions WHERE session_id=@s
    // AND is_admin_session=0).
    internal static async Task<long?> SessionOwner(SpacebarDbContext ctx, CancellationToken ct, string sessionId) =>
        await ctx.Sessions.AsNoTracking().Where(s => s.SessionId == sessionId && !s.IsAdminSession)
            .Select(s => (long?)s.UserId).FirstOrDefaultAsync(ct);

    // Presence delivery membership probe (was SELECT 1 FROM dbo.members WHERE guild_id=@g AND id=@u).
    internal static Task<bool> IsMember(SpacebarDbContext ctx, CancellationToken ct, long guildId, long userId) =>
        ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == userId, ct);

    // AudienceRule thread fallback (was SELECT type,parent_id FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static async Task<(int Type, long? ParentId)?> ChannelParent(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId)
    {
        var row = await ctx.Channels.AsNoTracking().Where(c => c.Id == channelId && c.GuildId == guildId)
            .Select(c => new { c.Type, c.ParentId }).FirstOrDefaultAsync(ct);
        return row == null ? null : (row.Type, row.ParentId);
    }

    // Legacy Rabbit subscription set (was SELECT session_id FROM dbo.sessions WHERE is_admin_session=0).
    internal static Task<List<string>> DeviceSessionIds(SpacebarDbContext ctx, CancellationToken ct) =>
        ctx.Sessions.AsNoTracking().Where(s => !s.IsAdminSession).Select(s => s.SessionId).ToListAsync(ct);

    // ---- GatewayForumSoundboard -------------------------------------------------
    // Forum probe (was SELECT type FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static Task<int?> ForumChannelType(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId) =>
        ChannelTypeInGuild(ctx, ct, channelId, guildId);

    // Unread count of one thread (was SELECT COUNT(*) FROM dbo.messages WHERE channel_id=@c AND id>@a).
    internal static Task<int> MessagesAfter(SpacebarDbContext ctx, CancellationToken ct, long channelId, long afterId) =>
        ctx.Messages.AsNoTracking().CountAsync(m => m.ChannelId == channelId && m.Id > afterId, ct);
}
