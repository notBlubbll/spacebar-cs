using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.message_channel_mentions (Database/0001_schema.sql). Genuine composite
// PK over (message_id, channel_id).
[Table("message_channel_mentions", Schema = "dbo")]
public class MessageChannelMention
{
    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }
}
