// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/topics/voice-connections.mdx
// (https://docs.discord.food/topics/voice-connections, discord-userdoccers master).
//
// This page has no RouteHeader blocks: it documents the voice Gateway WebSocket
// protocol, the UDP/WebRTC transport handshake and RTC media, not HTTP resources.
// The voice Gateway itself is already served by
// Controllers/API/Media/VoiceEndpoint.cs (mapped from Media/MediaEndpoints.cs as
// GET/CONNECT /voice and /webrtc), with VoiceSessions.cs (resume/replay),
// VoiceDave.cs (DAVE/MLS), VoiceStreamTickets.cs (Go Live) and Gateway/GatewayVoice.cs
// (Gateway op 4 Update Voice State -> VOICE_STATE_UPDATE + VOICE_SERVER_UPDATE).
// The native UDP relay and SFU (Spacebar.Sfu) are existing infrastructure and are kept.
//
// Verified opcode coverage against the page's Gateway Commands / Gateway Events:
//   inbound handled:  0 IDENTIFY, 1 SELECT_PROTOCOL, 3 HEARTBEAT, 5 SPEAKING, 7 RESUME,
//                     12 VIDEO, 16 VOICE_BACKEND_VERSION, 23 DAVE_PROTOCOL_TRANSITION_READY,
//                     26 MLS_KEY_PACKAGE, 28 MLS_COMMIT_WELCOME, 31 MLS_INVALID_COMMIT_WELCOME
//   inbound ignored:  14 SESSION_UPDATE, 15 MEDIA_SINK_WANTS, 32 NO_ROUTE
//                     (informational commands; the reference gateway ignores them too)
//   outbound produced: 2 READY, 4 SESSION_DESCRIPTION, 5 SPEAKING, 6 HEARTBEAT_ACK, 8 HELLO,
//                     9 RESUMED, 11 CLIENTS_CONNECT, 12 VIDEO, 13 CLIENT_DISCONNECT,
//                     15 MEDIA_SINK_WANTS (UDP sink ack), 16 VOICE_BACKEND_VERSION,
//                     18 CLIENT_FLAGS, 20 CLIENT_PLATFORM, 21/22/24 DAVE transitions,
//                     25 MLS_EXTERNAL_SENDER_PACKAGE, 27 MLS_PROPOSALS, 29/30 MLS commit/welcome
//   Ready/Session Description carry the documented fields: ssrc, ip, port, modes,
//   experiments, streams (omitted when none requested); audio_codec, video_codec,
//   media_session_id, mode, secret_key, sdp, dave_protocol_version, keyframe_interval.
// Gateway version negotiation (?v=, clamped to 3..9 with HELLO {v, heartbeat_interval})
// and the documented close codes (4000/4001/4002/4003/4004/4005/4006/4008/4009/
// 4011/4012/4013/4014/4016) are implemented in VoiceEndpoint.cs.
namespace Spacebar.Server;

public static class VoiceConnectionsDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: the page documents no HTTP routes, and the voice Gateway
        // protocol it documents is already served by VoiceEndpoint.Map / MapGateway.
    }
}
