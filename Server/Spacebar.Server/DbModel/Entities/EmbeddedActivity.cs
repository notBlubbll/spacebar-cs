// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.embedded_activities (Database/0021_guild_misc_activities.sql), a
// simplified twin of discord-oss's EmbeddedActivity entity (src/database/entities):
// one row per application once it is embed-enabled (APPLICATION_EMBEDDED flag, 1<<17).
// Upstream also tracks builtin activities (whiteboard) and per-activity asset lists;
// those subsystems are not ported here (documented simplification).
[Table("embedded_activities", Schema = "dbo")]
public sealed class EmbeddedActivity
{
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("on_shelf")] public bool OnShelf { get; set; }
    [Column("shelf_rank")] public int ShelfRank { get; set; } = 1000;
    [Column("config")] public string Config { get; set; } = "{}";

    // 0034_application_assets.sql. NOT NULL default '[]'.
    [Column("url_mappings")] public string UrlMappings { get; set; } = "[]";

    [Column("assets")] public string Assets { get; set; } = "[]";
}
