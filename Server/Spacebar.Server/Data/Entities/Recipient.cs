using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.recipients (Database/0001_schema.sql). Surrogate bigint [id] PK, not
// a composite (channel_id, user_id) key; distinct from dbo.former_recipients
// (FormerRecipient).
[Table("recipients", Schema = "dbo")]
public class Recipient
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("closed")]
    public bool Closed { get; set; }
}
