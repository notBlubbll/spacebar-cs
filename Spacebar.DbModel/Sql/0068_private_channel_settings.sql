-- DM/private-channel user guild settings, after discord-oss e9d908f3 src/database/entities/User.ts:301-302
-- (private_channel_settings jsonb, nullable). Idempotent: safe on a database that already has it.
IF COL_LENGTH('dbo.users', 'private_channel_settings') IS NULL
    ALTER TABLE dbo.users ADD private_channel_settings nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
