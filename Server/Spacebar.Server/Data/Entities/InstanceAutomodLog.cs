using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.instance_automod_log (Database/0004_e2ee_security.sql).
[Table("instance_automod_log", Schema = "dbo")]
public class InstanceAutomodLog
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("channel_id")]
    public long? ChannelId { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }

    [Column("rule")]
    [MaxLength(64)]
    public string Rule { get; set; } = string.Empty;

    [Column("action")]
    [MaxLength(32)]
    public string Action { get; set; } = string.Empty;

    [Column("would_action")]
    [MaxLength(32)]
    public string? WouldAction { get; set; }

    [Column("source")]
    [MaxLength(32)]
    public string Source { get; set; } = string.Empty;

    [Column("matched_content")]
    public string? MatchedContent { get; set; }

    [Column("metadata")]
    public string? Metadata { get; set; }

    [Column("reversed")]
    public bool Reversed { get; set; }

    [Column("reversed_by")]
    public long? ReversedBy { get; set; }

    [Column("reversed_at")]
    public DateTime? ReversedAt { get; set; }

    [Column("false_positive")]
    public bool FalsePositive { get; set; }

    [Column("suspended_until")]
    public DateTime? SuspendedUntil { get; set; }

    [Column("deleted_messages")]
    public int? DeletedMessages { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
