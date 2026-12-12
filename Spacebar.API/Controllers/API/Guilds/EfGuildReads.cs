// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 1 EF Core read projections for the Guilds module. These mirror the raw
// GuildStore.Rows conversions (snowflake-like columns to strings, known JSON
// columns to JsonElements, timestamps stamped UTC) so responses stay byte-identical.
// Only pure-read GET paths use them: helpers read back after in-transaction writes
// (LoadGuild, ChannelRow, RoleRow for mutate handlers) must stay raw SQL to observe
// the uncommitted connection-local changes.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfGuildReads
{
    // Copy of GuildStore.JsonFields (that helper layer is shared with other modules
    // and stays untouched): string columns holding JSON deserialize into JsonElements.
    private static readonly HashSet<string> JsonFieldKeys = new(StringComparer.Ordinal) {
        "features", "colors", "tags", "theme", "theme_colors", "permission_overwrites", "thread_metadata", "applied_tags",
        "welcome_screen", "badge_ids", "avatar_decoration_data", "display_name_styles", "collectibles", "primary_guild", "roles", "user"
    };

    // Same per-cell conversions as GuildStore.Rows: id/*_id/permissions become strings,
    // known JSON columns become JsonElements, DateTimes are stamped UTC.
    internal static object? Cell(string key, object? value)
    {
        if (value == null) return null;
        if (key == "id" || key.EndsWith("_id", StringComparison.Ordinal) || key == "permissions")
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        if (value is string json && JsonFieldKeys.Contains(key))
            return JsonSerializer.Deserialize<JsonElement>(json);
        if (value is DateTime timestamp)
            return DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        return value;
    }

    internal static GuildRow Row(params (string key, object? value)[] cells)
    {
        var row = new GuildRow();
        foreach (var (key, value) in cells) row[key] = Cell(key, value);
        return row;
    }

    internal static SpacebarDbContext Context(GuildRequest r) =>
        r.Http.RequestServices.GetRequiredService<SpacebarDbContext>();

    private static CancellationToken Ct(GuildRequest r) => r.Http.RequestAborted;

    // EF twin of GuildEndpoints.LoadGuild: dbo.guilds JOIN dbo.members with the flat
    // GuildFields projection, optionally enriched with roles/emojis/stickers.
    internal static async Task<GuildRow> LoadGuild(GuildRequest r, long guildId, bool related = false)
    {
        var ctx = Context(r);
        var row = await ctx.Guilds
            .Where(g => g.Id == guildId)
            .Join(ctx.Members.Where(m => m.Id == r.User), g => g.Id, m => m.GuildId, (g, m) => new { g, m })
            .Select(x => new
            {
                x.g.Id, x.g.Name, x.g.OwnerId, x.g.Icon, x.g.Banner, x.g.Splash, x.g.DiscoverySplash,
                x.g.Description, x.g.Features, x.g.Region, x.g.AfkChannelId, x.g.AfkTimeout,
                x.g.VerificationLevel, x.g.DefaultMessageNotifications, x.g.ExplicitContentFilter,
                x.g.SystemChannelId, x.g.SystemChannelFlags, x.g.RulesChannelId, x.g.PublicUpdatesChannelId,
                x.g.PreferredLocale, x.g.MaxMembers, x.g.MaxPresences, x.g.MaxVideoChannelUsers,
                x.g.MemberCount, x.g.Large, x.g.MfaLevel, x.g.PremiumTier, x.g.PremiumSubscriptionCount,
                x.g.PremiumProgressBarEnabled, x.g.NsfwLevel, x.g.WidgetChannelId, x.g.WidgetEnabled,
                x.g.WelcomeScreen, x.g.VanityUrlCode, x.m.JoinedAt
            })
            .FirstOrDefaultAsync(Ct(r))
            ?? throw GuildError.Guild();
        var guild = Row(
            ("id", (object?)row.Id), ("name", (object?)row.Name), ("owner_id", (object?)row.OwnerId),
            ("icon", (object?)row.Icon), ("banner", (object?)row.Banner), ("splash", (object?)row.Splash),
            ("discovery_splash", (object?)row.DiscoverySplash), ("description", (object?)row.Description),
            ("features", (object?)row.Features), ("region", (object?)row.Region),
            ("afk_channel_id", (object?)row.AfkChannelId), ("afk_timeout", (object?)row.AfkTimeout),
            ("verification_level", (object?)row.VerificationLevel),
            ("default_message_notifications", (object?)row.DefaultMessageNotifications),
            ("explicit_content_filter", (object?)row.ExplicitContentFilter),
            ("system_channel_id", (object?)row.SystemChannelId),
            ("system_channel_flags", (object?)row.SystemChannelFlags),
            ("rules_channel_id", (object?)row.RulesChannelId),
            ("public_updates_channel_id", (object?)row.PublicUpdatesChannelId),
            ("preferred_locale", (object?)row.PreferredLocale), ("max_members", (object?)row.MaxMembers),
            ("max_presences", (object?)row.MaxPresences),
            ("max_video_channel_users", (object?)row.MaxVideoChannelUsers),
            ("member_count", (object?)row.MemberCount), ("large", (object?)row.Large),
            ("mfa_level", (object?)row.MfaLevel), ("premium_tier", (object?)row.PremiumTier),
            ("premium_subscription_count", (object?)row.PremiumSubscriptionCount),
            ("premium_progress_bar_enabled", (object?)row.PremiumProgressBarEnabled),
            ("nsfw_level", (object?)row.NsfwLevel), ("widget_channel_id", (object?)row.WidgetChannelId),
            ("widget_enabled", (object?)row.WidgetEnabled), ("welcome_screen", (object?)row.WelcomeScreen),
            ("vanity_url_code", (object?)row.VanityUrlCode), ("joined_at", (object?)row.JoinedAt));
        if (related)
        {
            guild["roles"] = await RoleRows(ctx, r, guildId);
            guild["emojis"] = await EmojiRows(ctx, Ct(r), guildId);
            guild["stickers"] = await StickerRows(ctx, Ct(r), guildId);
        }
        return guild;
    }

    // EF twin of GuildEndpoints.RoleRows/RoleRow: flat dbo.roles projection, same
    // column order, "NULL AS description" preserved as a null cell.
    internal static async Task<List<GuildRow>> RoleRows(SpacebarDbContext ctx, GuildRequest r, long gid)
    {
        var rows = await ctx.Roles
            .Where(role => role.GuildId == gid)
            .OrderBy(role => role.Position).ThenBy(role => role.Id)
            .Select(role => new
            {
                role.Id, role.GuildId, role.Name, role.Permissions, role.Color, role.Colors,
                role.Position, role.Hoist, role.HoistPosition, role.Managed, role.Mentionable, role.Icon,
                role.UnicodeEmoji, role.Flags, role.Tags, Description = (string?)null
            })
            .ToListAsync(Ct(r));
        return rows.Select(role => Row(
            ("id", (object?)role.Id), ("guild_id", (object?)role.GuildId), ("name", (object?)role.Name),
            ("permissions", (object?)role.Permissions), ("color", (object?)role.Color),
            ("colors", (object?)role.Colors), ("position", (object?)role.Position),
            ("hoist", (object?)role.Hoist), ("hoist_position", (object?)role.HoistPosition),
            ("managed", (object?)role.Managed),
            ("mentionable", (object?)role.Mentionable), ("icon", (object?)role.Icon),
            ("unicode_emoji", (object?)role.UnicodeEmoji), ("flags", (object?)role.Flags),
            ("tags", (object?)role.Tags), ("description", role.Description))).ToList();
    }

    internal static async Task<GuildRow> RoleRow(SpacebarDbContext ctx, GuildRequest r, long gid, long id) =>
        (await ctx.Roles
            .Where(role => role.GuildId == gid && role.Id == id)
            .Select(role => new
            {
                role.Id, role.GuildId, role.Name, role.Permissions, role.Color, role.Colors,
                role.Position, role.Hoist, role.HoistPosition, role.Managed, role.Mentionable, role.Icon,
                role.UnicodeEmoji, role.Flags, role.Tags, Description = (string?)null
            })
            .ToListAsync(Ct(r)) is [var row, ..]
            ? Row(
                ("id", (object?)row.Id), ("guild_id", (object?)row.GuildId), ("name", (object?)row.Name),
                ("permissions", (object?)row.Permissions), ("color", (object?)row.Color),
                ("colors", (object?)row.Colors), ("position", (object?)row.Position),
                ("hoist", (object?)row.Hoist), ("hoist_position", (object?)row.HoistPosition),
                ("managed", (object?)row.Managed),
                ("mentionable", (object?)row.Mentionable), ("icon", (object?)row.Icon),
                ("unicode_emoji", (object?)row.UnicodeEmoji), ("flags", (object?)row.Flags),
                ("tags", (object?)row.Tags), ("description", row.Description))
            : throw GuildError.Role());

    // EF twin of the emojis probe in LoadGuild: same columns, no ORDER BY (the raw
    // query had none either, so ordering remains unspecified on both paths).
    private static async Task<List<GuildRow>> EmojiRows(SpacebarDbContext ctx, CancellationToken ct, long gid)
    {
        var rows = await ctx.Emojis
            .Where(e => e.GuildId == gid)
            .Select(e => new { e.Id, e.Name, e.Animated, e.Available, e.Managed, e.RequireColons, e.Roles })
            .ToListAsync(ct);
        return rows.Select(e => Row(
            ("id", (object?)e.Id), ("name", (object?)e.Name), ("animated", (object?)e.Animated),
            ("available", (object?)e.Available), ("managed", (object?)e.Managed),
            ("require_colons", (object?)e.RequireColons), ("roles", (object?)e.Roles))).ToList();
    }

    // EF twin of the stickers probe in LoadGuild. The raw query aliased tags AS
    // sticker_tags and copied the (unparsed, still string) value to the "tags" key
    // afterwards; both quirks are reproduced so the JSON matches exactly.
    private static async Task<List<GuildRow>> StickerRows(SpacebarDbContext ctx, CancellationToken ct, long gid)
    {
        var rows = await ctx.Stickers
            .Where(s => s.GuildId == gid)
            .Select(s => new
            {
                s.Id, s.Name, s.Description, s.Available, Tag = s.Tags, s.PackId, s.GuildId, s.Type, s.FormatType
            })
            .ToListAsync(ct);
        var stickers = rows.Select(s => Row(
            ("id", (object?)s.Id), ("name", (object?)s.Name), ("description", (object?)s.Description),
            ("available", (object?)s.Available), ("sticker_tags", (object?)s.Tag), ("pack_id", (object?)s.PackId),
            ("guild_id", (object?)s.GuildId), ("type", (object?)s.Type),
            ("format_type", (object?)s.FormatType))).ToList();
        foreach (var sticker in stickers) { sticker["tags"] = sticker["sticker_tags"]; sticker.Remove("sticker_tags"); }
        return stickers;
    }

    // EF twin of the GET theme read (SELECT id,theme_colors,theme_gradient_angle,theme_base_mix FROM
    // dbo.guilds WHERE id=@g): the string JSON column becomes a JsonElement and the angle stays a CLR
    // double exactly like GuildStore.Rows, so the JsonObject under Results.Json is byte-identical.
    // The PATCH handler keeps the raw LoadTheme read-back, which observes its own uncommitted update.
    internal static async Task<JsonObject> LoadTheme(GuildRequest r, long gid)
    {
        var row = await Context(r).Guilds
            .Where(g => g.Id == gid)
            .Select(g => new { g.ThemeColors, g.ThemeGradientAngle, g.ThemeBaseMix })
            .FirstOrDefaultAsync(r.Http.RequestAborted) ?? throw GuildError.Guild();
        var cells = Row(
            ("theme_colors", (object?)row.ThemeColors),
            ("theme_gradient_angle", (object?)row.ThemeGradientAngle),
            ("theme_base_mix", (object?)row.ThemeBaseMix));
        return new JsonObject
        {
            ["guild_id"] = GuildInput.Snow(gid),
            ["theme_colors"] = cells["theme_colors"] is JsonElement colors ? JsonNode.Parse(colors.GetRawText()) : null,
            ["theme_gradient_angle"] = cells["theme_gradient_angle"] is double degrees ? JsonValue.Create(degrees) : null,
            ["theme_base_mix"] = (string?)cells["theme_base_mix"],
        };
    }

    // EF twin of the GET member-settings probe (SELECT settings FROM dbo.members WHERE guild_id=@g AND
    // id=@u): dbo.members keys on [index], but (id, guild_id) is a unique index, so the same predicate
    // always selects that one row; a null row keeps the handler's Unknown Member error.
    internal static Task<string?> MemberSettings(GuildRequest r, long gid) =>
        Context(r).Members.Where(m => m.GuildId == gid && m.Id == r.User)
            .Select(m => m.Settings).FirstOrDefaultAsync(r.Http.RequestAborted);

    // EF twin of the GET welcome-screen probe (SELECT welcome_screen FROM dbo.guilds WHERE id=@g).
    internal static Task<string?> WelcomeScreen(GuildRequest r, long gid) =>
        Context(r).Guilds.Where(g => g.Id == gid)
            .Select(g => g.WelcomeScreen).FirstOrDefaultAsync(r.Http.RequestAborted);

    // EF twin of the GET widget read (SELECT widget_enabled AS enabled,widget_channel_id AS channel_id
    // FROM dbo.guilds WHERE id=@g): enabled passes through as bool, channel_id becomes an invariant
    // string via the shared Cell conversion, so Results.Json output is byte-identical.
    internal static async Task<GuildRow> WidgetSettings(GuildRequest r, long gid)
    {
        var row = await Context(r).Guilds
            .Where(g => g.Id == gid)
            .Select(g => new { g.WidgetEnabled, g.WidgetChannelId })
            .FirstOrDefaultAsync(r.Http.RequestAborted) ?? throw GuildError.Guild();
        return Row(("enabled", (object?)row.WidgetEnabled), ("channel_id", (object?)row.WidgetChannelId));
    }
}

// Phase 3 write plumbing. The Guilds Map handler wraps every mutating request in an explicit local
// SERIALIZABLE SqlTransaction (unlike the ambient TransactionScope the Chat/Accounts write helpers
// assumed). A context over the request's own SqlConnection must therefore be told about that
// transaction, because SqlClient refuses commands issued on a connection with a pending local
// transaction; Map fills these two HttpContext.Items entries and this accessor wires them together.
// Ownership stays with Map: contextOwnsConnection:false and an externally supplied transaction keep
// context disposal from closing the connection or committing the transaction early.
internal static class GuildEfWrites
{
    internal const string ConnectionItem = "Spacebar.EfGuilds.Connection";
    internal const string TransactionItem = "Spacebar.EfGuilds.Transaction";

    internal static SpacebarDbContext Bound(GuildStore store)
    {
        var context = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(store.Connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (store.Transaction is not null) context.Database.UseTransaction(store.Transaction);
        return context;
    }

    internal static SpacebarDbContext Bound(GuildRequest r)
    {
        // Prefer the store the request already holds: it is the same connection Map stashes in
        // HttpContext items, and it is also set for ad-hoc GuildRequests (invite join) that never
        // touch those items. If a caller stashed a transaction only on the items, honor that too.
        var context = Bound(r.Db);
        if (r.Db.Transaction is null && r.Http.Items[TransactionItem] is SqlTransaction extra)
            context.Database.UseTransaction(extra);
        return context;
    }
}
