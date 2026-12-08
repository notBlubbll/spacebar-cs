using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.staff_role_members (Database/0005_discord_oss_features.sql).
// Composite PK ([user_id], [role_id]); role delete cascades in the schema.
[Table("staff_role_members", Schema = "dbo")]
public class StaffRoleMember
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("role_id")]
    public long RoleId { get; set; }

    [Column("assigned_by")]
    public long? AssignedBy { get; set; }

    [Column("assigned_at")]
    public DateTime AssignedAt { get; set; }
}
