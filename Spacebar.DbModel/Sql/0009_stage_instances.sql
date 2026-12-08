-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 StageInstance contract.
IF OBJECT_ID(N'dbo.stage_instances', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.stage_instances (
        id bigint NOT NULL CONSTRAINT pk_stage_instances PRIMARY KEY,
        guild_id bigint NOT NULL,
        channel_id bigint NOT NULL,
        topic nvarchar(120) COLLATE Latin1_General_100_BIN2 NOT NULL,
        privacy_level int NOT NULL CONSTRAINT df_stage_instances_privacy DEFAULT (2),
        guild_scheduled_event_id bigint NULL,
        empty_since datetime2(6) NULL,
        CONSTRAINT uq_stage_instances_channel UNIQUE (channel_id),
        CONSTRAINT ck_stage_instances_privacy CHECK (privacy_level IN (1, 2)),
        CONSTRAINT fk_stage_instances_channel FOREIGN KEY (channel_id) REFERENCES dbo.channels(id) ON DELETE CASCADE,
        CONSTRAINT fk_stage_instances_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id)
    );
    CREATE INDEX ix_stage_instances_guild ON dbo.stage_instances(guild_id);
END;
