using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.automod_strikes (Database/0004_e2ee_security.sql). User strikes for escalation.
[Table("automod_strikes", Schema = "dbo")]
public class AutomodStrike
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("rule")]
    [MaxLength(64)]
    public string Rule { get; set; } = string.Empty;

    [Column("log_id")]
    public long LogId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }
}
