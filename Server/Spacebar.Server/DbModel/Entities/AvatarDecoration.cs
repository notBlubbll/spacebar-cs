// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.avatar_decorations (Database/0001_schema.sql). Snowflake id is caller-supplied.
// Attribute-mapped so this conversion slice does not need an OnModelCreating hook.
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data.Entities;

[Table("avatar_decorations", Schema = "dbo")]
public sealed class AvatarDecoration
{
    [Column("id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }

    [Column("asset")]
    public string Asset { get; set; } = string.Empty;

    [Column("approved")]
    public bool Approved { get; set; }

    [Column("uploader_id")]
    public long? UploaderId { get; set; }

    [Column("public")]
    public bool Public { get; set; }

    [Column("allowed_user_ids")]
    public string AllowedUserIds { get; set; } = "[]";

    [Column("allowed_guild_ids")]
    public string AllowedGuildIds { get; set; } = "[]";

    [Column("allowed_role_ids")]
    public string AllowedRoleIds { get; set; } = "[]";
}
