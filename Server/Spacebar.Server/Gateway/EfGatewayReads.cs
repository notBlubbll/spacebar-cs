// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core read probes for the Gateway module. Only pure autocommit reads on paths
// without a transaction use them (READY hydration, guild-op handling): everything the
// Serializable voice/disconnect transactions touch, every FOR JSON/OPENJSON/OUTER APPLY
// projection, dbo.read_states/dbo.recipients (no entities) and dbo.user_settings_protos
// (no entity) stay on the raw layer. Row conversions mirror AccountSql.Row (id/*_id
// longs to invariant strings, timestamps to UTC DateTimeOffset, named JSON columns to
// JsonElements) so READY and guild-op payloads stay byte-identical.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class EfGatewayReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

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

    // GatewayMembers.HandleGuildOp opcode 36 probe (was SELECT id,status FROM
    // dbo.channels c WHERE guild_id=@g AND type=2 AND EXISTS(SELECT 1 FROM
    // dbo.voice_states v WHERE v.channel_id=c.id)).
    internal static async Task<List<GuildRow>> VoiceChannels(SpacebarDbContext ctx, CancellationToken ct, long guildId)
    {
        var rows = await ctx.Channels
            .Where(c => c.GuildId == guildId && c.Type == 2 && ctx.VoiceStates.Any(v => v.ChannelId == c.Id))
            .Select(c => new { c.Id, c.Status }).ToListAsync(ct);
        return rows.Select(c => new GuildRow { ["id"] = AccountSql.Id(c.Id), ["status"] = c.Status }).ToList();
    }

    // GatewayMembers.Lazy channel probe (was SELECT 1 FROM dbo.channels WHERE id=@c AND guild_id=@g).
    internal static Task<bool> ChannelInGuild(SpacebarDbContext ctx, CancellationToken ct, long channelId, long guildId) =>
        ctx.Channels.AnyAsync(c => c.Id == channelId && c.GuildId == guildId, ct);

    // GatewayMembers.Lazy list-identity input (was SELECT permission_overwrites FROM
    // dbo.channels WHERE id=@c). Null keeps ListId's "everyone" branch identical.
    internal static async Task<string?> ChannelOverwrites(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        await ctx.Channels.Where(c => c.Id == channelId).Select(c => c.PermissionOverwrites).FirstOrDefaultAsync(ct);
}
