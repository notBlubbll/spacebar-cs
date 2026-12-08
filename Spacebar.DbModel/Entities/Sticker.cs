using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.stickers (Database/0001_schema.sql).
[Table("stickers", Schema = "dbo")]
public class Sticker
{
    [Column("id")]
    public long Id { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Column("available")]
    public bool? Available { get; set; }

    [Column("tags")]
    public string? Tags { get; set; }

    [Column("pack_id")]
    public long? PackId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("format_type")]
    public int FormatType { get; set; }

    // Database/0036_store_catalog.sql. The picker orders a pack's stickers by sort_value, then id.
    [Column("sort_value")]
    public int? SortValue { get; set; }

    [Column("version")]
    public long Version { get; set; }
}
