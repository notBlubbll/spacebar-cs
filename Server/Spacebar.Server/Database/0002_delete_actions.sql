-- SPDX-License-Identifier: AGPL-3.0-or-later
-- Ordinary, trusted FKs enforce every reference. These statement-level actions cover paths
-- SQL Server cannot represent declaratively (duplicate paths, cycles and self SET NULL).
-- All statements run in the initiating DELETE's transaction. A surviving NO ACTION
-- reference rejects the entire operation, including actions already performed.

CREATE TRIGGER dbo.tr_messages_delete ON dbo.messages INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    UPDATE m SET message_reference_id = NULL
      FROM dbo.messages m JOIN deleted d ON d.id = m.message_reference_id;
    -- Attachments, mentions and message_stickers use declarative cascades.
    DELETE m FROM dbo.messages m JOIN deleted d ON d.id = m.id;
END;
GO

CREATE TRIGGER dbo.tr_instance_bans_delete ON dbo.instance_bans INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    UPDATE b SET origin_instance_ban_id = NULL
      FROM dbo.instance_bans b JOIN deleted d ON d.id = b.origin_instance_ban_id;
    DELETE b FROM dbo.instance_bans b JOIN deleted d ON d.id = b.id;
END;
GO

CREATE TRIGGER dbo.tr_avatar_decorations_delete ON dbo.avatar_decorations INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    UPDATE u SET avatar_decoration_id = NULL
      FROM dbo.users u JOIN deleted d ON d.id = u.avatar_decoration_id;
    DELETE a FROM dbo.avatar_decorations a JOIN deleted d ON d.id = a.id;
END;
GO

CREATE TRIGGER dbo.tr_channels_delete ON dbo.channels INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    -- Messages can have NO ACTION references to webhooks scheduled for deletion.
    DELETE m FROM dbo.messages m WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (m.channel_id, m.thread_id));
    DELETE w FROM dbo.webhooks w WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (w.channel_id, w.source_channel_id));
    DELETE a FROM dbo.attachments a JOIN deleted d ON d.id = a.channel_id;
    UPDATE a SET channel_id = NULL FROM dbo.cloud_attachments a JOIN deleted d ON d.id = a.channel_id;
    DELETE i FROM dbo.invites i JOIN deleted d ON d.id = i.channel_id;
    DELETE m FROM dbo.message_channel_mentions m JOIN deleted d ON d.id = m.channel_id;
    DELETE r FROM dbo.read_states r JOIN deleted d ON d.id = r.channel_id;
    DELETE r FROM dbo.recipients r JOIN deleted d ON d.id = r.channel_id;
    DELETE s FROM dbo.streams s JOIN deleted d ON d.id = s.channel_id;
    DELETE t FROM dbo.tags t JOIN deleted d ON d.id = t.channel_id;
    DELETE t FROM dbo.thread_members t JOIN deleted d ON d.id = t.id;
    DELETE v FROM dbo.voice_states v JOIN deleted d ON d.id = v.channel_id;
    DELETE c FROM dbo.channels c JOIN deleted d ON d.id = c.id;
END;
GO

CREATE TRIGGER dbo.tr_guilds_delete ON dbo.guilds INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    -- Take a stable set even when another session attempts a concurrent channel insert.
    DECLARE @channels TABLE (id bigint PRIMARY KEY);
    INSERT @channels SELECT c.id FROM dbo.channels c WITH (UPDLOCK, HOLDLOCK)
        JOIN deleted d ON d.id = c.guild_id;

    -- Only guilds being deleted can release their NO ACTION references. A surviving
    -- guild pointing at one of these channels/templates still prevents the DELETE.
    UPDATE g SET afk_channel_id = NULL, public_updates_channel_id = NULL,
        rules_channel_id = NULL, system_channel_id = NULL, widget_channel_id = NULL, template_id = NULL
      FROM dbo.guilds g JOIN deleted d ON d.id = g.id;

    -- Form the union before deleting *any* webhook: a guild message outside its guild's
    -- channel list may refer to a webhook that is inside the list (and vice versa).
    DELETE m FROM dbo.messages m
      WHERE EXISTS (SELECT 1 FROM deleted d WHERE d.id = m.guild_id)
         OR EXISTS (SELECT 1 FROM @channels c WHERE c.id IN (m.channel_id, m.thread_id));
    DELETE c FROM dbo.channels c JOIN @channels p ON p.id = c.id;
    DELETE w FROM dbo.webhooks w WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (w.guild_id, w.source_guild_id));
    DELETE b FROM dbo.bans b JOIN deleted d ON d.id = b.guild_id;
    DELETE e FROM dbo.emojis e JOIN deleted d ON d.id = e.guild_id;
    DELETE i FROM dbo.invites i JOIN deleted d ON d.id = i.guild_id;
    DELETE m FROM dbo.members m JOIN deleted d ON d.id = m.guild_id;
    DELETE r FROM dbo.roles r JOIN deleted d ON d.id = r.guild_id;
    DELETE s FROM dbo.stickers s JOIN deleted d ON d.id = s.guild_id;
    DELETE t FROM dbo.templates t JOIN deleted d ON d.id = t.source_guild_id;
    DELETE v FROM dbo.voice_states v JOIN deleted d ON d.id = v.guild_id;
    DELETE g FROM dbo.guilds g JOIN deleted d ON d.id = g.id;
END;
GO

CREATE TRIGGER dbo.tr_users_delete ON dbo.users INSTEAD OF DELETE AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    -- Remove the full set of doomed messages before their application/webhook parents.
    DELETE m FROM dbo.messages m WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (m.author_id, m.member_id));
    DELETE a FROM dbo.applications a WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (a.owner_id, a.bot_user_id));
    DELETE a FROM dbo.automod_rules a JOIN deleted d ON d.id = a.creator_id;
    DELETE a FROM dbo.avatar_decorations a JOIN deleted d ON d.id = a.uploader_id;
    DELETE b FROM dbo.backup_codes b JOIN deleted d ON d.id = b.user_id;
    DELETE b FROM dbo.bans b JOIN deleted d ON d.id = b.user_id;
    UPDATE a SET user_id = NULL FROM dbo.cloud_attachments a JOIN deleted d ON d.id = a.user_id;
    DELETE a FROM dbo.connected_accounts a JOIN deleted d ON d.id = a.user_id;
    DELETE i FROM dbo.invites i WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (i.inviter_id, i.target_user_id));
    DELETE m FROM dbo.members m JOIN deleted d ON d.id = m.id;
    DELETE m FROM dbo.message_user_mentions m JOIN deleted d ON d.id = m.user_id;
    DELETE n FROM dbo.notes n WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (n.owner_id, n.target_id));
    DELETE r FROM dbo.read_states r JOIN deleted d ON d.id = r.user_id;
    DELETE r FROM dbo.recipients r JOIN deleted d ON d.id = r.user_id;
    DELETE r FROM dbo.relationships r WHERE EXISTS
        (SELECT 1 FROM deleted d WHERE d.id IN (r.from_id, r.to_id));
    DELETE s FROM dbo.security_keys s JOIN deleted d ON d.id = s.user_id;
    DELETE s FROM dbo.sessions s JOIN deleted d ON d.id = s.user_id;
    DELETE s FROM dbo.stickers s JOIN deleted d ON d.id = s.user_id;
    DELETE s FROM dbo.stream_sessions s JOIN deleted d ON d.id = s.user_id;
    DELETE s FROM dbo.streams s JOIN deleted d ON d.id = s.owner_id;
    DELETE t FROM dbo.team_members t JOIN deleted d ON d.id = t.user_id;
    DELETE v FROM dbo.voice_states v JOIN deleted d ON d.id = v.user_id;
    DELETE w FROM dbo.webhooks w JOIN deleted d ON d.id = w.user_id;
    DELETE u FROM dbo.users u JOIN deleted d ON d.id = u.id;
END;
