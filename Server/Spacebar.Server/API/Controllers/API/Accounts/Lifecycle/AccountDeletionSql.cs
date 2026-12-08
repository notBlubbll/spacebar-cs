// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // The account, permissions, resource ownership and deletion all share the caller's SERIALIZABLE
    // transaction. dbo.tr_users_delete handles the pinned schema's ordinary cascades; this batch
    // resolves surviving references and unkeyed settings before invoking it.
    private const string DeleteAccountSql = """
        SET NOCOUNT ON;
        DECLARE @settings int = (SELECT settings_index FROM dbo.users WITH (UPDLOCK) WHERE id=@target);
        DECLARE @notices TABLE(recipient bigint, resource bigint, event_name varchar(32), channel_type int NULL);

        IF @managed=0 AND EXISTS(SELECT 1 FROM dbo.guilds WHERE owner_id=@target)
            THROW 51001, 'Transfer or delete owned guilds first.', 1;

        -- An accepted team administrator can retain their team's resources. Do not promote a
        -- pending invitee or grant an unrelated user control of an application or bot token.
        UPDATE t SET owner_user_id=successor.user_id
        FROM dbo.teams t CROSS APPLY (
            SELECT TOP (1) m.user_id FROM dbo.team_members m JOIN dbo.users u ON u.id=m.user_id
            WHERE m.team_id=t.id AND m.user_id<>@target AND m.membership_state=2 AND m.role=N'admin'
              AND u.disabled=0 AND u.deleted=0 AND u.bot=0 ORDER BY m.id
        ) successor WHERE t.owner_user_id=@target;
        IF EXISTS(SELECT 1 FROM dbo.teams t WHERE t.owner_user_id=@target AND (
            EXISTS(SELECT 1 FROM dbo.team_members m WHERE m.team_id=t.id AND m.user_id<>@target) OR
            EXISTS(SELECT 1 FROM dbo.applications a WHERE a.team_id=t.id)))
            THROW 51002, 'Owned team has no successor.', 1;
        DELETE FROM dbo.teams WHERE owner_user_id=@target;
        UPDATE a SET owner_id=t.owner_user_id FROM dbo.applications a JOIN dbo.teams t ON t.id=a.team_id
        WHERE a.owner_id=@target AND t.owner_user_id IS NOT NULL AND t.owner_user_id<>@target;
        IF EXISTS(SELECT 1 FROM dbo.applications WHERE owner_id=@target AND (team_id IS NOT NULL OR bot_user_id IS NOT NULL))
            OR (@managed=0 AND EXISTS(SELECT 1 FROM dbo.applications WHERE bot_user_id=@target))
            THROW 51002, 'Application cannot be removed without affecting another identity.', 1;
        -- If an instance manager deletes a bot, retain the owning developer's application.
        UPDATE dbo.applications SET bot_user_id=NULL WHERE bot_user_id=@target;

        DECLARE @ownedGuilds TABLE(id bigint PRIMARY KEY, successor bigint NULL);
        INSERT @ownedGuilds SELECT g.id, nextOwner.id FROM dbo.guilds g OUTER APPLY (
            SELECT TOP (1) m.id FROM dbo.members m JOIN dbo.users u ON u.id=m.id
            LEFT JOIN dbo.member_roles mr ON mr.[index]=m.[index]
            LEFT JOIN dbo.roles r ON r.id=mr.role_id AND r.guild_id=g.id
            WHERE m.guild_id=g.id AND m.id<>@target AND m.pending=0 AND u.disabled=0 AND u.deleted=0 AND u.bot=0
            GROUP BY m.id ORDER BY COALESCE(MAX(r.position),-1) DESC, MIN(m.joined_at), m.id
        ) nextOwner WHERE g.owner_id=@target;
        IF EXISTS(SELECT 1 FROM @ownedGuilds g JOIN dbo.members m ON m.guild_id=g.id
                  WHERE g.successor IS NULL AND m.id<>@target)
            THROW 51003, 'No eligible owner among remaining guild members.', 1;
        UPDATE g SET owner_id=o.successor FROM dbo.guilds g JOIN @ownedGuilds o ON o.id=g.id WHERE o.successor IS NOT NULL;
        UPDATE e SET user_id=o.successor FROM dbo.emojis e JOIN @ownedGuilds o ON o.id=e.guild_id WHERE e.user_id=@target;
        UPDATE s SET user_id=o.successor FROM dbo.stickers s JOIN @ownedGuilds o ON o.id=s.guild_id WHERE s.user_id=@target;
        UPDATE a SET guild_id=NULL FROM dbo.applications a JOIN @ownedGuilds o ON o.id=a.guild_id WHERE o.successor IS NULL;
        DELETE a FROM dbo.automod_rules a JOIN @ownedGuilds o ON o.id=a.guild_id WHERE o.successor IS NULL;
        DELETE a FROM dbo.application_commands a JOIN @ownedGuilds o ON o.id=a.guild_id WHERE o.successor IS NULL;
        DELETE g FROM dbo.guilds g JOIN @ownedGuilds o ON o.id=g.id WHERE o.successor IS NULL;

        INSERT @notices SELECT DISTINCT m.id, m.guild_id, 'GUILD_MEMBER_REMOVE', NULL
        FROM dbo.members m WHERE m.id<>@target AND EXISTS(SELECT 1 FROM dbo.members me WHERE me.id=@target AND me.guild_id=m.guild_id);
        UPDATE g SET member_count=(SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id AND m.id<>@target)
        FROM dbo.guilds g WHERE EXISTS(SELECT 1 FROM dbo.members me WHERE me.guild_id=g.id AND me.id=@target);
        UPDATE c SET member_count=(SELECT COUNT(*) FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
                                   WHERE t.id=c.id AND m.id<>@target)
        FROM dbo.channels c WHERE EXISTS(SELECT 1 FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
                                         WHERE t.id=c.id AND m.id=@target);

        -- Visit only the target's private channels. Regular deletion preserves the surviving
        -- participant's DM history. The instance route explicitly closes and deletes paired DMs.
        DECLARE @rooms TABLE(id bigint PRIMARY KEY, kind int, successor bigint NULL, remove bit);
        INSERT @rooms SELECT c.id, c.type, remaining.firstUser,
            CASE WHEN remaining.total=0 OR (@managed=1 AND c.type=1 AND remaining.total=1) THEN 1 ELSE 0 END
        FROM dbo.channels c CROSS APPLY (SELECT MIN(r.user_id) firstUser, COUNT(DISTINCT r.user_id) total
            FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id<>@target) remaining
        WHERE c.guild_id IS NULL AND c.type IN (1,3) AND
              (c.owner_id=@target OR EXISTS(SELECT 1 FROM dbo.recipients r WHERE r.channel_id=c.id AND r.user_id=@target));
        INSERT @notices SELECT DISTINCT r.user_id, p.id,
            CASE WHEN p.remove=1 THEN 'CHANNEL_DELETE' ELSE 'CHANNEL_RECIPIENT_REMOVE' END, p.kind
        FROM @rooms p JOIN dbo.recipients r ON r.channel_id=p.id WHERE r.user_id<>@target;
        UPDATE c SET owner_id=p.successor FROM dbo.channels c JOIN @rooms p ON p.id=c.id WHERE p.remove=0 AND c.owner_id=@target;
        DELETE c FROM dbo.channels c JOIN @rooms p ON p.id=c.id WHERE p.remove=1;
        UPDATE c SET owner_id=g.owner_id FROM dbo.channels c JOIN dbo.guilds g ON g.id=c.guild_id WHERE c.owner_id=@target;

        -- Preserve records that still belong to other people or guilds when their creator,
        -- executor, associated member or application goes away. In particular, do not delete
        -- a surviving user's message merely because it referenced a departing webhook.
        UPDATE dbo.audit_logs SET user_id=NULL WHERE user_id=@target;
        UPDATE dbo.audit_logs SET target_id=NULL WHERE target_id=@target;
        UPDATE dbo.bans SET executor_id=NULL WHERE executor_id=@target;
        UPDATE dbo.templates SET creator_id=NULL WHERE creator_id=@target;
        UPDATE dbo.automod_rules SET creator_id=NULL WHERE creator_id=@target;
        UPDATE dbo.emojis SET user_id=NULL WHERE user_id=@target;
        UPDATE dbo.stickers SET user_id=NULL WHERE user_id=@target;
        UPDATE dbo.messages SET member_id=NULL WHERE member_id=@target AND (author_id IS NULL OR author_id<>@target);
        UPDATE m SET webhook_id=NULL FROM dbo.messages m JOIN dbo.webhooks w ON w.id=m.webhook_id
        LEFT JOIN dbo.applications a ON a.id=w.application_id WHERE w.user_id=@target OR a.owner_id=@target;
        UPDATE m SET application_id=NULL FROM dbo.messages m JOIN dbo.applications a ON a.id=m.application_id WHERE a.owner_id=@target;
        DELETE cmd FROM dbo.application_commands cmd JOIN dbo.applications a ON a.id=cmd.application_id WHERE a.owner_id=@target;

        DECLARE @lastMessages TABLE(channel_id bigint PRIMARY KEY);
        INSERT @lastMessages SELECT c.id FROM dbo.channels c JOIN dbo.messages m ON m.id=c.last_message_id WHERE m.author_id=@target;
        IF @persistBan=1 AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WITH (UPDLOCK) WHERE user_id=@target AND is_allowlisted=0)
            INSERT dbo.instance_bans(id,user_id,reason) VALUES(@banId,@target,@reason);
        DELETE FROM dbo.user_settings_protos WHERE user_id=@target;
        DELETE FROM dbo.users WHERE id=@target;
        DELETE FROM dbo.user_settings WHERE [index]=@settings AND NOT EXISTS(SELECT 1 FROM dbo.users WHERE settings_index=@settings);
        UPDATE c SET last_message_id=(SELECT MAX(m.id) FROM dbo.messages m WHERE m.channel_id=c.id)
        FROM dbo.channels c JOIN @lastMessages affected ON affected.channel_id=c.id;
        SELECT recipient, resource, event_name, channel_type FROM @notices;
        """;
}
