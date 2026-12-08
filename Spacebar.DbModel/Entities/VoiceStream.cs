using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.streams (Database/0001_schema.sql). Named VoiceStream (not Stream) to
// avoid any ambiguity with System.IO.Stream.
[Table("streams", Schema = "dbo")]
public class VoiceStream
{
    [Column("id")]
    public long Id { get; set; }

    [Column("owner_id")]
    public long OwnerId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("endpoint")]
    public string Endpoint { get; set; } = string.Empty;
}
