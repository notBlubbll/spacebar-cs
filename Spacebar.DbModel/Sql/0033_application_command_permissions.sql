-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss e9d908f3 postgres migration 1790947136129-ApplicationCommandPermissions.ts plus the
-- two foreign-key indexes from 1791137482916-MoreForeignKeyIndexes.ts. The table backs the
-- command-permission overwrite routes ported in Applications/ApplicationCommands.cs and is resolved
-- at interaction time by the canUseCommand path in Applications/Interactions.cs.
--
-- The shape matches the on-first-use creation in ApplicationCommands.cs exactly, so databases that
-- already created the table through that path are unaffected; every statement is guarded.

IF OBJECT_ID(N'dbo.application_command_permissions', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.application_command_permissions (
        id bigint NOT NULL,
        guild_id bigint NOT NULL,
        application_id bigint NOT NULL,
        permissions nvarchar(max) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CONSTRAINT pk_application_command_permissions PRIMARY KEY (id, guild_id),
        CONSTRAINT fk_application_command_permissions_guild FOREIGN KEY (guild_id) REFERENCES dbo.guilds(id) ON DELETE CASCADE,
        CONSTRAINT fk_application_command_permissions_application FOREIGN KEY (application_id) REFERENCES dbo.applications(id) ON DELETE CASCADE,
        CONSTRAINT ck_application_command_permissions_json CHECK (ISJSON(permissions) = 1)
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_application_command_permissions_application' AND object_id = OBJECT_ID(N'dbo.application_command_permissions'))
    CREATE INDEX idx_application_command_permissions_application ON dbo.application_command_permissions (application_id);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_application_command_permissions_guild' AND object_id = OBJECT_ID(N'dbo.application_command_permissions'))
    CREATE INDEX idx_application_command_permissions_guild ON dbo.application_command_permissions (guild_id);
GO
