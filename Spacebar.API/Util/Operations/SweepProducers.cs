// SPDX-License-Identifier: AGPL-3.0-or-later
// Producers for the media sweep queues. discord-oss installs them as database triggers in
// 1793319526148-AttachmentFileCleanup and 1793354208517-ImageFileCleanup; the native tables live
// in 0035_background_sweeps.sql, which the sweep workers own, so the triggers are ensured here
// (idempotently) on the database the workers already open. Without them the queues stay empty and
// the attachment/image sweeps are idle.
//
// Attachment queues:
//   * AFTER DELETE on dbo.attachments (upstream TRG_attachments_queue_file_delete)
//   * AFTER DELETE on dbo.attachment_holds (upstream TRG_attachment_holds_queue_file_delete)
// Image queues: one trigger per (table, column) in upstream's IMAGES list, plus users.recent_avatars.
//
// Known difference: SQL Server does not fire triggers for foreign-key cascades, so an attachment
// removed by the declarative cascade from dbo.messages is not queued here; upstream's PostgreSQL
// cascade does fire its row trigger. Covering that path needs a change to the message-delete
// trigger in Spacebar.DbModel/Sql/0002_delete_actions.sql (parent-owned), recorded in
// .opencode-findings/verify-jobs.md.
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class SweepProducers
{
    private static readonly (string Table, string Column, string Path)[] Images =
    [
        ("users", "avatar", "avatars/{id}/{hash}"),
        ("users", "banner", "banners/{id}/{hash}"),
        ("webhooks", "avatar", "avatars/{id}/{hash}"),
        ("messages", "avatar", "avatars/{author_id}/{hash}"),
        ("members", "avatar", "guilds/{guild_id}/users/{id}/avatars/{hash}"),
        ("members", "banner", "guilds/{guild_id}/users/{id}/avatars/{hash}"),
        ("guilds", "icon", "icons/{id}/{hash}"),
        ("guilds", "banner", "banners/{id}/{hash}"),
        ("guilds", "splash", "splashes/{id}/{hash}"),
        ("guilds", "discovery_splash", "discovery-splashes/{id}/{hash}"),
        ("channels", "icon", "channel-icons/{id}/{hash}"),
        ("roles", "icon", "role-icons/{id}/{hash}.png"),
        ("applications", "icon", "app-icons/{id}/{hash}"),
        ("applications", "cover_image", "app-icons/{id}/{hash}"),
        ("guild_scheduled_events", "image", "guild-events/{id}/{hash}"),
    ];

    internal static async Task EnsureAttachment(SqlConnection db, ILogger logger, CancellationToken ct)
    {
        if (!await EnsureOne(db, logger, "dbo.trg_attachments_queue_file_delete", """
            CREATE TRIGGER dbo.trg_attachments_queue_file_delete ON dbo.attachments AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.attachment_file_deletes (attachment_id, channel_id, message_id, filename)
                SELECT d.id, d.channel_id, d.message_id, d.filename FROM deleted d
                WHERE d.channel_id IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM dbo.attachment_file_deletes q WHERE q.attachment_id = d.id);
            END;
            """, ct)) return;
        await EnsureOne(db, logger, "dbo.trg_attachment_holds_queue_file_delete", """
            CREATE TRIGGER dbo.trg_attachment_holds_queue_file_delete ON dbo.attachment_holds AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.attachment_file_deletes (attachment_id, channel_id, message_id, filename)
                SELECT d.attachment_id, d.channel_id, d.message_id, d.filename FROM deleted d
                WHERE NOT EXISTS (SELECT 1 FROM dbo.attachment_file_deletes q WHERE q.attachment_id = d.attachment_id);
            END;
            """, ct);
    }

    internal static async Task EnsureImage(SqlConnection db, ILogger logger, CancellationToken ct)
    {
        foreach (var (table, column, path) in Images)
        {
            // Members are keyed by (guild_id, id); every other image table by id.
            var key = table == "members" ? "i.id = d.id AND i.guild_id = d.guild_id" : "i.id = d.id";
            var sql = $"""
                CREATE TRIGGER dbo.trg_{table}_{column}_image_file ON dbo.{table} AFTER UPDATE, DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT dbo.image_file_deletes ([path])
                    SELECT candidate.[path] FROM (
                        SELECT DISTINCT {PathExpression(path, column)} AS [path] FROM deleted d
                        WHERE d.[{column}] IS NOT NULL AND d.[{column}] <> ''
                          AND (NOT EXISTS (SELECT 1 FROM inserted)
                               OR EXISTS (SELECT 1 FROM inserted i WHERE {key} AND ISNULL(i.[{column}], '') <> d.[{column}]))
                    ) candidate
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.image_file_deletes q WHERE q.[path] = candidate.[path]);
                END;
                """;
            if (!await EnsureOne(db, logger, $"dbo.trg_{table}_{column}_image_file", sql, ct)) return;
        }
        // users.recent_avatars: upstream TRG_users_recent_avatars_image_file.
        await EnsureOne(db, logger, "dbo.trg_users_recent_avatars_image_file", """
            CREATE TRIGGER dbo.trg_users_recent_avatars_image_file ON dbo.users AFTER UPDATE, DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT dbo.image_file_deletes ([path])
                SELECT candidate.[path] FROM (
                    SELECT DISTINCT 'avatars/' + CONVERT(varchar(20), d.id) + '/' + JSON_VALUE(entry.value, '$.storage_hash') AS [path]
                    FROM deleted d CROSS APPLY OPENJSON(d.recent_avatars) entry
                    WHERE ISJSON(d.recent_avatars) = 1 AND JSON_VALUE(entry.value, '$.storage_hash') IS NOT NULL
                      AND (NOT EXISTS (SELECT 1 FROM inserted)
                           OR EXISTS (SELECT 1 FROM inserted i WHERE i.id = d.id AND ISNULL(i.recent_avatars, '') <> d.recent_avatars))
                ) candidate
                WHERE NOT EXISTS (SELECT 1 FROM dbo.image_file_deletes q WHERE q.[path] = candidate.[path]);
            END;
            """, ct);
    }

    private static string PathExpression(string path, string column)
    {
        string expression = path
            .Replace("{guild_id}", "' + CONVERT(varchar(20), d.guild_id) + '")
            .Replace("{author_id}", "' + CONVERT(varchar(20), d.author_id) + '")
            .Replace("{id}", "' + CONVERT(varchar(20), d.id) + '")
            .Replace("{hash}", "' + d.[" + column + "] + '");
        return "'" + expression + "'";
    }

    private static async Task<bool> EnsureOne(SqlConnection db, ILogger logger, string name, string ddl, CancellationToken ct)
    {
        await using (var probe = AccountSql.Command(db, "SELECT OBJECT_ID(@name, N'TR')", null, ("name", name)))
            if (await probe.ExecuteScalarAsync(ct) is not (null or DBNull)) return true;
        try
        {
            await using var create = new SqlCommand(ddl, db) { CommandTimeout = 30 };
            await create.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (SqlException error) when (error.Number is 2714 or 1913) { return true; }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not ensure producer {Trigger}; sweep skipped", name);
            return false;
        }
    }
}
