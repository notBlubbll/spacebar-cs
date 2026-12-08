using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.status_incidents (Database/0005_discord_oss_features.sql).
// [updates] and [component_ids] hold JSON arrays; scheduled_* are maintenance windows.
[Table("status_incidents", Schema = "dbo")]
public class StatusIncident
{
    [Column("id")]
    [MaxLength(255)]
    public string Id { get; set; } = string.Empty;

    [Column("name")]
    [MaxLength(500)]
    public string Name { get; set; } = string.Empty;

    [Column("impact")]
    [MaxLength(50)]
    public string Impact { get; set; } = string.Empty;

    [Column("status")]
    [MaxLength(50)]
    public string Status { get; set; } = string.Empty;

    [Column("updates")]
    public string Updates { get; set; } = string.Empty;

    [Column("component_ids")]
    public string ComponentIds { get; set; } = string.Empty;

    [Column("scheduled_for")]
    public DateTime? ScheduledFor { get; set; }

    [Column("scheduled_until")]
    public DateTime? ScheduledUntil { get; set; }

    // Column defaults are SYSUTCDATETIME(); inserts that omit the columns must not send DateTime.MinValue.
    [Column("created_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime CreatedAt { get; set; }

    [Column("updated_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime UpdatedAt { get; set; }

    [Column("resolved_at")]
    public DateTime? ResolvedAt { get; set; }
}
