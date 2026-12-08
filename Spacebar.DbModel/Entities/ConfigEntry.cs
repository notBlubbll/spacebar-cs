using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.config (Database/0001_schema.sql). PK is the [key] string; the
// class avoids the reserved-ish "Config" name. Value holds a JSON document.
[Table("config", Schema = "dbo")]
public class ConfigEntry
{
    [Column("key")]
    [MaxLength(850)]
    public string Key { get; set; } = string.Empty;

    [Column("value")]
    public string? Value { get; set; }
}
