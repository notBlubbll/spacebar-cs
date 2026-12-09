// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.storage_quota_accounts (Sql/0073_schema_gap_closure.sql), a twin of
// discord-oss src/database/entities/StorageQuotaAccount.ts.
[Table("storage_quota_accounts", Schema = "dbo")]
public sealed class StorageQuotaAccount
{
    [Column("namespace")] public string Namespace { get; set; } = string.Empty;
    [Column("key")] public string Key { get; set; } = string.Empty;
    [Column("used_bytes")] public long UsedBytes { get; set; }
    [Column("reserved_bytes")] public long ReservedBytes { get; set; }
    [Column("used_objects")] public long UsedObjects { get; set; }
    [Column("reserved_objects")] public long ReservedObjects { get; set; }
    [Column("state")] public string State { get; set; } = "inventory-required";
}
