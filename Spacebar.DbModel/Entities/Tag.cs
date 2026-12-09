using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.tags (Database/0001_schema.sql). PK is the snowflake [id].
[Table("tags", Schema = "dbo")]
public class Tag
{
    [Column("id")]
    public long Id { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("moderated")]
    public bool Moderated { get; set; }

    [Column("emoji_id")]
    public long? EmojiId { get; set; }

    [Column("emoji_name")]
    public string? EmojiName { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Tag.ts:35.
    [Column("position")]
    public int Position { get; set; }
}
