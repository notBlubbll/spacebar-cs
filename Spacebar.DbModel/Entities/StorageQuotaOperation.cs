// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.storage_quota_operations (Sql/0073_schema_gap_closure.sql), a twin of
// discord-oss src/database/entities/StorageQuotaOperation.ts.
[Table("storage_quota_operations", Schema = "dbo")]
public sealed class StorageQuotaOperation
{
    [Column("namespace")] public string Namespace { get; set; } = string.Empty;
    [Column("id")] public string Id { get; set; } = string.Empty;
    [Column("path")] public string Path { get; set; } = string.Empty;
    [Column("principal")] public string Principal { get; set; } = string.Empty;
    [Column("category")] public string Category { get; set; } = string.Empty;
    [Column("upper_bytes")] public long UpperBytes { get; set; }
    [Column("prior_bytes")] public long PriorBytes { get; set; }
    [Column("prior_exists")] public bool PriorExists { get; set; }
    [Column("prior_generation")] public string PriorGeneration { get; set; } = string.Empty;
    [Column("state")] public string State { get; set; } = "reserved";
    [Column("actual_bytes")] public long? ActualBytes { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
}
