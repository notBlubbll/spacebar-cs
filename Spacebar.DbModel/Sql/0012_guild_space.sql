-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 "Server Guide"/guild-space + home-tab contract:
-- guild_space (widgets/leaderboard/popular-games/whiteboard/image-text), guild_home_settings
-- (new-member welcome, new-member actions, resource channels), per-member completion tracking,
-- and incident-actions (mod-triggered invite/DM lockdown pauses).
--
-- channel_id columns below are intentionally left WITHOUT a foreign key to dbo.channels: a
-- CASCADE FK there would open a second delete path from dbo.guilds (guilds -> channels -> this
-- table) alongside the direct guild_id -> guilds CASCADE already on this table, which SQL Server
-- rejects as a second cascade path to the same descendant (see 0008's comment on the identical
-- hazard for guild_scheduled_events.creator_id). Channel references are validated in application
-- code instead.
IF OBJECT_ID(N'dbo.guild_space_settings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_space_settings (
        guild_id bigint NOT NULL CONSTRAINT pk_guild_space_settings PRIMARY KEY,
        enabled bit NOT NULL CONSTRAINT df_guild_space_settings_enabled DEFAULT (1),
        publish_status tinyint NOT NULL CONSTRAINT df_guild_space_settings_publish_status DEFAULT (0),
        channel_id bigint NULL,
        custom_banner_hash nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        widgets_json nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_guild_space_settings_widgets DEFAULT (N'[]'),
        CONSTRAINT fk_guild_space_settings_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT ck_guild_space_settings_publish_status CHECK (publish_status IN (0, 1)),
        CONSTRAINT ck_guild_space_settings_widgets_json CHECK (ISJSON(widgets_json, ARRAY) = 1)
    );
END;
GO

IF OBJECT_ID(N'dbo.guild_home_settings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_home_settings (
        guild_id bigint NOT NULL CONSTRAINT pk_guild_home_settings PRIMARY KEY,
        enabled bit NOT NULL CONSTRAINT df_guild_home_settings_enabled DEFAULT (0),
        welcome_message_json nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_guild_home_settings_welcome_message DEFAULT (N'{"author_ids":[],"message":""}'),
        new_member_actions_json nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_guild_home_settings_new_member_actions DEFAULT (N'[]'),
        resource_channels_json nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_guild_home_settings_resource_channels DEFAULT (N'[]'),
        CONSTRAINT fk_guild_home_settings_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT ck_guild_home_settings_welcome_message_json CHECK (ISJSON(welcome_message_json) = 1),
        CONSTRAINT ck_guild_home_settings_new_member_actions_json CHECK (ISJSON(new_member_actions_json, ARRAY) = 1),
        CONSTRAINT ck_guild_home_settings_resource_channels_json CHECK (ISJSON(resource_channels_json, ARRAY) = 1)
    );
END;
GO

IF OBJECT_ID(N'dbo.guild_incident_actions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_incident_actions (
        guild_id bigint NOT NULL CONSTRAINT pk_guild_incident_actions PRIMARY KEY,
        invites_disabled_until datetime2(6) NULL,
        dms_disabled_until datetime2(6) NULL,
        lockdown_duration_hours int NULL,
        dm_spam_detected_at datetime2(6) NULL,
        raid_detected_at datetime2(6) NULL,
        CONSTRAINT fk_guild_incident_actions_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE
    );
END;
GO

IF OBJECT_ID(N'dbo.guild_member_home_actions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_member_home_actions (
        guild_id bigint NOT NULL,
        user_id bigint NOT NULL,
        channel_id bigint NOT NULL,
        completed_at datetime2(6) NOT NULL CONSTRAINT df_guild_member_home_actions_completed_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_guild_member_home_actions PRIMARY KEY (guild_id, user_id, channel_id),
        CONSTRAINT fk_guild_member_home_actions_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT fk_guild_member_home_actions_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_guild_member_home_actions_user ON dbo.guild_member_home_actions(user_id);
END;
GO
