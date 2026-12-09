using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.members (Database/0001_schema.sql). PK is the sequence-backed [index],
// not the user id; (id, guild_id) is only a unique index.
[Table("members", Schema = "dbo")]
public class Member
{
    [Column("index")]
    public int Index { get; set; }

    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("nick")]
    public string? Nick { get; set; }

    [Column("joined_at")]
    public DateTime JoinedAt { get; set; }

    [Column("premium_since")]
    public long? PremiumSince { get; set; }

    [Column("deaf")]
    public bool Deaf { get; set; }

    [Column("mute")]
    public bool Mute { get; set; }

    [Column("pending")]
    public bool Pending { get; set; }

    [Column("settings")]
    public string Settings { get; set; } = string.Empty;

    [Column("last_message_id")]
    public long? LastMessageId { get; set; }

    [Column("joined_by")]
    public string? JoinedBy { get; set; }

    [Column("avatar")]
    public string? Avatar { get; set; }

    [Column("banner")]
    public string? Banner { get; set; }

    [Column("bio")]
    public string Bio { get; set; } = string.Empty;

    [Column("theme_colors")]
    public string? ThemeColors { get; set; }

    [Column("pronouns")]
    public string? Pronouns { get; set; }

    [Column("communication_disabled_until")]
    public DateTime? CommunicationDisabledUntil { get; set; }

    [Column("unusual_dm_activity_until")]
    public DateTime? UnusualDmActivityUntil { get; set; }

    [Column("source_invite_code")]
    public string? SourceInviteCode { get; set; }

    [Column("join_source_type")]
    public int? JoinSourceType { get; set; }

    [Column("inviter_id")]
    public long? InviterId { get; set; }

    // Sql/0071_channel_member_parity.sql. Supplemental member projection (always null upstream).
    [Column("integration_type")]
    public int? IntegrationType { get; set; }

    [Column("avatar_decoration_data")]
    public string? AvatarDecorationData { get; set; }

    [Column("display_name_styles")]
    public string? DisplayNameStyles { get; set; }

    [Column("collectibles")]
    public string? Collectibles { get; set; }

    // Database/0041_storefront_gaps.sql. Same array as users.profile_collectibles.
    [Column("profile_collectibles")]
    public string? ProfileCollectibles { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Member.ts:133-141.
    [Column("onboarding_responses")]
    public string? OnboardingResponses { get; set; }

    [Column("completed_new_member_actions")]
    public string? CompletedNewMemberActions { get; set; }
}
