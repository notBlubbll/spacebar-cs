// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

// Mirrors dbo.storage_inventory_work (Sql/0073_schema_gap_closure.sql), a twin of
// discord-oss src/database/entities/StorageInventoryWork.ts.
[Table("storage_inventory_work", Schema = "dbo")]
public sealed class StorageInventoryWork
{
    [Column("namespace")] public string Namespace { get; set; } = string.Empty;
    [Column("kind")] public string Kind { get; set; } = string.Empty;
    [Column("path")] public string Path { get; set; } = string.Empty;
    [Column("epoch")] public string Epoch { get; set; } = string.Empty;
    [Column("identity")] public string Identity { get; set; } = string.Empty;
    [Column("cursor")] public long Cursor { get; set; }
    [Column("prefix")] public string Prefix { get; set; } = string.Empty;
    [Column("state")] public string State { get; set; } = "pending";
}
