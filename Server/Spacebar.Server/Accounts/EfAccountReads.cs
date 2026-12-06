// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 1 EF Core read projections for the Accounts module. These mirror the raw
// AccountSql.Row conversions (ordinal key order, snowflake-like columns to invariant
// strings, known JSON columns to JsonElements, timestamps stamped UTC) so responses
// stay byte-identical. Only pure-read GET paths use them: the shared ReadUser /
// ReadSettings / RelationshipRows / MutualFriends helpers also serve in-transaction
// readbacks (UpdateUser, PatchSettings, Nickname, ChangeRelationship) and GetProfile,
// and must stay raw SQL to observe uncommitted connection-local changes.
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;

namespace Spacebar.Server;

internal static class EfAccountReads
{
    // Copies of the raw layers' JSON-column lists (those helper layers stay untouched):
    // string columns holding JSON deserialize into JsonElements.
    private static readonly HashSet<string> UserJsonFields = new(StringComparer.Ordinal) {
        "theme_colors", "badge_ids", "avatar_decoration_data", "display_name_styles", "collectibles", "primary_guild", "pride_badges"
    };
    private static readonly HashSet<string> SessionJsonFields = new(StringComparer.Ordinal) { "activities", "client_status", "last_seen_location_info" };
    private static readonly HashSet<string> RelationshipJsonFields = new(StringComparer.Ordinal) { "avatar_decoration_data" };
    private static readonly HashSet<string> NoJsonFields = new(StringComparer.Ordinal);

    // Same per-cell conversions as AccountSql.Row: id/*_id columns become invariant
    // strings, known JSON columns become JsonElements, DateTimes are stamped UTC.
    private static object? Cell(string key, object? value, HashSet<string> jsonFields)
    {
        if (value == null) return null;
        if (key == "id" || key.EndsWith("_id", StringComparison.Ordinal))
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        if (value is string json && jsonFields.Contains(key))
            return JsonSerializer.Deserialize<JsonElement>(json);
        if (value is DateTime timestamp)
            return DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        return value;
    }

    private static Dictionary<string,object?> Row(HashSet<string> jsonFields, params (string key, object? value)[] cells)
    {
        var row = new Dictionary<string,object?>(StringComparer.Ordinal);
        foreach (var (key, value) in cells) row[key] = Cell(key, value, jsonFields);
        return row;
    }

    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // Phase 2 simple writes: a transient context over the caller's already-open connection, so the EF
    // write reuses that connection (and joins any enlisted ambient transaction) instead of opening a
    // second pooled connection. Ownership stays with the caller: contextOwnsConnection:false keeps
    // context disposal from closing it.
    internal static SpacebarDbContext Bound(DbConnection connection) =>
        new(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).Options);

    // EF twin of AccountEndpoints.ReadUser for the standalone GET paths: dbo.users
    // projected in the exact PublicColumns(+PrivateColumns) order. Returns null instead
    // of throwing so handlers keep their own Unknown User error mapping. Settings are
    // NOT attached here: dbo.user_settings has no entity, so GetSelf appends them via
    // the raw ReadSettings.
    internal static async Task<Dictionary<string,object?>?> User(HttpContext http, long id, bool self, CancellationToken ct)
    {
        var row = await Context(http).Users
            .Where(u => u.Id == id)
            .Select(u => new
            {
                u.Id, u.Username, u.Discriminator, u.PublicFlags, u.Avatar, u.AccentColor,
                u.Banner, u.Bio, u.Bot, u.PremiumSince, u.PremiumType, u.ThemeColors, u.Pronouns,
                u.BadgeIds, u.AvatarDecorationData, u.DisplayNameStyles, u.Collectibles,
                u.PrimaryGuild, u.PrideBadges, u.Flags, u.MfaEnabled, u.Email, u.Phone,
                u.Verified, u.NsfwAllowed, u.Premium, u.PurchasedFlags, u.PremiumUsageFlags, u.Disabled
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var cells = new List<(string key, object? value)> {
            ("id", (object?)row.Id), ("username", (object?)row.Username), ("discriminator", (object?)row.Discriminator),
            ("public_flags", (object?)row.PublicFlags), ("avatar", (object?)row.Avatar), ("accent_color", (object?)row.AccentColor),
            ("banner", (object?)row.Banner), ("bio", (object?)row.Bio), ("bot", (object?)row.Bot),
            ("premium_since", (object?)row.PremiumSince), ("premium_type", (object?)row.PremiumType),
            ("theme_colors", (object?)row.ThemeColors), ("pronouns", (object?)row.Pronouns),
            ("badge_ids", (object?)row.BadgeIds), ("avatar_decoration_data", (object?)row.AvatarDecorationData),
            ("display_name_styles", (object?)row.DisplayNameStyles), ("collectibles", (object?)row.Collectibles),
            ("primary_guild", (object?)row.PrimaryGuild), ("pride_badges", (object?)row.PrideBadges)
        };
        if (self) cells.AddRange(new (string key, object? value)[] {
            ("flags", (object?)row.Flags), ("mfa_enabled", (object?)row.MfaEnabled), ("email", (object?)row.Email),
            ("phone", (object?)row.Phone), ("verified", (object?)row.Verified), ("nsfw_allowed", (object?)row.NsfwAllowed),
            ("premium", (object?)row.Premium), ("purchased_flags", (object?)row.PurchasedFlags),
            ("premium_usage_flags", (object?)row.PremiumUsageFlags), ("disabled", (object?)row.Disabled)
        });
        return Row(UserJsonFields, cells.ToArray());
    }

    // EF twin of the raw ListSessions SELECT: dbo.sessions rows for one user, admin
    // sessions excluded, created_at,session_id order. Cells mirror AccountSql.Row: "id"
    // keeps the string session_id, activities/client_status/last_seen_location_info
    // become JsonElements, client_info intentionally stays the raw JSON string (the
    // handler re-parses it for both response shapes), timestamps stamped UTC.
    internal static async Task<List<Dictionary<string,object?>>> Sessions(HttpContext http, long userId, CancellationToken ct)
    {
        var rows = await Context(http).Sessions
            .Where(s => s.UserId == userId && !s.IsAdminSession)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.SessionId)
            .Select(s => new
            {
                Id = s.SessionId, s.Status, s.Activities, s.ClientStatus, s.ClientInfo,
                s.LastSeen, s.LastSeenIp, s.LastSeenLocation, s.LastSeenLocationInfo, s.SessionNickname
            })
            .ToListAsync(ct);
        return rows.Select(s => Row(SessionJsonFields,
            ("id", (object?)s.Id), ("status", (object?)s.Status), ("activities", (object?)s.Activities),
            ("client_status", (object?)s.ClientStatus), ("client_info", (object?)s.ClientInfo),
            ("last_seen", (object?)s.LastSeen), ("last_seen_ip", (object?)s.LastSeenIp),
            ("last_seen_location", (object?)s.LastSeenLocation), ("last_seen_location_info", (object?)s.LastSeenLocationInfo),
            ("session_nickname", (object?)s.SessionNickname))).ToList();
    }

    // EF twin of RelationshipEndpoints.RelationshipRows for the standalone list GET:
    // dbo.relationships JOIN dbo.users ordered by r.id, @target optional. Columns after
    // the first eight move from the row into a nested user object exactly like the raw
    // helper does; the raw helper itself stays for the Nickname/ChangeRelationship
    // in-transaction readbacks.
    internal static async Task<List<Dictionary<string,object?>>> RelationshipList(HttpContext http, long self, long? target, CancellationToken ct)
    {
        var ctx = Context(http);
        var rows = await ctx.Relationships
            .Where(r => r.FromId == self && (target == null || r.ToId == target))
            .Join(ctx.Users, r => r.ToId, u => u.Id, (r, u) => new { r, u })
            .OrderBy(x => x.r.Id)
            .Select(x => new
            {
                Id = x.r.ToId, x.r.Type, x.r.Nickname, x.r.Note, x.r.Since, x.r.UserIgnored,
                x.r.StrangerRequest, x.r.IsSpamRequest,
                x.u.Username, x.u.Avatar, x.u.Discriminator, x.u.PublicFlags, x.u.Bot, x.u.System,
                x.u.AccentColor, x.u.Banner, x.u.AvatarDecorationData
            })
            .ToListAsync(ct);
        var list = new List<Dictionary<string,object?>>();
        foreach (var x in rows)
        {
            var row = Row(RelationshipJsonFields,
                ("id", (object?)x.Id), ("type", (object?)x.Type), ("nickname", (object?)x.Nickname),
                ("note", (object?)x.Note), ("since", (object?)x.Since), ("user_ignored", (object?)x.UserIgnored),
                ("stranger_request", (object?)x.StrangerRequest), ("is_spam_request", (object?)x.IsSpamRequest),
                ("username", (object?)x.Username), ("avatar", (object?)x.Avatar), ("discriminator", (object?)x.Discriminator),
                ("public_flags", (object?)x.PublicFlags), ("bot", (object?)x.Bot), ("system", (object?)x.System),
                ("accent_color", (object?)x.AccentColor), ("banner", (object?)x.Banner),
                ("avatar_decoration_data", (object?)x.AvatarDecorationData));
            var user = new Dictionary<string,object?> { ["id"]=row["id"] };
            foreach (var name in new[] { "username","avatar","discriminator","public_flags","bot","system","accent_color","banner","avatar_decoration_data" })
            {
                user[name]=row[name]; row.Remove(name);
            }
            row["user"]=user; list.Add(row);
        }
        return list;
    }

    // EF twin of FriendByName's plain user-resolution lookup (SELECT id FROM dbo.users WHERE
    // username=@name AND discriminator=@tag;): autocommit single-row read with no lock hints or
    // JSON paths, the same shape as the UserExists probe above. ExecutedScalar's first-row
    // tolerance is preserved with FirstOrDefault (a duplicate username/discriminator pair picks
    // an arbitrary row both ways). Returns null instead of throwing so the handler keeps its
    // Unknown User mapping. The relationship mutation itself stays in the raw Serializable path,
    // which re-validates both users under UPDLOCK.
    internal static async Task<long?> UserIdByName(HttpContext http, string username, string discriminator, CancellationToken ct) =>
        await Context(http).Users
            .Where(u => u.Username == username && u.Discriminator == discriminator)
            .Select(u => (long?)u.Id)
            .FirstOrDefaultAsync(ct);

    // EF twin of the GET mutuals user-existence probe (SELECT 1 FROM dbo.users WHERE id=@target).
    internal static Task<bool> UserExists(HttpContext http, long userId, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id == userId, ct);

    // EF twin of RelationshipEndpoints.MutualFriends for the standalone GET: the caller's
    // friendships joined to the target's on the shared friend id, u columns account-shaped,
    // ordered by u.id. The raw helper stays for GetProfile's consumption.
    internal static async Task<List<Dictionary<string,object?>>> MutualFriends(HttpContext http, long self, long target, CancellationToken ct)
    {
        var ctx = Context(http);
        var rows = await ctx.Relationships
            .Where(a => a.FromId == self && a.Type == 1)
            .Join(ctx.Relationships.Where(b => b.FromId == target && b.Type == 1),
                  a => a.ToId, b => b.ToId, (a, b) => a)
            .Join(ctx.Users, a => a.ToId, u => u.Id, (a, u) => new
            { u.Id, u.Username, u.Discriminator, u.Avatar, u.PublicFlags })
            .OrderBy(x => x.Id)
            .ToListAsync(ct);
        return rows.Select(u => Row(NoJsonFields,
            ("id", (object?)u.Id), ("username", (object?)u.Username), ("discriminator", (object?)u.Discriminator),
            ("avatar", (object?)u.Avatar), ("public_flags", (object?)u.PublicFlags))).ToList();
    }
}
