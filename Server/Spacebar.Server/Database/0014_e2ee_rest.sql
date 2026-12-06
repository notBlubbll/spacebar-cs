-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 E2EE REST remainder.
--
-- GET/PUT /channels/:id/e2ee and POST /e2ee/soundmoji need no new tables: they
-- read/write the existing dbo.channels.e2ee_enabled_at column
-- (Database/0004_e2ee_security.sql) and read dbo.soundboard_sounds
-- (Database/0006_discord_oss_more.sql).
--
-- POST /users/@me/e2ee/backup/keys(+/query) is per-message encrypted key
-- backup storage. Upstream's real table shape is (user_id, message_id, enc,
-- wrapped, created_at) with a composite PK on (user_id, message_id) -- see
-- discord-oss src/database/entities/E2ee.ts E2eeBackupKey.
--
-- NOTE: Database/0004_e2ee_security.sql already created a dbo.e2ee_backup_keys
-- table with the SAME NAME but a DIFFERENT, already-shipped column set (id,
-- user_id, public_key, wrapped_key -- "additional recipient keys for backup
-- decryption"), which does not match any upstream route. To avoid colliding
-- with that existing table/entity, this migration uses a distinct name;
-- reconciling the two is left to whoever owns Database/0004 + the matching
-- EF entity/partial DbContext file.
IF OBJECT_ID(N'dbo.e2ee_message_backup_keys', N'U') IS NULL
CREATE TABLE dbo.[e2ee_message_backup_keys] (
    [user_id] bigint NOT NULL,
    [message_id] bigint NOT NULL,
    [enc] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [wrapped] nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_message_backup_keys_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_e2ee_message_backup_keys] PRIMARY KEY ([user_id], [message_id]),
    CONSTRAINT [fk_e2ee_message_backup_keys_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO
