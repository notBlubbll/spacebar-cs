-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Member search filters from discord-oss Member
-- (src/database/entities/Member.ts:125,128,177 and members-search.ts:21,63,91).
-- All three are nullable upstream: source_invite_code string?, join_source_type number?,
-- unusual_dm_activity_until Date?. Guarded so the file is idempotent on a migrated database.

IF COL_LENGTH(N'dbo.members', N'unusual_dm_activity_until') IS NULL
    ALTER TABLE dbo.members ADD [unusual_dm_activity_until] datetime2(6) NULL;
GO
IF COL_LENGTH(N'dbo.members', N'source_invite_code') IS NULL
    ALTER TABLE dbo.members ADD [source_invite_code] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.members', N'join_source_type') IS NULL
    ALTER TABLE dbo.members ADD [join_source_type] int NULL;
GO
