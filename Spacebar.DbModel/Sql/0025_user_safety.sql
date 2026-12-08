-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 public intake for the report queue.
--
-- POST /api/reporting/:type now creates a report row (src/api/routes/reporting/index.ts -> createReport in
-- src/api/util/utility/reports.ts). The dbo.reports table from 0016_admin_automod.sql was created for the
-- admin reader only and lacks six columns that the upstream Report entity (src/database/entities/Report.ts)
-- writes on intake and keys its duplicate lookup on. All six are nullable and additive: the admin queue in
-- Community/AdminAutomod.cs selects its columns explicitly, so it is unaffected whether they are present.
--
-- No other table in this slice needs a change:
--   * consent  -> dbo.users.account_preferences (0020_accounts_apps_extra.sql), JSON blob, key "consents";
--   * standing -> dbo.user_violations (0017_admin_users_config.sql), read as-is;
--   * appeals  -> the same table: the appeal writes appeal_status/appealed_at/appeal_signal/
--                 appeal_user_input, all already present.

IF COL_LENGTH('dbo.reports', 'breadcrumbs') IS NULL
    ALTER TABLE dbo.reports ADD [breadcrumbs] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_reports_breadcrumbs] CHECK ([breadcrumbs] IS NULL OR ISJSON([breadcrumbs], ARRAY) = 1);
GO
IF COL_LENGTH('dbo.reports', 'elements') IS NULL
    ALTER TABLE dbo.reports ADD [elements] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_reports_elements] CHECK ([elements] IS NULL OR ISJSON([elements], VALUE) = 1);
GO
IF COL_LENGTH('dbo.reports', 'application_id') IS NULL
    ALTER TABLE dbo.reports ADD [application_id] bigint NULL;
GO
IF COL_LENGTH('dbo.reports', 'stage_instance_id') IS NULL
    ALTER TABLE dbo.reports ADD [stage_instance_id] bigint NULL;
GO
IF COL_LENGTH('dbo.reports', 'guild_scheduled_event_id') IS NULL
    ALTER TABLE dbo.reports ADD [guild_scheduled_event_id] bigint NULL;
GO
IF COL_LENGTH('dbo.reports', 'widget_id') IS NULL
    ALTER TABLE dbo.reports ADD [widget_id] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
GO
