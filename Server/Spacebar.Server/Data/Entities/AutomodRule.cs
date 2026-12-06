using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.automod_rules (Database/0001_schema.sql). PK is the snowflake [id].
[Table("automod_rules", Schema = "dbo")]
public class AutomodRule
{
    [Column("id")]
    public long Id { get; set; }

    [Column("enabled")]
    public bool Enabled { get; set; }

    [Column("event_type")]
    public int EventType { get; set; }

    [Column("exempt_channels")]
    public string ExemptChannels { get; set; } = string.Empty;

    [Column("exempt_roles")]
    public string ExemptRoles { get; set; } = string.Empty;

    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("position")]
    public int Position { get; set; }

    [Column("trigger_type")]
    public int TriggerType { get; set; }

    [Column("trigger_metadata")]
    public string? TriggerMetadata { get; set; }

    [Column("actions")]
    public string Actions { get; set; } = string.Empty;

    [Column("creator_id")]
    public long? CreatorId { get; set; }
}
