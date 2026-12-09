using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.emojis (Database/0001_schema.sql).
[Table("emojis", Schema = "dbo")]
public class Emoji
{
    [Column("id")]
    public long Id { get; set; }

    [Column("animated")]
    public bool Animated { get; set; }

    [Column("available")]
    public bool Available { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("user_id")]
    public long? UserId { get; set; }

    [Column("managed")]
    public bool Managed { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("require_colons")]
    public bool RequireColons { get; set; }

    [Column("roles")]
    public string Roles { get; set; } = string.Empty;

    [Column("groups")]
    public string? Groups { get; set; }

    [Column("application_id")]
    public long? ApplicationId { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Emoji.ts:59.
    [Column("version")]
    public long Version { get; set; }
}
