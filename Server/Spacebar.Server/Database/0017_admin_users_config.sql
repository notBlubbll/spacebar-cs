-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 admin API subset: users admin
-- (sessions+logout, password-reset, violations CRUD, mfa delete, badge-overrides,
-- pride-badges, staff-roles PUT, widgets, invites+disable-branch, customization-audit),
-- instance invites CRUD + revoke, experiments and settings. Experiments/settings reuse
-- the existing dbo.config key/value table (0001_schema.sql) and need no new table here.
-- Entities: src/database/entities/UserViolation.ts, src/database/entities/InstanceInvite.ts.

IF OBJECT_ID(N'dbo.user_violations', N'U') IS NULL
CREATE TABLE dbo.[user_violations] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [classification_type] int NOT NULL,
    [description] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [actions] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_user_violations_actions] DEFAULT (N'[]'),
    [flagged_content] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_user_violations_flagged_content] DEFAULT (N'[]'),
    [issued_by] bigint NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_user_violations_created_at] DEFAULT (SYSUTCDATETIME()),
    -- clients treat a violation as active until this passes; "permanent" uses the far-future
    -- sentinel 2100-01-01 (src/api/util/utility/safetyNotices.ts PERMANENT_VIOLATION_EXPIRY).
    [expires_at] datetime2(6) NOT NULL,
    [appeal_status] int NULL,
    [appealed_at] datetime2(6) NULL,
    [appeal_signal] int NULL,
    [appeal_user_input] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
    [appeal_resolved_by] bigint NULL,
    CONSTRAINT [pk_user_violations] PRIMARY KEY ([id]),
    CONSTRAINT [ck_user_violations_actions] CHECK (ISJSON([actions], ARRAY) = 1),
    CONSTRAINT [ck_user_violations_flagged_content] CHECK (ISJSON([flagged_content], ARRAY) = 1),
    CONSTRAINT [fk_user_violations_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE,
    -- issued_by/appeal_resolved_by are a second and third reference to dbo.users: SQL Server
    -- rejects more than one cascading path from the same child table (verified precedent:
    -- 0010_join_requests.sql's actioned_by_id, 0008_scheduled_events.sql's creator_id). Cleanup
    -- for these two happens in tr_users_delete below instead of a native cascade.
    CONSTRAINT [fk_user_violations_issued_by] FOREIGN KEY ([issued_by]) REFERENCES dbo.users([id]),
    CONSTRAINT [fk_user_violations_appeal_resolved_by] FOREIGN KEY ([appeal_resolved_by]) REFERENCES dbo.users([id])
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_user_violations_user_id' AND [object_id] = OBJECT_ID(N'dbo.user_violations'))
    CREATE INDEX [ix_user_violations_user_id] ON dbo.user_violations([user_id], [created_at] DESC);
GO

IF OBJECT_ID(N'dbo.instance_invites', N'U') IS NULL
CREATE TABLE dbo.[instance_invites] (
    [code] varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [creator_id] bigint NULL,
    [staff] bit NOT NULL CONSTRAINT [df_instance_invites_staff] DEFAULT (0),
    [note] nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
    [max_uses] int NOT NULL CONSTRAINT [df_instance_invites_max_uses] DEFAULT (1),
    [uses] int NOT NULL CONSTRAINT [df_instance_invites_uses] DEFAULT (0),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_instance_invites_created_at] DEFAULT (SYSUTCDATETIME()),
    [expires_at] datetime2(6) NULL,
    [revoked_at] datetime2(6) NULL,
    [revoked_by] bigint NULL,
    CONSTRAINT [pk_instance_invites] PRIMARY KEY ([code]),
    -- creator_id/revoked_by both reference dbo.users: plain FKs (NO ACTION), nulled by
    -- tr_users_delete below. The invite row itself survives its creator's deletion, same
    -- as instance invites surviving revocation: both are audit trail, not live state.
    CONSTRAINT [fk_instance_invites_creator] FOREIGN KEY ([creator_id]) REFERENCES dbo.users([id]),
    CONSTRAINT [fk_instance_invites_revoked_by] FOREIGN KEY ([revoked_by]) REFERENCES dbo.users([id])
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_instance_invites_creator' AND [object_id] = OBJECT_ID(N'dbo.instance_invites'))
    CREATE INDEX [ix_instance_invites_creator] ON dbo.instance_invites([creator_id]);
GO

-- One row per user describing which instance invite (if any) got them in and who invited
-- them, plus their personal bonus-invite allowance (src/database/entities/InstanceInvite.ts
-- InstanceInviteUser). Not a join table: every user has at most one such record.
IF OBJECT_ID(N'dbo.instance_invite_users', N'U') IS NULL
CREATE TABLE dbo.[instance_invite_users] (
    [user_id] bigint NOT NULL,
    [invite_code] varchar(32) COLLATE Latin1_General_100_BIN2 NULL,
    [inviter_id] bigint NULL,
    [joined_at] datetime2(6) NULL,
    [bonus_invites] int NOT NULL CONSTRAINT [df_instance_invite_users_bonus_invites] DEFAULT (0),
    CONSTRAINT [pk_instance_invite_users] PRIMARY KEY ([user_id]),
    CONSTRAINT [fk_instance_invite_users_invite] FOREIGN KEY ([invite_code]) REFERENCES dbo.instance_invites([code]),
    CONSTRAINT [fk_instance_invite_users_user] FOREIGN KEY ([user_id]) REFERENCES dbo.users([id]) ON DELETE CASCADE,
    -- inviter_id is a second reference to dbo.users (same restriction as above): nulled by
    -- tr_users_delete below instead of a native cascade.
    CONSTRAINT [fk_instance_invite_users_inviter] FOREIGN KEY ([inviter_id]) REFERENCES dbo.users([id])
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_instance_invite_users_inviter' AND [object_id] = OBJECT_ID(N'dbo.instance_invite_users'))
    CREATE INDEX [ix_instance_invite_users_inviter] ON dbo.instance_invite_users([inviter_id]);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_instance_invite_users_code' AND [object_id] = OBJECT_ID(N'dbo.instance_invite_users'))
    CREATE INDEX [ix_instance_invite_users_code] ON dbo.instance_invite_users([invite_code]);
GO

-- GET/PUT /api/admin/users/:id/widgets (admin surface for the client's profile-widgets
-- picker; same column shape convention as 0005's pride_badges addition).
IF COL_LENGTH('dbo.users', 'profile_widgets') IS NULL
    ALTER TABLE dbo.users ADD [profile_widgets] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT [df_users_profile_widgets] DEFAULT (N'[]')
        CONSTRAINT [ck_users_profile_widgets] CHECK (ISJSON([profile_widgets], ARRAY) = 1);
GO

-- Admin override for the user's account-standing page (src/schemas/responses/AccountStandingResponse.ts
-- AccountStandingState: 100 ALL_GOOD, 200 LIMITED, 300 VERY_LIMITED, 400 AT_RISK, 500 SUSPENDED).
-- NULL means "compute automatically from active violations" (accountStanding.ts).
IF COL_LENGTH('dbo.users', 'account_standing') IS NULL
    ALTER TABLE dbo.users ADD [account_standing] int NULL
        CONSTRAINT [ck_users_account_standing] CHECK ([account_standing] IS NULL OR [account_standing] IN (100, 200, 300, 400, 500));
GO

-- Extend the existing statement-level delete actions without replacing any other module's
-- actions (same technique as 0008/0010/0020's tr_users_delete extensions). All cleanup
-- occurs in the initiating DELETE's transaction. user_violations.user_id and
-- instance_invite_users.user_id cascade natively (single path each, declared above); only
-- the second/third references per table need manual nulling here.
DECLARE @userTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_users_delete'));
IF @userTrigger IS NULL THROW 51000, 'Missing user delete actions for admin-users-config migration.', 1;
IF CHARINDEX(N'-- admin-users-config cleanup', @userTrigger) = 0
BEGIN
    DECLARE @userAnchor nvarchar(max) = N'DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;';
    IF CHARINDEX(@userAnchor, @userTrigger) = 0 THROW 51000, 'User delete action anchor drifted.', 1;
    SET @userTrigger = REPLACE(@userTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @userTrigger = REPLACE(@userTrigger, @userAnchor,
        N'-- admin-users-config cleanup: preserve violations/invites, drop only the attribution.
    UPDATE v SET issued_by = NULL FROM dbo.user_violations v JOIN deleted d ON d.id = v.issued_by;
    UPDATE v SET appeal_resolved_by = NULL FROM dbo.user_violations v JOIN deleted d ON d.id = v.appeal_resolved_by;
    UPDATE i SET creator_id = NULL FROM dbo.instance_invites i JOIN deleted d ON d.id = i.creator_id;
    UPDATE i SET revoked_by = NULL FROM dbo.instance_invites i JOIN deleted d ON d.id = i.revoked_by;
    UPDATE iu SET inviter_id = NULL FROM dbo.instance_invite_users iu JOIN deleted d ON d.id = iu.inviter_id;
    ' + @userAnchor);
    EXEC sys.sp_executesql @userTrigger;
END;
GO
