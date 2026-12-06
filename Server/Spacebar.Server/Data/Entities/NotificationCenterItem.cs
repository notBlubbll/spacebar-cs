// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.notification_center_items (Database/0020_accounts_apps_extra.sql). GET
// /users/@me/notification-center/items upstream (src/api/routes/users/@me/notification-center/items.ts)
// is a fixture stub ({items:[],cursor:null,has_more:false}); this port keeps a real backing table so the
// inbox is a genuine dismissible, paginated feed instead of a permanently empty response.
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("notification_center_items", Schema = "dbo")]
public sealed class NotificationCenterItem
{
    [Column("id")] public long Id { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("type")] public string Type { get; set; } = string.Empty;
    [Column("body")] public string Body { get; set; } = "{}";
    [Column("created_at", TypeName = "datetime2(6)")] public DateTime CreatedAt { get; set; }
    [Column("dismissed_at", TypeName = "datetime2(6)")] public DateTime? DismissedAt { get; set; }
}
