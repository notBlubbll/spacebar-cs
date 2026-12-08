// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.announcement_messages (Database/0023_official_delivery.sql).
// Keyed on message_id, the same way upstream records a delivered announcement DM.
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("announcement_messages", Schema = "dbo")]
public sealed class AnnouncementMessage
{
    [Column("message_id"), Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long MessageId { get; set; }

    [Column("channel_id")]
    public long ChannelId { get; set; }

    [Column("user_id")]
    public long UserId { get; set; }

    [Column("announcement_id")]
    public long AnnouncementId { get; set; }
}
