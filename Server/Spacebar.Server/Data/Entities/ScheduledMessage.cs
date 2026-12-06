using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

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
}
