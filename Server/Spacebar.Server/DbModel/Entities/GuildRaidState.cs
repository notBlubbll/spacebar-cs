using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.guild_raid_state (Database/0004_e2ee_security.sql). Join/DM velocity per guild, keyed on guild_id.
[Table("guild_raid_state", Schema = "dbo")]
public class GuildRaidState
{
    [Column("guild_id")]
    public long GuildId { get; set; }

    [Column("invites_paused_until")]
    public DateTime? InvitesPausedUntil { get; set; }

    [Column("dms_paused_until")]
    public DateTime? DmsPausedUntil { get; set; }

    [Column("join_window_start")]
    public DateTime? JoinWindowStart { get; set; }

    [Column("join_count")]
    public int JoinCount { get; set; }

    [Column("dm_window_start")]
    public DateTime? DmWindowStart { get; set; }

    [Column("dm_count")]
    public int DmCount { get; set; }
}
