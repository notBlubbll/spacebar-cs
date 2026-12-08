// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.email_changes (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/api/util/utility/EmailChange.ts: one pending verification code per user, replaced on every
// PUT /users/@me/email resend.
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("email_changes", Schema = "dbo")]
public sealed class EmailChange
{
    [Column("user_id")] public long UserId { get; set; }
    [Column("code_hash")] public byte[] CodeHash { get; set; } = [];
    [Column("created_at", TypeName = "datetime2(6)")] public DateTime CreatedAt { get; set; }
    [Column("expires_at", TypeName = "datetime2(6)")] public DateTime ExpiresAt { get; set; }
    [Column("attempts")] public int Attempts { get; set; }
}
