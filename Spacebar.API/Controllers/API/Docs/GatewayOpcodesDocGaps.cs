// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc-gap record for pages/gateway/opcodes-and-close-codes.mdx
// (https://docs.discord.food/gateway/opcodes-and-close-codes, discord-userdoccers master).
//
// The page documents the Gateway and Voice WebSocket protocols, not HTTP routes, so there is
// nothing to map. The audit below compares it with the native implementations:
//   Gateway: Spacebar.API/Gateway/GatewayEndpoints.cs (Accept/Handle/Identify/Resume),
//            GatewayCodec.cs, GatewayVoice.cs, GatewayMembers.cs, RawWebSocket.cs
//   Voice:   Spacebar.API/Controllers/API/Media/{VoiceEndpoint,VoiceSessions,VoiceDave}.cs
// GatewayOpcodes/GatewayCloseCodes/VoiceOpcodes/VoiceCloseCodes below are the documented tables
// as code, so any code that reports an opcode or close reason can use the documented name and
// explanation instead of an ad-hoc string.
//
// Gateway opcodes (doc 0-43):
//   Handled: 0 Dispatch (send), 1 Heartbeat, 2 Identify, 3 Presence Update, 4 Voice State
//     Update, 6 Resume, 7 Reconnect (send), 8 Request Guild Members, 9 Invalid Session (send),
//     10 Hello (send), 11 Heartbeat ACK (send), 12 Guild Sync, 13 Call Connect, 14 Guild
//     Subscriptions (deprecated), 18 Stream Create, 19 Stream Delete, 20 Stream Watch,
//     22 Stream Set Paused, 28 Request Forum Unreads, 31 Request Soundboard Sounds,
//     36 Request Channel Statuses (deprecated; returns the empty status list), 37 Guild
//     Subscriptions Bulk, 40 QoS Heartbeat (ACK only; no QoS telemetry is retained),
//     41 Update Time Spent Session ID (no-op), 43 Request Channel Info.
//   Accepted alias: 15 Lobby Connect. The doc strikes it out, the pinned reference has no
//     handler, and the native handler treats the payload as a legacy LazyRequest range request
//     (marked `unverified:` at GatewayMembers.HandleGuildOp).
//   Ignored (no native handler: no dispatch and no close): 5 Voice Server Ping, 16 Lobby
//     Disconnect, 17 Lobby Voice States, 21 Stream Ping, 23-27 (struck out in the doc),
//     29 Remote Command, 30 Request Deleted Entity IDs, 32/33 Speed Test (deprecated),
//     34 Request Last Messages, 35 Search Recent Members, 38 Guild Channels Resync,
//     39 Request Channel Member Count, 42 Lobby Voice Server Ping.
//   The doc's 29/30/34/35/38/39 are Discord-side features with no native implementation;
//   they are residual feature gaps, not close-code deviations.
//
// Gateway close codes (doc 4000-4016):
//   Emitted natively: 4000 (unexpected failure), 4002 (decode/negotiation), 4003 (payload
//     before identify), 4004 (bad token), 4005 (second identify), 4006 (session removed; the
//     doc strikes 4006 out but the pinned reference still uses it), 4008 (frame/command rate,
//     identify rate, pending-event overflow), 4009 (liveness timeout), 4010 (bad shard),
//     4012 (bad gateway version), 4014 (disallowed intents).
//   Not emitted: 4001 Unknown opcode (unknown opcodes are ignored, matching the pinned
//     reference's no-handler default), 4007 Invalid seq (a bad RESUME gets op 9 `d:false` and
//     the socket stays open), 4011 Sharding required and 4013 Invalid intent(s) (declared
//     upstream but never emitted; see the GW-05 note in Identify), 4015 Too many sessions and
//     4016 Connection request canceled (no session cap or console-device flow exists here).
//
// Voice opcodes (doc 0-32): the full inbound/outbound matrix is in
// .opencode-findings/verify-voice-opcodes.md. VoiceEndpoint handles inbound 0,1,3,5,7,12,14,
// 15,16,23,26,28,31,32 (14/15/32 are ignored like the reference), and the gateway sends the
// receive-side 2,4,6,8,9,11,13,18,20 plus the DAVE opcodes 21,22,24,25,27,29,30 and the 16
// VERSION reply. Every other inbound opcode closes 4001.
//
// Voice close codes (doc 4001-4022):
//   Emitted natively: 4000 (invalid version / UDP disabled), 4001 (unsupported opcode),
//     4002 (decode/schema errors), 4003 (payload before identify), 4004 (bad credentials),
//     4005 (second identify / duplicate user), 4006 (invalid or superseded session),
//     4008 (command rate; the doc calls this 4021 Rate limited), 4009 (pre-auth / heartbeat
//     timeout), 4011 (two-peer room full; the doc calls this Server not found), 4012 (video
//     unsupported; the doc calls this Unknown protocol), 4013 (transport failure),
//     4014 (session ended/revoked), 4016 (unknown encryption mode).
//   Not emitted: 4015 Voice server crashed (only in FINAL_CLOSE_CODES, never sent),
//     4017 E2EE required (DAVE is negotiated instead), 4020 Bad request (malformed payloads
//     close 4002 like the reference), 4021 Rate limited (the reference uses 4008),
//     4022 Disconnected (the reference uses 4014).
namespace Spacebar.Server;

public static class GatewayOpcodesDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // Nothing to map: the Gateway is a WebSocket endpoint (GatewayEndpoints.MapGateway)
        // and this page defines no HTTP routes.
    }
}

/// <summary>Gateway opcodes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class GatewayOpcodes
{
    public static string? Name(int opcode) => opcode switch
    {
        0 => "Dispatch",
        1 => "Heartbeat",
        2 => "Identify",
        3 => "Presence Update",
        4 => "Voice State Update",
        5 => "Voice Server Ping",
        6 => "Resume",
        7 => "Reconnect",
        8 => "Request Guild Members",
        9 => "Invalid Session",
        10 => "Hello",
        11 => "Heartbeat ACK",
        12 => "Guild Sync",
        13 => "Call Connect",
        14 => "Guild Subscriptions",
        15 => "Lobby Connect",
        16 => "Lobby Disconnect",
        17 => "Lobby Voice States",
        18 => "Stream Create",
        19 => "Stream Delete",
        20 => "Stream Watch",
        21 => "Stream Ping",
        22 => "Stream Set Paused",
        23 => "LFG Subscriptions",
        24 => "Request Guild Application Commands",
        25 => "Embedded Activity Create",
        26 => "Embedded Activity Delete",
        27 => "Embedded Activity Update",
        28 => "Request Forum Unreads",
        29 => "Remote Command",
        30 => "Request Deleted Entity IDs",
        31 => "Request Soundboard Sounds",
        32 => "Speed Test Create",
        33 => "Speed Test Delete",
        34 => "Request Last Messages",
        35 => "Search Recent Members",
        36 => "Request Channel Statuses",
        37 => "Guild Subscriptions Bulk",
        38 => "Guild Channels Resync",
        39 => "Request Channel Member Count",
        40 => "QoS Heartbeat",
        41 => "Update Time Spent Session ID",
        42 => "Lobby Voice Server Ping",
        43 => "Request Channel Info",
        _ => null
    };
}

/// <summary>Gateway close event codes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class GatewayCloseCodes
{
    public const int UnknownError = 4000;
    public const int UnknownOpcode = 4001;
    public const int DecodeError = 4002;
    public const int NotAuthenticated = 4003;
    public const int AuthenticationFailed = 4004;
    public const int AlreadyAuthenticated = 4005;
    /// <summary>Deprecated in the doc; still emitted for a removed session.</summary>
    public const int SessionNoLongerValid = 4006;
    public const int InvalidSeq = 4007;
    public const int RateLimited = 4008;
    public const int SessionTimedOut = 4009;
    public const int InvalidShard = 4010;
    public const int ShardingRequired = 4011;
    public const int InvalidApiVersion = 4012;
    public const int InvalidIntents = 4013;
    public const int DisallowedIntents = 4014;
    public const int TooManySessions = 4015;
    public const int ConnectionRequestCanceled = 4016;

    public static string? Name(int code) => code switch
    {
        UnknownError => "Unknown error",
        UnknownOpcode => "Unknown opcode",
        DecodeError => "Decode error",
        NotAuthenticated => "Not authenticated",
        AuthenticationFailed => "Authentication failed",
        AlreadyAuthenticated => "Already authenticated",
        SessionNoLongerValid => "Session no longer valid",
        InvalidSeq => "Invalid seq",
        RateLimited => "Rate limited",
        SessionTimedOut => "Session timed out",
        InvalidShard => "Invalid shard",
        ShardingRequired => "Sharding required",
        InvalidApiVersion => "Invalid API version",
        InvalidIntents => "Invalid intent(s)",
        DisallowedIntents => "Disallowed intent(s)",
        TooManySessions => "Too many sessions",
        ConnectionRequestCanceled => "Connection request canceled",
        _ => null
    };

    public static string? Explain(int code) => code switch
    {
        UnknownError => "We're not sure what went wrong. Try reconnecting?",
        UnknownOpcode => "You sent an invalid Gateway opcode or an invalid payload for an opcode. Don't do that!",
        DecodeError => "You sent an invalid payload. Don't do that!",
        NotAuthenticated => "You sent us a payload prior to identifying, or this session has been invalidated.",
        AuthenticationFailed => "The account token sent with your identify payload is incorrect.",
        AlreadyAuthenticated => "You sent more than one identify payload. Don't do that!",
        SessionNoLongerValid => "Your session is no longer valid.",
        InvalidSeq => "The sequence sent when resuming the session was invalid. Reconnect and start a new session.",
        RateLimited => "Woah nelly! You're sending payloads too quickly. Slow it down! You will be disconnected on receiving this.",
        SessionTimedOut => "Your session timed out. Reconnect and start a new one.",
        InvalidShard => "You sent us an invalid shard when identifying.",
        ShardingRequired => "The session would have handled too many guilds - you are required to shard your connection in order to connect.",
        InvalidApiVersion => "You sent an invalid version for the Gateway.",
        InvalidIntents => "You sent an invalid intent for a Gateway intent. You may have incorrectly calculated the bitwise value.",
        DisallowedIntents => "You sent a disallowed intent for a Gateway intent. You may have tried to specify an intent that you have not enabled or are not approved for.",
        TooManySessions => "You have more than the allowed amount of user account Gateway sessions open.",
        ConnectionRequestCanceled => "Console device connection request was canceled. The Gateway session is no longer needed.",
        _ => null
    };
}

/// <summary>Voice opcodes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class VoiceOpcodes
{
    public static string? Name(int opcode) => opcode switch
    {
        0 => "Identify",
        1 => "Select Protocol",
        2 => "Ready",
        3 => "Heartbeat",
        4 => "Session Description",
        5 => "Speaking",
        6 => "Heartbeat ACK",
        7 => "Resume",
        8 => "Hello",
        9 => "Resumed",
        10 => "Signal",
        11 => "Clients Connect",
        12 => "Video",
        13 => "Client Disconnect",
        14 => "Session Update",
        15 => "Media Sink Wants",
        16 => "Voice Backend Version",
        17 => "Channel Options Update",
        18 => "Client Flags",
        19 => "Speed Test",
        20 => "Client Platform",
        21 => "DAVE Protocol Prepare Transition",
        22 => "DAVE Protocol Execute Transition",
        23 => "DAVE Protocol Transition Ready",
        24 => "DAVE Protocol Prepare Epoch",
        25 => "MLS External Sender Package",
        26 => "MLS Key Package",
        27 => "MLS Proposals",
        28 => "MLS Commit Welcome",
        29 => "MLS Announce Commit Transition",
        30 => "MLS Welcome",
        31 => "MLS Invalid Commit Welcome",
        32 => "No Route",
        _ => null
    };
}

/// <summary>Voice close event codes from pages/gateway/opcodes-and-close-codes.mdx.</summary>
public static class VoiceCloseCodes
{
    public const int UnknownOpcode = 4001;
    public const int FailedToDecodePayload = 4002;
    public const int NotAuthenticated = 4003;
    public const int AuthenticationFailed = 4004;
    public const int AlreadyAuthenticated = 4005;
    public const int SessionNoLongerValid = 4006;
    public const int SessionTimeout = 4009;
    public const int ServerNotFound = 4011;
    public const int UnknownProtocol = 4012;
    public const int WebRtcCrashed = 4013;
    public const int Disconnected = 4014;
    public const int VoiceServerCrashed = 4015;
    public const int UnknownEncryptionMode = 4016;
    public const int E2eeRequired = 4017;
    public const int BadRequest = 4020;
    public const int RateLimited = 4021;
    public const int AllClientsDisconnected = 4022;

    public static string? Name(int code) => code switch
    {
        UnknownOpcode => "Unknown opcode",
        FailedToDecodePayload => "Failed to decode payload",
        NotAuthenticated => "Not authenticated",
        AuthenticationFailed => "Authentication failed",
        AlreadyAuthenticated => "Already authenticated",
        SessionNoLongerValid => "Session no longer valid",
        SessionTimeout => "Session timeout",
        ServerNotFound => "Server not found",
        UnknownProtocol => "Unknown protocol",
        WebRtcCrashed => "WebRTC crashed",
        Disconnected => "Disconnected",
        VoiceServerCrashed => "Voice server crashed",
        UnknownEncryptionMode => "Unknown encryption mode",
        E2eeRequired => "E2EE required",
        BadRequest => "Bad request",
        RateLimited => "Rate limited",
        AllClientsDisconnected => "Disconnected",
        _ => null
    };

    public static string? Explain(int code) => code switch
    {
        UnknownOpcode => "You sent an invalid opcode.",
        FailedToDecodePayload => "You sent an invalid payload in your identifying to the Gateway.",
        NotAuthenticated => "You sent a payload before identifying with the Gateway.",
        AuthenticationFailed => "The token you sent in your identify payload is incorrect.",
        AlreadyAuthenticated => "You sent more than one identify payload. Stahp.",
        SessionNoLongerValid => "Your session is no longer valid.",
        SessionTimeout => "Your session has timed out.",
        ServerNotFound => "We can't find the server you're trying to connect to.",
        UnknownProtocol => "We didn't recognize the protocol you sent.",
        WebRtcCrashed => "The WebRTC connection crashed. Our bad! Try resuming.",
        Disconnected => "Disconnect individual client (you were kicked, the main Gateway session was dropped, etc.). Should not reconnect.",
        VoiceServerCrashed => "The server crashed. Our bad! Try resuming.",
        UnknownEncryptionMode => "We didn't recognize your encryption.",
        E2eeRequired => "This channel requires a client supporting E2EE via the DAVE Protocol.",
        BadRequest => "You sent a malformed request.",
        RateLimited => "Rate limit exceeded. Should not reconnect.",
        AllClientsDisconnected => "Disconnect all clients (channel deleted, voice server changed, call ended, etc.). Should not reconnect.",
        _ => null
    };
}
