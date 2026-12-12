using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.roles (Database/0001_schema.sql).
[Table("roles", Schema = "dbo")]
public class Role
{
    [Column("id")]
    public long Id { get; set; }

    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("color")]
    public int Color { get; set; }

    [Column("hoist")]
    public bool Hoist { get; set; }

    [Column("managed")]
    public bool Managed { get; set; }

    [Column("mentionable")]
    public bool Mentionable { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("permissions")]
    public string Permissions { get; set; } = string.Empty;

    [Column("position")]
    public int Position { get; set; }

    [Column("icon")]
    public string? Icon { get; set; }

    [Column("unicode_emoji")]
    public string? UnicodeEmoji { get; set; }

    [Column("tags")]
    public string? Tags { get; set; }

    [Column("flags")]
    public int Flags { get; set; }

    [Column("colors")]
    public string Colors { get; set; } = string.Empty;

    // Sql/0087_role_hoist_position.sql. Rigel's independent hoist ordering.
    [Column("hoist_position")]
    public int? HoistPosition { get; set; }

    // Sql/0073_schema_gap_closure.sql. discord-oss Role.ts:62.
    [Column("version")]
    public long Version { get; set; }
}
