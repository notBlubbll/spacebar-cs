// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.account_appeals (Database/0018_auth_remainder.sql). A deliberately simplified stand-in
// for discord-oss's full automod suspension/appeal workflow (src/api/routes/auth/appeal.ts), which
// depends on account_standing/suspended_until/join_status fields and a moderator appeals queue that
// do not exist anywhere in this port (that surface is the separate, much larger "Admin API" gap -
// automod admin/reports/appeals - tracked for a different slice). This table only records one
// pending appeal message per disabled account for a human moderator to read later; there is no
// MFA-gated appeal-ticket exchange and no automated accept/reject.
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("account_appeals", Schema = "dbo")]
public sealed class AccountAppeal
{
    [Column("id")] public long Id { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("message")] [MaxLength(1000)] public string Message { get; set; } = string.Empty;
    [Column("created_at", TypeName = "datetime2(6)")] public DateTime CreatedAt { get; set; }
}
