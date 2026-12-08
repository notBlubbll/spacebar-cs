// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 2 EF Core helpers for the Protocol/Admin modules. Only simple, autocommit,
// single-table probes over entity-mapped tables moved here, mirroring the raw call
// sites exactly so responses stay byte-identical. Everything else in these modules
// stays raw SQL: entity-less tables (dbo.badges, dbo.teams, dbo.team_members,
// dbo.staff_roles, dbo.status_*, dbo.config, dbo.e2ee_*, dbo.friend_invites,
// dbo.raid_*, dbo.avatar_decorations, dbo.user_activity_stats, dbo.client_release,
// dbo.applications, dbo.recipients), FOR JSON / OPENJSON / JSON_MODIFY / STRING_AGG
// queries, reads that must observe an uncommitted connection-local write, and every
// explicit transaction (UPDLOCK/HOLDLOCK/SERIALIZABLE batches), where one transaction
// keeps one technology.
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class EfProtocolReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // Same-connection context. Protocol handlers open SqlConnection and, on writes, a SqlTransaction.
    // contextOwnsConnection:false so disposal does not close the caller's connection or complete its transaction.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // Twin of the "SELECT rights FROM dbo.users WHERE id = @id" endpoint guards:
    // ExecuteScalar yielding no row degraded to 0 rights, exactly like FirstOrDefault.
    internal static async Task<long> Rights(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        await ctx.Users.Where(u => u.Id == userId).Select(u => (long?)u.Rights).FirstOrDefaultAsync(ct) ?? 0;

    // Twin of the safety-hub account-standing probe (username, discriminator by id).
    // discriminator is nvarchar, so Convert.ToString over the reader and the stored
    // string agree; a missing row keeps the handler's Unauthorized mapping.
    internal static async Task<(string Username, string Discriminator)?> Names(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        await ctx.Users.Where(u => u.Id == userId).Select(u => new { u.Username, u.Discriminator })
            .FirstOrDefaultAsync(ct) is { } row ? (row.Username, row.Discriminator) : null;

    // EF twin of AdminAccess.Of (raw users.rights OR the rights of the user's assigned staff
    // roles, with OPERATOR masked off each role's rights exactly like StaffRoles.ts
    // loadStaffRoles). Admin gates call the raw twin on their own open connection; this
    // exists so the EF/raw pair stays complete like Rights above. A missing user yields
    // zero rights, the same as Rights.
    internal static async Task<long> EffectiveRights(SpacebarDbContext ctx, long userId, CancellationToken ct)
    {
        var raw = await ctx.Users.Where(u => u.Id == userId).Select(u => (long?)u.Rights).FirstOrDefaultAsync(ct) ?? 0;
        var granted = await ctx.StaffRoleMembers.Where(m => m.UserId == userId)
            .Join(ctx.StaffRoles, m => m.RoleId, r => r.Id, (m, r) => r.Rights & ~AdminAccess.Operator)
            .ToListAsync(ct);
        return granted.Aggregate(raw, (all, right) => all | right);
    }

    // Twin of the pride-badges read (SELECT pride_badges FROM dbo.users WHERE id = @id).
    // A missing row falls back to "[]" exactly like the raw handler; a stored empty
    // string reaches the handler unchanged on both paths.
    internal static async Task<string> PrideBadges(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        await ctx.Users.Where(u => u.Id == userId).Select(u => u.PrideBadges).FirstOrDefaultAsync(ct) ?? "[]";

    // Twin of the friend-invite bot probe (SELECT bot FROM dbo.users WHERE id = @user):
    // only an explicit true gated bots; a missing row also passed as "not a bot".
    internal static async Task<bool> Bot(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        await ctx.Users.Where(u => u.Id == userId).Select(u => (bool?)u.Bot).FirstOrDefaultAsync(ct) ?? false;

    // Twin of the clan-badge guild probe (SELECT 1 FROM dbo.guilds WHERE id = @id).
    internal static Task<bool> GuildExists(SpacebarDbContext ctx, long guildId, CancellationToken ct) =>
        ctx.Guilds.AnyAsync(g => g.Id == guildId, ct);

    // Twin of the policies/stats counter probe: COUNT_BIG(*) per core table, executed
    // as four Count calls so every figure stays a plain long like reader.GetInt64.
    internal static async Task<(long Users, long Guilds, long Messages, long Members)> Counts(SpacebarDbContext ctx, CancellationToken ct) =>
        (await ctx.Users.CountAsync(ct), await ctx.Guilds.CountAsync(ct),
         await ctx.Messages.CountAsync(ct), await ctx.Members.CountAsync(ct));
}
