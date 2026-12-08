// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 2 EF Core helpers for the Community module. Only rule-1 call sites use these:
// single-table or simple two-table SELECT/writes over tables that have a DbSet, with
// no locking hints, FOR JSON/OPENJSON/STRING_AGG or SYSUTCDATETIME boundary logic.
// Everything the module serves through those constructs (public invite profiles,
// audit-log projections, FOR JSON user subqueries, thread_members/tags/automod_rules)
// stays on the raw layer; this file carries the minimum support code.
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfCommunityReads
{
    // Transient context over the caller's connection. contextOwnsConnection:false keeps
    // context disposal from closing it. The community layer opens SqlTransaction objects
    // (Begin/Commit) rather than ambient TransactionScopes, so whenever a transaction is
    // pending on the connection it must be handed to EF via UseTransaction to observe
    // uncommitted connection-local state; with transaction null (post-commit readers,
    // ambient enlisted chat connections, autocommit) the context attaches implicitly.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // PublicUserFields twin: SELECT id,username,discriminator,avatar,bot,system,banner,
    // accent_color,public_flags,avatar_decoration_data FROM dbo.users. Cells mirror
    // AccountSql.Row exactly: ordinal key order, id to an invariant string, the known JSON
    // column to a JsonElement (null stays null), booleans/numbers boxed like SQL types.
    internal static async Task<List<Dictionary<string, object?>>> PublicUsers(SpacebarDbContext ctx, IEnumerable<long> ids, CancellationToken ct)
    {
        var targets = ids.Distinct().ToArray();
        if (targets.Length == 0) return [];
        var rows = await ctx.Users
            .Where(u => targets.Contains(u.Id))
            .Select(u => new
            {
                u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.System,
                u.Banner, u.AccentColor, u.PublicFlags, u.AvatarDecorationData
            })
            .ToListAsync(ct);
        return rows.Select(u => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = u.Id.ToString(CultureInfo.InvariantCulture),
            ["username"] = u.Username,
            ["discriminator"] = u.Discriminator,
            ["avatar"] = u.Avatar,
            ["bot"] = u.Bot,
            ["system"] = u.System,
            ["banner"] = u.Banner,
            ["accent_color"] = u.AccentColor,
            ["public_flags"] = u.PublicFlags,
            ["avatar_decoration_data"] = u.AvatarDecorationData is string json
                ? JsonSerializer.Deserialize<JsonElement>(json)
                : null
        }).ToList();
    }

    internal static async Task<Dictionary<string, object?>?> PublicUser(SpacebarDbContext ctx, long id, CancellationToken ct)
    {
        var users = await PublicUsers(ctx, [id], ct);
        return users.Count == 0 ? null : users[0];
    }

    // StickerFields twin: SELECT id,name,description,available,tags,pack_id,guild_id,
    // user_id,type,format_type FROM dbo.stickers, flattened rows in the raw layer's column
    // order. tags is NOT in the community JsonColumns list so it stays a string on both
    // paths; *_id columns stringify; id-column order matters because consumers index by key.
    internal static async Task<List<Dictionary<string, object?>>> StickerRows(SpacebarDbContext ctx, CancellationToken ct, long? guild = null, long? id = null, bool packed = false)
    {
        IQueryable<Sticker> stickers = ctx.Stickers;
        if (guild is long g) stickers = stickers.Where(s => s.GuildId == g);
        if (packed) stickers = stickers.Where(s => s.PackId != null);
        if (id is long sid) stickers = stickers.Where(s => s.Id == sid);
        var rows = await stickers.OrderBy(s => s.SortValue).ThenBy(s => s.Id)
            .Select(s => new
            {
                s.Id, s.Name, s.Description, s.Available, s.Tags, s.PackId, s.GuildId, s.UserId, s.Type, s.FormatType, s.SortValue, s.Version
            })
            .ToListAsync(ct);
        var result = rows.Select(s => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = s.Id.ToString(CultureInfo.InvariantCulture),
            ["name"] = s.Name,
            ["description"] = s.Description,
            ["available"] = s.Available,
            ["tags"] = s.Tags,
            ["pack_id"] = s.PackId.HasValue ? s.PackId.Value.ToString(CultureInfo.InvariantCulture) : null,
            ["guild_id"] = s.GuildId.HasValue ? s.GuildId.Value.ToString(CultureInfo.InvariantCulture) : null,
            ["user_id"] = s.UserId.HasValue ? s.UserId.Value.ToString(CultureInfo.InvariantCulture) : null,
            ["type"] = s.Type,
            ["format_type"] = s.FormatType
        }).ToList();
        // Guild sticker routes keep the original ten columns. Only the pack picker needs the order.
        if (packed)
            for (var i = 0; i < rows.Count; i++)
            {
                result[i]["sort_value"] = rows[i].SortValue;
                result[i]["version"] = rows[i].Version;
            }
        return result;
    }
}
