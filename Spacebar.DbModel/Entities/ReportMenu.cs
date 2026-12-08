using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.report_menus (Database/0001_schema.sql). Column casing is preserved
// exactly as declared in the SQL.
[Table("report_menus", Schema = "dbo")]
public class ReportMenu
{
    [Column("id")]
    public long Id { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("variant")]
    public string Variant { get; set; } = string.Empty;

    [Column("is_current")]
    public bool IsCurrent { get; set; }

    [Column("inherits")]
    public string? Inherits { get; set; }

    [Column("content")]
    public string Content { get; set; } = string.Empty;
}
