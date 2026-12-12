-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Wishlists (discord-userdoccers docs PR #563, pages/resources/wishlist.mdx).
-- A wishlist is a per-user ordered collection of SKUs that other users can gift from.
-- Upstream keeps the list behind /users/@me and exposes a public /wishlists/{id} view whose
-- visibility is controlled by the owner (0 PRIVATE, 1 PUBLIC); wishlist_settings on the user
-- profile is a map of wishlist id -> {visibility, updated_at}, which maps 1:1 onto these rows.
-- store_skus already holds the catalog (0073), so items reference it by id; a wishlist item
-- must survive a catalog row being deleted, hence no FK to store_skus.
-- Idempotent. No secrets.

IF OBJECT_ID(N'dbo.wishlists', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.wishlists (
        id bigint NOT NULL CONSTRAINT pk_wishlists PRIMARY KEY,
        user_id bigint NOT NULL,
        visibility int NOT NULL CONSTRAINT df_wishlists_visibility DEFAULT (0),
        created_at datetime2(6) NOT NULL CONSTRAINT df_wishlists_created_at DEFAULT (SYSUTCDATETIME()),
        updated_at datetime2(6) NOT NULL CONSTRAINT df_wishlists_updated_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT fk_wishlists_user FOREIGN KEY (user_id) REFERENCES dbo.users (id) ON DELETE CASCADE,
        CONSTRAINT ck_wishlists_visibility CHECK (visibility IN (0, 1))
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ux_wishlists_user' AND object_id = OBJECT_ID(N'dbo.wishlists'))
    CREATE UNIQUE INDEX ux_wishlists_user ON dbo.wishlists (user_id);
GO

IF OBJECT_ID(N'dbo.wishlist_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.wishlist_items (
        wishlist_id bigint NOT NULL,
        sku_id nvarchar(255) COLLATE Latin1_General_100_BIN2 NOT NULL,
        position int NOT NULL CONSTRAINT df_wishlist_items_position DEFAULT (0),
        added_at datetime2(6) NOT NULL CONSTRAINT df_wishlist_items_added_at DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT pk_wishlist_items PRIMARY KEY (wishlist_id, sku_id),
        CONSTRAINT fk_wishlist_items_wishlist FOREIGN KEY (wishlist_id) REFERENCES dbo.wishlists (id) ON DELETE CASCADE
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_wishlist_items_position' AND object_id = OBJECT_ID(N'dbo.wishlist_items'))
    CREATE INDEX ix_wishlist_items_position ON dbo.wishlist_items (wishlist_id, position, sku_id);
GO
