-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 parity slice: threads-extras (archived paging,
-- per-member GET, pins/ack), mentions-inbox dismissal, multi-avatar gallery, relationships ignore,
-- and DM helpers (missed-routes.md "Threads extras", "Mentions / message requests", "Multi-avatar
-- gallery", "Relationships", "DM helpers"). See Chat/ThreadsExtra.cs, Chat/DmHelpers.cs,
-- Accounts/MentionsInbox.cs, Accounts/AvatarGallery.cs, Accounts/RelationshipsIgnore.cs.
--
-- dbo.relationships.user_ignored and dbo.channels.thread_metadata already exist (0001_schema.sql):
-- the ignore routes and the archived/active thread listings need NO new storage at all.
--
-- Four additive, idempotent changes remain:
--   dbo.users.recent_avatars        - src/database/entities/User.ts recent_avatars (jsonb there,
--                                      nvarchar(max) JSON array here); GET/DELETE /users/@me/avatars.
--   dbo.recipients.blocked_user_warning_dismissed - src/database/entities/Recipient.ts; POST
--                                      /channels/:id/blocked-user-warning-dismissal.
--   dbo.recipients.message_request_timestamp      - src/database/entities/Recipient.ts; read by
--                                      PUT /channels/recipients/@me/batch-reject (sets it back to
--                                      NULL). Nothing in this port populates it yet -- creating a
--                                      pending "message request" DM is a separate, not-yet-ported
--                                      slice of users/@me/channels.ts's POST handler (owned by
--                                      Chat/DirectMessages.cs, outside this migration's file list) --
--                                      so the column exists and is readable/clearable, but always
--                                      reads back NULL until that future slice sets it.
--   dbo.mention_dismissals (new table) - src/database/entities/MentionDismissal.ts; DELETE
--                                      /users/@me/mentions/:message_id.

IF COL_LENGTH('dbo.users', 'recent_avatars') IS NULL
    ALTER TABLE dbo.users ADD [recent_avatars] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_users_recent_avatars] CHECK ([recent_avatars] IS NULL OR ISJSON([recent_avatars], ARRAY) = 1);
GO

IF COL_LENGTH('dbo.recipients', 'blocked_user_warning_dismissed') IS NULL
    ALTER TABLE dbo.recipients ADD [blocked_user_warning_dismissed] bit NOT NULL
        CONSTRAINT [df_recipients_blocked_user_warning_dismissed] DEFAULT (0);
GO

IF COL_LENGTH('dbo.recipients', 'message_request_timestamp') IS NULL
    ALTER TABLE dbo.recipients ADD [message_request_timestamp] datetime2(6) NULL;
GO

-- Composite (user_id, message_id) key: a dismissal is per-viewer, per-message. message_id cascades
-- natively (single path, mirrors dbo.message_user_mentions.message_id); user_id does not (users
-- already has many cascade paths -- see 0001_schema.sql's "ON DELETE CASCADE: tr_users_delete"
-- comments) and is cleaned up by the tr_users_delete extension below instead.
IF OBJECT_ID(N'dbo.mention_dismissals', N'U') IS NULL
CREATE TABLE dbo.[mention_dismissals] (
    [user_id] bigint NOT NULL,
    [message_id] bigint NOT NULL,
    [dismissed_at] datetime2(6) NOT NULL CONSTRAINT [df_mention_dismissals_dismissed_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_mention_dismissals] PRIMARY KEY ([user_id], [message_id]),
    CONSTRAINT [fk_mention_dismissals_message] FOREIGN KEY ([message_id]) REFERENCES dbo.[messages] ([id]) ON DELETE CASCADE
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_mention_dismissals_message' AND [object_id] = OBJECT_ID(N'dbo.mention_dismissals'))
    CREATE INDEX [ix_mention_dismissals_message] ON dbo.mention_dismissals([message_id]);
GO

-- Extend the existing statement-level delete actions (same technique as 0008/0010/0020): a deleted
-- user's own dismissal rows disappear (the dismissal is meaningless without the dismisser), run
-- before the final physical DELETE FROM dbo.users so dbo.mention_dismissals never outlives the row
-- its PK depends on.
DECLARE @userTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_users_delete'));
IF @userTrigger IS NULL THROW 51000, 'Missing user delete actions for chat-accounts-extra migration.', 1;
IF CHARINDEX(N'-- chat-accounts-extra mention-dismissal cleanup', @userTrigger) = 0
BEGIN
    DECLARE @userAnchor nvarchar(max) = N'DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;';
    IF CHARINDEX(@userAnchor, @userTrigger) = 0 THROW 51000, 'User delete action anchor drifted.', 1;
    SET @userTrigger = REPLACE(@userTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @userTrigger = REPLACE(@userTrigger, @userAnchor,
        N'-- chat-accounts-extra mention-dismissal cleanup: the dismissal is meaningless without the dismisser.
    DELETE md FROM dbo.mention_dismissals md JOIN deleted d ON d.id = md.user_id;
    ' + @userAnchor);
    EXEC sys.sp_executesql @userTrigger;
END;
GO
