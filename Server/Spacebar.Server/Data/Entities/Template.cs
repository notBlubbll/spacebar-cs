using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.templates (Database/0001_schema.sql). PK is the snowflake [id];
// [code] is nvarchar(850) with a unique index in the schema (not the key).
[Table("templates", Schema = "dbo")]
public class Template
{
    [Column("id")]
    public long Id { get; set; }

    [Column("code")]
    [MaxLength(850)]
    public string Code { get; set; } = string.Empty;

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("description")]
    public string? Description { get; set; }

    [Column("usage_count")]
    public int? UsageCount { get; set; }

    [Column("creator_id")]
    public long? CreatorId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }

    [Column("serialized_source_guild")]
    public string SerializedSourceGuild { get; set; } = string.Empty;
}
