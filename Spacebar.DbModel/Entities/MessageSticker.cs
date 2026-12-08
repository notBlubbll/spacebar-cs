using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.message_stickers (Database/0001_schema.sql). Genuine composite PK
// over (message_id, sticker_id).
[Table("message_stickers", Schema = "dbo")]
public class MessageSticker
{
    [Column("message_id")]
    public long MessageId { get; set; }

    [Column("sticker_id")]
    public long StickerId { get; set; }
}
