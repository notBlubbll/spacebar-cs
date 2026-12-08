using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.former_recipients (Database/0004_e2ee_security.sql). E2EE context sharing after leaving a DM.
[Table("former_recipients", Schema = "dbo")]
public class FormerRecipient
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("left_at")]
    public DateTime LeftAt { get; set; }
}
