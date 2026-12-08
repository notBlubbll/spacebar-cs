using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.raid_events (Database/0004_e2ee_security.sql). Individual events within an incident.
[Table("raid_events", Schema = "dbo")]
public class RaidEvent
{
    [Column("id")]
    public long Id { get; set; }

    [Column("incident_id")]
    public long IncidentId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("event_type")]
    [MaxLength(32)]
    public string EventType { get; set; } = string.Empty;

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
