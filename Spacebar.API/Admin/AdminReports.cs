// SPDX-License-Identifier: AGPL-3.0-or-later
// Projections adapted from the pinned AdminApi User, Guild, Discovery and Media controllers.
using System.Text.Json;
using Spacebar.Models.AdminApi;

namespace Spacebar.Server;

internal static partial class AdminRoutes
{
    private const string UserSelect = """
        SELECT u.id,u.username,u.discriminator,u.avatar,u.accent_color,u.banner,JSON_QUERY(u.theme_colors) theme_colors,
               u.pronouns,u.phone,u.desktop,u.mobile,u.premium,u.premium_type,u.bot,u.bio,u.system,u.nsfw_allowed,
               u.mfa_enabled,u.webauthn_enabled,CONVERT(varchar(32),u.created_at,126)+'Z' created_at,
               CONVERT(varchar(32),u.premium_since,126)+'Z' premium_since,u.verified,u.disabled,u.deleted,u.email,
               IIF(u.flags<0,18446744073709551616+u.flags,u.flags) flags,
               IIF(u.public_flags<0,18446744073709551616+u.public_flags,u.public_flags) public_flags,
               IIF(u.rights<0,18446744073709551616+u.rights,u.rights) rights,
               JSON_QUERY((SELECT TOP (1) CONVERT(varchar(20),a.id) id,a.name FROM dbo.applications a WHERE a.bot_user_id=u.id ORDER BY a.id FOR JSON PATH,WITHOUT_ARRAY_WRAPPER)) application_bot_user,
               (SELECT COUNT(*) FROM dbo.messages m WHERE m.author_id=u.id) message_count,
               (SELECT COUNT(*) FROM dbo.sessions s WHERE s.user_id=u.id) session_count,
               (SELECT COUNT(*) FROM dbo.templates t WHERE t.creator_id=u.id) template_count,
               (SELECT COUNT(*) FROM dbo.voice_states v WHERE v.user_id=u.id) voice_state_count,
               (SELECT COUNT(*) FROM dbo.members m WHERE m.id=u.id) guild_count,
               (SELECT COUNT(*) FROM dbo.guilds g WHERE g.owner_id=u.id) owned_guild_count
        FROM dbo.users u
        """;

    private static readonly Dictionary<string,string> UserSort = typeof(UserModel).GetProperties()
        .Where(p => p.Name is not (nameof(UserModel.ApplicationBotUser) or nameof(UserModel.ConnectedAccounts)))
        .ToDictionary(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name), p => JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name), StringComparer.Ordinal);

    private static Task<IResult> Users(Request r)
    {
        if (r.Id is long id) return r.Projection<UserModel>(UserSelect + " WHERE u.id=@id", "u.id", true, ("id", id));
        var key = r.Query("orderBy") ?? "id";
        if (!UserSort.TryGetValue(key, out var column)) throw new AdminError(400, "Unsupported user orderBy field.");
        var order = "[" + column + "]" + (r.Flag("ascending") ? " ASC" : " DESC");
        return r.Projection<UserModel>(UserSelect, column == "id" ? order : order + ", u.id");
    }

    private const string GuildFields = """
        SELECT g.id,g.afk_channel_id,g.afk_timeout,g.banner,g.default_message_notifications,g.description,g.discovery_splash,
               g.explicit_content_filter,JSON_QUERY(g.features) features,g.primary_category_id,g.icon,g.large,g.max_members,
               g.max_presences,g.max_video_channel_users,g.member_count,g.presence_count,g.template_id,g.mfa_level,g.name,
               g.owner_id,g.preferred_locale,g.premium_subscription_count,g.premium_tier,g.public_updates_channel_id,
               g.rules_channel_id,g.region,g.splash,g.system_channel_id,g.system_channel_flags,g.unavailable,g.verification_level,
               g.welcome_screen,g.widget_channel_id,g.widget_enabled,g.nsfw_level,g.nsfw,g.parent,g.premium_progress_bar_enabled,
               JSON_QUERY(g.channel_ordering) channel_ordering
        """;

    private static Task<IResult> Guilds(Request r) => r.Projection<GuildModel>(GuildFields + """
        ,(SELECT COUNT(*) FROM dbo.channels c WHERE c.guild_id=g.id) channel_count,
         (SELECT COUNT(*) FROM dbo.roles c WHERE c.guild_id=g.id) role_count,
         (SELECT COUNT(*) FROM dbo.emojis c WHERE c.guild_id=g.id) emoji_count,
         (SELECT COUNT(*) FROM dbo.stickers c WHERE c.guild_id=g.id) sticker_count,
         (SELECT COUNT(*) FROM dbo.invites c WHERE c.guild_id=g.id) invite_count,
         (SELECT COUNT(*) FROM dbo.messages c WHERE c.guild_id=g.id) message_count,
         (SELECT COUNT(*) FROM dbo.bans c WHERE c.guild_id=g.id) ban_count,
         (SELECT COUNT(*) FROM dbo.voice_states c WHERE c.guild_id=g.id) voice_state_count
         FROM dbo.guilds g
        """, "g.id");

    private const string Discoverable = "EXISTS (SELECT 1 FROM OPENJSON(g.features) f WHERE f.type=1 AND f.value=N'DISCOVERABLE' AND DATALENGTH(f.value)=24)";
    private static Task<IResult> Discovery(Request r) => DiscoverableGuilds(r, r.Flag("includeExcluded"));
    private static Task<IResult> DiscoverableGuilds(Request r, bool includeExcluded) => r.Projection<DiscoverableGuildModel>(
        GuildFields + ",g.discovery_weight,g.discovery_excluded FROM dbo.guilds g WHERE " + Discoverable +
        " AND (@excluded=1 OR g.discovery_excluded=0)" + (r.Id.HasValue ? " AND g.id=@id" : ""),
        "g.discovery_weight DESC,g.member_count DESC,g.id", r.Id.HasValue, ("excluded", includeExcluded), ("id", r.Id));

    private static async Task<IResult> UpdateDiscovery(Request r)
    {
        var update = await r.Body<DiscoverableGuildUpdateModel>();
        if (update.DiscoveryExcluded is null && update.DiscoveryWeight is null) throw new AdminError(400, "No discovery fields supplied.");
        var changed = await r.Db.Write("UPDATE g SET discovery_weight=COALESCE(@weight,discovery_weight),discovery_excluded=COALESCE(@hide,discovery_excluded) " +
            "FROM dbo.guilds g WHERE g.id=@id AND (@excluded=1 OR g.discovery_excluded=0) AND " + Discoverable,
            ("weight", update.DiscoveryWeight), ("hide", update.DiscoveryExcluded), ("excluded", r.Flag("includeExcluded")), ("id", r.Id));
        return changed == 0 ? Results.NotFound() : await DiscoverableGuilds(r, true);
    }

    private static Task<IResult> Stickers(Request r) => r.Projection<StickerModel>(
        "SELECT id,name,description,available,tags,pack_id,guild_id,user_id,type,format_type FROM dbo.stickers", "id");

    private static Task<IResult> Attachments(Request r) => r.Projection<JsonElement>("""
        SELECT CONVERT(varchar(20),a.id) id,CONVERT(varchar(20),a.message_id) messageId,CONVERT(varchar(20),a.channel_id) channelId,
               a.filename,a.size,a.width,a.height,a.content_type contentType,a.description,a.flags
        FROM dbo.attachments a JOIN dbo.messages m ON m.id=a.message_id WHERE m.author_id=@id
        """, "a.id", false, ("id", r.Id));
}
