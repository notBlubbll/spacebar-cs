using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.read_states (Database/0001_schema.sql). Single-column bigint [id] PK
// (not the (channel_id, user_id) pair some audits guessed); user_id is NOT NULL but
// channel_id is nullable: non-channel feature read states (read_state_type != CHANNEL,
// e.g. an acknowledged user feature) are stored with channel_id NULL and resource_id set.
// The unique/index relationship is left unmodeled, matching the core tables.
[Table("read_states", Schema = "dbo")]
public class ReadState
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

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
