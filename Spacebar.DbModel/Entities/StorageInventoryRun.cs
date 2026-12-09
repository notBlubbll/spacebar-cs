// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.storage_inventory_runs (Sql/0073_schema_gap_closure.sql), a twin of
// discord-oss src/database/entities/StorageInventoryRun.ts. One row per namespace inventory run.
[Table("storage_inventory_runs", Schema = "dbo")]
public sealed class StorageInventoryRun
{
    [Column("namespace")] public string Namespace { get; set; } = string.Empty;
    [Column("epoch")] public string Epoch { get; set; } = string.Empty;
    [Column("root_identity")] public string RootIdentity { get; set; } = string.Empty;
    [Column("barrier_digest")] public string BarrierDigest { get; set; } = string.Empty;
    [Column("state")] public string State { get; set; } = "running";
    [Column("phase")] public string Phase { get; set; } = "content";
    [Column("error_code")] public string? ErrorCode { get; set; }
    [Column("policy")] public string Policy { get; set; } = "{}";
    [Column("created_at")] public DateTime CreatedAt { get; set; }
    [Column("completed_at")] public DateTime? CompletedAt { get; set; }
}
