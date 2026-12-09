using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.channels (Database/0001_schema.sql, extended by 0004 e2ee_enabled_at).
[Table("channels", Schema = "dbo")]
public class Channel
{
    [Column("id")]
    public long Id { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("name")]
    public string? Name { get; set; }

    [Column("icon")]
    public string? Icon { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("last_message_id")]
    public long? LastMessageId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("parent_id")]
    public long? ParentId { get; set; }

    [Column("owner_id")]
    public long? OwnerId { get; set; }

    [Column("default_auto_archive_duration")]
    public int? DefaultAutoArchiveDuration { get; set; }

    [Column("permission_overwrites")]
    public string? PermissionOverwrites { get; set; }

    [Column("video_quality_mode")]
    public int? VideoQualityMode { get; set; }

    // Sql/0071_channel_member_parity.sql. Voice/stage region override.
    [Column("rtc_region")]
    public string? RtcRegion { get; set; }

    [Column("bitrate")]
    public int? Bitrate { get; set; }

    [Column("user_limit")]
    public int? UserLimit { get; set; }

    [Column("nsfw")]
    public bool Nsfw { get; set; }

    [Column("rate_limit_per_user")]
    public int? RateLimitPerUser { get; set; }

    [Column("topic")]
    public string? Topic { get; set; }

    [Column("retention_policy_id")]
    public string? RetentionPolicyId { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    [Column("default_thread_rate_limit_per_user")]
    public int? DefaultThreadRateLimitPerUser { get; set; }

    [Column("thread_metadata")]
    public string? ThreadMetadata { get; set; }

    [Column("member_count")]
    public int? MemberCount { get; set; }

    [Column("message_count")]
    public int? MessageCount { get; set; }

    [Column("total_message_sent")]
    public int? TotalMessageSent { get; set; }

    [Column("applied_tags")]
    public string? AppliedTags { get; set; }

    [Column("last_pin_timestamp")]
    public DateTime? LastPinTimestamp { get; set; }

    [Column("status")]
    public string? Status { get; set; }

    [Column("e2ee_enabled_at")]
    public DateTime? E2eeEnabledAt { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Channel.ts:33,223-229.
    [Column("version")]
    public long Version { get; set; }

    [Column("default_sort_order")]
    public int? DefaultSortOrder { get; set; }

    [Column("default_forum_layout")]
    public int? DefaultForumLayout { get; set; }

    [Column("default_tag_setting")]
    public string? DefaultTagSetting { get; set; }
}
