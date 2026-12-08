using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.status_metrics (Database/0005_discord_oss_features.sql).
// Uptime samples per component; [value] is a float (SQL) column.
[Table("status_metrics", Schema = "dbo")]
public class StatusMetric
{
    [Column("id")]
    public long Id { get; set; }

    [Column("component_id")]
    [MaxLength(255)]
    public string ComponentId { get; set; } = string.Empty;

    [Column("metric_type")]
    [MaxLength(50)]
    public string MetricType { get; set; } = string.Empty;

    [Column("value")]
    public double Value { get; set; }

    [Column("recorded_at")]
    public DateTime RecordedAt { get; set; }
}
