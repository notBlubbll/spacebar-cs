-- SPDX-License-Identifier: AGPL-3.0-or-later
-- OAuth2 authorizations, short-lived single-use authorization codes and hashed tokens.
IF COL_LENGTH(N'dbo.applications', N'client_secret_hash') IS NULL
    ALTER TABLE dbo.applications ADD [client_secret_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF OBJECT_ID(N'dbo.application_authorizations', N'U') IS NULL
CREATE TABLE dbo.application_authorizations (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [application_id] bigint NOT NULL,
    [scopes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_application_authorizations_scopes] DEFAULT (N'[]'),
    [integration_type] int NOT NULL CONSTRAINT [df_application_authorizations_integration_type] DEFAULT (0),
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_application_authorizations_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_application_authorizations] PRIMARY KEY ([id]),
    CONSTRAINT [uq_application_authorizations_user_application] UNIQUE ([user_id], [application_id]),
    CONSTRAINT [ck_application_authorizations_scopes] CHECK (ISJSON([scopes], ARRAY) = 1)
);
GO
-- applications.owner_id/bot_user_id -> users has no DB-level cascade of its own (dbo.tr_users_delete
-- handles that procedurally), so a direct cascade here is the only path from either root to this
-- table: no multiple-cascade-path conflict.
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_application_authorizations_user')
    ALTER TABLE dbo.application_authorizations ADD CONSTRAINT [fk_application_authorizations_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_application_authorizations_application')
    ALTER TABLE dbo.application_authorizations ADD CONSTRAINT [fk_application_authorizations_application] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE;
GO

IF OBJECT_ID(N'dbo.oauth2_tokens', N'U') IS NULL
CREATE TABLE dbo.oauth2_tokens (
    [id] bigint NOT NULL,
    [user_id] bigint NOT NULL,
    [application_id] bigint NOT NULL,
    [authorization_id] bigint NULL,
    [scopes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_oauth2_tokens_scopes] DEFAULT (N'[]'),
    [access_token_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [refresh_token_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NULL,
    [code_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NULL,
    [expires_at] datetime2(6) NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_oauth2_tokens_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_oauth2_tokens] PRIMARY KEY ([id]),
    CONSTRAINT [ck_oauth2_tokens_scopes] CHECK (ISJSON([scopes], ARRAY) = 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ux_oauth2_tokens_access_hash' AND [object_id]=OBJECT_ID(N'dbo.oauth2_tokens'))
    CREATE UNIQUE INDEX [ux_oauth2_tokens_access_hash] ON dbo.oauth2_tokens([access_token_hash]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ux_oauth2_tokens_refresh_hash' AND [object_id]=OBJECT_ID(N'dbo.oauth2_tokens'))
    CREATE UNIQUE INDEX [ux_oauth2_tokens_refresh_hash] ON dbo.oauth2_tokens([refresh_token_hash]) WHERE [refresh_token_hash] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ux_oauth2_tokens_code_hash' AND [object_id]=OBJECT_ID(N'dbo.oauth2_tokens'))
    CREATE UNIQUE INDEX [ux_oauth2_tokens_code_hash] ON dbo.oauth2_tokens([code_hash]) WHERE [code_hash] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_oauth2_tokens_user_application' AND [object_id]=OBJECT_ID(N'dbo.oauth2_tokens'))
    CREATE INDEX [ix_oauth2_tokens_user_application] ON dbo.oauth2_tokens([user_id], [application_id]);
GO
-- Direct cascades on user_id/application_id (same reasoning as application_authorizations above).
-- authorization_id is deliberately NOT ON DELETE CASCADE/SET NULL: oauth2_tokens.user_id and
-- .application_id always match the authorization they point to (InsertToken only ever binds an
-- authorization_id from a row looked up by that same user_id+application_id), so the direct
-- cascades above already remove every token that could dangle; a second cascading path through
-- authorization_id would make this table reachable from dbo.users via two routes at once
-- (users -> application_authorizations -> oauth2_tokens, and users -> oauth2_tokens directly),
-- which SQL Server rejects as a multiple-cascade-path constraint.
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_tokens_user')
    ALTER TABLE dbo.oauth2_tokens ADD CONSTRAINT [fk_oauth2_tokens_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_tokens_application')
    ALTER TABLE dbo.oauth2_tokens ADD CONSTRAINT [fk_oauth2_tokens_application] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_tokens_authorization')
    ALTER TABLE dbo.oauth2_tokens ADD CONSTRAINT [fk_oauth2_tokens_authorization] FOREIGN KEY ([authorization_id]) REFERENCES dbo.application_authorizations ([id]);
GO

IF OBJECT_ID(N'dbo.oauth2_authorization_codes', N'U') IS NULL
CREATE TABLE dbo.oauth2_authorization_codes (
    [code_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [user_id] bigint NOT NULL,
    [application_id] bigint NOT NULL,
    [authorization_id] bigint NOT NULL,
    [scopes] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [redirect_uri] nvarchar(2048) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [code_challenge] varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    [guild_id] bigint NULL,
    [expires_at] datetime2(6) NOT NULL,
    [consumed_at] datetime2(6) NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_oauth2_authorization_codes_created_at] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [pk_oauth2_authorization_codes] PRIMARY KEY ([code_hash]),
    CONSTRAINT [ck_oauth2_authorization_codes_scopes] CHECK (ISJSON([scopes], ARRAY) = 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_oauth2_authorization_codes_expiry' AND [object_id]=OBJECT_ID(N'dbo.oauth2_authorization_codes'))
    CREATE INDEX [ix_oauth2_authorization_codes_expiry] ON dbo.oauth2_authorization_codes([expires_at]);
GO
-- Same shape as oauth2_tokens above: direct cascades on user_id/application_id, plain (non-cascading)
-- FK on authorization_id. Every caller that deletes an application_authorizations row (DeleteAuthorization,
-- RevokeAuthorizationIfNotBotInstall) already deletes this table's rows for that authorization first.
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_authorization_codes_user')
    ALTER TABLE dbo.oauth2_authorization_codes ADD CONSTRAINT [fk_oauth2_authorization_codes_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE CASCADE;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_authorization_codes_application')
    ALTER TABLE dbo.oauth2_authorization_codes ADD CONSTRAINT [fk_oauth2_authorization_codes_application] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE;
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE [name]=N'fk_oauth2_authorization_codes_authorization')
    ALTER TABLE dbo.oauth2_authorization_codes ADD CONSTRAINT [fk_oauth2_authorization_codes_authorization] FOREIGN KEY ([authorization_id]) REFERENCES dbo.application_authorizations ([id]);
GO

IF OBJECT_ID(N'dbo.oauth2_refresh_tokens', N'U') IS NULL
CREATE TABLE dbo.oauth2_refresh_tokens (
    [token_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NOT NULL,
    [oauth2_token_id] bigint NOT NULL,
    [created_at] datetime2(6) NOT NULL CONSTRAINT [df_oauth2_refresh_tokens_created_at] DEFAULT (SYSUTCDATETIME()),
    [consumed_at] datetime2(6) NULL,
    [revoked_at] datetime2(6) NULL,
    CONSTRAINT [pk_oauth2_refresh_tokens] PRIMARY KEY ([token_hash]),
    CONSTRAINT [fk_oauth2_refresh_tokens_token] FOREIGN KEY ([oauth2_token_id]) REFERENCES dbo.oauth2_tokens([id]) ON DELETE CASCADE
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_oauth2_refresh_tokens_token' AND [object_id]=OBJECT_ID(N'dbo.oauth2_refresh_tokens'))
    CREATE INDEX [ix_oauth2_refresh_tokens_token] ON dbo.oauth2_refresh_tokens([oauth2_token_id], [consumed_at]);
GO
