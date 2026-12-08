using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.badges (Database/0001_schema.sql).
[Table("badges", Schema = "dbo")]
public class Badge
{
    [Column("id")]
    [MaxLength(850)]
    public string Id { get; set; } = string.Empty;

    [Column("description")]
    public string Description { get; set; } = string.Empty;

    [Column("icon")]
    public string Icon { get; set; } = string.Empty;

    [Column("link")]
    public string? Link { get; set; }
}
