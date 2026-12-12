// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/interactions/application-commands.mdx
// (https://docs.discord.food/interactions/application-commands, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by this port, so this file maps no
// routes; it records the verification against the runtime route table
// (dotnet Spacebar.API.dll --list-routes):
//   GET    /api/applications/{appId}/application-command-index
//   GET    /api/channels/{channelId}/application-command-index
//   GET    /api/guilds/{guildId}/application-command-index
//   GET    /api/users/@me/application-command-index
//   GET    /api/applications/{appId}/commands
//   POST   /api/applications/{appId}/commands
//   GET    /api/applications/{appId}/commands/{commandId}
//   PATCH  /api/applications/{appId}/commands/{commandId}
//   DELETE /api/applications/{appId}/commands/{commandId}
//   PUT    /api/applications/{appId}/commands
//   GET    /api/applications/{appId}/guilds/{guildId}/commands
//   POST   /api/applications/{appId}/guilds/{guildId}/commands
//   GET    /api/applications/{appId}/guilds/{guildId}/commands/{commandId}
//   PATCH  /api/applications/{appId}/guilds/{guildId}/commands/{commandId}
//   DELETE /api/applications/{appId}/guilds/{guildId}/commands/{commandId}
//   PUT    /api/applications/{appId}/guilds/{guildId}/commands
//   GET    /api/applications/{appId}/guilds/{guildId}/commands/permissions
//   GET    /api/applications/{appId}/guilds/{guildId}/commands/{commandId}/permissions
//   PUT    /api/applications/{appId}/guilds/{guildId}/commands/{commandId}/permissions
//
// Command CRUD (global + guild, including the documented PUT bulk overwrite), the guild
// command index and the command permission routes live in
// Controllers/API/Applications/ApplicationCommands.cs; the application, channel and user
// command indexes in Controllers/API/Applications/ApplicationsExtra.cs. Both files are
// mapped from ApplicationEndpoints.MapApplications. Commands are stored in
// dbo.application_commands and projected with the documented fields (snowflakes as
// strings, localization dictionaries plus the requester's name_localized /
// description_localized, version bumped on writes); guild permission overwrites live in
// dbo.application_command_permissions.
namespace Spacebar.Server;

public static class ApplicationCommandsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: all documented routes are mapped by MapApplications().
    }
}
