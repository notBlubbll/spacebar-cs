-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 contracts for this slice:
--   src/database/entities/User.ts (account_preferences JSON column),
--   src/api/util/utility/{EmailChange,phoneVerification,harvest}.ts (EmailChange/PhoneVerification/Harvest),
--   src/database/entities/ApplicationWidgetConfig.ts + ApplicationIdentity.ts (application widgets),
--   plus a small notification-center inbox and an embedded-activity config side table this port adds
--   because the activities launch plane itself is out of this slice (see .opencode-findings/missed-routes.md).

-- account_preferences: shared per-user JSON prefs blob (email categories, email-settings-initialized flag,
-- notification flags, badge display settings). dbo.Protocol/BadgeEndpoints.cs already reads/writes this
-- column name; it was never added by any earlier migration, so this also fixes that latent "Invalid column
-- name" bug, not just this slice's email/notification prefs.
IF COL_LENGTH('dbo.users', 'account_preferences') IS NULL
    ALTER TABLE dbo.users ADD [account_preferences] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT [ck_users_account_preferences] CHECK ([account_preferences] IS NULL OR ISJSON([account_preferences], VALUE) = 1);
GO

-- PUT /users/@me/email resend + POST /users/@me/email/verify-code: one pending code per user, replaced
-- on every PUT. Hashed (never store the plaintext code); short (10 minute) expiry matches upstream.
IF OBJECT_ID(N'dbo.email_changes', N'U') IS NULL
CREATE TABLE dbo.[email_changes] (
    [user_id] bigint NOT NULL,
    [code_hash] varbinary(32) NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_email_changes_created_at] DEFAULT (SYSUTCDATETIME()),
    [expires_at] datetime2(6) NOT NULL,
    [attempts] int NOT NULL CONSTRAINT [df_email_changes_attempts] DEFAULT (0),
    CONSTRAINT [pk_email_changes] PRIMARY KEY CLUSTERED ([user_id]),
    CONSTRAINT [fk_email_changes_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO

-- POST/DELETE /users/@me/phone + POST /phone-verifications/{resend,verify}: keyed by the normalized phone
-- number (not the user), matching upstream (verify.ts runs with authentication:"optional" -- a phone can be
-- verified before the caller is tied to an account at all). user_id is advisory only (who requested the
-- send), so no FK: deleting that account must not block an in-flight verification for the same phone number.
IF OBJECT_ID(N'dbo.phone_verifications', N'U') IS NULL
CREATE TABLE dbo.[phone_verifications] (
    [phone] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NULL,
    [code_hash] varbinary(32) NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_phone_verifications_created_at] DEFAULT (SYSUTCDATETIME()),
    [expires_at] datetime2(6) NOT NULL,
    [attempts] int NOT NULL CONSTRAINT [df_phone_verifications_attempts] DEFAULT (0),
    CONSTRAINT [pk_phone_verifications] PRIMARY KEY CLUSTERED ([phone])
);
GO

-- GET/POST /users/@me/harvest + GET /data-packages/{token}: GDPR export job. One pending job per user
-- (filtered unique index), file_key points into the existing MediaStore object store (dbo.push_devices-style
-- plumbing reuse: this port's MediaStore.Write/OpenAsync, not a brand-new storage layer).
IF OBJECT_ID(N'dbo.harvest_jobs', N'U') IS NULL
CREATE TABLE dbo.[harvest_jobs] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [status] varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_harvest_jobs_status] DEFAULT ('pending'),
    [backends] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_harvest_jobs_backends] DEFAULT (N'[]'),
    [file_key] nvarchar(300) COLLATE Latin1_General_100_BIN2 NULL,
    [requested_at] datetime2(6) NOT NULL CONSTRAINT [df_harvest_jobs_requested_at] DEFAULT (SYSUTCDATETIME()),
    [completed_at] datetime2(6) NULL,
    CONSTRAINT [pk_harvest_jobs] PRIMARY KEY NONCLUSTERED ([id]),
    CONSTRAINT [ck_harvest_jobs_status] CHECK ([status] IN (N'pending', N'completed', N'failed')),
    CONSTRAINT [ck_harvest_jobs_backends] CHECK (ISJSON([backends], ARRAY) = 1),
    CONSTRAINT [fk_harvest_jobs_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'uq_harvest_jobs_user_pending' AND [object_id] = OBJECT_ID(N'dbo.harvest_jobs'))
    CREATE UNIQUE INDEX [uq_harvest_jobs_user_pending] ON dbo.[harvest_jobs]([user_id]) WHERE [status] = 'pending';
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_harvest_jobs_user' AND [object_id] = OBJECT_ID(N'dbo.harvest_jobs'))
    CREATE INDEX [ix_harvest_jobs_user] ON dbo.[harvest_jobs]([user_id], [requested_at] DESC);
GO

-- GET /users/@me/notification-center/items: a small real inbox (upstream's own handler is a fixture
-- stub that always returns {items:[]}; this port keeps the table so other slices/admin tooling can push
-- real rows into it, and dismissal is real pagination state instead of a no-op).
IF OBJECT_ID(N'dbo.notification_center_items', N'U') IS NULL
CREATE TABLE dbo.[notification_center_items] (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [type] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [body] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_notification_center_items_body] DEFAULT (N'{}'),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_notification_center_items_created_at] DEFAULT (SYSUTCDATETIME()),
    [dismissed_at] datetime2(6) NULL,
    CONSTRAINT [pk_notification_center_items] PRIMARY KEY NONCLUSTERED ([id]),
    CONSTRAINT [ck_notification_center_items_body] CHECK (ISJSON([body], VALUE) = 1),
    CONSTRAINT [fk_notification_center_items_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_notification_center_items_user' AND [object_id] = OBJECT_ID(N'dbo.notification_center_items'))
    CREATE INDEX [ix_notification_center_items_user] ON dbo.[notification_center_items]([user_id], [dismissed_at], [id] DESC);
GO

-- GET/PUT/DELETE /applications/{id}/widget-config + POST .../assets + GET .../widget-configs
-- (src/database/entities/ApplicationWidgetConfig.ts, embedded JSON column there; modeled as a side table
-- here since this port's Application entity/table is otherwise untouched by this slice).
IF OBJECT_ID(N'dbo.application_widget_configs', N'U') IS NULL
CREATE TABLE dbo.[application_widget_configs] (
    [application_id] bigint NOT NULL,
    [config_id] bigint NOT NULL,
    [surfaces] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_app_widget_configs_surfaces] DEFAULT (N'{}'),
    [assets] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_app_widget_configs_assets] DEFAULT (N'[]'),
    [is_public] bit NOT NULL CONSTRAINT [df_app_widget_configs_public] DEFAULT (0),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_app_widget_configs_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_application_widget_configs] PRIMARY KEY CLUSTERED ([application_id]),
    CONSTRAINT [ck_app_widget_configs_surfaces] CHECK (ISJSON([surfaces], VALUE) = 1),
    CONSTRAINT [ck_app_widget_configs_assets] CHECK (ISJSON([assets], ARRAY) = 1),
    CONSTRAINT [fk_app_widget_configs_app] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE
);
GO

-- Per-user values for an application's widget ("data" value_type fields): GET/PUT/PATCH/DELETE
-- /applications/{id}/users/{user_id}/widget-data (src/database/entities/ApplicationIdentity.ts).
IF OBJECT_ID(N'dbo.application_widget_data', N'U') IS NULL
CREATE TABLE dbo.[application_widget_data] (
    [application_id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [username] nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
    [data] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_app_widget_data_data] DEFAULT (N'{}'),
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_app_widget_data_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_application_widget_data] PRIMARY KEY CLUSTERED ([application_id], [user_id]),
    CONSTRAINT [ck_app_widget_data_data] CHECK (ISJSON([data], VALUE) = 1),
    CONSTRAINT [fk_app_widget_data_app] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE,
    CONSTRAINT [fk_app_widget_data_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE
);
GO

-- GET/PATCH /applications/{id}/embedded-activity-config. Upstream scopes this per "owned embedded
-- activity" (an ephemeral voice-channel activity launch record from the activities launch plane, which
-- is a separate, not-yet-ported slice -- see missed-routes.md "Embedded activities"). Scoped per
-- application instead here (one config per app, owner-authenticated) so the config surface itself is
-- real and ready for that slice to key off application_id later.
IF OBJECT_ID(N'dbo.application_activity_configs', N'U') IS NULL
CREATE TABLE dbo.[application_activity_configs] (
    [application_id] bigint NOT NULL,
    [supported_platforms] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_app_activity_configs_platforms] DEFAULT (N'["web"]'),
    [default_orientation_lock_state] int NOT NULL CONSTRAINT [df_app_activity_configs_orientation] DEFAULT (1),
    [tablet_default_orientation_lock_state] int NOT NULL CONSTRAINT [df_app_activity_configs_tablet_orientation] DEFAULT (1),
    [requires_age_gate] bit NOT NULL CONSTRAINT [df_app_activity_configs_age_gate] DEFAULT (0),
    [activity_preview_video_asset_id] nvarchar(300) COLLATE Latin1_General_100_BIN2 NULL,
    [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_app_activity_configs_updated_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_application_activity_configs] PRIMARY KEY CLUSTERED ([application_id]),
    CONSTRAINT [ck_app_activity_configs_platforms] CHECK (ISJSON([supported_platforms], ARRAY) = 1),
    CONSTRAINT [fk_app_activity_configs_app] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE
);
GO

-- Extend the existing statement-level delete actions (same technique as 0008/0010): email_changes and
-- harvest_jobs already cascade natively (single FK path from users), so only the free-floating
-- phone_verifications.user_id advisory column needs manual cleanup here.
DECLARE @userTrigger nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.tr_users_delete'));
IF @userTrigger IS NULL THROW 51000, 'Missing user delete actions for accounts-apps-extra migration.', 1;
IF CHARINDEX(N'-- accounts-apps-extra phone-verification requester cleanup', @userTrigger) = 0
BEGIN
    DECLARE @userAnchor nvarchar(max) = N'DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;';
    IF CHARINDEX(@userAnchor, @userTrigger) = 0 THROW 51000, 'User delete action anchor drifted.', 1;
    SET @userTrigger = REPLACE(@userTrigger, N'CREATE TRIGGER', N'ALTER TRIGGER');
    SET @userTrigger = REPLACE(@userTrigger, @userAnchor,
        N'-- accounts-apps-extra phone-verification requester cleanup: keep the verification row (someone
    -- else may still be mid-flow on that phone number), drop only the requester attribution.
    UPDATE pv SET user_id = NULL FROM dbo.phone_verifications pv JOIN deleted d ON d.id = pv.user_id;
    ' + @userAnchor);
    EXEC sys.sp_executesql @userTrigger;
END;
GO
