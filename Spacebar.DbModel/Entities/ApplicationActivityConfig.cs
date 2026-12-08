// SPDX-License-Identifier: AGPL-3.0-or-later
// Mirrors dbo.application_activity_configs (Database/0020_accounts_apps_extra.sql). discord-oss 5ca66ac3
// src/api/routes/applications/#application_id/embedded-activity-config.ts, scoped per application
// (owner-authenticated) rather than per in-flight embedded-activity launch: the activities launch plane
// itself is a separate, not-yet-ported slice (see .opencode-findings/missed-routes.md).
using System.ComponentModel.DataAnnotations.Schema;

namespace Spacebar.Server.Data.Entities;

[Table("application_activity_configs", Schema = "dbo")]
public sealed class ApplicationActivityConfig
{
    [Column("application_id")] public long ApplicationId { get; set; }
    [Column("supported_platforms")] public string SupportedPlatforms { get; set; } = "[\"web\"]";
    [Column("default_orientation_lock_state")] public int DefaultOrientationLockState { get; set; } = 1;
    [Column("tablet_default_orientation_lock_state")] public int TabletDefaultOrientationLockState { get; set; } = 1;
    [Column("requires_age_gate")] public bool RequiresAgeGate { get; set; }
    [Column("activity_preview_video_asset_id")] public string? ActivityPreviewVideoAssetId { get; set; }
    [Column("updated_at", TypeName = "datetime2(6)")] public DateTime UpdatedAt { get; set; }
}
