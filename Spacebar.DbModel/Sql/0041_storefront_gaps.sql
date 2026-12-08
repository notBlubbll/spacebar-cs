-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss 5ca66ac3 profile collectibles (src/database/migration/postgres/
-- 1790933976000-UserGlobalNameProfileCollectibles.ts) and the deleted-item cleanup in
-- src/api/util/utility/store.ts clearStoreSelections. users and members already clear
-- avatar_decoration_data and collectibles.nameplate; this column is the array that
-- cleanup also filters. Idempotent. No secrets.

IF COL_LENGTH(N'dbo.users', N'profile_collectibles') IS NULL
    ALTER TABLE dbo.users ADD profile_collectibles nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT ck_users_profile_collectibles CHECK (profile_collectibles IS NULL OR ISJSON(profile_collectibles, ARRAY) = 1);
GO

IF COL_LENGTH(N'dbo.members', N'profile_collectibles') IS NULL
    ALTER TABLE dbo.members ADD profile_collectibles nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL
        CONSTRAINT ck_members_profile_collectibles CHECK (profile_collectibles IS NULL OR ISJSON(profile_collectibles, ARRAY) = 1);
GO