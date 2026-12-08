// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.announcement_deliveries (Database/0023_official_delivery.sql).
// Composite primary key (announcement_id, user_id). No foreign keys: the schema leaves
// both references unenforced so SQL Server does not reject a second cascade path.
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server.Data.Entities;

[Table("announcement_deliveries", Schema = "dbo")]
[PrimaryKey(nameof(AnnouncementId), nameof(UserId))]
public sealed class AnnouncementDelivery
{
    [Column("announcement_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long AnnouncementId { get; set; }

    [Column("user_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long UserId { get; set; }

    [Column("status"), MaxLength(16)]
    public string Status { get; set; } = "queued";

    [Column("attempts")]
    public int Attempts { get; set; }

    [Column("next_retry_at")]
    public DateTime NextRetryAt { get; set; }

    [Column("last_error"), MaxLength(256)]
    public string? LastError { get; set; }

    [Column("lease_token"), MaxLength(64)]
    public string? LeaseToken { get; set; }

    [Column("message_id")]
    public long? MessageId { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
