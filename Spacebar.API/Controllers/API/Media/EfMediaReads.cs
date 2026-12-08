// SPDX-License-Identifier: AGPL-3.0-or-later
// EF Core read probes for the CDN/media surface: pure autocommit reads on tables that
// have entities (dbo.channels, dbo.config, dbo.guilds, dbo.members). The storage tables
// without entities (dbo.attachments, dbo.cloud_attachments, dbo.avatar_decorations) and
// the voice-ticket authentication path stay on the raw SQL layer.
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfMediaReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // Transient context over a caller-owned connection (voice tickets, attachment reservations,
    // CDN probes). Disposing it never closes the connection the handler opened, and a non-null
    // transaction enlists the write in the caller's transaction instead of a second connection.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // AttachmentIndex.List existence gate (was SELECT 1 FROM dbo.channels WHERE id=@ch).
    internal static Task<bool> ChannelExists(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Channels.AnyAsync(c => c.Id == channelId, ct);

    // VoiceEndpoint.Regions guild VIP probe (was SELECT g.features FROM dbo.guilds g
    // JOIN dbo.members m ON m.guild_id=g.id AND m.id=@user WHERE g.id=@guild). Null
    // result keeps the handler's NotFound mapping identical to the raw scalar.
    internal static async Task<string?> GuildFeatures(SpacebarDbContext ctx, CancellationToken ct, long guildId, long userId) =>
        await ctx.Members.Where(m => m.GuildId == guildId && m.Id == userId)
            .Join(ctx.Guilds.Where(g => g.Id == guildId), m => m.GuildId, g => (long?)g.Id, (m, g) => g.Features)
            .FirstOrDefaultAsync(ct);

    // VoiceEndpoint.Regions region config (was SELECT [key],[value] FROM dbo.config
    // WHERE [key] LIKE N'regions[_]%'); [_] stays a literal-underscore character class
    // in the translated LIKE, matching the raw pattern exactly.
    internal static Task<List<ConfigEntry>> RegionConfig(SpacebarDbContext ctx, CancellationToken ct) =>
        ctx.ConfigEntries.Where(c => EF.Functions.Like(c.Key, "regions[_]%")).ToListAsync(ct);

    // ---- VoiceEndpoint ----------------------------------------------------------------
    // Stage-channel probe (was SELECT 1 FROM dbo.channels WHERE id=@c AND type=13).
    internal static Task<bool> IsStageChannel(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Channels.AsNoTracking().AnyAsync(c => c.Id == channelId && c.Type == 13, ct);

    // Go Live owner probe (was SELECT 1 FROM dbo.streams WHERE id=@s AND owner_id=@u).
    internal static Task<bool> OwnsStream(SpacebarDbContext ctx, CancellationToken ct, long streamId, long userId) =>
        ctx.VoiceStreams.AsNoTracking().AnyAsync(s => s.Id == streamId && s.OwnerId == userId, ct);

    // voice-channel-effects guild of the caller's voice state (was SELECT guild_id FROM
    // dbo.voice_states WHERE user_id=@u AND channel_id=@c). First row, matching FirstOrDefault.
    // Null means no voice_states row. A row whose guild_id is null (a DM call) is a hit:
    // the raw FirstOrDefault distinguished a missing row from a null guild_id.
    internal sealed record VoiceGuildHit(long? GuildId);
    internal static async Task<VoiceGuildHit?> VoiceGuild(SpacebarDbContext ctx, CancellationToken ct, long userId, long channelId)
    {
        var row = await ctx.VoiceStates.AsNoTracking().Where(v => v.UserId == userId && v.ChannelId == channelId)
            .Select(v => new { v.GuildId }).FirstOrDefaultAsync(ct);
        return row == null ? null : new VoiceGuildHit(row.GuildId);
    }

    // voice-channel-effects emoji lookup (was SELECT name, animated FROM dbo.emojis WHERE id=@id).
    internal static async Task<(string Name, bool Animated)?> Emoji(SpacebarDbContext ctx, CancellationToken ct, long emojiId)
    {
        var row = await ctx.Emojis.AsNoTracking().Where(e => e.Id == emojiId)
            .Select(e => new { e.Name, e.Animated }).FirstOrDefaultAsync(ct);
        return row == null ? null : (row.Name, row.Animated);
    }

    // ---- VoiceStreamTickets -----------------------------------------------------------
    // Guild stream admission (was SELECT 1 FROM dbo.members WHERE id=@u AND guild_id=@g).
    internal static Task<bool> IsMember(SpacebarDbContext ctx, CancellationToken ct, long userId, long guildId) =>
        ctx.Members.AsNoTracking().AnyAsync(m => m.Id == userId && m.GuildId == guildId, ct);

    // DM stream admission (was SELECT 1 FROM dbo.recipients WHERE channel_id=@c AND user_id=@u).
    internal static Task<bool> IsRecipient(SpacebarDbContext ctx, CancellationToken ct, long channelId, long userId) =>
        ctx.Recipients.AsNoTracking().AnyAsync(r => r.ChannelId == channelId && r.UserId == userId, ct);

    // Atomic stream-ticket claim (was UPDATE dbo.stream_sessions SET used=1 WHERE id=@id AND used=0).
    // The affected-row count is the caller's exactly-one check.
    internal static Task<int> ClaimStreamTicket(SpacebarDbContext ctx, CancellationToken ct, long streamSessionId) =>
        ctx.StreamSessions.Where(s => s.Id == streamSessionId && !s.Used)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Used, true), ct);

    // ---- VoiceSessions ----------------------------------------------------------------
    // Resume validity for a Go Live ticket (was SELECT 1 FROM dbo.stream_sessions WHERE
    // stream_id=@s AND user_id=@u AND token=@t AND session_id=@ss).
    internal static Task<bool> StreamSessionExists(SpacebarDbContext ctx, CancellationToken ct, long streamId, long userId, string token, string sessionId) =>
        ctx.StreamSessions.AsNoTracking().AnyAsync(s => s.StreamId == streamId && s.UserId == userId && s.Token == token && s.SessionId == sessionId, ct);

    // Resume validity for a voice session (was SELECT 1 FROM dbo.voice_states WHERE
    // user_id=@u AND session_id=@ss AND token=@t AND channel_id=@c).
    internal static Task<bool> VoiceSessionExists(SpacebarDbContext ctx, CancellationToken ct, long userId, string sessionId, string token, long channelId) =>
        ctx.VoiceStates.AsNoTracking().AnyAsync(v => v.UserId == userId && v.SessionId == sessionId && v.Token == token && v.ChannelId == channelId, ct);

    // ---- MediaAttachments -------------------------------------------------------------
    // CDN attachment fallback (was SELECT message_id FROM dbo.attachments WHERE id=@id AND
    // channel_id=@channel AND filename=@name).
    internal static async Task<long?> AttachmentMessage(SpacebarDbContext ctx, CancellationToken ct, long attachmentId, long channelId, string filename) =>
        await ctx.Attachments.AsNoTracking()
            .Where(a => a.Id == attachmentId && a.ChannelId == channelId && a.Filename == filename)
            .Select(a => a.MessageId).FirstOrDefaultAsync(ct);

    // Cloud upload lookup outside a transaction (was SELECT id,user_file_size,size FROM
    // dbo.cloud_attachments WHERE channel_id=@c AND upload_filename=@p AND user_filename=@f
    // AND user_attachment_id=@a AND (@u IS NULL OR user_id=@u)). The locked re-read stays raw.
    internal static async Task<(long Id, int? Size, bool Complete)?> CloudAttachment(SpacebarDbContext ctx, CancellationToken ct, long channelId, string path, string filename, string clientId, long? userId)
    {
        var row = await ctx.CloudAttachments.AsNoTracking()
            .Where(a => a.ChannelId == channelId && a.UploadFilename == path && a.UserFilename == filename
                && a.UserAttachmentId == clientId && (userId == null || a.UserId == userId))
            .Select(a => new { a.Id, a.UserFileSize, a.Size }).FirstOrDefaultAsync(ct);
        return row == null ? null : (row.Id, row.UserFileSize, row.Size != null);
    }

    // Publish the uploaded bytes (was UPDATE dbo.cloud_attachments SET size=@n,content_type=@m,
    // width=@w,height=@h WHERE id=@id).
    internal static Task<int> CompleteCloudAttachment(SpacebarDbContext ctx, CancellationToken ct, long id, int size, string mime, int? width, int? height) =>
        ctx.CloudAttachments.Where(a => a.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Size, (int?)size).SetProperty(a => a.ContentType, (string?)mime)
                .SetProperty(a => a.Width, width).SetProperty(a => a.Height, height), ct);

    // Drop a reservation (was DELETE FROM dbo.cloud_attachments WHERE id=@id).
    internal static Task<int> DeleteCloudAttachment(SpacebarDbContext ctx, CancellationToken ct, long id) =>
        ctx.CloudAttachments.Where(a => a.Id == id).ExecuteDeleteAsync(ct);

    // ---- CdnAvatarMaintenance ---------------------------------------------------------
    // Repoint one user's stored avatar name (was UPDATE dbo.messages/users/webhooks SET avatar=@new
    // WHERE <owner>=@user AND avatar=@old).
    internal static Task<int> RepointMessageAvatars(SpacebarDbContext ctx, CancellationToken ct, long userId, string oldName, string newName) =>
        ctx.Messages.Where(m => m.AuthorId == userId && m.Avatar == oldName).ExecuteUpdateAsync(s => s.SetProperty(m => m.Avatar, (string?)newName), ct);

    internal static Task<int> RepointUserAvatar(SpacebarDbContext ctx, CancellationToken ct, long userId, string oldName, string newName) =>
        ctx.Users.Where(u => u.Id == userId && u.Avatar == oldName).ExecuteUpdateAsync(s => s.SetProperty(u => u.Avatar, (string?)newName), ct);

    internal static Task<int> RepointWebhookAvatar(SpacebarDbContext ctx, CancellationToken ct, long webhookId, string oldName, string newName) =>
        ctx.Webhooks.Where(w => w.Id == webhookId && w.Avatar == oldName).ExecuteUpdateAsync(s => s.SetProperty(w => w.Avatar, (string?)newName), ct);

    // ---- StageVoice -------------------------------------------------------------------
    // Stage channel type (was SELECT type FROM dbo.channels WHERE guild_id=@g AND id=@c).
    internal static async Task<int?> ChannelType(SpacebarDbContext ctx, CancellationToken ct, long guildId, long channelId) =>
        await ctx.Channels.AsNoTracking().Where(c => c.GuildId == guildId && c.Id == channelId).Select(c => (int?)c.Type).FirstOrDefaultAsync(ct);

    // Stage audience (was SELECT id FROM dbo.members WHERE guild_id=@g).
    internal static Task<List<long>> MemberIds(SpacebarDbContext ctx, CancellationToken ct, long guildId) =>
        ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync(ct);

    // ---- VoiceMaintenance -------------------------------------------------------------
    // AFK settings (was SELECT afk_channel_id,afk_timeout FROM dbo.guilds WHERE id=@g).
    internal static async Task<(long? AfkChannelId, int? AfkTimeout)?> AfkSettings(SpacebarDbContext ctx, CancellationToken ct, long guildId)
    {
        var row = await ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId)
            .Select(g => new { g.AfkChannelId, g.AfkTimeout }).FirstOrDefaultAsync(ct);
        return row == null ? null : (row.AfkChannelId, row.AfkTimeout);
    }

    // ---- MediaEndpoints ---------------------------------------------------------------
    // Decoration preset fallback (was SELECT TOP(1) id FROM dbo.avatar_decorations WHERE
    // asset=@asset AND approved=1 AND [public]=1).
    internal static async Task<long?> PublicDecoration(SpacebarDbContext ctx, CancellationToken ct, string asset) =>
        await ctx.AvatarDecorations.AsNoTracking().Where(d => d.Asset == asset && d.Approved && d.Public)
            .Select(d => (long?)d.Id).FirstOrDefaultAsync(ct);

    // ---- CdnAssetRoutes ---------------------------------------------------------------
    // Published changelogs up to today (was SELECT id, show_on_startup FROM dbo.changelogs WHERE
    // published=1 AND date<=CONVERT(varchar(10),SYSUTCDATETIME(),23) ORDER BY date,id).
    // The date column is a checked YYYY-MM-DD varchar under a binary collation, so an ordinal
    // comparison against today's UTC date matches CONVERT(varchar(10), SYSUTCDATETIME(), 23).
    private static bool OnOrBefore(string date, string today) => string.CompareOrdinal(date, today) <= 0;

    internal static async Task<List<(string Id, bool Show)>> PublishedChangelogs(SpacebarDbContext ctx, CancellationToken ct, string today)
    {
        var rows = await ctx.Changelogs.AsNoTracking().Where(c => c.Published)
            .OrderBy(c => c.Date).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Date, c.ShowOnStartup }).ToListAsync(ct);
        return rows.Where(c => OnOrBefore(c.Date, today))
            .Select(c => (c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), c.ShowOnStartup)).ToList();
    }

    // One published changelog (was SELECT id, date, body, image, youtube_video_id FROM
    // dbo.changelogs WHERE id=@id AND published=1 AND date<=<today>).
    internal static async Task<(string Id, string Date, string Body, string? Image, string? Video)?> Changelog(SpacebarDbContext ctx, CancellationToken ct, long id, string today)
    {
        var row = await ctx.Changelogs.AsNoTracking().Where(c => c.Id == id && c.Published)
            .Select(c => new { c.Id, c.Date, c.Body, c.Image, c.YoutubeVideoId }).FirstOrDefaultAsync(ct);
        if (row == null || !OnOrBefore(row.Date, today)) return null;
        return (row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Date, row.Body, row.Image, row.YoutubeVideoId);
    }

    // Custom games catalog (was SELECT id,name,aliases FROM dbo.custom_games ORDER BY name ASC).
    internal static async Task<List<(long Id, string Name, string Aliases)>> CustomGames(SpacebarDbContext ctx, CancellationToken ct) =>
        (await ctx.CustomGames.AsNoTracking().OrderBy(g => g.Name).Select(g => new { g.Id, g.Name, g.Aliases }).ToListAsync(ct))
        .Select(g => (g.Id, g.Name, g.Aliases)).ToList();

    // ---- MediaStore.CdnPolicy ---------------------------------------------------------
    // Signing/CDN settings (was SELECT [key],[value] FROM dbo.config WHERE [key] IN (...)).
    internal static Task<List<ConfigEntry>> ConfigValues(SpacebarDbContext ctx, CancellationToken ct, string[] keys) =>
        ctx.ConfigEntries.AsNoTracking().Where(c => keys.Contains(c.Key)).ToListAsync(ct);
}
