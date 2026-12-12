using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// discord-oss src/database/entities/ScheduledMessage.ts:6-13. Stored in dbo.scheduled_messages.state.
public enum ScheduledMessageState : short
{
    Scheduled = 0,
    ErrorScheduledMessagesDisabled = 1,
    ErrorUserNotFound = 2,
    ErrorUserCannotUseScheduledMessages = 3,
    ErrorChannelNotFound = 4,
    ErrorSendFailed = 5,
}

// Mirrors dbo.scheduled_messages (Database/0006_discord_oss_more.sql).
[Table("scheduled_messages", Schema = "dbo")]
public class ScheduledMessage
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("content")]
    public string Content { get; set; } = string.Empty;

    [Column("send_at")]
    public DateTime SendAt { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss ScheduledMessage.ts:68-81.
    [Column("payload")]
    public string? Payload { get; set; }

    [Column("state")]
    public short State { get; set; }

    [Column("claim_token")]
    public Guid? ClaimToken { get; set; }

    [Column("claim_until")]
    public DateTime? ClaimUntil { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }
}
