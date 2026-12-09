// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.storage_quota_objects (Sql/0073_schema_gap_closure.sql), a twin of
// discord-oss src/database/entities/StorageQuotaObject.ts.
[Table("storage_quota_objects", Schema = "dbo")]
public sealed class StorageQuotaObject
{
    [Column("namespace")] public string Namespace { get; set; } = string.Empty;
    [Column("path")] public string Path { get; set; } = string.Empty;
    [Column("principal")] public string Principal { get; set; } = string.Empty;
    [Column("category")] public string Category { get; set; } = string.Empty;
    [Column("bytes")] public long Bytes { get; set; }
    [Column("generation")] public string Generation { get; set; } = string.Empty;
    [Column("pending_operation")] public string? PendingOperation { get; set; }
    [Column("state")] public string State { get; set; } = "reserved";
}
