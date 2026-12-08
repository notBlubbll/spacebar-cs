using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.embed_cache (Database/0001_schema.sql).
[Table("embed_cache", Schema = "dbo")]
public class EmbedCache
{
    [Column("id")]
    public long Id { get; set; }

    [Column("url")]
    public string Url { get; set; } = string.Empty;

    [Column("embed")]
    public string? Embed { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("embeds")]
    public string? Embeds { get; set; }
}
