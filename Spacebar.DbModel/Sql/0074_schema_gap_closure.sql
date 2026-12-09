-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Closes the remaining discord-oss entity gaps that are real columns/tables rather than
-- native design divergences (the divergences are recorded in the schema diff report).
-- Upstream clone: discord-oss e9d908f3 src/database/entities/**.
-- Every statement is guarded so the file is idempotent on an already-migrated database,
-- and SQL Server batches are separated with GO.

-- ---------------------------------------------------------------------------
-- Simple parity columns
-- ---------------------------------------------------------------------------
IF COL_LENGTH(N'dbo.channels', N'version') IS NULL
    ALTER TABLE dbo.channels ADD [version] bigint NOT NULL CONSTRAINT df_channels_version DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.channels', N'default_sort_order') IS NULL
    ALTER TABLE dbo.channels ADD [default_sort_order] int NULL;
GO
IF COL_LENGTH(N'dbo.channels', N'default_forum_layout') IS NULL
    ALTER TABLE dbo.channels ADD [default_forum_layout] int NULL;
GO
IF COL_LENGTH(N'dbo.channels', N'default_tag_setting') IS NULL
    ALTER TABLE dbo.channels ADD [default_tag_setting] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.cloud_attachments', N'content_hash') IS NULL
    ALTER TABLE dbo.cloud_attachments ADD [content_hash] nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.emojis', N'version') IS NULL
    ALTER TABLE dbo.emojis ADD [version] bigint NOT NULL CONSTRAINT df_emojis_version DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.roles', N'version') IS NULL
    ALTER TABLE dbo.roles ADD [version] bigint NOT NULL CONSTRAINT df_roles_version DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.guilds', N'channels_version') IS NULL
    ALTER TABLE dbo.guilds ADD [channels_version] bigint NOT NULL CONSTRAINT df_guilds_channels_version DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.guilds', N'vanity_url_code') IS NULL
    ALTER TABLE dbo.guilds ADD [vanity_url_code] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.members', N'onboarding_responses') IS NULL
    ALTER TABLE dbo.members ADD [onboarding_responses] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.members', N'completed_new_member_actions') IS NULL
    ALTER TABLE dbo.members ADD [completed_new_member_actions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.messages', N'soundboard_sounds') IS NULL
    ALTER TABLE dbo.messages ADD [soundboard_sounds] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.messages', N'call') IS NULL
    ALTER TABLE dbo.messages ADD [call] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'kind') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [kind] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_raid_incidents_kind DEFAULT (N'');
GO
IF COL_LENGTH(N'dbo.raid_incidents', N'user_ids') IS NULL
    ALTER TABLE dbo.raid_incidents ADD [user_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_raid_incidents_user_ids DEFAULT (N'[]');
GO
IF COL_LENGTH(N'dbo.tags', N'position') IS NULL
    ALTER TABLE dbo.tags ADD [position] int NOT NULL CONSTRAINT df_tags_position DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.thread_members', N'user_id') IS NULL
    ALTER TABLE dbo.thread_members ADD [user_id] bigint NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_thread_members_user_id' AND [object_id] = OBJECT_ID(N'dbo.thread_members'))
    CREATE INDEX ix_thread_members_user_id ON dbo.thread_members ([user_id]);
GO
IF COL_LENGTH(N'dbo.applications', N'interactions_private_key') IS NULL
    ALTER TABLE dbo.applications ADD [interactions_private_key] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.applications', N'integration_types_config') IS NULL
    ALTER TABLE dbo.applications ADD [integration_types_config] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.applications', N'widget_config') IS NULL
    ALTER TABLE dbo.applications ADD [widget_config] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.applications', N'widget_public') IS NULL
    ALTER TABLE dbo.applications ADD [widget_public] bit NOT NULL CONSTRAINT df_applications_widget_public DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.automod_appeals', N'restriction_key') IS NULL
    ALTER TABLE dbo.automod_appeals ADD [restriction_key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_automod_appeals_restriction_key DEFAULT (N'');
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ux_automod_appeals_user_restriction' AND [object_id] = OBJECT_ID(N'dbo.automod_appeals'))
    CREATE UNIQUE INDEX ux_automod_appeals_user_restriction ON dbo.automod_appeals ([user_id], [restriction_key]) WHERE [restriction_key] <> N'';
GO
IF COL_LENGTH(N'dbo.user_violations', N'appeal_review_messages') IS NULL
    ALTER TABLE dbo.user_violations ADD [appeal_review_messages] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_user_violations_appeal_review_messages DEFAULT (N'[]');
GO
IF COL_LENGTH(N'dbo.users', N'hide_premium_badge') IS NULL
    ALTER TABLE dbo.users ADD [hide_premium_badge] bit NOT NULL CONSTRAINT df_users_hide_premium_badge DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.scheduled_messages', N'payload') IS NULL
    ALTER TABLE dbo.scheduled_messages ADD [payload] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.scheduled_messages', N'state') IS NULL
    ALTER TABLE dbo.scheduled_messages ADD [state] smallint NOT NULL CONSTRAINT df_scheduled_messages_state DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.scheduled_messages', N'claim_token') IS NULL
    ALTER TABLE dbo.scheduled_messages ADD [claim_token] uniqueidentifier NULL;
GO
IF COL_LENGTH(N'dbo.scheduled_messages', N'claim_until') IS NULL
    ALTER TABLE dbo.scheduled_messages ADD [claim_until] datetime2(6) NULL;
GO
IF COL_LENGTH(N'dbo.scheduled_messages', N'message_id') IS NULL
    ALTER TABLE dbo.scheduled_messages ADD [message_id] bigint NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_scheduled_messages_due' AND [object_id] = OBJECT_ID(N'dbo.scheduled_messages'))
    CREATE INDEX ix_scheduled_messages_due ON dbo.scheduled_messages ([state], [send_at]);
GO

-- ---------------------------------------------------------------------------
-- Member verification: typed form fields and join-request responses.
-- Upstream keeps both in JSON (Guild.ts:397 member_verification,
-- GuildJoinRequest.ts form_responses). The JSON columns stay authoritative for the
-- existing handlers; these tables give the validation worker a typed shape:
--   form field: field_type, label, description, automations, required, values,
--               choices, placeholder (GuildManagement.ts:197-219)
--   response:   field_type, label, required, response
-- ---------------------------------------------------------------------------
IF COL_LENGTH(N'dbo.guilds', N'member_verification_version') IS NULL
    ALTER TABLE dbo.guilds ADD [member_verification_version] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF COL_LENGTH(N'dbo.guilds', N'member_verification_description') IS NULL
    ALTER TABLE dbo.guilds ADD [member_verification_description] nvarchar(300) COLLATE Latin1_General_100_BIN2 NULL;
GO
IF OBJECT_ID(N'dbo.guild_member_verification_fields', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_member_verification_fields (
        [guild_id] bigint NOT NULL,
        [position] int NOT NULL,
        [field_type] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [label] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [description] nvarchar(300) COLLATE Latin1_General_100_BIN2 NULL,
        [automations] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [required] bit NOT NULL CONSTRAINT df_guild_member_verification_fields_required DEFAULT (0),
        [values] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [choices] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [placeholder] nvarchar(300) COLLATE Latin1_General_100_BIN2 NULL,
        CONSTRAINT pk_guild_member_verification_fields PRIMARY KEY ([guild_id], [position])
    );
END
GO
IF OBJECT_ID(N'dbo.join_request_form_responses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.join_request_form_responses (
        [join_request_id] bigint NOT NULL,
        [position] int NOT NULL,
        [field_type] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [label] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [required] bit NOT NULL CONSTRAINT df_join_request_form_responses_required DEFAULT (0),
        [response] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        CONSTRAINT pk_join_request_form_responses PRIMARY KEY ([join_request_id], [position])
    );
END
GO

-- ---------------------------------------------------------------------------
-- Storage sweep producers: attachment/image/cloud inventory and quota tables.
-- Upstream entities: StorageInventoryRun.ts, StorageInventoryWork.ts,
-- StorageQuotaAccount.ts, StorageQuotaObject.ts, StorageQuotaOperation.ts.
-- Composite keys match upstream (no surrogate id).
-- ---------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.storage_inventory_runs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.storage_inventory_runs (
        [namespace] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [epoch] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [root_identity] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [barrier_digest] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [state] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_inventory_runs_state DEFAULT (N'running'),
        [phase] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_inventory_runs_phase DEFAULT (N'content'),
        [error_code] nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        [policy] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT df_storage_inventory_runs_created_at DEFAULT (SYSUTCDATETIME()),
        [completed_at] datetime2(6) NULL,
        CONSTRAINT pk_storage_inventory_runs PRIMARY KEY ([namespace])
    );
END
GO
IF OBJECT_ID(N'dbo.storage_inventory_work', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.storage_inventory_work (
        [namespace] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [kind] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [path] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [epoch] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [identity] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [cursor] bigint NOT NULL CONSTRAINT df_storage_inventory_work_cursor DEFAULT (0),
        [prefix] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [state] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_inventory_work_state DEFAULT (N'pending'),
        CONSTRAINT pk_storage_inventory_work PRIMARY KEY ([namespace], [kind], [path])
    );
END
GO
IF OBJECT_ID(N'dbo.storage_quota_accounts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.storage_quota_accounts (
        [namespace] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [key] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [used_bytes] bigint NOT NULL CONSTRAINT df_storage_quota_accounts_used_bytes DEFAULT (0),
        [reserved_bytes] bigint NOT NULL CONSTRAINT df_storage_quota_accounts_reserved_bytes DEFAULT (0),
        [used_objects] bigint NOT NULL CONSTRAINT df_storage_quota_accounts_used_objects DEFAULT (0),
        [reserved_objects] bigint NOT NULL CONSTRAINT df_storage_quota_accounts_reserved_objects DEFAULT (0),
        [state] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_quota_accounts_state DEFAULT (N'inventory-required'),
        CONSTRAINT pk_storage_quota_accounts PRIMARY KEY ([namespace], [key])
    );
END
GO
IF OBJECT_ID(N'dbo.storage_quota_objects', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.storage_quota_objects (
        [namespace] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [path] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [principal] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [category] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [bytes] bigint NOT NULL CONSTRAINT df_storage_quota_objects_bytes DEFAULT (0),
        [generation] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [pending_operation] nvarchar(100) COLLATE Latin1_General_100_BIN2 NULL,
        [state] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_quota_objects_state DEFAULT (N'reserved'),
        CONSTRAINT pk_storage_quota_objects PRIMARY KEY ([namespace], [path])
    );
END
GO
IF OBJECT_ID(N'dbo.storage_quota_operations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.storage_quota_operations (
        [namespace] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [id] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [path] nvarchar(300) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [principal] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [category] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [upper_bytes] bigint NOT NULL,
        [prior_bytes] bigint NOT NULL,
        [prior_exists] bit NOT NULL,
        [prior_generation] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [state] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_storage_quota_operations_state DEFAULT (N'reserved'),
        [actual_bytes] bigint NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT df_storage_quota_operations_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_storage_quota_operations PRIMARY KEY ([namespace], [id])
    );
END
GO
