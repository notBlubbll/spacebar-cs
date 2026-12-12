// SPDX-License-Identifier: AGPL-3.0-or-later
// Guild integrations directory, ported from discord-oss 5ca66ac3
// src/api/routes/guilds/#guild_id/integrations.ts (GET /, DELETE /:integration_id).
// The Map delegate is GuildEndpoints' own request wrapper (same GuildEndpoints partial, so the
// routes keep the guild module's session, SERIALIZABLE transaction and event-publish semantics).
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static class GuildIntegrationDirectory
    {
        // One row per application-backed bot member: members whose user is a bot and that own an
        // application row (upstream Member.find({ user: { bot: true } }) + Application.find In(ids)).
        private const string IntegrationRows = """
            SELECT CONVERT(varchar(20),a.id) application_id,a.name,a.icon,COALESCE(a.description,N'') description,COALESCE(a.summary,N'') summary,a.flags,
              CONVERT(varchar(20),o.id) owner_id,o.username owner_name,o.discriminator owner_discriminator,o.avatar owner_avatar,
              (SELECT CONVERT(varchar(20),r.id) FROM dbo.roles r WHERE r.guild_id=@g AND r.managed=1 AND r.tags IS NOT NULL
                AND JSON_VALUE(r.tags,'$.bot_id')=CONVERT(varchar(20),a.id)) role_id
            FROM dbo.members m JOIN dbo.users b ON b.id=m.id AND b.bot=1
            JOIN dbo.applications a ON a.bot_user_id=m.id
            LEFT JOIN dbo.users o ON o.id=a.owner_id
            WHERE m.guild_id=@g ORDER BY m.joined_at,m.id
            """;

        internal static void MapIntegrations(WebApplication app)
        {
            Map(app, "GET", GuildPath + "/integrations", List);
            Map(app, "DELETE", GuildPath + "/integrations/{integrationId:long}", Delete);
            // Documented create/modify/sync/list-channel routes (Docs/IntegrationDocGaps.cs consolidated here).
            GuildIntegrationDocs.Map(app);
        }

        private static async Task<IResult> List(GuildRequest r)
        {
            long gid = r.Guild;
            await r.Authority(gid, GuildPerm.Guild);
            var rows = await r.Db.Rows(IntegrationRows, ("g", gid));
            var items = new List<object>(rows.Count);
            foreach (var row in rows)
            {
                string id = (string)row["application_id"]!;
                var bot = await PublicUser(r, long.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
                // PublicUser throws for a deleted user; upstream's owner relation is optional, so guard the lookup.
                object? owner = null;
                if (row["owner_id"] != null && await r.Db.Scalar("SELECT 1 FROM dbo.users WHERE id=@u", ("u", row.Id("owner_id"))) != null)
                    owner = await PublicUser(r, row.Id("owner_id"));
                items.Add(new
                {
                    id,
                    type = "discord",
                    name = row["name"],
                    @account = new { id, name = row["name"] },
                    enabled = true,
                    scopes = new[] { "bot", "applications.commands" },
                    role_id = row["role_id"],
                    user = owner,
                    application = new
                    {
                        id, name = row["name"], icon = row["icon"], description = row["description"], summary = row["summary"],
                        type = (string?)null, flags = row["flags"], bot,
                    },
                });
            }
            return Results.Json(items);
        }

        private static GuildError UnknownIntegration() => new(404, 10008, "Unknown Integration");

        private static async Task<IResult> Delete(GuildRequest r)
        {
            long gid = r.Guild, integration = r.Id("integrationId");
            await r.Authority(gid, GuildPerm.Guild);
            // Upstream: only a bot member of this guild counts as an integration.
            // EF twin of SELECT m.id,b.bot FROM members JOIN users. Bound joins the guild transaction.
            await using var memberCtx = GuildEfWrites.Bound(r);
            var member = await memberCtx.Members.AsNoTracking().Where(m => m.GuildId == gid && m.Id == integration)
                .Join(memberCtx.Users.AsNoTracking(), m => m.Id, u => u.Id, (m, u) => new { u.Bot })
                .FirstOrDefaultAsync(r.Http.RequestAborted);
            if (member == null || !member.Bot) throw UnknownIntegration();
            // EF twin of SELECT name FROM dbo.applications WHERE id=@i, on the same bound context.
            string? name = await memberCtx.Applications.AsNoTracking()
                .Where(a => a.Id == integration).Select(a => a.Name).FirstOrDefaultAsync(r.Http.RequestAborted);
            string reason = Uri.UnescapeDataString(r.Http.Request.Headers["X-Audit-Log-Reason"].ToString());
            if (reason.Length > 512) throw GuildError.Invalid("X-Audit-Log-Reason");
            var audience = await r.Audience(gid);
            var user = await PublicUser(r, integration);
            await r.Db.Write("DELETE FROM dbo.members WHERE guild_id=@g AND id=@i; UPDATE dbo.guilds SET member_count=CASE WHEN member_count>0 THEN member_count-1 ELSE 0 END WHERE id=@g",
                ("g", gid), ("i", integration));
            // AuditLogEvents.INTEGRATION_DELETE (82) with the upstream diff shape, then MEMBER_KICK (20);
            // both rows target the integration id like integrations.ts.
            await r.Db.Write("""
                INSERT dbo.audit_logs(id,guild_id,target_id,user_id,action_type,changes,options,reason)
                VALUES(@a,@g,@i,@u,82,@c1,N'{}',@reason),(@b,@g,@i,@u,20,N'[]',N'{}',@reason)
                """, ("a", r.Next()), ("b", r.Next()), ("i", integration), ("g", Snow(gid)), ("u", r.User),
                ("c1", JsonSerializer.Serialize(new object[] { new { key = "type", old_value = "discord", new_value = (string?)null }, new { key = "name", old_value = name, new_value = (string?)null } })),
                ("reason", reason.Length == 0 ? null : reason));
            r.Emit(audience, "GUILD_INTEGRATIONS_UPDATE", new { guild_id = Snow(gid) });
            r.Emit(audience, "GUILD_MEMBER_REMOVE", new { guild_id = Snow(gid), user });
            // integrations.ts:83 emitCommandIndexUpdate(integrationId, guildId): recount the commands
            // of the bot applications still in the guild and broadcast the new index version.
            var counts = await r.Db.Rows("""
                SELECT c.type, COUNT_BIG(*) AS n FROM dbo.application_commands c
                JOIN dbo.applications a ON a.id=c.application_id
                JOIN dbo.members m ON m.id=a.bot_user_id AND m.guild_id=@g
                WHERE c.guild_id IS NULL OR c.guild_id=@g GROUP BY c.type
                """, ("g", gid));
            var index = new Dictionary<string, int> { ["1"] = 0, ["2"] = 0, ["3"] = 0 };
            foreach (var count in counts) index[Convert.ToString(count["type"], System.Globalization.CultureInfo.InvariantCulture)!] = Convert.ToInt32(count["n"], System.Globalization.CultureInfo.InvariantCulture);
            r.Emit(audience, "GUILD_APPLICATION_COMMAND_INDEX_UPDATE", new { guild_id = Snow(gid), application_command_counts = index, version = Snow(r.Next()) });
            return Results.NoContent();
        }
    }
}
