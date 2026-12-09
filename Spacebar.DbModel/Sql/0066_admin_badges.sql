-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss e9d908f3 src/database/entities/Badge.ts: a badge also carries a rarity and
-- free-form details, both nullable. Admin badges/index.ts serializes them and accepts them
-- on create/update. Guarded so the file is idempotent on a migrated database.

IF COL_LENGTH(N'dbo.badges', N'rarity') IS NULL
    ALTER TABLE dbo.badges ADD [rarity] int NULL;
GO
IF COL_LENGTH(N'dbo.badges', N'details') IS NULL
    ALTER TABLE dbo.badges ADD [details] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
