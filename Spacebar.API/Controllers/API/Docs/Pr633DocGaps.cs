// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/gateway/gateway-events.mdx, as changed by discord-userdoccers
// PR #633 "Miscellaneous Additions"
// (https://github.com/discord-userdoccers/discord-userdoccers/pull/633).
//
// The PR is docs-only and touches exactly that one file: it adds index rows for
// Initial Guild, State Update, Presences Replace, Lobby Member Connect, Lobby Member
// Disconnect, User Settings Proto Update and Voice State Update Batch, and writes new
// sections for State Update, Presences Replace and Voice State Update Batch. It adds
// no RouteHeader block and no HTTP route: every added item is a Gateway dispatch, so
// this hook maps no routes (same shape as UsingGatewayDocGaps / VoiceConnectionsDocGaps).
//
// Per-event status on this server:
//
//   USER_SETTINGS_PROTO_UPDATE - implemented.
//     SettingsProtoEndpoints.cs:130 (PATCH settings-proto) and :208 (PATCH settings)
//     publish { settings: { proto, type }, json_settings: { proto, type }, partial: false }
//     to every session of the user, and Accounts/UserSettings.cs:426 (AnnounceSettings)
//     does the same for the settings routes. The documented fields settings and
//     partial are present; json_settings is an extra field.
//
//   VOICE_STATE_UPDATE_BATCH - skipped.
//     Only the single VOICE_STATE_UPDATE is produced (Gateway/GatewayVoice.cs:163,
//     Guilds/GuildMembers.cs:498, Media/StageVoice.cs:90, Media/StageInstances.cs:205,
//     Community/ScheduledEventsEndpoints.cs:297). No producer emits the documented
//     { voice_states: [...] } batch. The producers and the op-4 handling live in shared
//     Gateway files this docs-gap hook must not edit.
//
//   PRESENCES_REPLACE - skipped.
//     Presence fan-out only sends PRESENCE_UPDATE (Gateway/SpacebarEvents.cs:414-432,
//     PublishPresence/DeliverPresence). The documented post-outage bulk replace is not
//     emitted anywhere; adding it belongs to the shared gateway presence code.
//
//   INITIAL_GUILD - skipped.
//     READY carries the guild list inline (Gateway/GatewayState.cs:161-289: unavailable
//     entries at :264, full client-state entries at :270) and no dispatch named
//     INITIAL_GUILD exists. initial_guild_id (client state) is not parsed anywhere, so
//     the documented pre-READY event cannot be produced without editing the gateway
//     identify/READY code.
//
//   STATE_UPDATE - skipped.
//     Apex assignments are computed on demand and served in READY (GatewayState.cs:299)
//     and GET /api/apex/experiments (Community/AdminUsersAndConfig.cs:1340, shared
//     ApexExperiments at :1559). No STATE_UPDATE dispatch is emitted when assignments
//     change; the docs themselves mark it as "Posibly sent". Wiring it into the admin
//     experiment routes would mean re-implementing AdminUsersAndConfig's private
//     handlers, which this hook does not do.
//
//   LOBBY_MEMBER_CONNECT / LOBBY_MEMBER_DISCONNECT - skipped.
//     Lobby membership changes emit LOBBY_MEMBER_ADD / LOBBY_MEMBER_UPDATE /
//     LOBBY_MEMBER_REMOVE instead (Lobbies/LobbyEndpoints.cs:463, :603-604, :658,
//     :704, :714-715, :751-752, :773; documented at :950-952). The connect/disconnect
//     events would have to be produced inside the shared lobby handlers.
namespace Spacebar.Server;

public static class Pr633DocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No routes to map: discord-userdoccers PR #633 only documents Gateway
        // dispatch events (gateway-events.mdx), which are produced by the shared
        // Gateway code and cannot be added from a docs-gap hook.
    }
}
