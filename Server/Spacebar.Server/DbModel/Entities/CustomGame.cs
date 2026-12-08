// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.custom_games (Database/0030_providers.sql). Aliases is a JSON array.
[Table("custom_games", Schema = "dbo")]
public sealed class CustomGame
{
    [Column("id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }

    [Column("name"), MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Column("aliases")]
    public string Aliases { get; set; } = "[]";

    [Column("icon_hash"), MaxLength(255)]
    public string? IconHash { get; set; }

    [Column("cover_image_hash"), MaxLength(255)]
    public string? CoverImageHash { get; set; }

    [Column("created_by")]
    public long? CreatedBy { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
