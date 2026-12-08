using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.saved_messages (Database/0006_discord_oss_more.sql):
// reminders when remind_at is set, plain bookmarks when null.
[Table("saved_messages", Schema = "dbo")]
public class SavedMessage
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("remind_at")]
    public DateTime? RemindAt { get; set; }

    [Column("notes")]
    public string? Notes { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
