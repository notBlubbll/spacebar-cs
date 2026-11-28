-- Used only by Verify.ps1 in its newly-created LocalDB database.
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE 'SpacebarAdminTest[_]%' OR EXISTS (SELECT 1 FROM dbo.guilds)
    THROW 52000,'Expected an empty admin fixture database',1;
BEGIN TRANSACTION;
INSERT dbo.users(id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,system,nsfw_allowed,mfa_enabled,
    created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints)
SELECT id,username,N'0001',0,0,0,0,0,N'',0,0,0,SYSUTCDATETIME(),1,0,0,-1,0,0,0,0,N'{"marker":"fixture-private-value"}',N'[]'
FROM (VALUES (101,N'owner fixture'),(102,N'target fixture')) f(id,username);
INSERT dbo.user_settings([index]) VALUES(502);
UPDATE dbo.users SET settings_index=502 WHERE id=102;
INSERT dbo.guilds(id,owner_id,name,features,large,premium_tier,unavailable,welcome_screen,widget_enabled,nsfw,channel_ordering,member_count)
VALUES(201,101,N'fixture guild',N'["DISCOVERABLE"]',0,0,0,N'{}',0,0,N'["301"]',0);
INSERT dbo.roles(id,guild_id,name,permissions,color,colors,position,hoist,mentionable) VALUES(201,201,N'@everyone',N'1024',0,N'{"primary_color":0}',0,0,0);
INSERT dbo.channels(id,guild_id,created_at,type,nsfw,flags) VALUES(301,201,SYSUTCDATETIME(),0,0,0),(302,NULL,SYSUTCDATETIME(),1,0,0);
UPDATE dbo.guilds SET system_channel_id=301 WHERE id=201;
INSERT dbo.messages(id,channel_id,guild_id,author_id,embeds,reactions,type) VALUES(401,301,201,102,N'[]',N'[]',0),(402,302,NULL,102,N'[]',N'[]',0);
UPDATE dbo.channels SET last_message_id=402 WHERE id=302;
INSERT dbo.attachments(id,filename,size,channel_id,message_id) VALUES(501,N'fixture.png',37,302,402);
INSERT dbo.stickers(id,guild_id,name,type,format_type) VALUES(601,201,N'fixture sticker',1,1);
INSERT dbo.sessions(session_id,user_id,client_info,client_status,status,last_seen_ip) VALUES(N'fixture-a',102,N'{}',N'{}',N'offline',N'192.0.2.8'),(N'fixture-b',102,N'{}',N'{}',N'offline',N'192.0.2.9');
INSERT dbo.config([key],[value]) VALUES(N'security_fixtureSecret',N'"fixture-private-value"');
INSERT dbo.teams(id,name,owner_user_id) VALUES(701,N'block deletion',102);
COMMIT;
