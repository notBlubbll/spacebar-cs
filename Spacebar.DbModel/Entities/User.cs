using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.users (Database/0001_schema.sql, extended by 0005 pride_badges/badge_overrides).
[Table("users", Schema = "dbo")]
public class User
{
    [Column("id")]
    public long Id { get; set; }

    [Column("username")]
    public string Username { get; set; } = string.Empty;

    [Column("discriminator")]
    public string Discriminator { get; set; } = string.Empty;

    [Column("avatar")]
    public string? Avatar { get; set; }

    [Column("accent_color")]
    public int? AccentColor { get; set; }

    [Column("banner")]
    public string? Banner { get; set; }

    [Column("theme_colors")]
    public string? ThemeColors { get; set; }

    [Column("pronouns")]
    public string? Pronouns { get; set; }

    [Column("phone")]
    public string? Phone { get; set; }

    [Column("desktop")]
    public bool Desktop { get; set; }

    [Column("mobile")]
    public bool Mobile { get; set; }

    [Column("premium")]
    public bool Premium { get; set; }

    [Column("premium_type")]
    public int PremiumType { get; set; }

    [Column("bot")]
    public bool Bot { get; set; }

    [Column("bio")]
    public string Bio { get; set; } = string.Empty;

    [Column("system")]
    public bool System { get; set; }

    [Column("nsfw_allowed")]
    public bool NsfwAllowed { get; set; }

    [Column("mfa_enabled")]
    public bool MfaEnabled { get; set; }

    [Column("totp_secret")]
    public string? TotpSecret { get; set; }

    [Column("totp_last_ticket")]
    public string? TotpLastTicket { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("premium_since")]
    public DateTime? PremiumSince { get; set; }

    [Column("verified")]
    public bool Verified { get; set; }

    [Column("disabled")]
    public bool Disabled { get; set; }

    [Column("deleted")]
    public bool Deleted { get; set; }

    [Column("email")]
    public string? Email { get; set; }

    [Column("flags")]
    public long Flags { get; set; }

    [Column("public_flags")]
    public long PublicFlags { get; set; }

    [Column("purchased_flags")]
    public long PurchasedFlags { get; set; }

    [Column("premium_usage_flags")]
    public int PremiumUsageFlags { get; set; }

    [Column("rights")]
    public long Rights { get; set; }

    [Column("data")]
    public string Data { get; set; } = string.Empty;

    [Column("fingerprints")]
    public string Fingerprints { get; set; } = string.Empty;

    [Column("settings_index")]
    public int? SettingsIndex { get; set; }

    [Column("webauthn_enabled")]
    public bool WebauthnEnabled { get; set; }

    [Column("badge_ids")]
    public string? BadgeIds { get; set; }

    [Column("avatar_decoration_data")]
    public string? AvatarDecorationData { get; set; }

    [Column("display_name_styles")]
    public string? DisplayNameStyles { get; set; }

    [Column("collectibles")]
    public string? Collectibles { get; set; }

    [Column("primary_guild")]
    public string? PrimaryGuild { get; set; }

    [Column("avatar_decoration_id")]
    public long? AvatarDecorationId { get; set; }

    [Column("pride_badges")]
    public string PrideBadges { get; set; } = string.Empty;

    [Column("badge_overrides")]
    public string? BadgeOverrides { get; set; }

    // Added by Database/0017_admin_users_config.sql. JSON array of profile widgets; the
    // column default is N'[]' and a CHECK requires a JSON array.
    [Column("profile_widgets")]
    public string ProfileWidgets { get; set; } = "[]";

    // Added by Database/0020_accounts_apps_extra.sql. Shared per-user JSON prefs blob
    // (email categories, notification flags). Nullable: an unset row stores NULL.
    [Column("account_preferences")]
    public string? AccountPreferences { get; set; }

    // Added by Database/0068_private_channel_settings.sql. DM/private-channel UserGuildSettings
    // blob (discord-oss User.ts:301-302); NULL until the user writes private settings.
    [Column("private_channel_settings")]
    public string? PrivateChannelSettings { get; set; }

    // Added by Database/0019_chat_accounts_extra.sql. JSON array of recent avatars;
    // NULL until the gallery records one.
    [Column("recent_avatars")]
    public string? RecentAvatars { get; set; }

    // Database/0041_storefront_gaps.sql. JSON array of equipped profile collectibles.
    // NULL until one is set; deleted store items are removed from the array.
    [Column("profile_collectibles")]
    public string? ProfileCollectibles { get; set; }

    // Database/0017_admin_users_config.sql. Nullable, no default: an explicit NULL on insert
    // is the same row the previous INSERT (which omitted the column) stored.
    [Column("account_standing")]
    public int? AccountStanding { get; set; }

    // Database/0032_ip_identity.sql. Same nullability. The column collation is BIN2, so an
    // equality comparison uses that collation without a COLLATE clause.
    [Column("registration_ip")]
    public string? RegistrationIp { get; set; }

    // Database/0044_account_profile_fields.sql. JSON object from
    // src/api/util/utility/typingIndicator.ts normalizeTypingIndicatorStyle.
    [Column("typing_indicator_style")]
    public string? TypingIndicatorStyle { get; set; }

    // Sql/0074_schema_gap_closure.sql. discord-oss User.ts:168.
    [Column("hide_premium_badge")]
    public bool HidePremiumBadge { get; set; }
}
