-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Raid incident parity with discord-oss RaidIncident (src/database/entities/RaidIncident.ts).
-- 0004 created the native table with type/affected_users/metadata/paused_until; the admin contract
-- and the existing raid protection engine seed and read those. The upstream fields are added here
-- instead of renaming, so both shapes stay readable:
--   kind             = legacy [type]           (join_raid, dm_raid, mention_raid, spam_wave, ...)
--   user_ids         = legacy [affected_users]
--   details          = legacy [metadata] when [details] is null
-- New writes fill both. This does not drop or rename anything.

IF COL_LENGTH(N'dbo.raid_incidents', N'last_event_at') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [last_event_at] datetime2(6) NULL;
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'event_count') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [event_count] int NOT NULL CONSTRAINT [df_raid_incidents_event_count] DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'deleted_messages') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [deleted_messages] int NOT NULL CONSTRAINT [df_raid_incidents_deleted_messages] DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'invite_code') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [invite_code] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'details') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [details] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_raid_incidents_details] CHECK ([details] IS NULL OR ISJSON([details], VALUE) = 1);
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'actions') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [actions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT [df_raid_incidents_actions] DEFAULT (N'[]')
        CONSTRAINT [ck_raid_incidents_actions] CHECK (ISJSON([actions], ARRAY) = 1);
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'ended_by') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [ended_by] bigint NULL;
GO

UPDATE dbo.raid_incidents
SET [last_event_at] = COALESCE([last_event_at], [ended_at], [started_at]),
    [details] = COALESCE([details], [metadata]),
    [event_count] = CASE WHEN [event_count] = 0 THEN 1 ELSE [event_count] END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'idx_raid_incidents_last_event_at' AND [object_id] = OBJECT_ID(N'dbo.raid_incidents'))
    CREATE INDEX [idx_raid_incidents_last_event_at] ON dbo.raid_incidents ([last_event_at] DESC);
GO
