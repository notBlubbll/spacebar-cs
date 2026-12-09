-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Channel and member columns for discord-oss parity.
--  * channels.rtc_region: the voice/stage region override. The call payload default is
--    handled separately (src/database/voice/PrivateCalls.ts uses regions.default).
--  * members.inviter_id: the user whose invite added the member (Member.ts:143).
--  * members.integration_type: supplemental member projection (Member.toSupplementalMember).
-- Every statement is guarded so this file is idempotent on a migrated database.

IF COL_LENGTH(N'dbo.channels', N'rtc_region') IS NULL
    ALTER TABLE dbo.channels ADD [rtc_region] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.members', N'inviter_id') IS NULL
    ALTER TABLE dbo.members ADD [inviter_id] bigint NULL;
GO
IF COL_LENGTH(N'dbo.members', N'integration_type') IS NULL
    ALTER TABLE dbo.members ADD [integration_type] int NULL;
GO
