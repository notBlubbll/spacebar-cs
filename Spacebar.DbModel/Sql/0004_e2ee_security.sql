-- SPDX-License-Identifier: AGPL-3.0-or-later
-- E2EE (DAVE protocol) and instance security tables.
-- Ported from discord-oss E2EE schema + automod/raid protection.

-- ============================================================================
-- E2EE TABLES
-- ============================================================================

-- User identity keys (Ed25519 signing key pairs)
CREATE TABLE dbo.[e2ee_identities] (
    [user_id] bigint NOT NULL,
    [public_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [previous_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
    [rotation_signature] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_identities_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_e2ee_identities] PRIMARY KEY ([user_id]),
    CONSTRAINT [fk_e2ee_identities_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);

-- E2EE devices (each device has an X25519 prekey for key exchange)
CREATE TABLE dbo.[e2ee_devices] (
    [id] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NOT NULL,
    [name] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
    [signing_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [identity_signature] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [status] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_e2ee_devices_status] DEFAULT (N'pending'),
    [prekey_id] int NOT NULL,
    [prekey_public] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [prekey_signature] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [prekey_updated_at] datetime2(6) NOT NULL,
    [session_id] nvarchar(850) COLLATE Latin1_General_100_BIN2 NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_devices_created_at] DEFAULT (SYSUTCDATETIME()),
    [revoked_at] datetime2(6) NULL,
    CONSTRAINT [pk_e2ee_devices] PRIMARY KEY NONCLUSTERED ([id]),
    CONSTRAINT [fk_e2ee_devices_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE,
    CONSTRAINT [ck_e2ee_devices_status] CHECK ([status] IN (N'pending', N'active', N'revoked'))
);
CREATE INDEX [idx_e2ee_devices_user_id] ON dbo.[e2ee_devices] ([user_id]);
CREATE INDEX [idx_e2ee_devices_session_id] ON dbo.[e2ee_devices] ([session_id]) WHERE [session_id] IS NOT NULL;

-- E2EE key backups (Argon2id-encrypted identity key backup)
CREATE TABLE dbo.[e2ee_backups] (
    [user_id] bigint NOT NULL,
    [mode] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [kdf] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_e2ee_backups_kdf] CHECK (ISJSON([kdf], VALUE) = 1),
    [salt] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [wrapped_secret] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
    [identity_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [wrapped_identity] nvarchar(1024) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [backup_public_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [backup_key_signature] nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [wrapped_backup_key] nvarchar(1024) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [version] int NOT NULL CONSTRAINT [df_e2ee_backups_version] DEFAULT (1),
    [trust] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [trust_version] int NOT NULL CONSTRAINT [df_e2ee_backups_trust_version] DEFAULT (0),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_backups_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_e2ee_backups] PRIMARY KEY ([user_id]),
    CONSTRAINT [fk_e2ee_backups_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE,
    CONSTRAINT [ck_e2ee_backups_mode] CHECK ([mode] IN (N'password', N'recovery'))
);

-- E2EE recovery (server-escrowed backup secret for password recovery)
CREATE TABLE dbo.[e2ee_recovery] (
    [user_id] bigint NOT NULL,
    [identity_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [backup_public_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [backup_version] int NOT NULL,
    [encrypted_secret] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_recovery_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_e2ee_recovery] PRIMARY KEY ([user_id]),
    CONSTRAINT [fk_e2ee_recovery_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);

-- E2EE backup keys (additional recipient keys for backup decryption)
CREATE TABLE dbo.[e2ee_backup_keys] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [public_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [wrapped_key] nvarchar(1024) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_e2ee_backup_keys_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_e2ee_backup_keys] PRIMARY KEY ([id]),
    CONSTRAINT [fk_e2ee_backup_keys_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
CREATE INDEX [idx_e2ee_backup_keys_user_id] ON dbo.[e2ee_backup_keys] ([user_id]);

-- Former recipients (for E2EE context sharing after leaving a DM)
CREATE TABLE dbo.[former_recipients] (
    [id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [left_at] datetime2(6) NOT NULL CONSTRAINT [df_former_recipients_left_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_former_recipients] PRIMARY KEY ([id]),
    CONSTRAINT [fk_former_recipients_channel_id] FOREIGN KEY ([channel_id]) REFERENCES dbo.[channels] ([id]) ON DELETE CASCADE
);
CREATE INDEX [idx_former_recipients_channel_user] ON dbo.[former_recipients] ([channel_id], [user_id]);

-- Add e2ee_enabled_at to channels for encrypted DM/group DM channels
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.channels') AND name = 'e2ee_enabled_at')
    ALTER TABLE dbo.[channels] ADD [e2ee_enabled_at] datetime2(6) NULL;
GO

-- ============================================================================
-- INSTANCE AUTOMOD TABLES
-- ============================================================================

-- Instance automod configuration
CREATE TABLE dbo.[instance_automod_config] (
    [id] int NOT NULL CONSTRAINT [df_instance_automod_config_id] DEFAULT (1),
    [settings] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_instance_automod_config_settings] CHECK (ISJSON([settings], VALUE) = 1),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_instance_automod_config_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_instance_automod_config] PRIMARY KEY ([id])
);

-- Instance automod log
CREATE TABLE dbo.[instance_automod_log] (
    [id] bigint NOT NULL,
    [user_id] bigint NULL,
    [guild_id] bigint NULL,
    [channel_id] bigint NULL,
    [message_id] bigint NULL,
    [rule] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [action] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [would_action] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
    [source] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [matched_content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_instance_automod_log_metadata] CHECK ([metadata] IS NULL OR ISJSON([metadata], VALUE) = 1),
    [reversed] bit NOT NULL CONSTRAINT [df_instance_automod_log_reversed] DEFAULT (0),
    [reversed_by] bigint NULL,
    [reversed_at] datetime2(6) NULL,
    [false_positive] bit NOT NULL CONSTRAINT [df_instance_automod_log_false_positive] DEFAULT (0),
    [suspended_until] datetime2(6) NULL,
    [deleted_messages] int NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_instance_automod_log_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_instance_automod_log] PRIMARY KEY ([id])
);
CREATE INDEX [idx_instance_automod_log_user_id] ON dbo.[instance_automod_log] ([user_id]) WHERE [user_id] IS NOT NULL;
CREATE INDEX [idx_instance_automod_log_rule] ON dbo.[instance_automod_log] ([rule]);
CREATE INDEX [idx_instance_automod_log_created_at] ON dbo.[instance_automod_log] ([created_at] DESC);

-- User automod strikes (for escalation)
CREATE TABLE dbo.[automod_strikes] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [rule] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [log_id] bigint NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_automod_strikes_created_at] DEFAULT (SYSUTCDATETIME()),
    [expires_at] datetime2(6) NOT NULL,
    CONSTRAINT [pk_automod_strikes] PRIMARY KEY ([id]),
    CONSTRAINT [fk_automod_strikes_user_id] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
CREATE INDEX [idx_automod_strikes_user_rule] ON dbo.[automod_strikes] ([user_id], [rule], [expires_at]);

-- ============================================================================
-- RAID PROTECTION TABLES
-- ============================================================================

-- Raid incidents
CREATE TABLE dbo.[raid_incidents] (
    [id] bigint NOT NULL,
    [guild_id] bigint NULL,
    [type] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [status] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_raid_incidents_status] DEFAULT (N'active'),
    [started_at] datetime2(6) NOT NULL CONSTRAINT [df_raid_incidents_started_at] DEFAULT (SYSUTCDATETIME()),
    [ended_at] datetime2(6) NULL,
    [paused_until] datetime2(6) NULL,
    [affected_users] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_raid_incidents_affected_users] CHECK (ISJSON([affected_users], ARRAY) = 1),
    [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT [ck_raid_incidents_metadata] CHECK ([metadata] IS NULL OR ISJSON([metadata], VALUE) = 1),
    CONSTRAINT [pk_raid_incidents] PRIMARY KEY ([id]),
    CONSTRAINT [ck_raid_incidents_type] CHECK ([type] IN (N'join_raid', N'dm_raid', N'mention_raid', N'spam_wave')),
    CONSTRAINT [ck_raid_incidents_status] CHECK ([status] IN (N'active', N'resolved', N'dismissed'))
);
CREATE INDEX [idx_raid_incidents_guild_id] ON dbo.[raid_incidents] ([guild_id]) WHERE [guild_id] IS NOT NULL;
CREATE INDEX [idx_raid_incidents_status] ON dbo.[raid_incidents] ([status], [started_at] DESC);

-- Raid event log (individual events within an incident)
CREATE TABLE dbo.[raid_events] (
    [id] bigint NOT NULL,
    [incident_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [event_type] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_raid_events_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_raid_events] PRIMARY KEY ([id]),
    CONSTRAINT [fk_raid_events_incident_id] FOREIGN KEY ([incident_id]) REFERENCES dbo.[raid_incidents] ([id]) ON DELETE CASCADE
);
CREATE INDEX [idx_raid_events_incident_id] ON dbo.[raid_events] ([incident_id]);

-- Guild raid state (for tracking join/DM velocity per guild)
CREATE TABLE dbo.[guild_raid_state] (
    [guild_id] bigint NOT NULL,
    [invites_paused_until] datetime2(6) NULL,
    [dms_paused_until] datetime2(6) NULL,
    [join_window_start] datetime2(6) NULL,
    [join_count] int NOT NULL CONSTRAINT [df_guild_raid_state_join_count] DEFAULT (0),
    [dm_window_start] datetime2(6) NULL,
    [dm_count] int NOT NULL CONSTRAINT [df_guild_raid_state_dm_count] DEFAULT (0),
    CONSTRAINT [pk_guild_raid_state] PRIMARY KEY ([guild_id]),
    CONSTRAINT [fk_guild_raid_state_guild_id] FOREIGN KEY ([guild_id]) REFERENCES dbo.[guilds] ([id]) ON DELETE CASCADE
);

GO
