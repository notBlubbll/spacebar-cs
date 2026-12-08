using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.categories (Database/0001_schema.sql). PK is the smallint [id] filled
// by the NEXT VALUE FOR sequence default.
[Table("categories", Schema = "dbo")]
public class Category
{
    [Column("id")]
    public short Id { get; set; }

    [Column("name")]
    public string? Name { get; set; }

    [Column("localizations")]
    public string Localizations { get; set; } = string.Empty;

    [Column("is_primary")]
    public bool? IsPrimary { get; set; }

    [Column("icon")]
    public string? Icon { get; set; }
}
