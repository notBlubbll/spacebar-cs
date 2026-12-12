// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/resources/stage-instance.mdx
// (https://docs.discord.food/resources/stage-instance, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by
// Controllers/API/Media/StageInstances.cs (mapped from Program.cs via
// MapMedia -> StageVoice.Map -> MapStageInstances), so this file maps no routes; it
// records the verification against the runtime route table:
//   POST   /stage-instances
//   GET    /stage-instances/{channel_id}
//   PATCH  /stage-instances/{channel_id}
//   DELETE /stage-instances/{channel_id}
//
// The group is mounted at /api/stage-instances; ApiVersionPath normalizes the
// /api/v6..v10 aliases to /api, so the documented paths resolve for every client
// version. Behaviour checked against the page:
// - Stage Instance Object: id/guild_id/channel_id/guild_scheduled_event_id are
//   snowflakes serialized as strings, topic and privacy_level are echoed,
//   invite_code is the documented nullable field (null until a stage invite is
//   stored), and the deprecated discoverable_disabled flag is emitted.
// - POST requires a moderator (MANAGE_CHANNELS|MUTE_MEMBERS|MOVE_MEMBERS),
//   validates topic 1-120 and privacy_level 1|2 (default GUILD_ONLY), optionally
//   activates the guild scheduled event, sends the start notification only with
//   MENTION_EVERYONE, and dispatches STAGE_INSTANCE_CREATE.
// - GET returns the stage instance for the channel or 10067 Unknown Stage Instance.
// - PATCH updates topic/privacy_level and dispatches STAGE_INSTANCE_UPDATE.
// - DELETE returns 204, clears the channel's voice states, completes the
//   associated scheduled event and dispatches STAGE_INSTANCE_DELETE.
// Documented errors: 10003 Unknown Channel, 50013 Missing Permissions,
// 10067 Unknown Stage Instance, 150006 The Stage is already open, 60003 MFA.
// The 5-minute no-speaker auto-close is the StageInstanceSweep hosted service.
namespace Spacebar.Server;

public static class StageInstanceDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: all documented routes are mapped by MapStageInstances().
    }
}
