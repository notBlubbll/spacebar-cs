-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss e9d908f3 asset storage for OAuth applications and embedded activities: the
-- application assets column (proxy-config / RPC asset CRUD in Applications/ApplicationMedia.cs)
-- plus the embedded_activities url_mappings + assets columns the same file maintains. These mirror
-- the on-first-use ALTERs in ApplicationMedia.cs exactly, so databases that already created the
-- columns through that path are unaffected; every statement is guarded.

IF COL_LENGTH(N'dbo.applications', N'assets') IS NULL
    ALTER TABLE dbo.applications ADD assets nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.embedded_activities', N'url_mappings') IS NULL
    ALTER TABLE dbo.embedded_activities ADD url_mappings nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT df_embedded_activities_url_mappings DEFAULT (N'[]');
GO
IF COL_LENGTH(N'dbo.embedded_activities', N'assets') IS NULL
    ALTER TABLE dbo.embedded_activities ADD assets nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT df_embedded_activities_assets DEFAULT (N'[]');
GO
