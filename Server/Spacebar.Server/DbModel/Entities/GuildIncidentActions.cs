using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_incident_actions (Database/0012_guild_space.sql). One row per guild, keyed on
// guild_id (1:1 with dbo.guilds, same shape as GuildRaidState). discord-oss
// 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 PUT /guilds/:id/incident-actions: mod-triggered
// invite/DM lockdown pauses (distinct from, but kept in sync with, Security/RaidProtection's
// automatic raid-detected pauses).
[Table("guild_incident_actions", Schema = "dbo")]
public class GuildIncidentActions
{
    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("invites_disabled_until")]
    public DateTime? InvitesDisabledUntil { get; set; }

    [Column("dms_disabled_until")]
    public DateTime? DmsDisabledUntil { get; set; }

    [Column("lockdown_duration_hours")]
    public int? LockdownDurationHours { get; set; }

    [Column("dm_spam_detected_at")]
    public DateTime? DmSpamDetectedAt { get; set; }

    [Column("raid_detected_at")]
    public DateTime? RaidDetectedAt { get; set; }
}
