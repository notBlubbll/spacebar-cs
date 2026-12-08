using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.staff_roles (Database/0005_discord_oss_features.sql). Rights is
// the discord-oss-style rights bitmask; four seed rows exist in the schema.
[Table("staff_roles", Schema = "dbo")]
public class StaffRole
{
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    [MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [Column("color")]
    public int? Color { get; set; }

    [Column("rights")]
    public long Rights { get; set; }

    [Column("position")]
    public int Position { get; set; }

    [Column("show_badge")]
    public bool ShowBadge { get; set; }

    // Column default is SYSUTCDATETIME(); inserts that omit the column must not send DateTime.MinValue.
    [Column("created_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime CreatedAt { get; set; }
}
