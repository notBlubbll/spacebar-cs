// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.passwordless_challenges (Database/0018_auth_remainder.sql). Not present upstream as a
// standalone table: discord-oss signs a stateless JWT ("passwordless" ticket) instead. This native
// port has no equivalent of JwtKeypairManager's purpose-tagged ticket signing available outside
// Accounts/SpacebarSessions.cs (full-session tokens only), so the WebAuthn assertion state for a
// usernameless ("conditional mediation" / passwordless) login ceremony - which exists before any
// user is known, so it cannot live on a dbo.users row - is kept here instead: one row per
// in-flight ceremony, looked up by a hash of the opaque ticket handed to the client, single-use
// (deleted on redemption by AuthHardening.TakePasswordlessChallenge).
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("passwordless_challenges", Schema = "dbo")]
public sealed class PasswordlessChallenge
{
    [Column("ticket_hash")] [MaxLength(64)] public string TicketHash { get; set; } = string.Empty;
    [Column("rp")] [MaxLength(255)] public string Rp { get; set; } = string.Empty;
    [Column("origin")] [MaxLength(255)] public string Origin { get; set; } = string.Empty;
    [Column("state")] public string State { get; set; } = string.Empty;
    [Column("expires_at", TypeName = "datetime2(6)")] public DateTime ExpiresAt { get; set; }
}
