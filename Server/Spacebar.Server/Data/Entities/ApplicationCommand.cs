using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.application_commands (Database/0001_schema.sql).
[Table("application_commands", Schema = "dbo")]
public class ApplicationCommand
{
    [Column("id")]
    public long Id { get; set; }

    [Column("type")]
    public int Type { get; set; }

    [Column("application_id")]
    public long ApplicationId { get; set; }

    [Column("guild_id")]
    public long? GuildId { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("name_localizations")]
    public string? NameLocalizations { get; set; }

    [Column("description")]
    public string Description { get; set; } = string.Empty;

    [Column("description_localizations")]
    public string? DescriptionLocalizations { get; set; }

    [Column("options")]
    public string Options { get; set; } = string.Empty;

    [Column("default_member_permissions")]
    public string? DefaultMemberPermissions { get; set; }

    [Column("dm_permission")]
    public bool DmPermission { get; set; }

    [Column("permissions")]
    public string? Permissions { get; set; }

    [Column("nsfw")]
    public bool Nsfw { get; set; }

    [Column("integration_types")]
    public string? IntegrationTypes { get; set; }

    [Column("global_popularity_rank")]
    public int GlobalPopularityRank { get; set; }

    [Column("contexts")]
    public string? Contexts { get; set; }

    [Column("version")]
    public long Version { get; set; }

    [Column("handler")]
    public int Handler { get; set; }
}
