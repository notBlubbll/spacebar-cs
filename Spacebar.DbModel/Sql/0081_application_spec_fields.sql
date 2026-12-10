-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Official discord-api-spec application fields that had no native column.
-- Upstream clone: discord-oss e9d908f3 src/database/entities/Application.ts
-- (max_participants, role_connections_verification_url) and
-- src/schemas/api/developers/ApplicationModifySchema.ts.
-- Guarded so the file is idempotent on an already-migrated database.

IF COL_LENGTH(N'dbo.applications', N'max_participants') IS NULL
    ALTER TABLE dbo.applications ADD [max_participants] int NULL;
GO
IF COL_LENGTH(N'dbo.applications', N'role_connections_verification_url') IS NULL
    ALTER TABLE dbo.applications ADD [role_connections_verification_url] nvarchar(2048) COLLATE Latin1_General_100_BIN2 NULL;
GO
