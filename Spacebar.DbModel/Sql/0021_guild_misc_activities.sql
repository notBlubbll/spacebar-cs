-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 contracts:
--   Guild.profile / Guild.discovery_metadata JSONB side-fields (guild_misc_profiles),
--   EmbeddedActivity / ActivityInstance / ActivityInstanceParticipant
--   (src/database/entities/EmbeddedActivity.ts, src/database/voice/ActivityInstances.ts).
IF OBJECT_ID(N'dbo.guild_misc_profiles', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_misc_profiles (
        guild_id bigint NOT NULL CONSTRAINT pk_guild_misc_profiles PRIMARY KEY,
        tag nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
        badge int NULL,
        badge_color_primary nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        badge_color_secondary nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        visibility int NOT NULL CONSTRAINT df_guild_misc_profiles_visibility DEFAULT (1),
        brand_color_primary nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        game_application_ids nvarchar(max) NOT NULL CONSTRAINT df_guild_misc_profiles_game_app_ids DEFAULT (N'[]'),
        traits nvarchar(max) NOT NULL CONSTRAINT df_guild_misc_profiles_traits DEFAULT (N'[]'),
        discovery_metadata nvarchar(max) NOT NULL CONSTRAINT df_guild_misc_profiles_discovery_metadata DEFAULT (N'{}'),
        discovery_category_ids nvarchar(max) NOT NULL CONSTRAINT df_guild_misc_profiles_discovery_category_ids DEFAULT (N'[]'),
        CONSTRAINT fk_guild_misc_profiles_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE
    );
END;

IF OBJECT_ID(N'dbo.embedded_activities', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.embedded_activities (
        application_id bigint NOT NULL CONSTRAINT pk_embedded_activities PRIMARY KEY,
        on_shelf bit NOT NULL CONSTRAINT df_embedded_activities_on_shelf DEFAULT (0),
        shelf_rank int NOT NULL CONSTRAINT df_embedded_activities_shelf_rank DEFAULT (1000),
        config nvarchar(max) NOT NULL CONSTRAINT df_embedded_activities_config DEFAULT (N'{}'),
        CONSTRAINT fk_embedded_activities_application FOREIGN KEY (application_id) REFERENCES dbo.applications(id) ON DELETE CASCADE
    );
END;

IF OBJECT_ID(N'dbo.activity_instances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.activity_instances (
        id bigint NOT NULL CONSTRAINT pk_activity_instances PRIMARY KEY,
        application_id bigint NOT NULL,
        channel_id bigint NOT NULL,
        guild_id bigint NULL,
        CONSTRAINT uq_activity_instances_app_channel UNIQUE (application_id, channel_id),
        CONSTRAINT fk_activity_instances_application FOREIGN KEY (application_id) REFERENCES dbo.applications(id) ON DELETE CASCADE,
        CONSTRAINT fk_activity_instances_channel FOREIGN KEY (channel_id) REFERENCES dbo.channels(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_activity_instances_guild ON dbo.activity_instances(guild_id);
END;

IF OBJECT_ID(N'dbo.activity_instance_participants', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.activity_instance_participants (
        id bigint NOT NULL CONSTRAINT pk_activity_instance_participants PRIMARY KEY,
        instance_id bigint NOT NULL,
        user_id bigint NOT NULL,
        session_id nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        nonce nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        joined_at datetime2(6) NOT NULL,
        CONSTRAINT uq_activity_instance_participants_instance_user UNIQUE (instance_id, user_id),
        CONSTRAINT fk_activity_instance_participants_instance FOREIGN KEY (instance_id) REFERENCES dbo.activity_instances(id) ON DELETE CASCADE
    );
    CREATE INDEX ix_activity_instance_participants_user ON dbo.activity_instance_participants(user_id);
END;
