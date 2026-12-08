-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss IP identity (already at pin 5ca66ac; not part of the e9d908f3 delta):
--   users.registration_ip + users.registration_ip_group (1792004815273-AccountIps, 1794163870529-IpHashGroups)
--   sessions.last_seen_ip_group (1794163870529-IpHashGroups)
-- sessions.last_seen_ip already exists (0001_schema.sql). Values written by Accounts are
-- upstream iph1_ HMAC-SHA256 digests, not the plaintext address. Columns stay nullable and
-- unconstrained so a pre-cutover plaintext row can still be read.
IF COL_LENGTH(N'dbo.users', N'registration_ip') IS NULL
    ALTER TABLE dbo.users ADD registration_ip nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;

IF COL_LENGTH(N'dbo.users', N'registration_ip_group') IS NULL
    ALTER TABLE dbo.users ADD registration_ip_group nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;

IF COL_LENGTH(N'dbo.sessions', N'last_seen_ip_group') IS NULL
    ALTER TABLE dbo.sessions ADD last_seen_ip_group nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_users_registration_ip' AND [object_id] = OBJECT_ID(N'dbo.users'))
    CREATE INDEX ix_users_registration_ip ON dbo.users (registration_ip) WHERE registration_ip IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_users_registration_ip_group' AND [object_id] = OBJECT_ID(N'dbo.users'))
    CREATE INDEX ix_users_registration_ip_group ON dbo.users (registration_ip_group) WHERE registration_ip_group IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_sessions_last_seen_ip_group' AND [object_id] = OBJECT_ID(N'dbo.sessions'))
    CREATE INDEX ix_sessions_last_seen_ip_group ON dbo.sessions (last_seen_ip_group) WHERE last_seen_ip_group IS NOT NULL;
GO
