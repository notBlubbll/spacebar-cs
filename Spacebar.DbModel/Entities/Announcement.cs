// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.announcements (Database/0023_official_delivery.sql).
// Keys are attributes because SpacebarDbContext.OnModelCreating is parent-owned and
// cannot grow a hook for this conversion.
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("announcements", Schema = "dbo")]
public sealed class Announcement
{
    [Column("id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }

    [Column("title"), MaxLength(200)]
    public string? Title { get; set; }

    [Column("body")]
    public string Body { get; set; } = string.Empty;

    [Column("audience"), MaxLength(16)]
    public string Audience { get; set; } = string.Empty;

    [Column("sent_by")]
    public long? SentBy { get; set; }

    [Column("recipient_count")]
    public int RecipientCount { get; set; }

    [Column("attachment_count")]
    public int AttachmentCount { get; set; }

    [Column("durable")]
    public bool Durable { get; set; }

    // Column default is SYSUTCDATETIME(). ValueGeneratedOnAdd omits the column on INSERT
    // and reads it back, so two announcements created back-to-back stay in server-clock order.
    // Do not assign CreatedAt before SaveChanges: a non-default value would be written instead.
    [Column("created_at", TypeName = "datetime2(6)")]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public DateTime CreatedAt { get; set; }
}
