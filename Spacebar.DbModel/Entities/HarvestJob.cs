// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.harvest_jobs (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/api/util/utility/harvest.ts Harvest/HarvestRecord, scoped down to this port's GDPR export slice
// (one pending job per user; [file_key] points into the existing MediaStore object store).
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("harvest_jobs", Schema = "dbo")]
public sealed class HarvestJob
{
    [Column("id")] public long Id { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("status")] public string Status { get; set; } = "pending";
    [Column("backends")] public string Backends { get; set; } = "[]";
    [Column("file_key")] public string? FileKey { get; set; }
    // Column default is SYSUTCDATETIME(); EF must not send a client clock value for it.
    [Column("requested_at", TypeName = "datetime2(6)")]
    [DatabaseGenerated(DatabaseGeneratedOption.Computed)]
    public DateTime RequestedAt { get; set; }

    [Column("completed_at", TypeName = "datetime2(6)")] public DateTime? CompletedAt { get; set; }
}
