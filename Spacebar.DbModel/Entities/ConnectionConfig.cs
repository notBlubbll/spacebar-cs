using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.connection_config (Database/0001_schema.sql). String key is
// nvarchar(850) NONCLUSTERED PK.
[Table("connection_config", Schema = "dbo")]
public class ConnectionConfig
{
    [Column("key")]
    [MaxLength(850)]
    public string Key { get; set; } = string.Empty;

    [Column("value")]
    public string? Value { get; set; }
}
