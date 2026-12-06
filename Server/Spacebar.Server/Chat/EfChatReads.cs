// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 1 EF Core read helpers for the Chat module. Pure-GET handlers only: these run
// before any in-request mutation on paths without the write transaction. Reads that
// happen inside a write (UPDLOCK/JSON read-modify-write paths) or inside POST handlers
// running under the ambient TransactionScope with an already-enlisted connection stay
// on raw SQL so uncommitted connection-local state remains observable and no MSDTC
// promotion starts. Predicates and orderings mirror ChatEndpoints' SQL exactly so
// responses stay byte-identical; ephemeral rows ((flags & 64)!=0) never enter history.
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfChatReads
{
    internal static SpacebarDbContext Context(IServiceProvider services) =>
        services.GetRequiredService<SpacebarDbContext>();

    // Phase 2 simple writes (single-statement saved/scheduled handlers): a transient context over the
    // request's already-open SqlConnection, so the EF write runs on the SAME connection (inside the same
    // read-committed TransactionScope or autocommit stream) as the raw layer — no second connection joins
    // the transaction, and uncommitted connection-local state stays observable in both directions. The
    // connection is owned by the caller; contextOwnsConnection:false keeps context disposal from closing it.
    internal static SpacebarDbContext Bound(DbConnection connection) =>
        new(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).Options);

    // Twin of ChatEndpoints.VisibleMessage.
    private static IQueryable<Message> History(SpacebarDbContext ctx, long channelId) =>
        ctx.Messages.Where(m => m.ChannelId == channelId && (m.Flags & 64) == 0);

    // GetMessage: author probe for the no-history-permission fallback
    // (SELECT author_id FROM dbo.messages WHERE channel_id=@c AND id=@m). The raw probe
    // does NOT exclude ephemeral rows, so neither does this one.
    internal static Task<long?> MessageAuthor(SpacebarDbContext ctx, CancellationToken ct, long channelId, long messageId) =>
        ctx.Messages.Where(m => m.ChannelId == channelId && m.Id == messageId)
            .Select(m => m.AuthorId).FirstOrDefaultAsync(ct);

    // History id pages (ListMessages, UserMessages): same id selections and orderings as the
    // TOP/UNION ALL branches of the raw query, so LoadMessages receives identical page order.
    internal static async Task<List<long>> HistoryPage(SpacebarDbContext ctx, CancellationToken ct, long channelId, int limit, long? around, long? before, long? after)
    {
        var page = History(ctx, channelId);
        if (around is not null && limit > 1)
        {
            // The raw query unions two bounded halves around the cursor; both halves are taken
            // here and merged newest-first in memory (ties break on the unique id either way).
            var older = await page.Where(m => m.Id < around.Value)
                .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).Take(limit / 2)
                .Select(m => new { m.Id, m.Timestamp }).ToListAsync(ct);
            var newer = await page.Where(m => m.Id >= around.Value)
                .OrderBy(m => m.Timestamp).ThenBy(m => m.Id).Take(limit / 2)
                .Select(m => new { m.Id, m.Timestamp }).ToListAsync(ct);
            var merged = older.Concat(newer).ToList();
            return merged.OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
                .Select(m => m.Id).ToList();
        }
        if (around is not null) return await page.Where(m => m.Id == around.Value).Select(m => m.Id).ToListAsync(ct);
        if (after is not null)
            return await page.Where(m => m.Id > after.Value)
                .OrderBy(m => m.Timestamp).ThenBy(m => m.Id).Take(limit).Select(m => m.Id).ToListAsync(ct);
        return await page.Where(m => before == null || m.Id < before.Value)
            .OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id).Take(limit)
            .Select(m => m.Id).ToListAsync(ct);
    }

    // ListPins: pinned ids, newest pin first (pinned_at DESC,id DESC).
    internal static Task<List<long>> PinnedIds(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        History(ctx, channelId).Where(m => m.PinnedAt != null)
            .OrderByDescending(m => m.PinnedAt).ThenByDescending(m => m.Id)
            .Select(m => m.Id).ToListAsync(ct);

    // UserMessages: existence probe (SELECT 1 FROM dbo.users WHERE id=@u).
    internal static Task<bool> UserExists(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        ctx.Users.AnyAsync(u => u.Id == userId, ct);

    // MentionInbox: candidate channels of the requester's guild memberships
    // (dbo.channels JOIN dbo.members ON m.guild_id=c.guild_id AND m.id=@u, optional guild filter).
    internal static Task<List<long>> MentionCandidates(SpacebarDbContext ctx, CancellationToken ct, long? guild, long userId) =>
        ctx.Channels.Join(ctx.Members.Where(m => m.Id == userId), c => c.GuildId, m => (long?)m.GuildId, (c, m) => c)
            .Where(c => guild == null || guild == 0 || c.GuildId == guild)
            .Select(c => c.Id).ToListAsync(ct);

    // SearchMessages: owner-or-member access probe for guild-wide search.
    internal static Task<bool> GuildSearchAccess(SpacebarDbContext ctx, CancellationToken ct, long guildId, long userId) =>
        ctx.Guilds.AnyAsync(g => g.Id == guildId &&
            (g.OwnerId == userId || ctx.Members.Any(m => m.GuildId == g.Id && m.Id == userId)), ct);

    // SavedList/BookmarkPage pages over dbo.saved_messages (raw layer's column order:
    // id,channel_id,message_id,user_id,remind_at,created_at; the SavedRow mapper stays in the handlers).
    internal static Task<List<SavedMessage>> ReminderRows(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        ctx.SavedMessages.Where(s => s.UserId == userId && s.RemindAt != null)
            .OrderBy(s => s.RemindAt).ToListAsync(ct);

    internal static Task<List<long>> BookmarkIds(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        ctx.SavedMessages.Where(s => s.UserId == userId && s.RemindAt == null)
            .OrderByDescending(s => s.CreatedAt).Select(s => s.MessageId).ToListAsync(ct);

    internal static Task<List<SavedMessage>> SavedRows(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        ctx.SavedMessages.Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToListAsync(ct);

    internal static Task<List<SavedMessage>> BookmarkPage(SpacebarDbContext ctx, CancellationToken ct, long userId, int limit, DateTime? before) =>
        (before == null
            ? ctx.SavedMessages.Where(s => s.UserId == userId && s.RemindAt == null)
            : ctx.SavedMessages.Where(s => s.UserId == userId && s.RemindAt == null && s.CreatedAt < before))
        .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.MessageId).Take(limit).ToListAsync(ct);

    // Phase 3 write-path probes: plain SELECTs over DbSet-backed tables only. Inside a write
    // handler (ambient read-committed TransactionScope) these run on the request's OWN
    // SqlConnection via Bound(), so uncommitted connection-local state stays observable and no
    // second connection promotes the local transaction to MSDTC. Predicates/projections/orderings
    // mirror ChatEndpoints' SQL 1:1. Probes with locking hints, FOR JSON/OPENJSON, server-clock
    // expressions (SYSUTCDATETIME/DATEDIFF_BIG) or non-DbSet tables stay on raw SQL.
    //
    // SendMessage nonce deduplication probe: newest earlier visible message by the same author
    // carrying the same client nonce (TOP(1) ... ORDER BY m.id DESC).
    internal static Task<long?> NonceMessage(SpacebarDbContext ctx, CancellationToken ct, long channelId, long userId, string nonce) =>
        ctx.Messages.Where(m => m.ChannelId == channelId && m.AuthorId == userId && m.Nonce == nonce && (m.Flags & 64) == 0)
            .OrderByDescending(m => m.Id).Select(m => (long?)m.Id).FirstOrDefaultAsync(ct);

    // EditMessage author probe (SELECT author_id FROM dbo.messages WHERE id=@m): no channel filter.
    internal static Task<long?> MessageAuthorById(SpacebarDbContext ctx, CancellationToken ct, long messageId) =>
        ctx.Messages.Where(m => m.Id == messageId).Select(m => m.AuthorId).FirstOrDefaultAsync(ct);

    // DeleteMessages/purge candidate page: visible ids in the inclusive [after,before] window,
    // oldest first; (@self=1 OR author_id<>@u) folded into the predicate.
    internal static Task<List<long>> PurgePage(SpacebarDbContext ctx, CancellationToken ct, long channelId, long after, long before, long userId, bool self) =>
        ctx.Messages.Where(m => m.ChannelId == channelId && m.Id >= after && m.Id <= before
                && (self || m.AuthorId != userId) && (m.Flags & 64) == 0)
            .OrderBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);

    // Reactions probe: the raw reactions JSON of a visible message. A NULL reactions column yields
    // null and the caller maps it to Unknown Message exactly like the raw probe.
    internal static Task<string?> ReactionsJson(SpacebarDbContext ctx, CancellationToken ct, long channelId, long messageId) =>
        ctx.Messages.Where(m => m.ChannelId == channelId && m.Id == messageId && (m.Flags & 64) == 0)
            .Select(m => m.Reactions).FirstOrDefaultAsync(ct);

    // Custom emoji resolution: poll creation probes available emojis only; reactions resolves any.
    internal static async Task<(string Name, bool Animated, long? Guild)?> CustomEmoji(SpacebarDbContext ctx, CancellationToken ct, long emojiId, bool availableOnly)
    {
        var row = await ctx.Emojis.Where(e => e.Id == emojiId && (!availableOnly || e.Available))
            .Select(e => new { e.Name, e.Animated, e.GuildId }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Name, row.Animated, row.GuildId);
    }

    // Vote bot-account gate (SELECT bot FROM dbo.users WHERE id=@u); a missing row never blocks.
    internal static Task<bool?> UserBot(SpacebarDbContext ctx, CancellationToken ct, long userId) =>
        ctx.Users.Where(u => u.Id == userId).Select(u => (bool?)u.Bot).FirstOrDefaultAsync(ct);

    // ChangePin capacity probe (SELECT COUNT(*) FROM dbo.messages WHERE channel_id=@c AND pinned_at IS NOT NULL).
    internal static Task<int> PinCount(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Messages.CountAsync(m => m.ChannelId == channelId && m.PinnedAt != null, ct);

    // FollowAnnouncements: the existing type-2 crosspost hook for the (source,destination) pair,
    // and the destination channel's webhook count for the capacity gate.
    internal static Task<long?> CrosspostHook(SpacebarDbContext ctx, CancellationToken ct, long sourceChannel, long channel) =>
        ctx.Webhooks.Where(w => w.Type == 2 && w.SourceChannelId == sourceChannel && w.ChannelId == channel)
            .OrderBy(w => w.Id).Select(w => (long?)w.Id).FirstOrDefaultAsync(ct);

    internal static Task<int> WebhookCount(SpacebarDbContext ctx, CancellationToken ct, long channelId) =>
        ctx.Webhooks.CountAsync(w => w.ChannelId == channelId, ct);

    // Poll read probe (Polls.ReadPoll consumers: Vote/Voters/EndPoll/expiry sweep): id, author and
    // raw poll JSON of a visible message. Null when the row is missing; a NULL poll column is
    // surfaced to the caller (error 520006) exactly like the raw row mapper.
    internal static async Task<(long Id, long? Author, string? Poll)?> VisiblePoll(SpacebarDbContext ctx, CancellationToken ct, long channel, long messageId)
    {
        var row = await ctx.Messages.Where(m => m.Id == messageId && m.ChannelId == channel && (m.Flags & 64) == 0)
            .Select(m => new { m.Id, m.AuthorId, m.Poll }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Id, row.AuthorId, row.Poll);
    }

    // SendMessage/DM block gate: a blocked relationship (type 2) between the sender and any DM
    // recipient sharing the channel. Mirrors ChatEndpoints' recipients JOIN relationships probe
    // exactly (OR-folded pairwise predicate, rel.type=2), so one matching row blocks identically.
    internal static Task<bool> RecipientBlocked(SpacebarDbContext ctx, CancellationToken ct, long channelId, long userId) =>
        ctx.Recipients.AnyAsync(rc => rc.ChannelId == channelId &&
            ctx.Relationships.Any(rel => rel.Type == 2 &&
                ((rel.FromId == rc.UserId && rel.ToId == userId) || (rel.ToId == rc.UserId && rel.FromId == userId))), ct);
}
