-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Official application role-connection metadata, per-user role connections and SKU
-- subscriptions. Entitlements and the SKU catalog already live in
-- 0073_store_skus_entitlements.sql; these tables back the remaining app/store routes.
-- Idempotent. No secrets.

IF OBJECT_ID(N'dbo.application_role_connections_metadata', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.application_role_connections_metadata (
        application_id bigint NOT NULL CONSTRAINT pk_application_role_connections_metadata PRIMARY KEY,
        metadata nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_application_role_connections_metadata_metadata DEFAULT (N'[]'),
        updated_at datetime2(6) NOT NULL
            CONSTRAINT df_application_role_connections_metadata_updated_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF OBJECT_ID(N'dbo.application_user_role_connections', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.application_user_role_connections (
        application_id bigint NOT NULL,
        user_id bigint NOT NULL,
        platform_name nvarchar(100) COLLATE Latin1_General_100_BIN2 NULL,
        platform_username nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        metadata nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_application_user_role_connections_metadata DEFAULT (N'{}'),
        updated_at datetime2(6) NOT NULL
            CONSTRAINT df_application_user_role_connections_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_application_user_role_connections PRIMARY KEY (application_id, user_id),
        CONSTRAINT fk_application_user_role_connections_user FOREIGN KEY (user_id)
            REFERENCES dbo.users (id) ON DELETE CASCADE
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_application_user_role_connections_user' AND object_id = OBJECT_ID(N'dbo.application_user_role_connections'))
    CREATE INDEX ix_application_user_role_connections_user ON dbo.application_user_role_connections (user_id);
GO

IF OBJECT_ID(N'dbo.store_subscriptions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_subscriptions (
        id bigint NOT NULL CONSTRAINT pk_store_subscriptions PRIMARY KEY,
        user_id bigint NOT NULL,
        sku_ids nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_subscriptions_sku_ids DEFAULT (N'[]'),
        renewal_sku_ids nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL,
        entitlement_ids nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_subscriptions_entitlement_ids DEFAULT (N'[]'),
        current_period_start datetime2(6) NOT NULL,
        current_period_end datetime2(6) NOT NULL,
        status int NOT NULL CONSTRAINT df_store_subscriptions_status DEFAULT (0),
        canceled_at datetime2(6) NULL,
        country nvarchar(8) COLLATE Latin1_General_100_BIN2 NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_store_subscriptions_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_store_subscriptions_user FOREIGN KEY (user_id)
            REFERENCES dbo.users (id) ON DELETE CASCADE
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_store_subscriptions_user' AND object_id = OBJECT_ID(N'dbo.store_subscriptions'))
    CREATE INDEX ix_store_subscriptions_user ON dbo.store_subscriptions (user_id, created_at DESC, id DESC);
GO
