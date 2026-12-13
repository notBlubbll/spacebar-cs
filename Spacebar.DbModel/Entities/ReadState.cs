using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.read_states (Database/0001_schema.sql, then 0088_read_state_resources.sql).
// Single-column bigint [id] PK (not the (channel_id, user_id) pair some audits guessed).
// channel_id is nullable since 0088: a non-channel read state (read_state_type other than 0:
// guild events, notification center, guild home, onboarding, message requests) keeps its
// resource in resource_id and leaves channel_id NULL, so the channel FK stays satisfied only
// for channel rows. The unique indexes are partial and left unmodeled, matching the core tables.
[Table("read_states", Schema = "dbo")]
public class ReadState
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("resource_id")]
    public long? ResourceId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("last_message_id")]
    public long? LastMessageId { get; set; }

    [Column("notifications_cursor")]
    public string? NotificationsCursor { get; set; }

    [Column("last_pin_timestamp")]
    public DateTime? LastPinTimestamp { get; set; }

    [Column("mention_count")]
    public int MentionCount { get; set; }

    [Column("last_acked_id")]
    public long? LastAckedId { get; set; }

    [Column("badge_count")]
    public int BadgeCount { get; set; }

    [Column("read_state_type")]
    public int ReadStateType { get; set; }

    [Column("flags")]
    public int Flags { get; set; }
}
