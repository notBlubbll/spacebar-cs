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
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfAccountReads
{
    // Copies of the raw layers' JSON-column lists (those helper layers stay untouched):
    // string columns holding JSON deserialize into JsonElements.
    private static readonly HashSet<string> UserJsonFields = new(StringComparer.Ordinal) {
        "theme_colors", "badge_ids", "avatar_decoration_data", "display_name_styles", "typing_indicator_style", "collectibles", "primary_guild", "pride_badges"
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
    // write reuses that connection instead of opening a second pooled connection. The accounts layer
    // opens explicit SqlTransaction objects (Begin/Commit) rather than ambient TransactionScopes, so a
    // pending transaction must be handed to EF via UseTransaction to observe uncommitted connection-local
    // state; with transaction null (autocommit reads, post-commit) the context attaches implicitly.
    // Ownership stays with the caller: contextOwnsConnection:false keeps context disposal from closing it.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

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
                u.Id, u.Username, u.Discriminator, GlobalName = EF.Functions.JsonValue(u.Data, "$.global_name"), u.PublicFlags, u.Avatar, u.AccentColor,
                u.Banner, u.Bio, u.Bot, u.System, u.PremiumSince, u.PremiumType, u.ThemeColors, u.Pronouns,
                u.BadgeIds, u.AvatarDecorationData, u.DisplayNameStyles, u.TypingIndicatorStyle, u.Collectibles,
                u.PrimaryGuild, u.PrideBadges, u.Flags, u.MfaEnabled, u.Email, u.Phone,
                u.Verified, u.NsfwAllowed, u.Premium, u.PurchasedFlags, u.PremiumUsageFlags, u.Disabled
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return null;
        var cells = new List<(string key, object? value)> {
            ("id", (object?)row.Id), ("username", (object?)row.Username), ("discriminator", (object?)row.Discriminator),
            ("global_name", (object?)row.GlobalName), ("public_flags", (object?)row.PublicFlags), ("avatar", (object?)row.Avatar), ("accent_color", (object?)row.AccentColor),
            ("banner", (object?)row.Banner), ("bio", (object?)row.Bio), ("bot", (object?)row.Bot), ("system", (object?)row.System),
            ("premium_since", (object?)row.PremiumSince), ("premium_type", (object?)row.PremiumType),
            ("theme_colors", (object?)row.ThemeColors), ("pronouns", (object?)row.Pronouns),
            ("badge_ids", (object?)row.BadgeIds), ("avatar_decoration_data", (object?)row.AvatarDecorationData),
            ("display_name_styles", (object?)row.DisplayNameStyles), ("typing_indicator_style", (object?)row.TypingIndicatorStyle),
            ("collectibles", (object?)row.Collectibles),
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

    // --- Accounts + Chat conversion slice -------------------------------------------------------
    // Plain single-statement reads/writes over DbSet-backed tables. Callers that already hold a
    // SqlConnection (and maybe a SqlTransaction) pass them to Bound so the EF command runs on that
    // same connection and sees the same uncommitted rows. Predicates, projections and orderings
    // mirror the raw statements these replace; nulls stay null.

    // SELECT email FROM dbo.users WHERE id=@id AND bot=0. Null when the row is absent (the caller
    // maps that to Unknown user); a present row with a NULL email returns (true, null).
    internal static async Task<(bool Found, string? Email)?> HumanEmail(SpacebarDbContext ctx, long id, CancellationToken ct)
    {
        var row = await ctx.Users.Where(u => u.Id == id && !u.Bot).Select(u => new { u.Email }).FirstOrDefaultAsync(ct);
        return row is null ? null : (true, row.Email);
    }

    // SELECT 1 FROM dbo.users WHERE id=@id AND verified=1 AND email IS NOT NULL AND email<>@next.
    internal static Task<bool> VerifiedEmailDiffers(SpacebarDbContext ctx, long id, string next, CancellationToken ct) =>
        ctx.Users.AnyAsync(u => u.Id == id && u.Verified && u.Email != null && u.Email != next, ct);

    // SELECT account_preferences FROM dbo.users WHERE id=@id. A missing row and a NULL column both
    // come back null, exactly like ExecuteScalar.
    internal static Task<string?> AccountPreferences(SpacebarDbContext ctx, long id, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).Select(u => u.AccountPreferences).FirstOrDefaultAsync(ct);

    // UPDATE dbo.email_changes SET attempts=attempts+1 WHERE user_id=@id.
    internal static Task<int> BumpEmailAttempts(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.EmailChanges.Where(e => e.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Attempts, e => e.Attempts + 1), ct);

    // DELETE FROM dbo.email_changes WHERE user_id=@id.
    internal static Task<int> DeleteEmailChange(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.EmailChanges.Where(e => e.UserId == userId).ExecuteDeleteAsync(ct);

    // UPDATE dbo.users SET account_preferences=@prefs WHERE id=@id.
    internal static Task<int> SetAccountPreferences(SpacebarDbContext ctx, long id, string prefs, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.AccountPreferences, prefs), ct);

    // UPDATE dbo.users SET phone=NULL WHERE phone=@phone AND id<>@id.
    internal static Task<int> ClearPhoneOthers(SpacebarDbContext ctx, long id, string phone, CancellationToken ct) =>
        ctx.Users.Where(u => u.Phone == phone && u.Id != id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Phone, (string?)null), ct);

    // UPDATE dbo.users SET phone=@phone WHERE id=@id (and the phone=NULL form of the same statement).
    internal static Task<int> SetPhone(SpacebarDbContext ctx, long id, string? phone, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Phone, phone), ct);

    // UPDATE dbo.phone_verifications SET attempts=attempts+1 WHERE phone=@phone.
    internal static Task<int> BumpPhoneAttempts(SpacebarDbContext ctx, string phone, CancellationToken ct) =>
        ctx.PhoneVerifications.Where(p => p.Phone == phone)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Attempts, p => p.Attempts + 1), ct);

    // DELETE FROM dbo.phone_verifications WHERE phone=@phone.
    internal static Task<int> DeletePhoneVerification(SpacebarDbContext ctx, string phone, CancellationToken ct) =>
        ctx.PhoneVerifications.Where(p => p.Phone == phone).ExecuteDeleteAsync(ct);

    // SELECT COUNT_BIG(*) FROM dbo.relationships WHERE from_id=@me.
    internal static Task<long> RelationshipCount(SpacebarDbContext ctx, long fromId, CancellationToken ct) =>
        ctx.Relationships.LongCountAsync(r => r.FromId == fromId, ct);

    // SELECT TOP (1) 1 FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id
    // WHERE a.id=@me AND b.id=@target. Any shared guild is enough.
    internal static Task<bool> ShareGuild(SpacebarDbContext ctx, long self, long target, CancellationToken ct) =>
        ctx.Members.AnyAsync(a => a.Id == self && ctx.Members.Any(b => b.GuildId == a.GuildId && b.Id == target), ct);

    // SELECT TOP (1) 1 FROM dbo.relationships a JOIN dbo.relationships b ON b.to_id=a.to_id
    // WHERE a.from_id=@self AND b.from_id=@target AND a.type=1 AND b.type=1.
    internal static Task<bool> ShareFriend(SpacebarDbContext ctx, long self, long target, CancellationToken ct) =>
        ctx.Relationships.AnyAsync(a => a.FromId == self && a.Type == 1 &&
            ctx.Relationships.Any(b => b.ToId == a.ToId && b.FromId == target && b.Type == 1), ct);

    // SELECT a.guild_id FROM dbo.members a JOIN dbo.members b ON b.guild_id=a.guild_id
    // WHERE a.id=@self AND b.id=@target. No ORDER BY, so the raw scan order is not significant.
    internal static Task<List<long>> SharedGuildIds(SpacebarDbContext ctx, long self, long target, CancellationToken ct) =>
        ctx.Members.Where(a => a.Id == self && ctx.Members.Any(b => b.GuildId == a.GuildId && b.Id == target))
            .Select(a => a.GuildId).ToListAsync(ct);

    // UPDATE dbo.relationships SET nickname=@nickname WHERE from_id=@me AND to_id=@target.
    internal static Task<int> SetNickname(SpacebarDbContext ctx, long self, long target, string? nickname, CancellationToken ct) =>
        ctx.Relationships.Where(r => r.FromId == self && r.ToId == target)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Nickname, nickname), ct);

    // SELECT from_id,type FROM dbo.relationships WHERE (from_id=@me AND to_id=@target)
    // OR (from_id=@target AND to_id=@me). The caller folds the two directions itself.
    internal static Task<List<(long From, int Type)>> RelationshipPair(SpacebarDbContext ctx, long self, long target, CancellationToken ct) =>
        ctx.Relationships.Where(r => (r.FromId == self && r.ToId == target) || (r.FromId == target && r.ToId == self))
            .Select(r => new ValueTuple<long, int>(r.FromId, r.Type)).ToListAsync(ct);

    // UPDATE dbo.recipients SET closed=0 WHERE channel_id=@c AND (closed=1 OR user_id IN (@a,@b)).
    internal static Task<int> ReopenFriendDm(SpacebarDbContext ctx, long channel, long a, long b, CancellationToken ct) =>
        ctx.Recipients.Where(rc => rc.ChannelId == channel && (rc.Closed || rc.UserId == a || rc.UserId == b))
            .ExecuteUpdateAsync(s => s.SetProperty(rc => rc.Closed, false), ct);

    // UPDATE dbo.relationships SET user_ignored=0 WHERE from_id=@from AND to_id=@to.
    internal static Task<int> ClearIgnored(SpacebarDbContext ctx, long from, long to, CancellationToken ct) =>
        ctx.Relationships.Where(r => r.FromId == from && r.ToId == to)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserIgnored, false), ct);

    // SELECT TOP (1) id, status, backends, requested_at, completed_at FROM dbo.harvest_jobs
    // WHERE user_id=@id ORDER BY requested_at DESC, id DESC.
    internal static Task<HarvestJob?> LatestHarvest(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.HarvestJobs.Where(j => j.UserId == userId)
            .OrderByDescending(j => j.RequestedAt).ThenByDescending(j => j.Id).FirstOrDefaultAsync(ct);

    // SELECT username, discriminator, email, phone, created_at FROM dbo.users WHERE id=@id.
    internal static async Task<(string Username, string Discriminator, string? Email, string? Phone, DateTime CreatedAt)?> HarvestAccount(SpacebarDbContext ctx, long id, CancellationToken ct)
    {
        var row = await ctx.Users.Where(u => u.Id == id)
            .Select(u => new { u.Username, u.Discriminator, u.Email, u.Phone, u.CreatedAt }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Username, row.Discriminator, row.Email, row.Phone, row.CreatedAt);
    }

    // SELECT file_key FROM dbo.harvest_jobs WHERE id=@id AND user_id=@user AND status='completed'.
    internal static Task<string?> CompletedHarvestKey(SpacebarDbContext ctx, long id, long userId, CancellationToken ct) =>
        ctx.HarvestJobs.Where(j => j.Id == id && j.UserId == userId && j.Status == "completed")
            .Select(j => j.FileKey).FirstOrDefaultAsync(ct);

    // INSERT INTO dbo.harvest_jobs (id,user_id,status,backends) VALUES (...). requested_at is omitted
    // so the column default (SYSUTCDATETIME()) stamps it, exactly like the raw INSERT did: the
    // property is database-generated, so EF leaves it out of the INSERT.
    internal static async Task InsertHarvest(SpacebarDbContext ctx, long id, long userId, string backends, CancellationToken ct)
    {
        ctx.HarvestJobs.Add(new HarvestJob { Id = id, UserId = userId, Status = "pending", Backends = backends });
        await ctx.SaveChangesAsync(ct);
    }

    // SELECT content FROM dbo.notes WHERE target_id=@target AND owner_id=@me. A missing row and a
    // duplicate pair both collapse to one value, matching ExecuteScalar's first-row tolerance.
    internal static Task<string?> NoteContent(SpacebarDbContext ctx, long owner, long target, CancellationToken ct) =>
        ctx.Notes.Where(n => n.TargetId == target && n.OwnerId == owner).Select(n => n.Content).FirstOrDefaultAsync(ct);

    internal sealed record ReadyConnectedAccount(long Id, string ExternalId, string Type, string Name, bool Verified,
        int Visibility, string Integrations, string? Metadata, string? TokenData);

    // Identify.ts:797-824: READY sends every connected account of the requesting user through
    // ConnectedAccountDTO(account, true) - no visibility/revoked filter, metadata_ unconditional,
    // and the owner's access_token only when it has not expired.
    internal static async Task<List<ReadyConnectedAccount>> ConnectedAccountsForReady(SpacebarDbContext ctx, long userId, CancellationToken ct)
    {
        var rows = await ctx.ConnectedAccounts.Where(a => a.UserId == userId)
            .Select(a => new { a.Id, a.ExternalId, a.Type, a.Name, a.Verified, a.Visibility, a.Integrations, a.Metadata, a.TokenData })
            .ToListAsync(ct);
        return rows.Select(a => new ReadyConnectedAccount(a.Id, a.ExternalId, a.Type, a.Name, a.Verified,
            a.Visibility, a.Integrations, a.Metadata, a.TokenData)).ToList();
    }

    // SELECT id,type,name,verified, CASE WHEN metadata_visibility<>0 THEN metadata END
    // FROM dbo.connected_accounts WHERE user_id=@id AND visibility<>0 AND revoked=0.
    internal static Task<List<(long Id, string Type, string Name, bool Verified, string? Metadata)>> ConnectedAccounts(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.ConnectedAccounts.Where(a => a.UserId == userId && a.Visibility != 0 && !a.Revoked)
            .Select(a => new ValueTuple<long, string, string, bool, string?>(a.Id, a.Type, a.Name, a.Verified, a.MetadataVisibility != 0 ? a.Metadata : null))
            .ToListAsync(ct);

    // SELECT a.guild_id AS id, a.nick FROM dbo.members a JOIN dbo.members b ON a.guild_id=b.guild_id
    // WHERE a.id=@id AND b.id=@me.
    internal static Task<List<(long Guild, string? Nick)>> MutualGuilds(SpacebarDbContext ctx, long userId, long viewer, CancellationToken ct) =>
        ctx.Members.Where(a => a.Id == userId && ctx.Members.Any(b => b.GuildId == a.GuildId && b.Id == viewer))
            .Select(a => new ValueTuple<long, string?>(a.GuildId, a.Nick)).ToListAsync(ct);

    // SELECT a.guild_id,a.nick,a.avatar,a.banner,a.bio,a.joined_at,a.premium_since FROM dbo.members a
    // WHERE a.id=@id AND a.guild_id=@guild AND EXISTS (SELECT 1 FROM dbo.members b WHERE b.id=@me AND b.guild_id=a.guild_id).
    internal static async Task<(long Guild, string? Nick, string? Avatar, string? Banner, string Bio, DateTime Joined, long? Premium)?> ProfileMember(SpacebarDbContext ctx, long userId, long viewer, long guild, CancellationToken ct)
    {
        var row = await ctx.Members.Where(a => a.Id == userId && a.GuildId == guild && ctx.Members.Any(b => b.Id == viewer && b.GuildId == a.GuildId))
            .Select(a => new { a.GuildId, a.Nick, a.Avatar, a.Banner, a.Bio, a.JoinedAt, a.PremiumSince }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.GuildId, row.Nick, row.Avatar, row.Banner, row.Bio, row.JoinedAt, row.PremiumSince);
    }

    // SELECT r.role_id AS id FROM dbo.member_roles r JOIN dbo.members m ON m.[index]=r.[index]
    // WHERE m.id=@id AND m.guild_id=@guild AND r.role_id<>@guild.
    internal static Task<List<long>> ProfileRoles(SpacebarDbContext ctx, long userId, long guild, CancellationToken ct) =>
        ctx.MemberRoles.Where(r => r.RoleId != guild && ctx.Members.Any(m => m.Index == r.Index && m.Id == userId && m.GuildId == guild))
            .Select(r => r.RoleId).ToListAsync(ct);

    // SELECT display_name_styles FROM dbo.users WHERE id=@u.
    internal static Task<string?> DisplayNameStyles(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).Select(u => u.DisplayNameStyles).FirstOrDefaultAsync(ct);

    // SELECT {settings fields} FROM dbo.users u JOIN dbo.user_settings s ON s.[index]=u.settings_index WHERE u.id=@id.
    internal static Task<UserSetting?> SettingsRow(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId && u.SettingsIndex != null)
            .Join(ctx.UserSettings, u => u.SettingsIndex, s => (int?)s.Index, (u, s) => s).FirstOrDefaultAsync(ct);

    // UPDATE dbo.users SET settings_index=@s WHERE id=@id.
    internal static Task<int> LinkSettings(SpacebarDbContext ctx, long userId, int index, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SettingsIndex, (int?)index), ct);

    // UPDATE dbo.sessions SET status=@status WHERE user_id=@id AND status<>N'offline' AND is_admin_session=0.
    internal static Task<int> BroadcastSessionStatus(SpacebarDbContext ctx, long userId, string status, CancellationToken ct) =>
        ctx.Sessions.Where(s => s.UserId == userId && s.Status != "offline" && !s.IsAdminSession)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, status), ct);

    // SELECT user_settings FROM dbo.user_settings_protos WHERE user_id=@u.
    internal static Task<string?> ProtoSettings(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.UserSettingsProtos.Where(p => p.UserId == userId).Select(p => p.UserSettings).FirstOrDefaultAsync(ct);

    // UPDATE dbo.user_settings_protos SET user_settings=@json WHERE user_id=@u.
    internal static Task<int> WriteProtoSettings(SpacebarDbContext ctx, long userId, string json, CancellationToken ct) =>
        ctx.UserSettingsProtos.Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.UserSettings, json), ct);

    // The recipient's friend-request privacy row: proto document, legacy friend_source_flags and
    // restricted_guilds. Both settings joins are LEFT JOINs, so a user with neither still returns a row
    // (empty legacy strings); a missing user returns null and the caller allows the request.
    internal static async Task<(string? Proto, string LegacyFlags, string LegacyGuilds)?> FriendPrivacy(SpacebarDbContext ctx, long target, CancellationToken ct)
    {
        var row = await ctx.Users.Where(u => u.Id == target)
            .Select(u => new
            {
                Proto = ctx.UserSettingsProtos.Where(p => p.UserId == u.Id).Select(p => p.UserSettings).FirstOrDefault(),
                Flags = ctx.UserSettings.Where(s => (int?)s.Index == u.SettingsIndex).Select(s => s.FriendSourceFlags).FirstOrDefault(),
                Guilds = ctx.UserSettings.Where(s => (int?)s.Index == u.SettingsIndex).Select(s => s.RestrictedGuilds).FirstOrDefault(),
            }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Proto, row.Flags ?? "", row.Guilds ?? "");
    }

    // SELECT profile_widgets FROM dbo.users WHERE id=@id. A missing row yields null (the caller
    // falls back to "[]", the column default).
    internal static Task<string?> ProfileWidgets(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).Select(u => u.ProfileWidgets).FirstOrDefaultAsync(ct);

    // UPDATE dbo.users SET profile_widgets=@json WHERE id=@id.
    internal static Task<int> SetProfileWidgets(SpacebarDbContext ctx, long userId, string json, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.ProfileWidgets, json), ct);

    // SELECT id, name FROM dbo.custom_games ORDER BY id.
    internal static Task<List<(long Id, string Name)>> CustomGames(SpacebarDbContext ctx, CancellationToken ct) =>
        ctx.CustomGames.OrderBy(g => g.Id).Select(g => new ValueTuple<long, string>(g.Id, g.Name)).ToListAsync(ct);

    // UPDATE dbo.users SET verified=1 WHERE id=@id.
    internal static Task<int> VerifyUser(SpacebarDbContext ctx, long id, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Verified, true), ct);

    // UPDATE dbo.users SET disabled=0,deleted=0 WHERE id=@id.
    internal static Task<int> RestoreUser(SpacebarDbContext ctx, long id, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, false).SetProperty(u => u.Deleted, false), ct);

    // UPDATE dbo.users SET totp_last_ticket=@ticket WHERE id=@id.
    internal static Task<int> SetTotpTicket(SpacebarDbContext ctx, long id, string ticket, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastTicket, ticket), ct);

    // DELETE FROM dbo.sessions WHERE user_id=@id.
    internal static Task<int> DeleteSessions(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);

    // SELECT recent_avatars FROM dbo.users WHERE id=@id.
    internal static Task<string?> RecentAvatars(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).Select(u => u.RecentAvatars).FirstOrDefaultAsync(ct);

    // UPDATE dbo.users SET recent_avatars=@avatars WHERE id=@id.
    internal static Task<int> SetRecentAvatars(SpacebarDbContext ctx, long userId, string avatars, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.RecentAvatars, avatars), ct);

    // SELECT id,code,consumed FROM dbo.backup_codes WHERE user_id=@id AND expired=0 ORDER BY id.
    internal static Task<List<(long Id, string Code, bool Consumed)>> ActiveBackupCodes(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.BackupCodes.Where(b => b.UserId == userId && !b.Expired).OrderBy(b => b.Id)
            .Select(b => new ValueTuple<long, string, bool>(b.Id, b.Code, b.Consumed)).ToListAsync(ct);

    // SELECT 1 FROM dbo.messages WHERE id=@id.
    internal static Task<bool> MessageExists(SpacebarDbContext ctx, long messageId, CancellationToken ct) =>
        ctx.Messages.AnyAsync(m => m.Id == messageId, ct);

    // SELECT TOP (@take) id, type, body, created_at FROM dbo.notification_center_items
    // WHERE user_id=@id AND dismissed_at IS NULL AND (@cursor IS NULL OR id<@cursor) ORDER BY id DESC.
    internal static Task<List<(long Id, string Type, string Body, DateTime CreatedAt)>> NotificationItems(SpacebarDbContext ctx, long userId, int take, long? cursor, CancellationToken ct) =>
        ctx.NotificationCenterItems.Where(n => n.UserId == userId && n.DismissedAt == null && (cursor == null || n.Id < cursor))
            .OrderByDescending(n => n.Id).Take(take)
            .Select(n => new ValueTuple<long, string, string, DateTime>(n.Id, n.Type, n.Body, n.CreatedAt)).ToListAsync(ct);

    // SELECT username,discriminator,avatar FROM dbo.users WHERE id=@id.
    internal static async Task<(string Username, string Discriminator, string? Avatar)?> PublicIdentity(SpacebarDbContext ctx, long id, CancellationToken ct)
    {
        var row = await ctx.Users.Where(u => u.Id == id).Select(u => new { u.Username, u.Discriminator, u.Avatar }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Username, row.Discriminator, row.Avatar);
    }

    // SELECT disabled,deleted FROM dbo.users WHERE id=@id.
    internal static async Task<(bool Disabled, bool Deleted)?> AccountState(SpacebarDbContext ctx, long id, CancellationToken ct)
    {
        var row = await ctx.Users.Where(u => u.Id == id).Select(u => new { u.Disabled, u.Deleted }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Disabled, row.Deleted);
    }

    // SELECT u.flags,u.rights,u.bot FROM dbo.sessions s JOIN dbo.users u ON u.id=s.user_id
    // WHERE s.session_id=@device AND s.user_id=@id AND s.is_admin_session=0.
    internal static async Task<(long Flags, long Rights, bool Bot)?> SessionUser(SpacebarDbContext ctx, string device, long userId, CancellationToken ct)
    {
        var row = await ctx.Sessions.Where(s => s.SessionId == device && s.UserId == userId && !s.IsAdminSession)
            .Join(ctx.Users, s => s.UserId, u => u.Id, (s, u) => new { u.Flags, u.Rights, u.Bot }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Flags, row.Rights, row.Bot);
    }

    // SELECT [value] FROM dbo.config WHERE [key]=@key. A missing row and a NULL value both return null.
    internal static Task<string?> ConfigValue(SpacebarDbContext ctx, string key, CancellationToken ct) =>
        ctx.ConfigEntries.Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct);

    // SELECT [key],[value] FROM dbo.config WHERE [key] IN (...). NULL values are dropped by the caller.
    internal static Task<List<(string Key, string? Value)>> ConfigValues(SpacebarDbContext ctx, string[] keys, CancellationToken ct) =>
        ctx.ConfigEntries.Where(c => keys.Contains(c.Key)).Select(c => new ValueTuple<string, string?>(c.Key, c.Value)).ToListAsync(ct);

    // SELECT id,name FROM dbo.security_keys WHERE user_id=@id ORDER BY id.
    internal static Task<List<(long Id, string Name)>> SecurityKeyNames(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.SecurityKeys.Where(k => k.UserId == userId).OrderBy(k => k.Id)
            .Select(k => new ValueTuple<long, string>(k.Id, k.Name)).ToListAsync(ct);

    // SELECT key_id FROM dbo.security_keys WHERE user_id=@id ORDER BY id.
    internal static Task<List<string>> SecurityKeyIds(SpacebarDbContext ctx, long userId, CancellationToken ct) =>
        ctx.SecurityKeys.Where(k => k.UserId == userId).OrderBy(k => k.Id).Select(k => k.KeyId).ToListAsync(ct);

    // UPDATE dbo.security_keys SET counter=@counter WHERE user_id=@id AND id=@row AND counter=@previous.
    // The affected-row count is the caller's concurrency check (exactly one row must move).
    internal static Task<int> AdvanceSecurityKeyCounter(SpacebarDbContext ctx, long userId, long row, int previous, int counter, CancellationToken ct) =>
        ctx.SecurityKeys.Where(k => k.UserId == userId && k.Id == row && k.Counter == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.Counter, counter), ct);

    // SELECT COUNT_BIG(*) FROM dbo.users WHERE LOWER(username)=LOWER(@name) AND bot=0 AND (@except IS NULL OR id<>@except).
    // SQL Server's default CI collation already folds case, so the LOWER() pair is a no-op there and
    // EF's == comparison hits the same index the raw query does.
    internal static Task<long> UsernameCount(SpacebarDbContext ctx, string name, long? except, CancellationToken ct) =>
        ctx.Users.LongCountAsync(u => u.Username.ToLower() == name.ToLower() && !u.Bot && (except == null || u.Id != except), ct);

    // UPDATE dbo.users SET username=@name,discriminator=N'0' WHERE id=@id.
    internal static Task<int> SetUsername(SpacebarDbContext ctx, long id, string name, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Username, name).SetProperty(u => u.Discriminator, "0"), ct);

    // SELECT username FROM dbo.users WHERE id=@id.
    internal static Task<string?> UsernameOf(SpacebarDbContext ctx, long id, CancellationToken ct) =>
        ctx.Users.Where(u => u.Id == id).Select(u => u.Username).FirstOrDefaultAsync(ct);

    // SELECT 1 FROM dbo.users WHERE id=@id AND disabled=0 AND deleted=0.
    internal static Task<bool> ActiveUser(SpacebarDbContext ctx, long id, CancellationToken ct) =>
        ctx.Users.AnyAsync(u => u.Id == id && !u.Disabled && !u.Deleted, ct);

    // DELETE FROM dbo.push_devices WHERE provider=@provider AND token=@token.
    internal static Task<int> DeletePushDevices(SpacebarDbContext ctx, string provider, string token, CancellationToken ct) =>
        ctx.PushDevices.Where(p => p.Provider == provider && p.Token == token).ExecuteDeleteAsync(ct);

    // DELETE FROM dbo.push_devices WHERE user_id=@user AND provider=@provider AND token=@token.
    internal static Task<int> DeleteUserPushDevice(SpacebarDbContext ctx, long userId, string provider, string token, CancellationToken ct) =>
        ctx.PushDevices.Where(p => p.UserId == userId && p.Provider == provider && p.Token == token).ExecuteDeleteAsync(ct);
}
