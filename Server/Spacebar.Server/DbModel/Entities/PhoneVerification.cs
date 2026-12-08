// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.phone_verifications (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/api/util/utility/phoneVerification.ts: keyed by the normalized phone number, not the user --
// POST /phone-verifications/verify runs with authentication optional (pre-account verification).
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("phone_verifications", Schema = "dbo")]
public sealed class PhoneVerification
{
    [Column("phone")] [MaxLength(32)] public string Phone { get; set; } = string.Empty;
    [Column("user_id")] public long? UserId { get; set; }
    [Column("code_hash")] public byte[] CodeHash { get; set; } = [];
    [Column("created_at", TypeName = "datetime2(6)")] public DateTime CreatedAt { get; set; }
    [Column("expires_at", TypeName = "datetime2(6)")] public DateTime ExpiresAt { get; set; }
    [Column("attempts")] public int Attempts { get; set; }
}
