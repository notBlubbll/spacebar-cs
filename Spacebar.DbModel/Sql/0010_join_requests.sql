-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 GuildJoinRequest contract
-- (src/database/entities/GuildJoinRequest.ts, table "guild_join_requests" there).
IF OBJECT_ID(N'dbo.join_requests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.join_requests (
        id bigint NOT NULL CONSTRAINT pk_join_requests PRIMARY KEY,
        guild_id bigint NOT NULL,
        user_id bigint NOT NULL,
        application_status varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_join_requests_status DEFAULT ('STARTED'),
        form_responses nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_join_requests_form_responses DEFAULT (N'[]'),
        created_at datetime2(6) NOT NULL CONSTRAINT df_join_requests_created_at DEFAULT (SYSUTCDATETIME()),
        actioned_at datetime2(6) NULL,
        actioned_by_id bigint NULL,
        rejection_reason nvarchar(160) COLLATE Latin1_General_100_BIN2 NULL,
        last_seen datetime2(6) NULL,
        interview_channel_id bigint NULL,
        CONSTRAINT ck_join_requests_status CHECK (application_status IN (N'STARTED', N'SUBMITTED', N'REJECTED', N'APPROVED')),
        CONSTRAINT ck_join_requests_form_responses CHECK (ISJSON(form_responses, ARRAY) = 1),
        CONSTRAINT fk_join_requests_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT fk_join_requests_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE,
        -- No native ON DELETE action: a second cascading path from dbo.users (alongside
        -- fk_join_requests_user above) is rejected by SQL Server ("may cause cycles or
        -- multiple cascade paths"), verified empirically against a disposable LocalDB.
        -- Same restriction + same fix as fk_application_owner_id/fk_note_owner_id/
        -- fk_stream_owner_id (0001_schema.sql) and the 0008 scheduled-events creator_id:
        -- cleanup happens in tr_users_delete below instead of a native cascade.
        CONSTRAINT fk_join_requests_actioned_by FOREIGN KEY (actioned_by_id) REFERENCES dbo.users(id)
    );
    CREATE UNIQUE INDEX uq_join_requests_guild_user ON dbo.join_requests(guild_id, user_id);
    CREATE INDEX ix_join_requests_guild_status ON dbo.join_requests(guild_id, application_status);
    CREATE INDEX ix_join_requests_user ON dbo.join_requests(user_id);
END;
GO

-- Extend the existing statement-level delete actions without replacing any other
-- module's actions (same technique as 0008_scheduled_events.sql's tr_users_delete
-- extension). All cleanup occurs in the initiating DELETE's transaction.
DECLARE @userTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_users_delete'));
IF @userTrigger IS NULL THROW 51000, 'Missing user delete actions for join-requests migration.', 1;
IF CHARINDEX(N'-- join-requests actioned-by cleanup', @userTrigger) = 0
BEGIN
    DECLARE @userAnchor nvarchar(max) = N'DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;';
    IF CHARINDEX(@userAnchor, @userTrigger) = 0 THROW 51000, 'User delete action anchor drifted.', 1;
    SET @userTrigger = REPLACE(@userTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @userTrigger = REPLACE(@userTrigger, @userAnchor,
        N'-- join-requests actioned-by cleanup: preserve the request row, drop the moderator attribution.
    UPDATE jr SET actioned_by_id = NULL FROM dbo.join_requests jr JOIN deleted d ON d.id = jr.actioned_by_id;
    ' + @userAnchor);
    EXEC sys.sp_executesql @userTrigger;
END;
GO
