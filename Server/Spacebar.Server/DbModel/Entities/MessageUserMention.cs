using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.message_user_mentions (Database/0001_schema.sql). Genuine composite
// PK over (message_id, user_id).
[Table("message_user_mentions", Schema = "dbo")]
public class MessageUserMention
{
    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }
}
