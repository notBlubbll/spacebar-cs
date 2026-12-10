-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Partner SDK (specs/openapi.json: /partner-sdk/**): provisional-account links, issued
-- partner tokens and per-message external moderation metadata. Every statement is guarded so
-- the file is idempotent on an already-migrated database; batches are separated with GO.
--
-- external_user_id is opaque and may be 1024 characters (spec maxLength), which is too wide
-- for an index key, so the unique identity uses its SHA-256 base64url digest instead.

IF OBJECT_ID(N'dbo.partner_provisional_accounts', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.partner_provisional_accounts (
        [id] bigint NOT NULL,
        [application_id] bigint NOT NULL,
        [external_auth_type] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_partner_provisional_accounts_auth_type] DEFAULT (N''),
        [external_user_id] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [external_user_id_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [user_id] bigint NULL,
        [preferred_global_name] nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
        [unmerged_at] datetime2(6) NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT [df_partner_provisional_accounts_created_at] DEFAULT (SYSUTCDATETIME()),
        [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_partner_provisional_accounts_updated_at] DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT [pk_partner_provisional_accounts] PRIMARY KEY ([id]),
        CONSTRAINT [uq_partner_provisional_accounts_identity] UNIQUE ([application_id], [external_user_id_hash]),
        CONSTRAINT [fk_partner_provisional_accounts_application] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE,
        CONSTRAINT [fk_partner_provisional_accounts_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE SET NULL
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_partner_provisional_accounts_user' AND [object_id]=OBJECT_ID(N'dbo.partner_provisional_accounts'))
    CREATE INDEX [ix_partner_provisional_accounts_user] ON dbo.partner_provisional_accounts ([user_id]) WHERE [user_id] IS NOT NULL;
GO

IF OBJECT_ID(N'dbo.partner_tokens', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.partner_tokens (
        [id] bigint NOT NULL,
        [application_id] bigint NOT NULL,
        [provisional_account_id] bigint NULL,
        [user_id] bigint NULL,
        [token_type] nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_partner_tokens_token_type] DEFAULT (N'Bearer'),
        [scope] nvarchar(1024) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [df_partner_tokens_scope] DEFAULT (N''),
        [access_token_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [id_token_hash] varchar(43) COLLATE Latin1_General_100_BIN2 NULL,
        [expires_at] datetime2(6) NOT NULL,
        [revoked_at] datetime2(6) NULL,
        [created_at] datetime2(6) NOT NULL CONSTRAINT [df_partner_tokens_created_at] DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT [pk_partner_tokens] PRIMARY KEY ([id]),
        CONSTRAINT [fk_partner_tokens_application] FOREIGN KEY ([application_id]) REFERENCES dbo.[applications] ([id]) ON DELETE CASCADE,
        CONSTRAINT [fk_partner_tokens_user] FOREIGN KEY ([user_id]) REFERENCES dbo.[users] ([id]) ON DELETE SET NULL
    );
END
GO
-- provisional_account_id is deliberately not a foreign key: applications -> partner_tokens and
-- applications -> partner_provisional_accounts -> partner_tokens would be two cascade paths.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ux_partner_tokens_access_hash' AND [object_id]=OBJECT_ID(N'dbo.partner_tokens'))
    CREATE UNIQUE INDEX [ux_partner_tokens_access_hash] ON dbo.partner_tokens ([access_token_hash]);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ux_partner_tokens_id_hash' AND [object_id]=OBJECT_ID(N'dbo.partner_tokens'))
    CREATE UNIQUE INDEX [ux_partner_tokens_id_hash] ON dbo.partner_tokens ([id_token_hash]) WHERE [id_token_hash] IS NOT NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_partner_tokens_provisional' AND [object_id]=OBJECT_ID(N'dbo.partner_tokens'))
    CREATE INDEX [ix_partner_tokens_provisional] ON dbo.partner_tokens ([provisional_account_id], [revoked_at]);
GO

IF OBJECT_ID(N'dbo.partner_moderation_metadata', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.partner_moderation_metadata (
        [message_id] bigint NOT NULL,
        [channel_id] bigint NOT NULL,
        [user_id_1] bigint NOT NULL,
        [user_id_2] bigint NOT NULL,
        [metadata] nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [ck_partner_moderation_metadata_metadata] CHECK (ISJSON([metadata], OBJECT) = 1),
        [updated_by] bigint NULL,
        [updated_at] datetime2(6) NOT NULL CONSTRAINT [df_partner_moderation_metadata_updated_at] DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT [pk_partner_moderation_metadata] PRIMARY KEY ([message_id])
    );
END
GO
-- messages has an INSTEAD OF DELETE trigger (0002), so this auxiliary row is cleaned up by the
-- message pipeline rather than by a cascading foreign key; the index keeps that lookup cheap.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'ix_partner_moderation_metadata_dm' AND [object_id]=OBJECT_ID(N'dbo.partner_moderation_metadata'))
    CREATE INDEX [ix_partner_moderation_metadata_dm] ON dbo.partner_moderation_metadata ([user_id_1], [user_id_2]);
GO
