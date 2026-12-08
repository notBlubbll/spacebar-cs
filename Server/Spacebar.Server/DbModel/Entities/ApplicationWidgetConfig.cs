// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.application_widget_configs (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/database/entities/ApplicationWidgetConfig.ts: GET/PUT/DELETE /applications/{id}/widget-config,
// POST .../assets, GET .../widget-configs (plural, public listing).
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("application_widget_configs", Schema = "dbo")]
public sealed class ApplicationWidgetConfig
{
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("config_id")] public long ConfigId { get; set; }
    [Column("surfaces")] public string Surfaces { get; set; } = "{}";
    [Column("assets")] public string Assets { get; set; } = "[]";
    [Column("is_public")] public bool IsPublic { get; set; }
    [Column("updated_at", TypeName = "datetime2(6)")] public DateTime UpdatedAt { get; set; }
}
