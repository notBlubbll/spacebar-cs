-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Guild scheduled events, RSVP records, recurrence JSON, and occurrence exceptions.
-- SQL Server composite foreign keys require an explicit unique target key.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_channels_id_guild_id' AND [object_id] = OBJECT_ID(N'dbo.channels'))
    CREATE UNIQUE INDEX [uq_channels_id_guild_id] ON dbo.channels([id], [guild_id]);
GO
IF OBJECT_ID(N'dbo.guild_scheduled_events', N'U') IS NULL
CREATE TABLE dbo.[guild_scheduled_events] (
    [id] bigint NOT NULL,
    [guild_id] bigint NOT NULL,
    [channel_id] bigint NULL,
    [creator_id] bigint NULL,
    [name] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [description] nvarchar(1000) COLLATE Latin1_General_100_BIN2 NULL,
    [scheduled_start_time] datetime2(6) NOT NULL,
    [scheduled_end_time] datetime2(6) NULL,
    [privacy_level] int NOT NULL CONSTRAINT [df_guild_scheduled_events_privacy_level] DEFAULT (2),
    [status] int NOT NULL CONSTRAINT [df_guild_scheduled_events_status] DEFAULT (1),
    [entity_type] int NOT NULL,
    [entity_id] bigint NULL,
    [entity_metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [image] nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
    [recurrence_rule] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [exceptions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_guild_scheduled_events_exceptions] DEFAULT (N'[]'),
    [auto_start] bit NOT NULL CONSTRAINT [df_guild_scheduled_events_auto_start] DEFAULT (0),
    CONSTRAINT [pk_guild_scheduled_events] PRIMARY KEY ([id]),
    CONSTRAINT [uq_guild_scheduled_events_id_guild] UNIQUE ([id], [guild_id]),
    CONSTRAINT [fk_guild_scheduled_events_guild] FOREIGN KEY ([guild_id]) REFERENCES dbo.guilds([id]) ON DELETE CASCADE,
    -- Creator SET NULL is handled in tr_users_delete below: SQL Server rejects the
    -- second cascading path users -> events -> RSVP alongside users -> RSVP.
    CONSTRAINT [fk_guild_scheduled_events_creator] FOREIGN KEY ([creator_id]) REFERENCES dbo.users([id]),
    CONSTRAINT [fk_guild_scheduled_events_channel_guild] FOREIGN KEY ([channel_id], [guild_id]) REFERENCES dbo.channels([id], [guild_id]),
    CONSTRAINT [ck_guild_scheduled_events_privacy] CHECK ([privacy_level] = 2),
    CONSTRAINT [ck_guild_scheduled_events_status] CHECK ([status] BETWEEN 1 AND 4),
    CONSTRAINT [ck_guild_scheduled_events_entity_type] CHECK ([entity_type] BETWEEN 1 AND 3),
    CONSTRAINT [ck_guild_scheduled_events_dates] CHECK ([scheduled_end_time] IS NULL OR [scheduled_end_time] > [scheduled_start_time]),
    CONSTRAINT [ck_guild_scheduled_events_metadata_json] CHECK ([entity_metadata] IS NULL OR ISJSON([entity_metadata]) = 1),
    CONSTRAINT [ck_guild_scheduled_events_recurrence_json] CHECK ([recurrence_rule] IS NULL OR ISJSON([recurrence_rule]) = 1),
    CONSTRAINT [ck_guild_scheduled_events_exceptions_json] CHECK (ISJSON([exceptions], ARRAY) = 1)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_guild_scheduled_events_guild_status_start' AND [object_id] = OBJECT_ID(N'dbo.guild_scheduled_events'))
    CREATE INDEX [ix_guild_scheduled_events_guild_status_start] ON dbo.guild_scheduled_events([guild_id], [status], [scheduled_start_time]);
GO
IF OBJECT_ID(N'dbo.guild_scheduled_event_users', N'U') IS NULL
CREATE TABLE dbo.[guild_scheduled_event_users] (
    [id] bigint NOT NULL,
    [guild_scheduled_event_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [guild_id] bigint NOT NULL,
    [guild_scheduled_event_exception_id] bigint NULL,
    [response] int NOT NULL CONSTRAINT [df_guild_scheduled_event_users_response] DEFAULT (1),
    CONSTRAINT [pk_guild_scheduled_event_users] PRIMARY KEY ([id]),
    CONSTRAINT [fk_guild_scheduled_event_users_event_guild] FOREIGN KEY ([guild_scheduled_event_id], [guild_id]) REFERENCES dbo.guild_scheduled_events([id], [guild_id]) ON DELETE CASCADE,
    CONSTRAINT [fk_guild_scheduled_event_users_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE,
    CONSTRAINT [ck_guild_scheduled_event_users_response] CHECK ([response] IN (0, 1))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_guild_scheduled_event_users_series' AND [object_id] = OBJECT_ID(N'dbo.guild_scheduled_event_users'))
    CREATE UNIQUE INDEX [uq_guild_scheduled_event_users_series] ON dbo.guild_scheduled_event_users([guild_scheduled_event_id], [user_id]) WHERE [guild_scheduled_event_exception_id] IS NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_guild_scheduled_event_users_exception' AND [object_id] = OBJECT_ID(N'dbo.guild_scheduled_event_users'))
    CREATE UNIQUE INDEX [uq_guild_scheduled_event_users_exception] ON dbo.guild_scheduled_event_users([guild_scheduled_event_id], [user_id], [guild_scheduled_event_exception_id]) WHERE [guild_scheduled_event_exception_id] IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_guild_scheduled_event_users_count' AND [object_id] = OBJECT_ID(N'dbo.guild_scheduled_event_users'))
    CREATE INDEX [ix_guild_scheduled_event_users_count] ON dbo.guild_scheduled_event_users([guild_scheduled_event_id], [guild_scheduled_event_exception_id], [response]);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_guild_scheduled_event_users_user' AND [object_id] = OBJECT_ID(N'dbo.guild_scheduled_event_users'))
    CREATE INDEX [ix_guild_scheduled_event_users_user] ON dbo.guild_scheduled_event_users([user_id], [guild_id]);
GO

-- Extend the existing statement-level delete actions without replacing any other
-- module's actions. All cleanup occurs in the initiating DELETE's transaction.
DECLARE @channelTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_channels_delete'));
IF @channelTrigger IS NULL THROW 51000, 'Missing channel delete actions for scheduled-event migration.', 1;
IF CHARINDEX(N'-- scheduled-events cleanup', @channelTrigger) = 0
BEGIN
    DECLARE @channelAnchor nvarchar(max) = N'DELETE c FROM dbo.channels c JOIN deleted d ON d.id = c.id;';
    IF CHARINDEX(@channelAnchor, @channelTrigger) = 0 THROW 51000, 'Channel delete action anchor drifted.', 1;
    SET @channelTrigger = REPLACE(@channelTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @channelTrigger = REPLACE(@channelTrigger, @channelAnchor,
        N'-- scheduled-events cleanup: remove private-channel events before their channel.
    DELETE e FROM dbo.guild_scheduled_events e JOIN deleted d ON d.id = e.channel_id;
    ' + @channelAnchor);
    EXEC sys.sp_executesql @channelTrigger;
END;
GO
DECLARE @userTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_users_delete'));
IF @userTrigger IS NULL THROW 51000, 'Missing user delete actions for scheduled-event migration.', 1;
IF CHARINDEX(N'-- scheduled-events creator cleanup', @userTrigger) = 0
BEGIN
    DECLARE @userAnchor nvarchar(max) = N'DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;';
    IF CHARINDEX(@userAnchor, @userTrigger) = 0 THROW 51000, 'User delete action anchor drifted.', 1;
    SET @userTrigger = REPLACE(@userTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @userTrigger = REPLACE(@userTrigger, @userAnchor,
        N'-- scheduled-events creator cleanup: preserve events when their creator is deleted.
    UPDATE e SET creator_id = NULL FROM dbo.guild_scheduled_events e JOIN deleted d ON d.id = e.creator_id;
    ' + @userAnchor);
    EXEC sys.sp_executesql @userTrigger;
END;
GO
