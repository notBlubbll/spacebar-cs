using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.automod_user_state (Database/0016_admin_automod.sql). Side-state for
// per-user moderation facts dbo.users itself does not carry (suspension, join-approval
// status/reason, quarantine clearance). One row per user ever touched by the admin
// automod surface in Community/AdminAutomod.cs (raw SQL); DbSet exists for model
// validity only. Absence of a row means "never touched" for every feature that reads it.
[Table("automod_user_state", Schema = "dbo")]
public class AutomodUserState
{
    [Column("user_id")]
    public long UserId { get; set; }

    [Column("suspended_until")]
    public DateTime? SuspendedUntil { get; set; }

    [Column("quarantine_cleared_at")]
    public DateTime? QuarantineClearedAt { get; set; }

    [Column("join_status")]
    public string? JoinStatus { get; set; }

    [Column("join_reason")]
    public string? JoinReason { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
