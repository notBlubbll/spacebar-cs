// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Spacebar.Server;

/// <summary>
/// Docs-gap hook for <c>pages/resources/audit-log.mdx</c>
/// (https://docs.discord.food/resources/audit-log).
/// </summary>
/// <remarks>
/// The page documents exactly one route, <c>GET /guilds/{guild.id}/audit-logs</c>, and it is
/// already implemented by <c>CommunityEndpoints.MapModeration</c> in
/// <c>Controllers/API/Community/Moderation.cs</c>:
/// <list type="bullet">
/// <item>requires <c>VIEW_AUDIT_LOG</c> (403 / 50013 when missing);</item>
/// <item>supports <c>before</c>, <c>after</c>, <c>limit</c> (clamped 1-100, default 50),
/// <c>user_id</c>, <c>target_id</c> and <c>action_type</c> filters;</item>
/// <item>returns every documented response collection (<c>audit_log_entries</c>,
/// <c>users</c>, <c>integrations</c>, <c>webhooks</c>, <c>guild_scheduled_events</c>,
/// <c>threads</c>, <c>application_commands</c>, <c>auto_moderation_rules</c>) with the
/// documented entry / change / partial-role / partial-integration shapes; snowflake ids are
/// emitted as strings, <c>changes</c> and <c>options</c> as JSON, and the <c>action_type</c>
/// values written by the server match the documented event table.</item>
/// </list>
/// The previously recorded audit-log gaps (GUILD-D07 limit clamp and related-target
/// resolution, GUILD-D14 automod rule target shape) are closed and covered by
/// <c>guild_depth_contract.py</c>, so this hook intentionally maps no additional routes.
/// </remarks>
public static class AuditLogDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // Nothing to map: the documented route is already registered by
        // CommunityEndpoints.MapModeration (Moderation.cs).
    }
}
