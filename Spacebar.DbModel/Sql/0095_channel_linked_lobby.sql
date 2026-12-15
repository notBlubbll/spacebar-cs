-- A guild channel can be linked to a game lobby (the client shows "Text (Linked to Game)" and
-- the linked-lobby notice when linked_lobby carries an application_id). Configured on the channel
-- row; the API and gateway projections expose it when present.

IF COL_LENGTH('dbo.channels', 'linked_lobby') IS NULL
    ALTER TABLE dbo.channels ADD linked_lobby nvarchar(max) NULL;
GO
IF COL_LENGTH('dbo.channels', 'game_id') IS NULL
    ALTER TABLE dbo.channels ADD game_id bigint NULL;
GO
