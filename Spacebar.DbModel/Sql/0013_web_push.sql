-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 PushDevice contract
-- (src/database/entities/PushDevice.ts), scoped to this port's web-push slice.
-- [token] is nvarchar(max) (endpoint URLs run up to 2048 chars / 4096 bytes UTF-16, well past
-- SQL Server's 900-byte index key limit), so uniqueness/lookup go through a persisted SHA-256
-- hash of [provider]+token instead of the column itself -- same trick as every other
-- nvarchar(max)-keyed lookup in this schema's un-indexable text columns.
IF OBJECT_ID(N'dbo.push_devices', N'U') IS NULL
CREATE TABLE dbo.[push_devices] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [session_id] nvarchar(850) COLLATE Latin1_General_100_BIN2 NULL,
    [provider] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [token] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [keys] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [voip_provider] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
    [voip_token] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_push_devices_created_at] DEFAULT (SYSUTCDATETIME()),
    [provider_token_hash] AS (HASHBYTES('SHA2_256', [provider] + NCHAR(1) + [token])) PERSISTED NOT NULL,
    CONSTRAINT [pk_push_devices] PRIMARY KEY NONCLUSTERED ([id]),
    CONSTRAINT [fk_push_devices_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_push_devices_session_id] FOREIGN KEY ([session_id]) REFERENCES dbo.[sessions] ([session_id]) ON DELETE CASCADE,
    CONSTRAINT [ck_push_devices_keys_json] CHECK ([keys] IS NULL OR ISJSON([keys], VALUE) = 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_push_devices_provider_token_user' AND [object_id] = OBJECT_ID(N'dbo.push_devices'))
    CREATE UNIQUE INDEX [uq_push_devices_provider_token_user] ON dbo.push_devices([provider_token_hash], [user_id]);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_push_devices_provider_token' AND [object_id] = OBJECT_ID(N'dbo.push_devices'))
    CREATE INDEX [ix_push_devices_provider_token] ON dbo.push_devices([provider_token_hash]);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_push_devices_user_id' AND [object_id] = OBJECT_ID(N'dbo.push_devices'))
    CREATE INDEX [ix_push_devices_user_id] ON dbo.push_devices([user_id]);
GO
