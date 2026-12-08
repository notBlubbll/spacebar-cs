using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.staff_audit_log (Database/0005_discord_oss_features.sql).
// Staff-side audit trail; [target_id] is a string here, unlike dbo.audit_logs.
[Table("staff_audit_log", Schema = "dbo")]
public class StaffAuditLog
{
    [Column("id")]
    public long Id { get; set; }

    [Column("actor_id")]
    public long ActorId { get; set; }

    [Column("action")]
    [MaxLength(255)]
    public string Action { get; set; } = string.Empty;

    [Column("area")]
    [MaxLength(100)]
    public string Area { get; set; } = string.Empty;

    [Column("action_type")]
    public int ActionType { get; set; }

    [Column("target_id")]
    [MaxLength(255)]
    public string? TargetId { get; set; }

    [Column("options")]
    public string? Options { get; set; }

    [Column("changes")]
    public string? Changes { get; set; }

    // Column default is SYSUTCDATETIME(); inserts that omit the column must not send DateTime.MinValue.
    [Column("created_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime CreatedAt { get; set; }
}
