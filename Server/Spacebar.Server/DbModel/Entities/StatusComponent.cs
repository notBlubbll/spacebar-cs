using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.status_components (Database/0005_discord_oss_features.sql).
// Status-page component; PK is a string slug like "api"/"gateway".
[Table("status_components", Schema = "dbo")]
public class StatusComponent
{
    [Column("id")]
    [MaxLength(255)]
    public string Id { get; set; } = string.Empty;

    [Column("name")]
    [MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Column("status")]
    [MaxLength(50)]
    public string Status { get; set; } = string.Empty;

    [Column("position")]
    public int Position { get; set; }

    [Column("group_id")]
    [MaxLength(255)]
    public string? GroupId { get; set; }

    // Column default is SYSUTCDATETIME(); inserts that omit the column must not send DateTime.MinValue.
    [Column("updated_at")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime UpdatedAt { get; set; }
}
