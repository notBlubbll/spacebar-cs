using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.raid_incidents (Database/0004_e2ee_security.sql).
[Table("raid_incidents", Schema = "dbo")]
public class RaidIncident
{
    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("type")]
    [MaxLength(32)]
    public string Type { get; set; } = string.Empty;

    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = string.Empty;

    [Column("started_at")]
    public DateTime StartedAt { get; set; }

    [Column("ended_at")]
    public DateTime? EndedAt { get; set; }

    [Column("paused_until")]
    public DateTime? PausedUntil { get; set; }

    [Column("affected_users")]
    public string AffectedUsers { get; set; } = string.Empty;

    [Column("metadata")]
    public string? Metadata { get; set; }
}
