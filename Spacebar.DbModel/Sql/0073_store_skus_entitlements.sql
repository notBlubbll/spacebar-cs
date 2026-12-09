-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Native SKU and entitlement entities backing the store/monetization routes.
-- discord-oss ships these routes as fixtures (applications/#application_id/entitlements.ts and
-- skus.ts both res.json([])), so there is no upstream table to mirror: store_skus records the
-- catalog rows that entitlements point at, and entitlements records every grant made by
-- virtual-currency redemption, premium collectible claims and native admin/powerup flows.
-- Idempotent. No secrets.

IF OBJECT_ID(N'dbo.store_skus', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_skus (
        id nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_store_skus PRIMARY KEY,
        application_id bigint NULL,
        type int NOT NULL CONSTRAINT df_store_skus_type DEFAULT (0),
        product_line int NOT NULL CONSTRAINT df_store_skus_product_line DEFAULT (0),
        name nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT df_store_skus_name DEFAULT (N''),
        slug nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
        premium bit NOT NULL CONSTRAINT df_store_skus_premium DEFAULT (0),
        exclusive bit NOT NULL CONSTRAINT df_store_skus_exclusive DEFAULT (0),
        flags bigint NOT NULL CONSTRAINT df_store_skus_flags DEFAULT (0),
        access_type int NOT NULL CONSTRAINT df_store_skus_access_type DEFAULT (1),
        created_at datetime2(6) NOT NULL CONSTRAINT df_store_skus_created_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_store_skus_application' AND object_id = OBJECT_ID(N'dbo.store_skus'))
    CREATE INDEX ix_store_skus_application ON dbo.store_skus (application_id, created_at, id);
GO

IF OBJECT_ID(N'dbo.entitlements', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.entitlements (
        id bigint NOT NULL CONSTRAINT pk_entitlements PRIMARY KEY,
        sku_id nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
        application_id bigint NULL,
        user_id bigint NULL,
        guild_id bigint NULL,
        type int NOT NULL,
        deleted bit NOT NULL CONSTRAINT df_entitlements_deleted DEFAULT (0),
        consumed bit NOT NULL CONSTRAINT df_entitlements_consumed DEFAULT (0),
        gift_code_flags int NOT NULL CONSTRAINT df_entitlements_gift_code_flags DEFAULT (0),
        starts_at datetime2(6) NULL,
        ends_at datetime2(6) NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_entitlements_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_entitlements_sku FOREIGN KEY (sku_id) REFERENCES dbo.store_skus (id),
        CONSTRAINT fk_entitlements_user FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_entitlements_user' AND object_id = OBJECT_ID(N'dbo.entitlements'))
    CREATE INDEX ix_entitlements_user ON dbo.entitlements (user_id, created_at DESC, id DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_entitlements_application' AND object_id = OBJECT_ID(N'dbo.entitlements'))
    CREATE INDEX ix_entitlements_application ON dbo.entitlements (application_id, created_at DESC, id DESC);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_entitlements_guild' AND object_id = OBJECT_ID(N'dbo.entitlements'))
    CREATE INDEX ix_entitlements_guild ON dbo.entitlements (guild_id, created_at DESC, id DESC);
GO
