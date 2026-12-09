using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.user_violations (Database/0017_admin_users_config.sql). discord-oss
// 5ca66ac3 src/database/entities/UserViolation.ts: a staff-issued "classification"
// shown on the user's account standing page. actions/flagged_content are JSON arrays
// stored as nvarchar(max) (no JSON column type on SQL Server); classification_type and
// appeal_status mirror upstream's numeric enums (ClassificationType, AppealStatusValue).
[Table("user_violations", Schema = "dbo")]
public class UserViolation
{
    [Column("id")]
    public long Id { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("classification_type")]
    public int ClassificationType { get; set; }

    [Column("description")]
    public string Description { get; set; } = string.Empty;

    [Column("actions")]
    public string Actions { get; set; } = "[]";

    [Column("flagged_content")]
    public string FlaggedContent { get; set; } = "[]";

    [Column("issued_by")]
    public long? IssuedBy { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    // Clients treat a violation as active until this passes; "permanent" uses a far-future sentinel.
    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    [Column("appeal_status")]
    public int? AppealStatus { get; set; }

    [Column("appealed_at")]
    public DateTime? AppealedAt { get; set; }

    [Column("appeal_signal")]
    public int? AppealSignal { get; set; }

    [Column("appeal_user_input")]
    public string? AppealUserInput { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss UserViolation.ts:64.
    [Column("appeal_review_messages")]
    public string AppealReviewMessages { get; set; } = "[]";

    [Column("appeal_resolved_by")]
    public long? AppealResolvedBy { get; set; }
}
