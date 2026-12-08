-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Discord-OSS features (continued): Saved Messages, Scheduled Messages, Soundboard,
-- Invite Roles, Server Themes, Friend Invite Links, Guild Insights.
-- Every statement is idempotent: tables are created only when absent.

-- Saved messages: bookmarks (remind_at NULL) and reminders (remind_at set)
IF OBJECT_ID(N'dbo.saved_messages', N'U') IS NULL
CREATE TABLE dbo.[saved_messages] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [message_id] bigint NOT NULL,
    [remind_at] datetime2(6) NULL,
    [notes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_saved_messages_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_saved_messages] PRIMARY KEY ([id]),
    CONSTRAINT [fk_saved_messages_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_saved_messages_channel] FOREIGN KEY ([channel_id]) REFERENCES dbo.channels([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_saved_messages_message] FOREIGN KEY ([message_id]) REFERENCES dbo.messages([id]) ON DELETE CASCADE,
    CONSTRAINT [uq_saved_messages_user_message] UNIQUE ([user_id], [message_id])
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_saved_messages_user_remind_at' AND object_id = OBJECT_ID(N'dbo.saved_messages'))
    CREATE INDEX [ix_saved_messages_user_remind_at] ON dbo.saved_messages([user_id], [remind_at]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_saved_messages_user_created_at' AND object_id = OBJECT_ID(N'dbo.saved_messages'))
    CREATE INDEX [ix_saved_messages_user_created_at] ON dbo.saved_messages([user_id], [created_at]);
GO

-- Scheduled messages: queued by a user, delivered by the background sender
IF OBJECT_ID(N'dbo.scheduled_messages', N'U') IS NULL
CREATE TABLE dbo.[scheduled_messages] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [channel_id] bigint NOT NULL,
    [content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [send_at] datetime2(6) NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_scheduled_messages_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_scheduled_messages] PRIMARY KEY ([id]),
    CONSTRAINT [fk_scheduled_messages_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_scheduled_messages_channel] FOREIGN KEY ([channel_id]) REFERENCES dbo.channels([id]) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_scheduled_messages_send_at' AND object_id = OBJECT_ID(N'dbo.scheduled_messages'))
    CREATE INDEX [ix_scheduled_messages_send_at] ON dbo.scheduled_messages([send_at]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_scheduled_messages_user' AND object_id = OBJECT_ID(N'dbo.scheduled_messages'))
    CREATE INDEX [ix_scheduled_messages_user] ON dbo.scheduled_messages([user_id]);
GO

-- Soundboard: per-guild custom sounds (audio blobs live in the media store)
IF OBJECT_ID(N'dbo.soundboard_sounds', N'U') IS NULL
CREATE TABLE dbo.[soundboard_sounds] (
    [id] bigint NOT NULL,
    [guild_id] bigint NOT NULL,
    [name] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NULL,
    [volume] float NOT NULL CONSTRAINT [df_soundboard_sounds_volume] DEFAULT (1),
    [emoji_id] bigint NULL,
    [emoji_name] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
    [available] bit NOT NULL CONSTRAINT [df_soundboard_sounds_available] DEFAULT (1),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_soundboard_sounds_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_soundboard_sounds] PRIMARY KEY ([id]),
    CONSTRAINT [fk_soundboard_sounds_guild] FOREIGN KEY ([guild_id]) REFERENCES dbo.guilds([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_soundboard_sounds_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE SET NULL
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_soundboard_sounds_guild' AND object_id = OBJECT_ID(N'dbo.soundboard_sounds'))
    CREATE INDEX [ix_soundboard_sounds_guild] ON dbo.soundboard_sounds([guild_id]);
GO

-- Invite roles: extra roles granted on invite accept
IF COL_LENGTH('dbo.invites', 'role_ids') IS NULL
    ALTER TABLE dbo.invites ADD [role_ids] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT [df_invites_role_ids] DEFAULT (N'[]')
        CONSTRAINT [ck_invites_role_ids] CHECK (ISJSON([role_ids], ARRAY) = 1);
GO

-- Server themes: guild-wide color scheme
IF COL_LENGTH('dbo.guilds', 'theme_colors') IS NULL
    ALTER TABLE dbo.guilds ADD [theme_colors] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_guilds_theme_colors] CHECK (ISJSON([theme_colors], ARRAY) = 1);
GO

IF COL_LENGTH('dbo.guilds', 'theme_gradient_angle') IS NULL
    ALTER TABLE dbo.guilds ADD [theme_gradient_angle] float NULL;
GO

IF COL_LENGTH('dbo.guilds', 'theme_base_mix') IS NULL
    ALTER TABLE dbo.guilds ADD [theme_base_mix] nvarchar(50) COLLATE Latin1_General_100_BIN2 NULL;
GO

-- Friend invite links: shareable codes that create friendships
IF OBJECT_ID(N'dbo.friend_invites', N'U') IS NULL
CREATE TABLE dbo.[friend_invites] (
    [code] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NOT NULL,
    [uses] int NOT NULL CONSTRAINT [df_friend_invites_uses] DEFAULT (0),
    [max_uses] int NOT NULL CONSTRAINT [df_friend_invites_max_uses] DEFAULT (5),
    [expires_at] datetime2(6) NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_friend_invites_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_friend_invites] PRIMARY KEY ([code]),
    CONSTRAINT [fk_friend_invites_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_friend_invites_user' AND object_id = OBJECT_ID(N'dbo.friend_invites'))
    CREATE INDEX [ix_friend_invites_user] ON dbo.friend_invites([user_id]);
GO

-- Guild insights: daily aggregates for the analytics endpoints
IF OBJECT_ID(N'dbo.guild_insights_rollup', N'U') IS NULL
CREATE TABLE dbo.[guild_insights_rollup] (
    [guild_id] bigint NOT NULL,
    [day] date NOT NULL,
    [joins] int NOT NULL CONSTRAINT [df_guild_insights_rollup_joins] DEFAULT (0),
    [leaves] int NOT NULL CONSTRAINT [df_guild_insights_rollup_leaves] DEFAULT (0),
    [messages] int NOT NULL CONSTRAINT [df_guild_insights_rollup_messages] DEFAULT (0),
    [voice_minutes] int NOT NULL CONSTRAINT [df_guild_insights_rollup_voice_minutes] DEFAULT (0),
    CONSTRAINT [pk_guild_insights_rollup] PRIMARY KEY ([guild_id], [day]),
    CONSTRAINT [fk_guild_insights_rollup_guild] FOREIGN KEY ([guild_id]) REFERENCES dbo.guilds([id]) ON DELETE CASCADE
);
GO

-- Aggregation indexes (guarded for idempotence)
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_messages_guild_timestamp' AND object_id = OBJECT_ID('dbo.messages'))
    CREATE INDEX [ix_messages_guild_timestamp] ON dbo.messages([guild_id], [timestamp]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = 'ix_members_guild_joined_at' AND object_id = OBJECT_ID('dbo.members'))
    CREATE INDEX [ix_members_guild_joined_at] ON dbo.members([guild_id], [joined_at]);
GO
