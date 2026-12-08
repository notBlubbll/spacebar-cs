-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Run with sqlcmd -b -I only in an isolated empty database after --migrate.
-- Root DELETEs below deliberately overlap multiple paths. All test data is rolled back.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM dbo.guilds) OR EXISTS (SELECT 1 FROM dbo.users) OR EXISTS (SELECT 1 FROM dbo.messages)
    THROW 52000, 'This fixture requires a fresh, isolated Spacebar database.', 1;

BEGIN TRANSACTION;
INSERT dbo.guilds (id, name, features, large, premium_tier, unavailable, welcome_screen, widget_enabled, nsfw, channel_ordering)
SELECT id, N'fixture', N'[]', 0, 0, 0, N'{}', 0, 0, N'[]' FROM (VALUES (1), (2), (3)) v(id);
INSERT dbo.channels (id, guild_id, created_at, [type], nsfw, flags)
VALUES (10,1,SYSUTCDATETIME(),0,0,0), (11,2,SYSUTCDATETIME(),0,0,0), (12,3,SYSUTCDATETIME(),0,0,0);
UPDATE dbo.channels SET parent_id=10 WHERE id=11;
UPDATE dbo.guilds SET system_channel_id=11 WHERE id=1;
INSERT dbo.templates (id, code, name, created_at, updated_at, source_guild_id, serialized_source_guild)
VALUES (13, N'fixture', N'fixture', SYSUTCDATETIME(), SYSUTCDATETIME(),2,N'{}');
UPDATE dbo.guilds SET template_id=13 WHERE id=1;
INSERT dbo.webhooks (id,[type],guild_id,channel_id,source_guild_id,source_channel_id) VALUES (20,1,1,10,2,11);
INSERT dbo.messages (id, guild_id, channel_id, thread_id, webhook_id, embeds, reactions, [type])
VALUES (30,1,12,NULL,20,N'[]',N'[]',0), (31,3,12,11,20,N'[]',N'[]',0), (32,3,12,NULL,NULL,N'[]',N'[]',0);
UPDATE dbo.messages SET message_reference_id=30 WHERE id=32;
INSERT dbo.attachments (id,filename,size,channel_id,message_id) VALUES (40,N'a',0,10,30),(41,N'b',0,12,32);
INSERT dbo.cloud_attachments (id,channel_id,upload_filename,user_filename) VALUES (42,11,N'c',N'c');

DELETE dbo.guilds WHERE id IN (1,2);
IF EXISTS (SELECT 1 FROM dbo.guilds WHERE id IN (1,2)) OR EXISTS (SELECT 1 FROM dbo.channels WHERE id IN (10,11))
    OR EXISTS (SELECT 1 FROM dbo.messages WHERE id IN (30,31)) OR EXISTS (SELECT 1 FROM dbo.webhooks WHERE id=20)
    OR EXISTS (SELECT 1 FROM dbo.templates WHERE id=13) OR EXISTS (SELECT 1 FROM dbo.attachments WHERE id=40)
    OR NOT EXISTS (SELECT 1 FROM dbo.messages WHERE id=32 AND message_reference_id IS NULL)
    OR NOT EXISTS (SELECT 1 FROM dbo.attachments WHERE id=41) OR NOT EXISTS (SELECT 1 FROM dbo.cloud_attachments WHERE id=42 AND channel_id IS NULL)
    THROW 52001, 'Multi-guild cascade or SET NULL failed.', 1;

INSERT dbo.users (id, username, discriminator, desktop, mobile, premium, premium_type, bot, bio, system, nsfw_allowed,
    mfa_enabled, created_at, verified, disabled, deleted, flags, public_flags, purchased_flags, premium_usage_flags, rights, data, fingerprints)
SELECT id, N'fixture', N'0001', 0,0,0,0,0,N'',0,0,0,SYSUTCDATETIME(),0,0,0,0,0,0,0,0,N'{}',N'[]'
FROM (VALUES (50),(51),(52)) v(id);
INSERT dbo.applications (id,name,hook,bot_public,bot_require_code_grant,verify_key,flags,owner_id,bot_user_id)
VALUES (60,N'app',0,0,0,N'k',0,50,51);
INSERT dbo.notes (id,owner_id,target_id,content) VALUES (61,50,51,N'n'),(62,NULL,NULL,N'a'),(63,NULL,NULL,N'b');
INSERT dbo.avatar_decorations(id,asset,uploader_id,allowed_user_ids,allowed_guild_ids,allowed_role_ids)
VALUES (64,N'asset',50,N'[]',N'[]',N'[]');
UPDATE dbo.users SET avatar_decoration_id=64 WHERE id=52;
INSERT dbo.webhooks (id,[type],user_id,application_id) VALUES (70,1,51,60);
INSERT dbo.messages (id,author_id,member_id,webhook_id,application_id,embeds,reactions,[type])
VALUES (71,51,50,70,60,N'[]',N'[]',0);
UPDATE dbo.cloud_attachments SET user_id=51 WHERE id=42;
DELETE dbo.users WHERE id IN (50,51);
IF EXISTS (SELECT 1 FROM dbo.users WHERE id IN (50,51)) OR EXISTS (SELECT 1 FROM dbo.applications WHERE id=60)
    OR EXISTS (SELECT 1 FROM dbo.messages WHERE id=71) OR EXISTS (SELECT 1 FROM dbo.webhooks WHERE id=70)
    OR EXISTS (SELECT 1 FROM dbo.notes WHERE id=61) OR EXISTS (SELECT 1 FROM dbo.avatar_decorations WHERE id=64)
    OR NOT EXISTS (SELECT 1 FROM dbo.users WHERE id=52 AND avatar_decoration_id IS NULL)
    OR NOT EXISTS (SELECT 1 FROM dbo.cloud_attachments WHERE id=42 AND user_id IS NULL)
    OR (SELECT COUNT(*) FROM dbo.notes WHERE id IN (62,63))<>2
    THROW 52002, 'Multi-user cascade, nullable uniqueness or SET NULL failed.', 1;

-- A pack can name a sticker in the very set cascading from it.
INSERT dbo.sticker_packs (id,name) VALUES (80,N'pack');
INSERT dbo.stickers (id,name,pack_id,[type],format_type) VALUES (81,N'sticker',80,1,1);
UPDATE dbo.sticker_packs SET cover_sticker_fk_id=81 WHERE id=80;
DELETE dbo.sticker_packs WHERE id=80;
IF EXISTS (SELECT 1 FROM dbo.stickers WHERE id=81) THROW 52003, 'Sticker pack cascade failed.', 1;

-- The surviving guild's NO ACTION reference must still block deleting its channel.
UPDATE dbo.guilds SET rules_channel_id=12 WHERE id=3;
BEGIN TRY
    DELETE dbo.channels WHERE id=12;
    THROW 52004, 'A surviving NO ACTION reference did not prevent the DELETE.', 1;
END TRY
BEGIN CATCH
    IF ERROR_NUMBER()<>547 THROW;
END CATCH;
IF XACT_STATE()<>0 ROLLBACK;
PRINT 'Referential action fixtures passed.';
