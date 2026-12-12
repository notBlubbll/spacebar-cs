// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/auto-moderation.mdx
// (https://docs.discord.food/resources/auto-moderation, discord-userdoccers master).
//
// Every RouteHeader on that page is already served elsewhere in this port, so this
// file maps no routes; it exists to record the verification (confirmed against the
// runtime route table):
//   GET    /guilds/{guild.id}/auto-moderation/rules
//   GET    /guilds/{guild.id}/auto-moderation/rules/{automod_rule.id}
//   POST   /guilds/{guild.id}/auto-moderation/rules
//   POST   /guilds/{guild.id}/auto-moderation/rules/validate
//   PATCH  /guilds/{guild.id}/auto-moderation/rules/{automod_rule.id}
//   DELETE /guilds/{guild.id}/auto-moderation/rules/{automod_rule.id}
//   POST   /guilds/{guild.id}/auto-moderation/alert-action
//   PUT    /guilds/{guild.id}/incident-actions
//   POST   /guilds/{guild.id}/auto-moderation/false-alarm
//   POST   /guilds/{guild.id}/auto-moderation/report-raid
//   POST   /guilds/{guild.id}/auto-moderation/clear-mention-raid
//
// Rule CRUD lives in Controllers/API/Community/Automod.cs (mapped from
// Community/Moderation.cs); validate/alert-action/false-alarm/report-raid/
// clear-mention-raid in Controllers/API/Guilds/GuildMiscExtra.cs; incident-actions
// in Controllers/API/Guilds/SpaceHome.cs. The rule object is serialized with the
// documented fields (trigger_metadata/actions/exempt_* as JSON, snowflakes as
// strings) and the rule endpoints return error code 10069 for an unknown rule.
namespace Spacebar.Server;

public static class AutoModerationDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: all documented routes are mapped by the controllers above.
    }
}