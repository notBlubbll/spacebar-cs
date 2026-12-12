// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/guild-scheduled-event.mdx
// (https://docs.discord.food/resources/guild-scheduled-event, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by
// Controllers/API/Community/ScheduledEventsEndpoints.cs (mapped from Program.cs via
// MapScheduledEvents), so this file maps no routes; it records the verification
// against the runtime route table (dotnet Spacebar.Server.dll --list-routes):
//   GET    /users/@me/scheduled-events
//   GET    /guilds/{guild.id}/scheduled-events
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   POST   /guilds/{guild.id}/scheduled-events
//   PATCH  /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}
//   POST   /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions
//   PATCH  /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions/{guild_scheduled_event_exception.id}
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/exceptions/{guild_scheduled_event_exception.id}
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/counts
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users
//   PUT    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/@me
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/users/@me
//   GET    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users
//   PUT    /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users/@me
//   DELETE /guilds/{guild.id}/scheduled-events/{guild_scheduled_event.id}/{guild_scheduled_event_exception.id}/users/@me
//
// Exception CRUD lives in Controllers/API/Community/ScheduledEventsExceptions.cs, the
// subscription routes in ScheduledEventsUsers.cs, the sweep/recurrence lifecycle in
// ScheduledEventsLifecycle.cs, and creation limits, status transitions and serializers
// in ScheduledEventsEndpoints.cs / ScheduledEventsValidation.cs.
namespace Spacebar.Server;

public static class GuildScheduledEventDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: all documented routes are mapped by MapScheduledEvents().
    }
}
