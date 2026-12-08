-- SPDX-License-Identifier: AGPL-3.0-or-later
-- discord-oss e9d908f3 background-job queue tables (workers/api/src/jobs.ts):
--   message-purge      src/api/util/handlers/MessagePurge.ts     dbo.message_purges
--   attachment-files   src/api/util/handlers/AttachmentFiles.ts  dbo.attachment_file_deletes / dbo.attachment_holds
--   image-files        src/api/util/handlers/ImageFiles.ts       dbo.image_file_deletes
--   discovery-index    src/api/util/handlers/Discovery.ts        dbo.discovery_terms
--   message-purge also prunes dbo.guild_entity_deletes on an hourly cadence.
--
-- The three partial workers previously created their own tables on first tick; every statement
-- below is guarded so those databases are unaffected and the workers' SweepSchema.Ensure becomes
-- a no-op. A queue table is not a protocol surface, so this stays outside the parent-owned
-- Data/SpacebarDbContext.cs; the EF sets live in Data/SpacebarDbContext.EfConvertedSweeps.cs.

IF OBJECT_ID(N'dbo.message_purges', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.message_purges (
        channel_id bigint NOT NULL CONSTRAINT pk_message_purges PRIMARY KEY,
        created_at datetime2(6) NOT NULL CONSTRAINT df_message_purges_created_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF OBJECT_ID(N'dbo.guild_entity_deletes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.guild_entity_deletes (
        guild_id bigint NOT NULL,
        entity_type smallint NOT NULL,
        entity_id bigint NOT NULL,
        version bigint NOT NULL
    );
    CREATE INDEX ix_guild_entity_deletes_guild_version ON dbo.guild_entity_deletes (guild_id, version);
END
GO

IF OBJECT_ID(N'dbo.attachment_file_deletes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.attachment_file_deletes (
        attachment_id bigint NOT NULL CONSTRAINT pk_attachment_file_deletes PRIMARY KEY,
        channel_id bigint NOT NULL,
        message_id bigint NULL,
        filename nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        created_at datetime2(6) NOT NULL CONSTRAINT df_attachment_file_deletes_created_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF OBJECT_ID(N'dbo.attachment_holds', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.attachment_holds (
        attachment_id bigint NOT NULL,
        channel_id bigint NOT NULL,
        message_id bigint NULL,
        filename nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        holder_message_id bigint NULL,
        holder_report_id bigint NULL
    );
    CREATE INDEX ix_attachment_holds_attachment_id ON dbo.attachment_holds (attachment_id);
END
GO

IF OBJECT_ID(N'dbo.image_file_deletes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.image_file_deletes (
        [path] nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT pk_image_file_deletes PRIMARY KEY,
        created_at datetime2(6) NOT NULL CONSTRAINT df_image_file_deletes_created_at DEFAULT (SYSUTCDATETIME())
    );
END
GO

IF OBJECT_ID(N'dbo.discovery_terms', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.discovery_terms (
        term nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        guild_id bigint NOT NULL,
        weight int NOT NULL
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_discovery_terms_term_guild' AND object_id = OBJECT_ID(N'dbo.discovery_terms'))
    CREATE INDEX ix_discovery_terms_term_guild ON dbo.discovery_terms (term, guild_id);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_discovery_terms_guild' AND object_id = OBJECT_ID(N'dbo.discovery_terms'))
    CREATE INDEX ix_discovery_terms_guild ON dbo.discovery_terms (guild_id);
GO
