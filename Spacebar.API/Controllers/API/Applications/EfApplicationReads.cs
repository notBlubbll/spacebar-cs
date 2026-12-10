// SPDX-License-Identifier: AGPL-3.0-or-later
// Phase 1 EF Core read helpers for the Applications module. Same split as the other
// phases: only reads that (a) touch tables already backed by a DbSet and (b) run before
// this request's Serializable transaction has written anything the read must observe move
// to LINQ over the DI-scoped SpacebarDbContext. Everything with locking hints (UPDLOCK),
// FOR JSON/OPENJSON/JSON_VALUE, SYSUTCDATETIME() boundaries, OUTPUT clauses,
// multi-statement batches, in-transaction readbacks (CreateApp/EditApp/EditBot responses,
// webhook/emoji/message saves) or tables without an entity (applications, teams,
// application_commands, user_settings, config, attachments, message mention tables,
// recipients, member_roles) stays on the raw GuildStore path exactly as before — those
// helpers live in the handlers and are untouched. Read-after-write call sites must stay
// raw to observe the uncommitted connection-local changes; an EF read through the second
// connection would hang on the transaction's X locks or miss its fresh rows. Row building
// reuses EfGuildReads.Row so the snowflake-as-string / JSON-column / UTC-stamp conversions
// stay the shared byte-identical ones.
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static class EfApplicationReads
{
    internal static SpacebarDbContext Context(HttpContext http) =>
        http.RequestServices.GetRequiredService<SpacebarDbContext>();

    // Transient context over the caller's already-open connection. contextOwnsConnection:false
    // keeps disposal from closing it. Application handlers run inside one Serializable
    // SqlTransaction, so the transaction is enlisted via UseTransaction: EF then sees the same
    // uncommitted rows the raw statements wrote, and disposing the context does not commit or
    // roll that caller-owned transaction back.
    internal static SpacebarDbContext Bound(DbConnection connection, SqlTransaction? transaction = null)
    {
        var ctx = new SpacebarDbContext(new DbContextOptionsBuilder<SpacebarDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: false).UseSqlJson().Options);
        if (transaction is not null) ctx.Database.UseTransaction(transaction);
        return ctx;
    }

    // CommandFields column order. id/application_id/guild_id become invariant strings; version
    // stays a long (ProjectCommand snowflakes it); JSON columns stay raw strings for ParseColumns.
    internal static GuildRow CommandRow(ApplicationCommand c) => EfGuildReads.Row(
        ("id", (object?)c.Id), ("application_id", (object?)c.ApplicationId), ("guild_id", (object?)c.GuildId),
        ("type", (object?)c.Type), ("name", (object?)c.Name), ("name_localizations", (object?)c.NameLocalizations),
        ("description", (object?)c.Description), ("description_localizations", (object?)c.DescriptionLocalizations),
        ("options", (object?)c.Options), ("default_member_permissions", (object?)c.DefaultMemberPermissions),
        ("dm_permission", (object?)c.DmPermission), ("permissions", (object?)c.Permissions), ("nsfw", (object?)c.Nsfw),
        ("integration_types", (object?)c.IntegrationTypes), ("global_popularity_rank", (object?)c.GlobalPopularityRank),
        ("contexts", (object?)c.Contexts), ("version", (object?)c.Version), ("handler", (object?)c.Handler));

    // SQL: c.application_id=@a AND (c.guild_id=@g OR (c.guild_id IS NULL AND @g IS NULL)).
    // Split on the captured guild so a null parameter stays IS NULL (SQL NULL = NULL is not a match)
    // and a valued parameter is a plain equality. Dropping the filter when guild is null would
    // return every guild's commands.
    internal static IQueryable<ApplicationCommand> ScopedCommands(SpacebarDbContext ctx, long appId, long? guild) =>
        guild == null
            ? ctx.ApplicationCommands.Where(c => c.ApplicationId == appId && c.GuildId == null)
            : ctx.ApplicationCommands.Where(c => c.ApplicationId == appId && c.GuildId == guild.Value);

    // AppFields order. tags is a GuildStore JSON column (auto JsonElement); the other JSON
    // columns stay strings so the caller's ParseColumns still owns them.
    internal static GuildRow AppRow(Application app) => EfGuildReads.Row(
        ("id", (object?)app.Id), ("name", (object?)app.Name), ("icon", (object?)app.Icon),
        ("description", (object?)app.Description), ("summary", (object?)app.Summary), ("type", (object?)app.Type),
        ("hook", (object?)app.Hook), ("bot_public", (object?)app.BotPublic),
        ("bot_require_code_grant", (object?)app.BotRequireCodeGrant), ("verify_key", (object?)app.VerifyKey),
        ("flags", (object?)app.Flags), ("redirect_uris", (object?)app.RedirectUris),
        ("rpc_application_state", (object?)app.RpcApplicationState),
        ("store_application_state", (object?)app.StoreApplicationState),
        ("verification_state", (object?)app.VerificationState),
        ("interactions_endpoint_url", (object?)app.InteractionsEndpointUrl),
        ("integration_public", (object?)app.IntegrationPublic),
        ("integration_require_code_grant", (object?)app.IntegrationRequireCodeGrant),
        ("discoverability_state", (object?)app.DiscoverabilityState),
        ("discovery_eligibility_flags", (object?)app.DiscoveryEligibilityFlags),
        ("tags", (object?)app.Tags), ("cover_image", (object?)app.CoverImage),
        ("install_params", (object?)app.InstallParams),
        ("terms_of_service_url", (object?)app.TermsOfServiceUrl),
        ("privacy_policy_url", (object?)app.PrivacyPolicyUrl), ("owner_id", (object?)app.OwnerId),
        ("bot_user_id", (object?)app.BotUserId), ("team_id", (object?)app.TeamId),
        ("guild_id", (object?)app.GuildId), ("custom_install_url", (object?)app.CustomInstallUrl),
        ("integration_types_config", (object?)app.IntegrationTypesConfig),
        ("max_participants", (object?)app.MaxParticipants),
        ("role_connections_verification_url", (object?)app.RoleConnectionsVerificationUrl));

    internal static GuildRow PermissionRow(ApplicationCommandPermission p) => EfGuildReads.Row(
        ("id", (object?)p.Id), ("application_id", (object?)p.ApplicationId),
        ("guild_id", (object?)p.GuildId), ("permissions", (object?)p.Permissions));

    // MessageFields order. embeds/components stay raw strings (ParseColumns later). Timestamps
    // are stamped UTC the same way GuildStore.Rows stamps them.
    internal static GuildRow MessageRow(Message m) => EfGuildReads.Row(
        ("id", (object?)m.Id), ("channel_id", (object?)m.ChannelId), ("guild_id", (object?)m.GuildId),
        ("webhook_id", (object?)m.WebhookId), ("application_id", (object?)m.ApplicationId), ("author_id", (object?)m.AuthorId),
        ("type", (object?)m.Type), ("content", (object?)m.Content), ("timestamp", (object?)m.Timestamp),
        ("edited_timestamp", (object?)m.EditedTimestamp), ("tts", (object?)m.Tts), ("mention_everyone", (object?)m.MentionEveryone),
        ("flags", (object?)m.Flags), ("pinned_at", (object?)m.PinnedAt), ("embeds", (object?)m.Embeds),
        ("components", (object?)m.Components), ("nonce", (object?)m.Nonce), ("username", (object?)m.Username), ("avatar", (object?)m.Avatar), ("poll", (object?)m.Poll));


    // EF twin of ApplicationEndpoints.PublicUser for pure-read call sites. Same ten-cell
    // projection and key order as the raw SELECT; id/*_id keys become strings and
    // avatar_decoration_data a JsonElement via the shared EfGuildReads.Cell conversions.
    // The raw helper stays: EditBot/EditApp/CreateApp consume it after writing the bot user
    // in-transaction, which this second-connection context could not observe.
    internal static async Task<GuildRow?> PublicUser(HttpContext http, object? id, CancellationToken ct)
    {
        if (id == null) return null;
        long userId = id is long numeric ? numeric : Convert.ToInt64(id, CultureInfo.InvariantCulture);
        var row = await Context(http).Users
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.System, u.Banner,
                u.AccentColor, u.PublicFlags, u.AvatarDecorationData
            })
            .FirstOrDefaultAsync(ct);
        return row == null ? null : EfGuildReads.Row(
            ("id", (object?)row.Id), ("username", (object?)row.Username), ("discriminator", (object?)row.Discriminator),
            ("avatar", (object?)row.Avatar), ("bot", (object?)row.Bot), ("system", (object?)row.System),
            ("banner", (object?)row.Banner), ("accent_color", (object?)row.AccentColor),
            ("public_flags", (object?)row.PublicFlags), ("avatar_decoration_data", (object?)row.AvatarDecorationData));
    }

    // EF twin of ApplicationEndpoints.ProjectApp for the standalone GET paths
    // (/applications/{id}|@me, /oauth2/applications/@me, GET /applications). Mutate
    // responses keep the raw ProjectApp: the bot user row may carry this transaction's writes.
    internal static async Task<GuildRow> AttachOwnerBot(HttpContext http, GuildRow app, CancellationToken ct)
    {
        app["owner"] = await PublicUser(http, app["owner_id"], ct);
        app["bot"] = await PublicUser(http, app["bot_user_id"], ct);
        return app;
    }

    // EF twin of the TesterPreview allowlist probe: users by username + discriminator, not deleted.
    internal static async Task<GuildRow?> UserByNameTag(HttpContext http, string name, string tag, CancellationToken ct)
    {
        var row = await Context(http).Users
            .Where(u => u.Username == name && u.Discriminator == tag && !u.Deleted)
            .Select(u => new
            {
                u.Id, u.Username, u.Discriminator, u.Avatar, u.Bot, u.System, u.Banner,
                u.AccentColor, u.PublicFlags, u.AvatarDecorationData
            })
            .FirstOrDefaultAsync(ct);
        return row == null ? null : EfGuildReads.Row(
            ("id", (object?)row.Id), ("username", (object?)row.Username), ("discriminator", (object?)row.Discriminator),
            ("avatar", (object?)row.Avatar), ("bot", (object?)row.Bot), ("system", (object?)row.System),
            ("banner", (object?)row.Banner), ("accent_color", (object?)row.AccentColor),
            ("public_flags", (object?)row.PublicFlags), ("avatar_decoration_data", (object?)row.AvatarDecorationData));
    }

    // EF twin of CheckMfa's owner probe (totp_secret,mfa_enabled,webauthn_enabled). Runs before
    // any write of the EditApp/DeleteApp/ResetBot flows; SingleAsync mirrors the raw .Single().
    internal static async Task<GuildRow> MfaOwnerRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Users
            .Where(u => u.Id == id)
            .Select(u => new { u.TotpSecret, u.MfaEnabled, u.WebauthnEnabled })
            .SingleAsync(ct);
        return EfGuildReads.Row(
            ("totp_secret", (object?)row.TotpSecret), ("mfa_enabled", (object?)row.MfaEnabled),
            ("webauthn_enabled", (object?)row.WebauthnEnabled));
    }

    // Probes. The users rows they read are never written by the enclosing request before
    // the probe runs, so the second connection observes identical committed state.
    internal static Task<bool> OwnsGuild(HttpContext http, long guild, long userId, CancellationToken ct) =>
        Context(http).Guilds.AnyAsync(g => g.Id == guild && g.OwnerId == userId, ct);

    internal static Task<bool> UserUsable(HttpContext http, long id, bool bot, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id == id && u.Bot == bot && !u.Disabled && !u.Deleted, ct);

    internal static Task<bool> NsfwAllowed(HttpContext http, long id, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id == id && u.NsfwAllowed, ct);

    internal static Task<bool> BotRightsUsable(HttpContext http, long id, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id == id && ((u.Rights & 1) == 1 || (u.Rights & 33554432L) != 0), ct);

    internal static Task<bool> BotInGuild(HttpContext http, long bot, long guild, CancellationToken ct) =>
        Context(http).Members.AnyAsync(m => m.Id == bot && m.GuildId == guild, ct);

    // EF twin of the Authorize GET guild picker: dbo.guilds JOIN dbo.members ordered by g.id.
    // The per-row permissions enrichment stays on the raw ChannelAccess in the handler.
    internal static async Task<List<GuildRow>> AuthorizerGuilds(HttpContext http, long userId, CancellationToken ct)
    {
        var ctx = Context(http);
        var rows = await ctx.Guilds
            .Join(ctx.Members.Where(m => m.Id == userId), g => g.Id, m => m.GuildId, (g, m) => g)
            .OrderBy(g => g.Id)
            .Select(g => new { g.Id, g.Name, g.Icon, g.MfaLevel })
            .ToListAsync(ct);
        return rows.Select(g => EfGuildReads.Row(
            ("id", (object?)g.Id), ("name", (object?)g.Name),
            ("icon", (object?)g.Icon), ("mfa_level", (object?)g.MfaLevel))).ToList();
    }

    // EF twin of the approximated_guild_count probe (COUNT_BIG over dbo.members by bot id).
    internal static Task<long> ApproximateGuildCount(HttpContext http, long bot, CancellationToken ct) =>
        Context(http).Members.LongCountAsync(m => m.Id == bot, ct);

    // Channel probes. The hook-channel / interaction-room / partial projections match the raw
    // column lists exactly (the interaction payload serialises the row dictionary verbatim);
    // every call path resolves the channel before the request performs any channel write, and
    // thread_metadata deserialises via the shared EfGuildReads.Cell just like GuildStore.Rows.
    internal static async Task<GuildRow> HookChannelRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Channels
            .Where(c => c.Id == id)
            .Select(c => new { c.Id, c.GuildId, c.Type, c.ParentId, c.ThreadMetadata })
            .FirstOrDefaultAsync(ct) ?? throw GuildError.Channel();
        return EfGuildReads.Row(
            ("id", (object?)row.Id), ("guild_id", (object?)row.GuildId), ("type", (object?)row.Type),
            ("parent_id", (object?)row.ParentId), ("thread_metadata", (object?)row.ThreadMetadata));
    }

    internal static async Task<GuildRow> InteractionRoomRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Channels
            .Where(c => c.Id == id)
            .Select(c => new { c.Id, c.Type, c.Name, c.GuildId, c.ParentId, c.Nsfw, c.ThreadMetadata })
            .FirstOrDefaultAsync(ct) ?? throw GuildError.Channel();
        return EfGuildReads.Row(
            ("id", (object?)row.Id), ("type", (object?)row.Type), ("name", (object?)row.Name),
            ("guild_id", (object?)row.GuildId), ("parent_id", (object?)row.ParentId), ("nsfw", (object?)row.Nsfw),
            ("thread_metadata", (object?)row.ThreadMetadata));
    }

    // InteractionOptions.ResolveOption's second channel probe; .Single() mirrors the raw call.
    internal static async Task<GuildRow> PartialChannelRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Channels
            .Where(c => c.Id == id)
            .Select(c => new { c.Id, c.Type, c.Name, c.ParentId })
            .SingleAsync(ct);
        return EfGuildReads.Row(
            ("id", (object?)row.Id), ("type", (object?)row.Type),
            ("name", (object?)row.Name), ("parent_id", (object?)row.ParentId));
    }

    // Webhook projections (dbo.webhooks is the one Applications table with an entity). Key
    // order mirrors HookFields exactly. Converted call sites are the GET read and the
    // channel/guild listings, which run before any in-request webhook write; the non-GET
    // UPDLOCK read and post-UPDATE readbacks stay on the raw GuildStore.
    internal static async Task<GuildRow?> HookRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Webhooks
            .Where(w => w.Id == id)
            .FirstOrDefaultAsync(ct);
        return row == null ? null : ProjectHook(row);
    }

    internal static async Task<List<GuildRow>> HooksByChannel(HttpContext http, long channelId, CancellationToken ct)
    {
        var rows = await Context(http).Webhooks
            .Where(w => w.ChannelId == channelId)
            .OrderBy(w => w.Id)
            .ToListAsync(ct);
        return rows.Select(ProjectHook).ToList();
    }

    internal static async Task<List<GuildRow>> HooksByGuild(HttpContext http, long guildId, CancellationToken ct)
    {
        var rows = await Context(http).Webhooks
            .Where(w => w.GuildId == guildId)
            .OrderBy(w => w.Id)
            .ToListAsync(ct);
        return rows.Select(ProjectHook).ToList();
    }

    private static GuildRow ProjectHook(Webhook row) => EfGuildReads.Row(
        ("id", (object?)row.Id), ("type", (object?)row.Type), ("name", (object?)row.Name),
        ("avatar", (object?)row.Avatar), ("token", (object?)row.Token), ("guild_id", (object?)row.GuildId),
        ("channel_id", (object?)row.ChannelId), ("user_id", (object?)row.UserId),
        ("application_id", (object?)row.ApplicationId), ("source_guild_id", (object?)row.SourceGuildId),
        ("source_channel_id", (object?)row.SourceChannelId));

    private static List<GuildRow> ProjectHooks(List<Webhook> rows) =>
        rows.Select(ProjectHook).ToList();

    // Hook DELETE: the messages the bulk delete is about to consume, enumerated before the
    // delete writes anything (id,channel_id,guild_id ORDER BY channel_id,id, same cells).
    internal static async Task<List<GuildRow>> AffectedHookMessages(HttpContext http, long hookId, CancellationToken ct)
    {
        var rows = await Context(http).Messages
            .Where(m => m.WebhookId == hookId)
            .OrderBy(m => m.ChannelId).ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.ChannelId, m.GuildId })
            .ToListAsync(ct);
        return rows.Select(m => EfGuildReads.Row(
            ("id", (object?)m.Id), ("channel_id", (object?)m.ChannelId), ("guild_id", (object?)m.GuildId))).ToList();
    }

    // Webhook count for the per-channel max-hooks guard (COUNT_BIG parity via LongCount).
    internal static Task<long> HookChannelCount(HttpContext http, long channelId, CancellationToken ct) =>
        Context(http).Webhooks.LongCountAsync(w => w.ChannelId == channelId, ct);

    // EF twin of HookMessageRow for pre-write reads (GET/existence/patch-source checks).
    // Same nineteen cells in MessageFields order: embeds/components stay raw JSON strings
    // (ParseColumns runs later in ProjectMessage), id/*_id become strings, timestamps UTC.
    // The raw helper stays for the post-save readback, which must observe this request's writes.
    internal static async Task<GuildRow?> HookMessageRow(HttpContext http, long channel, long id, long hook, CancellationToken ct)
    {
        var row = await Context(http).Messages
            .Where(m => m.Id == id && m.WebhookId == hook && m.ChannelId == channel && (m.Flags & 64) == 0)
            .Select(m => new
            {
                m.Id, m.ChannelId, m.GuildId, m.WebhookId, m.ApplicationId, m.AuthorId, m.Type, m.Content,
                m.Timestamp, m.EditedTimestamp, m.Tts, m.MentionEveryone, m.Flags, m.PinnedAt,
                m.Embeds, m.Components, m.Nonce, m.Username, m.Avatar
            })
            .FirstOrDefaultAsync(ct);
        return row == null ? null : EfGuildReads.Row(
            ("id", (object?)row.Id), ("channel_id", (object?)row.ChannelId), ("guild_id", (object?)row.GuildId),
            ("webhook_id", (object?)row.WebhookId), ("application_id", (object?)row.ApplicationId),
            ("author_id", (object?)row.AuthorId), ("type", (object?)row.Type), ("content", (object?)row.Content),
            ("timestamp", (object?)row.Timestamp), ("edited_timestamp", (object?)row.EditedTimestamp),
            ("tts", (object?)row.Tts), ("mention_everyone", (object?)row.MentionEveryone),
            ("flags", (object?)row.Flags), ("pinned_at", (object?)row.PinnedAt),
            ("embeds", (object?)row.Embeds), ("components", (object?)row.Components),
            ("nonce", (object?)row.Nonce), ("username", (object?)row.Username), ("avatar", (object?)row.Avatar));
    }

    // EF twin of InteractionMember's dbo.members probe (pre-write in every call path); the
    // dbo.member_roles role probe has no entity and stays raw in the handler. Key order
    // mirrors the raw SELECT; premium_since is a long column, joined_at stamped UTC.
    internal static async Task<GuildRow?> InteractionMemberRow(HttpContext http, long guild, long user, CancellationToken ct)
    {
        var row = await Context(http).Members
            .Where(m => m.GuildId == guild && m.Id == user)
            .Select(m => new
            {
                m.Index, m.Nick, m.JoinedAt, m.PremiumSince, m.Avatar, m.Bio, m.Pending, m.Deaf, m.Mute, m.Flags
            })
            .FirstOrDefaultAsync(ct);
        return row == null ? null : EfGuildReads.Row(
            ("index", (object?)row.Index), ("nick", (object?)row.Nick), ("joined_at", (object?)row.JoinedAt),
            ("premium_since", (object?)row.PremiumSince), ("avatar", (object?)row.Avatar), ("bio", (object?)row.Bio),
            ("pending", (object?)row.Pending), ("deaf", (object?)row.Deaf), ("mute", (object?)row.Mute),
            ("flags", (object?)row.Flags));
    }

    // EF twin of ResolveOption's role resolution. The raw predicate guild_id=@g with a NULL
    // parameter never matches, so the guild filter collapses to "no row" rather than
    // disappearing (kind 8 then throws Unknown Role, kind 9 falls through, exactly as before).
    internal static async Task<GuildRow?> ResolveRoleRow(HttpContext http, long id, long? guild, CancellationToken ct)
    {
        if (guild == null) return null;
        var row = await Context(http).Roles
            .Where(r => r.Id == id && r.GuildId == guild.Value)
            .Select(r => new
            {
                r.Id, r.Name, r.Color, r.Colors, r.Hoist, r.Managed, r.Mentionable, r.Permissions,
                r.Position, r.Icon, r.UnicodeEmoji, r.Flags
            })
            .SingleOrDefaultAsync(ct);
        return row == null ? null : EfGuildReads.Row(
            ("id", (object?)row.Id), ("name", (object?)row.Name), ("color", (object?)row.Color),
            ("colors", (object?)row.Colors), ("hoist", (object?)row.Hoist), ("managed", (object?)row.Managed),
            ("mentionable", (object?)row.Mentionable), ("permissions", (object?)row.Permissions),
            ("position", (object?)row.Position), ("icon", (object?)row.Icon),
            ("unicode_emoji", (object?)row.UnicodeEmoji), ("flags", (object?)row.Flags));
    }

    // EF twin of StartInteraction's guild probe (id,features,preferred_locale AS locale);
    // SingleAsync mirrors the raw .Single().
    internal static async Task<GuildRow> GuildServerRow(HttpContext http, long guild, CancellationToken ct)
    {
        var row = await Context(http).Guilds
            .Where(g => g.Id == guild)
            .Select(g => new { g.Id, g.Features, g.PreferredLocale })
            .SingleAsync(ct);
        return EfGuildReads.Row(
            ("id", (object?)row.Id), ("features", (object?)row.Features),
            ("locale", (object?)row.PreferredLocale));
    }

    // EF twins of the Emojis handler: the GET/patch-existence read (always pre-write; the
    // roles/groups cells stay raw JSON strings, ParseColumns runs in the handler) and the
    // create-path max-emoji count. The post-write readback and the INSERT/UPDATE/DELETE
    // stay on the raw GuildStore.
    internal static Task<List<GuildRow>> ApplicationEmojis(HttpContext http, long appId, long? id, CancellationToken ct) =>
        ApplicationEmojis(Context(http), appId, id, ct);

    internal static async Task<List<GuildRow>> ApplicationEmojis(SpacebarDbContext ctx, long appId, long? id, CancellationToken ct)
    {
        var rows = await ctx.Emojis.AsNoTracking()
            .Where(e => e.ApplicationId == appId && (id == null || e.Id == id))
            .OrderBy(e => e.Id)
            .Select(e => new
            {
                e.Id, e.Name, e.Animated, e.Available, e.Managed, e.RequireColons,
                e.Roles, e.Groups, e.GuildId, e.UserId, e.ApplicationId
            })
            .ToListAsync(ct);
        return rows.Select(e => EfGuildReads.Row(
            ("id", (object?)e.Id), ("name", (object?)e.Name), ("animated", (object?)e.Animated),
            ("available", (object?)e.Available), ("managed", (object?)e.Managed),
            ("require_colons", (object?)e.RequireColons), ("roles", (object?)e.Roles), ("groups", (object?)e.Groups),
            ("guild_id", (object?)e.GuildId), ("user_id", (object?)e.UserId), ("application_id", (object?)e.ApplicationId))).ToList();
    }

    internal static Task<long> ApplicationEmojiCount(HttpContext http, long appId, CancellationToken ct) =>
        Context(http).Emojis.LongCountAsync(e => e.ApplicationId == appId, ct);

    // Probes used by BotsAndAuthorization (all pre-write, all single-table):
    // Authorize POST's MFA gate (mfa_enabled=1 OR webauthn_enabled=1),
    internal static Task<bool> MfaCapable(HttpContext http, long id, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id == id && (u.MfaEnabled || u.WebauthnEnabled), ct);

    // the ban gate (dbo.bans is one of the 18 Phase 0 tables),
    internal static Task<bool> Banned(HttpContext http, long guild, long user, CancellationToken ct) =>
        Context(http).Bans.AnyAsync(b => b.GuildId == guild && b.UserId == user, ct);

    // EditBot's pre-update bot identity read (username,discriminator WHERE bot=1; SingleAsync
    // mirrors the raw .Single()) and its duplicate-username probe (id<>@id).
    internal static async Task<GuildRow> BotIdentityRow(HttpContext http, long id, CancellationToken ct)
    {
        var row = await Context(http).Users
            .Where(u => u.Bot && u.Id == id)
            .Select(u => new { u.Username, u.Discriminator })
            .SingleAsync(ct);
        return EfGuildReads.Row(("username", (object?)row.Username), ("discriminator", (object?)row.Discriminator));
    }

    internal static Task<bool> IdentityTaken(HttpContext http, long id, string name, string discriminator, CancellationToken ct) =>
        Context(http).Users.AnyAsync(u => u.Id != id && u.Username == name && u.Discriminator == discriminator, ct);
}
