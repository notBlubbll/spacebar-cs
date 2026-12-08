using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.client_release (Database/0001_schema.sql).
[Table("client_release", Schema = "dbo")]
public class ClientRelease
{
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("pub_date")]
    public DateTime PubDate { get; set; }

    [Column("url")]
    public string Url { get; set; } = string.Empty;

    [Column("platform")]
    public string Platform { get; set; } = string.Empty;

    [Column("enabled")]
    public bool Enabled { get; set; }

    [Column("notes")]
    public string? Notes { get; set; }
}
