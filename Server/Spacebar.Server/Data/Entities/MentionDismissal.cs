// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors discord-oss 5ca66ac3 src/database/entities/MentionDismissal.ts (table "mention_dismissals"
// both there and here). Composite (user_id, message_id) key: a dismissal is per-viewer, per-message.
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("mention_dismissals", Schema = "dbo")]
public sealed class MentionDismissal
{
    [Column("user_id")] public long UserId { get; set; }
    [Column("message_id")] public long MessageId { get; set; }
    [Column("dismissed_at", TypeName = "datetime2(6)")] public DateTime DismissedAt { get; set; }
}
