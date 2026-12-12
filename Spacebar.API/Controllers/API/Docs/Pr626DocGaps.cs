// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for discord-userdoccers PR #626 "Document application channels"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/626), which changes:
//   pages/resources/channel.mdx  Channel structure fields, channel types, channel flags and the
//                                Modify Guild Channel application_id parameter
//   pages/resources/guild.mdx    GET /guilds/{guild.id}/embedded-applications
//   pages/topics/rpc.mdx         RPC notes for guild app channel activity sessions
//
// Route audit - the PR adds exactly one RouteHeader, and it is already served:
//   GET /api/guilds/{guild.id}/embedded-applications
//       Community/EmbeddedActivities.cs:20 (mapped by MapEmbeddedActivities), handler at :90.
//       It follows discord-oss embedded-applications.ts + activities/appChannels.ts: the caller
//       needs MANAGE_CHANNELS (:93), channel_id is validated against the guild and VIEW_CHANNEL
//       before the surface short-circuit (:100-106), surface must be exactly "1" (:107), and each
//       item is { application: public projection with embedded_surfaces [0, 1],
//       status: { supported: true } } (:114-122). The documented
//       status.reason enum (1 REQUIRES_BOT, 2 SURFACE_NOT_SUPPORTED) is never emitted by
//       upstream either: discord-oss maps every listed activity to supported: true, so this
//       server keeps that behavior instead of inventing ineligible rows.
//
// Shape audit for channel.mdx:
//   application_id?  ?snowflake, "the ID of the application associated with the channel".
//       Guilds/GuildChannels.cs:32 selects it and :50-51 keeps it only on GUILD_APP (type 21)
//       channels, matching upstream Channel.toJSON; :82 does the same for gateway projections.
//   app_permissions  string, computed permissions for the receiving application. Upstream only
//       emits this in interaction payloads (discord-oss interactions/index.ts:399), and this
//       server already does the same at Applications/Interactions.cs:133 (scope.BotBits).
//       The channel.mdx footnote marker has no definition in the PR, so no channel GET shape
//       is implied.
//   game_id? / last_non_message_activity_timestamp?  optional fields of the associated game and
//       the last non-message activity. This tree has no storage for either (no channels column
//       and no producer), and both are marked optional, so they are omitted rather than filled
//       with a fake null.
//   Channel types 19 MEDIA_THREAD, 20 GUILD_SPACE, 21 GUILD_APP. channels.type is a plain int
//       column with no enum restriction. GUILD_APP is fully wired (GuildChannels.cs:50, :241,
//       :279; EmbeddedActivities.cs:229-260), and GUILD_SPACE launches voiceless at
//       EmbeddedActivities.cs:258-260. MEDIA_THREAD is a thread type and passes through as-is.
//   Channel flags 1 << 22 IS_GAME_INVITES_CHANNEL and 1 << 23 HAS_ONLY_SYSTEM_MESSAGES. flags is
//       a stored int; GuildChannels.cs:248-251 accepts arbitrary flag bits (it only constrains
//       the room-disabled bit), and 1 << 23 is already produced in the DM flows
//       (Chat/DirectMessages.cs:272, Accounts/RelationshipEndpoints.cs:377-391).
//   Modify Guild Channel application_id?  Guilds/GuildChannels.cs:168 allows the key, :241-247
//       applies it only to type 21, :279 requires it when creating a GUILD_APP channel and
//       :286-299 rejects an application without an installed bot and published activity.
//
// rpc.mdx only adds client-side notes (activity instance participants are empty in guild app
// channel sessions and the participants update event does not fire). RPC is the local client
// protocol, not this HTTP server, so there is nothing to map here.
namespace Spacebar.Server;

public static class Pr626DocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No routes to map: PR #626's only RouteHeader (guild embedded applications) is
        // already registered, and the remaining changes are channel shape documentation
        // whose required fields are already served by GuildChannels/EmbeddedActivities
        // (optional game_id and last_non_message_activity_timestamp have no storage).
    }
}
