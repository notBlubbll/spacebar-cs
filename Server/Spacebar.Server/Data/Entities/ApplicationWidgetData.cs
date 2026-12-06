// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.application_widget_data (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/database/entities/ApplicationIdentity.ts: per-user values for an application's profile widget
// ("data" value_type fields), set by the app's bot or by the account owner.
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("application_widget_data", Schema = "dbo")]
public sealed class ApplicationWidgetData
{
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("user_id")] public long UserId { get; set; }
    [Column("username")] public string? Username { get; set; }
    [Column("data")] public string Data { get; set; } = "{}";
    [Column("updated_at", TypeName = "datetime2(6)")] public DateTime UpdatedAt { get; set; }
}
