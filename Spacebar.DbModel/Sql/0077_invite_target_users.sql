-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Official Discord API invite target-users contract
-- (discord/discord-api-spec 6542300: /invites/{code}/target-users and its
-- bulk-add, bulk-delete, job-status and {user_id} sub-routes).
--
-- target users restrict an invite to an explicit allow-list. The job row keeps the
-- asynchronous CSV-processing state exposed by GET .../target-users/job-status
-- (InviteTargetUsersJob: status 0 UNSPECIFIED, 1 PROCESSING, 2 COMPLETED, 3 FAILED).

IF OBJECT_ID(N'dbo.invite_target_users', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.invite_target_users (
        invite_code nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
        user_id bigint NOT NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_invite_target_users_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_invite_target_users PRIMARY KEY (invite_code, user_id),
        CONSTRAINT fk_invite_target_users_invite FOREIGN KEY (invite_code) REFERENCES dbo.invites(code) ON DELETE CASCADE,
        -- A deleted target user must not leave an un-deletable FK behind. Two cascading parents
        -- (invites and users) is the same shape as dbo.member_roles (members + roles).
        CONSTRAINT fk_invite_target_users_user FOREIGN KEY (user_id) REFERENCES dbo.users(id) ON DELETE CASCADE
    );
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_invite_target_users_user' AND [object_id] = OBJECT_ID(N'dbo.invite_target_users'))
    CREATE INDEX ix_invite_target_users_user ON dbo.invite_target_users(user_id);
GO

IF OBJECT_ID(N'dbo.invite_target_users_jobs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.invite_target_users_jobs (
        invite_code nvarchar(850) COLLATE Latin1_General_100_BIN2 NOT NULL,
        status int NOT NULL CONSTRAINT df_invite_target_users_jobs_status DEFAULT (0),
        total_users int NOT NULL CONSTRAINT df_invite_target_users_jobs_total_users DEFAULT (0),
        processed_users int NOT NULL CONSTRAINT df_invite_target_users_jobs_processed_users DEFAULT (0),
        created_at datetime2(6) NULL,
        completed_at datetime2(6) NULL,
        error_message nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        CONSTRAINT pk_invite_target_users_jobs PRIMARY KEY (invite_code),
        CONSTRAINT fk_invite_target_users_jobs_invite FOREIGN KEY (invite_code) REFERENCES dbo.invites(code) ON DELETE CASCADE,
        CONSTRAINT ck_invite_target_users_jobs_status CHECK (status IN (0, 1, 2, 3))
    );
END;
GO
