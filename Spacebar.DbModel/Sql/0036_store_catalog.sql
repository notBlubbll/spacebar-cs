-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac3 store catalogue and sticker-pack curation.
--   src/database/migration/postgres/1791560000000-Store.ts
--   src/database/migration/postgres/1791662738491-BuiltinStorePackCustomization.ts
--   src/database/migration/postgres/1791807003271-StoreSelectionDeletion.ts
--   src/database/migration/postgres/1791950314629-StickerPackCuration.ts
--   src/database/entities/StoreCollectible.ts, StickerPack.ts, Sticker.ts
--
-- Admin POST/PATCH for packs and items needs dbo.store_packs / store_items. Builtin pack
-- overrides need dbo.store_hidden_packs. Deleting an item records dbo.store_item_deletions so a
-- later profile write can drop that SKU; the row cleanup itself runs in the delete handler
-- (users/members have no profile_collectibles column, so there is no trigger).
-- sticker_packs gain sku_id/position/hidden and stickers gain version/sort_value/pack_upload,
-- the columns StickerPack.toJSON and the admin sticker writer already assume.

IF OBJECT_ID(N'dbo.store_packs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_packs (
        id bigint NOT NULL CONSTRAINT pk_store_packs PRIMARY KEY,
        name nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        summary nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_packs_summary DEFAULT (N''),
        banner_hash nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        logo_hash nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        position int NOT NULL CONSTRAINT df_store_packs_position DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_store_packs_created_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_store_packs_position' AND object_id = OBJECT_ID(N'dbo.store_packs'))
    CREATE INDEX ix_store_packs_position ON dbo.store_packs (position, created_at, id);
GO

IF OBJECT_ID(N'dbo.store_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_items (
        id bigint NOT NULL CONSTRAINT pk_store_items PRIMARY KEY,
        pack_id bigint NOT NULL,
        type int NOT NULL,
        name nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        summary nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_items_summary DEFAULT (N''),
        label nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_items_label DEFAULT (N''),
        data nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_items_data DEFAULT (N'{}')
            CONSTRAINT ck_store_items_data CHECK (ISJSON(data, OBJECT) = 1),
        position int NOT NULL CONSTRAINT df_store_items_position DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_store_items_created_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_store_items_pack_id FOREIGN KEY (pack_id) REFERENCES dbo.store_packs (id) ON DELETE CASCADE,
        CONSTRAINT ck_store_items_type CHECK (type BETWEEN 0 AND 3)
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_store_items_pack_id' AND object_id = OBJECT_ID(N'dbo.store_items'))
    CREATE INDEX ix_store_items_pack_id ON dbo.store_items (pack_id, position, created_at, id);
GO

IF OBJECT_ID(N'dbo.store_hidden_packs', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_hidden_packs (
        sku_id bigint NOT NULL CONSTRAINT pk_store_hidden_packs PRIMARY KEY,
        hidden bit NOT NULL CONSTRAINT df_store_hidden_packs_hidden DEFAULT (1),
        customization nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_store_hidden_packs_customization DEFAULT (N'{}')
            CONSTRAINT ck_store_hidden_packs_customization CHECK (ISJSON(customization, OBJECT) = 1)
    );
END
GO

IF OBJECT_ID(N'dbo.store_item_deletions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.store_item_deletions (
        sku_id nvarchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_store_item_deletions PRIMARY KEY,
        deleted_at datetime2(6) NOT NULL CONSTRAINT df_store_item_deletions_deleted_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF COL_LENGTH(N'dbo.sticker_packs', N'sku_id') IS NULL
    ALTER TABLE dbo.sticker_packs ADD sku_id bigint NULL;
GO
IF COL_LENGTH(N'dbo.sticker_packs', N'position') IS NULL
    ALTER TABLE dbo.sticker_packs ADD position int NOT NULL CONSTRAINT df_sticker_packs_position DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.sticker_packs', N'hidden') IS NULL
    ALTER TABLE dbo.sticker_packs ADD hidden bit NOT NULL CONSTRAINT df_sticker_packs_hidden DEFAULT (0);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_sticker_packs_position' AND object_id = OBJECT_ID(N'dbo.sticker_packs'))
    CREATE INDEX ix_sticker_packs_position ON dbo.sticker_packs (position, id);
GO

IF COL_LENGTH(N'dbo.stickers', N'version') IS NULL
    ALTER TABLE dbo.stickers ADD version bigint NOT NULL CONSTRAINT df_stickers_version DEFAULT (0);
GO
IF COL_LENGTH(N'dbo.stickers', N'sort_value') IS NULL
    ALTER TABLE dbo.stickers ADD sort_value int NULL;
GO
IF COL_LENGTH(N'dbo.stickers', N'pack_upload') IS NULL
    ALTER TABLE dbo.stickers ADD pack_upload bit NOT NULL CONSTRAINT df_stickers_pack_upload DEFAULT (0);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_stickers_pack_sort' AND object_id = OBJECT_ID(N'dbo.stickers'))
    CREATE INDEX ix_stickers_pack_sort ON dbo.stickers (pack_id, sort_value, id);
GO
