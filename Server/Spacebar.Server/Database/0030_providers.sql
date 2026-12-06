-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Provider administration and the public routes that read it. Pairs with
-- Admin/AdminProviders.cs and Integrations/{GameDirectory,ConnectionMetadata,GifDiscovery,ProfileWidgets}.cs
-- (discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577).
--
-- Storage decisions (prefer existing key/value tables over new entities):
--   * GIF provider settings live in dbo.config under integrations_gifs_{enabled,defaultProvider}
--     and integrations_gifs_{klipy,tenor}_{enabled,apiKey,apiKeyPath}, the same keys
--     Integrations/IntegrationSettings.cs already reads. Nothing new is created for them.
--   * Per-connection settings already live in dbo.connection_config as <provider>_<field>
--     (IntegrationDefaults seeds them); the admin PATCH writes those rows.
--   * The games admin route adds art and stores a catalogue, so one new table is warranted.
--
-- Only the custom game catalogue needs a table. Upstream's custom_games (migration
-- 1791550000000-CustomGames.ts) carries id, name, aliases (jsonb), icon_hash, cover_image_hash,
-- created_by (int8), created_at (timestamptz). The base class adds no further columns.
IF OBJECT_ID(N'dbo.custom_games', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.custom_games (
        id bigint NOT NULL CONSTRAINT pk_custom_games PRIMARY KEY,
        name nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        aliases nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL
            CONSTRAINT df_custom_games_aliases DEFAULT (N'[]')
            CONSTRAINT ck_custom_games_aliases CHECK (ISJSON(aliases, ARRAY) = 1),
        icon_hash nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
        cover_image_hash nvarchar(255) COLLATE Latin1_General_100_BIN2 NULL,
        created_by bigint NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_custom_games_created_at DEFAULT (SYSUTCDATETIME())
    );

    -- The public games routes list the catalogue ordered by name (DetectableGames.load -> ORDER BY name ASC).
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ix_custom_games_name' AND [object_id] = OBJECT_ID(N'dbo.custom_games'))
        CREATE INDEX ix_custom_games_name ON dbo.custom_games (name) INCLUDE (aliases, icon_hash, cover_image_hash);
END
GO

-- The profile widget selection already exists as dbo.users.profile_widgets (0017_admin_users_config.sql,
-- a JSON array column with an ISJSON ARRAY check). GET/PUT /users/@me/widgets read and write it, so
-- no profile-widget column is added here; this migration only guarantees the defaults the new
-- provider settings read are present, which IntegrationDefaults materializes at host startup.
--
-- Upstream seeds nothing for gif/connection settings: Config defaults apply until an operator
-- changes them. The native settings reader treats an absent row as "unset", which is the same
-- outcome, so this migration deliberately adds no seed rows.
GO
