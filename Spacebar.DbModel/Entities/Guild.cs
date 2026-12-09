using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guilds (Database/0001_schema.sql, extended by 0006 theme columns).
[Table("guilds", Schema = "dbo")]
public class Guild
{
    [Column("id")]
    public long Id { get; set; }

    [Column("afk_channel_id")]
    public long? AfkChannelId { get; set; }

    [Column("afk_timeout")]
    public int? AfkTimeout { get; set; }

    [Column("banner")]
    public string? Banner { get; set; }

    [Column("default_message_notifications")]
    public int? DefaultMessageNotifications { get; set; }

    [Column("description")]
    public string? Description { get; set; }

    [Column("discovery_splash")]
    public string? DiscoverySplash { get; set; }

    // Added by Database/0026_guild_analytics.sql; used by Media/ImageFilesSweepWorker.cs for the
    // home-headers reference check (upstream Guild.home_header).
    [Column("home_header")]
    public string? HomeHeader { get; set; }

    [Column("explicit_content_filter")]
    public int? ExplicitContentFilter { get; set; }

    [Column("features")]
    public string Features { get; set; } = string.Empty;

    [Column("primary_category_id")]
    public short? PrimaryCategoryId { get; set; }

    [Column("icon")]
    public string? Icon { get; set; }

    [Column("large")]
    public bool Large { get; set; }

    [Column("max_members")]
    public int? MaxMembers { get; set; }

    [Column("max_presences")]
    public int? MaxPresences { get; set; }

    [Column("max_video_channel_users")]
    public int? MaxVideoChannelUsers { get; set; }

    [Column("member_count")]
    public int? MemberCount { get; set; }

    [Column("presence_count")]
    public int? PresenceCount { get; set; }

    [Column("template_id")]
    public long? TemplateId { get; set; }

    [Column("mfa_level")]
    public int? MfaLevel { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("owner_id")]
    public long? OwnerId { get; set; }

    [Column("preferred_locale")]
    public string? PreferredLocale { get; set; }

    [Column("premium_subscription_count")]
    public int? PremiumSubscriptionCount { get; set; }

    [Column("premium_tier")]
    public int PremiumTier { get; set; }

    [Column("public_updates_channel_id")]
    public long? PublicUpdatesChannelId { get; set; }

    [Column("rules_channel_id")]
    public long? RulesChannelId { get; set; }

    [Column("region")]
    public string? Region { get; set; }

    [Column("splash")]
    public string? Splash { get; set; }

    [Column("system_channel_id")]
    public long? SystemChannelId { get; set; }

    [Column("system_channel_flags")]
    public int? SystemChannelFlags { get; set; }

    [Column("safety_alerts_channel_id")]
    public long? SafetyAlertsChannelId { get; set; }

    [Column("unavailable")]
    public bool Unavailable { get; set; }

    [Column("verification_level")]
    public int? VerificationLevel { get; set; }

    [Column("welcome_screen")]
    public string WelcomeScreen { get; set; } = string.Empty;

    [Column("widget_channel_id")]
    public long? WidgetChannelId { get; set; }

    [Column("widget_enabled")]
    public bool WidgetEnabled { get; set; }

    [Column("nsfw_level")]
    public int? NsfwLevel { get; set; }

    [Column("nsfw")]
    public bool Nsfw { get; set; }

    [Column("parent")]
    public string? Parent { get; set; }

    [Column("premium_progress_bar_enabled")]
    public bool? PremiumProgressBarEnabled { get; set; }

    [Column("channel_ordering")]
    public string ChannelOrdering { get; set; } = string.Empty;

    [Column("discovery_weight")]
    public int DiscoveryWeight { get; set; }

    [Column("discovery_excluded")]
    public bool DiscoveryExcluded { get; set; }

    [Column("theme_colors")]
    public string? ThemeColors { get; set; }

    [Column("theme_gradient_angle")]
    public double? ThemeGradientAngle { get; set; }

    [Column("theme_base_mix")]
    public string? ThemeBaseMix { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Guild.ts:375,384.
    [Column("channels_version")]
    public long ChannelsVersion { get; set; }

    [Column("vanity_url_code")]
    public string? VanityUrlCode { get; set; }
}
