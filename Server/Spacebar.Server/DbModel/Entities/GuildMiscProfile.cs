// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_misc_profiles (Database/0021_guild_misc_activities.sql). Side table
// for the fields discord-oss keeps on Guild.profile / Guild.discovery_metadata JSONB
// columns that our dbo.guilds table does not have (tag/badge/visibility/traits/discovery
// metadata blob); dbo.guilds.primary_category_id already exists and stays authoritative
// for the primary discovery category. One row per guild, created lazily on first PATCH.
[Table("guild_misc_profiles", Schema = "dbo")]
public sealed class GuildMiscProfile
{
    [Column("guild_id")] public long GuildId { get; set; }
    [Column("tag"), MaxLength(32)] public string? Tag { get; set; }
    [Column("badge")] public int? Badge { get; set; }
    [Column("badge_color_primary"), MaxLength(16)] public string? BadgeColorPrimary { get; set; }
    [Column("badge_color_secondary"), MaxLength(16)] public string? BadgeColorSecondary { get; set; }
    [Column("visibility")] public int Visibility { get; set; } = 1;
    [Column("brand_color_primary"), MaxLength(16)] public string? BrandColorPrimary { get; set; }
    [Column("game_application_ids")] public string GameApplicationIds { get; set; } = "[]";
    [Column("traits")] public string Traits { get; set; } = "[]";
    [Column("discovery_metadata")] public string DiscoveryMetadata { get; set; } = "{}";
    [Column("discovery_category_ids")] public string DiscoveryCategoryIds { get; set; } = "[]";
}
