-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Discord Social SDK lobbies (specs/openapi.json: /lobbies/**).
-- Native storage for LobbyResponse, LobbyMemberResponse, LobbyMessageResponse and the
-- per-message external moderation metadata. Every statement is guarded so the file is
-- idempotent on an already-migrated database; batches are separated with GO.

IF OBJECT_ID(N'dbo.lobbies', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lobbies (
        [id] bigint NOT NULL,
        [application_id] bigint NOT NULL CONSTRAINT df_lobbies_application_id DEFAULT (0),
        [owner_id] bigint NOT NULL,
        [name] nvarchar(100) COLLATE Latin1_General_100_BIN2 NULL,
        [secret] nvarchar(250) COLLATE Latin1_General_100_BIN2 NULL,
        [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [flags] int NOT NULL CONSTRAINT df_lobbies_flags DEFAULT (0),
        [idle_timeout_seconds] int NULL,
        [override_event_webhooks_url] nvarchar(512) COLLATE Latin1_General_100_BIN2 NULL,
        [linked_channel_id] bigint NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT df_lobbies_created_at DEFAULT (SYSUTCDATETIME()),
        [updated_at] datetime2(6) NOT NULL CONSTRAINT df_lobbies_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_lobbies PRIMARY KEY ([id])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ux_lobbies_secret' AND [object_id] = OBJECT_ID(N'dbo.lobbies'))
    CREATE UNIQUE INDEX ux_lobbies_secret ON dbo.lobbies ([secret]) WHERE [secret] IS NOT NULL;
GO

IF OBJECT_ID(N'dbo.lobby_members', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lobby_members (
        [lobby_id] bigint NOT NULL,
        [user_id] bigint NOT NULL,
        [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [flags] int NOT NULL CONSTRAINT df_lobby_members_flags DEFAULT (0),
        [additional_name] nvarchar(80) COLLATE Latin1_General_100_BIN2 NULL,
        [joined_at] datetime2(6) NOT NULL CONSTRAINT df_lobby_members_joined_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_lobby_members PRIMARY KEY ([lobby_id], [user_id]),
        CONSTRAINT fk_lobby_members_lobby FOREIGN KEY ([lobby_id]) REFERENCES dbo.lobbies ([id]) ON DELETE CASCADE
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_lobby_members_user_id' AND [object_id] = OBJECT_ID(N'dbo.lobby_members'))
    CREATE INDEX ix_lobby_members_user_id ON dbo.lobby_members ([user_id]);
GO

IF OBJECT_ID(N'dbo.lobby_invites', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lobby_invites (
        [code] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [lobby_id] bigint NOT NULL,
        [inviter_id] bigint NOT NULL,
        [target_user_id] bigint NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT df_lobby_invites_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_lobby_invites PRIMARY KEY ([code]),
        CONSTRAINT fk_lobby_invites_lobby FOREIGN KEY ([lobby_id]) REFERENCES dbo.lobbies ([id]) ON DELETE CASCADE
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_lobby_invites_lobby_id' AND [object_id] = OBJECT_ID(N'dbo.lobby_invites'))
    CREATE INDEX ix_lobby_invites_lobby_id ON dbo.lobby_invites ([lobby_id]);
GO

IF OBJECT_ID(N'dbo.lobby_messages', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lobby_messages (
        [id] bigint NOT NULL,
        [lobby_id] bigint NOT NULL,
        [channel_id] bigint NOT NULL,
        [author_id] bigint NOT NULL,
        [type] int NOT NULL CONSTRAINT df_lobby_messages_type DEFAULT (0),
        [content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_lobby_messages_content DEFAULT (N''),
        [embeds] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [payload] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        [flags] int NOT NULL CONSTRAINT df_lobby_messages_flags DEFAULT (0),
        [application_id] bigint NOT NULL CONSTRAINT df_lobby_messages_application_id DEFAULT (0),
        [created_at] datetime2(6) NOT NULL CONSTRAINT df_lobby_messages_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_lobby_messages PRIMARY KEY ([id]),
        CONSTRAINT fk_lobby_messages_lobby FOREIGN KEY ([lobby_id]) REFERENCES dbo.lobbies ([id]) ON DELETE CASCADE
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_lobby_messages_lobby_id' AND [object_id] = OBJECT_ID(N'dbo.lobby_messages'))
    CREATE INDEX ix_lobby_messages_lobby_id ON dbo.lobby_messages ([lobby_id], [id] DESC);
GO
-- The full SDKMessageRequest is kept verbatim beside the indexed columns, so the response can
-- echo every field the SDK sent (allowed_mentions, components, poll, nonce, ...).
IF COL_LENGTH(N'dbo.lobby_messages', N'payload') IS NULL
    ALTER TABLE dbo.lobby_messages ADD [payload] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF OBJECT_ID(N'dbo.lobby_message_moderation', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.lobby_message_moderation (
        [message_id] bigint NOT NULL,
        [lobby_id] bigint NOT NULL,
        [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [updated_at] datetime2(6) NOT NULL CONSTRAINT df_lobby_message_moderation_updated_at DEFAULT (SYSUTCDATETIME()),
        [updated_by] bigint NULL,
        CONSTRAINT pk_lobby_message_moderation PRIMARY KEY ([message_id]),
        CONSTRAINT fk_lobby_message_moderation_message FOREIGN KEY ([message_id]) REFERENCES dbo.lobby_messages ([id]) ON DELETE CASCADE
    );
END
GO
