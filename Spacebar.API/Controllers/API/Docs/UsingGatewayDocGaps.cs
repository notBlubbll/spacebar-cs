// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc gaps for pages/gateway/using-gateway.mdx
// (https://docs.discord.food/gateway/using-gateway, discord-userdoccers master).
//
// RouteHeader inventory on that page:
//   GET /gateway      (unauthenticated) -> Controllers/API/InstanceEndpoints.cs
//   GET /gateway/bot  (supportsBot)     -> Controllers/API/InstanceEndpoints.cs
// The WebSocket handshake itself is Gateway/GatewayEndpoints.cs (GET /gateway, plus a
// WebSocket upgrade on /). Both REST routes are already mapped, so this file maps none;
// it records the audit of the page's connection, encoding/compression, identify/resume
// and heartbeat rules against Gateway/GatewayCodec.cs, Gateway/GatewayEndpoints.cs,
// Gateway/GatewayResumeStore.cs and Gateway/Parity.md.
//
// MATCHES (verified against the source):
// - GET /gateway is public and returns { url } from InstanceSettings.Gateway;
//   GET /gateway/bot requires a bot token and returns
//   { url, shards, session_start_limit: { total, remaining, reset_after, max_concurrency } }
//   (401 unauthenticated, 403/50001 for a non-bot session).
// - encoding=json|etf (absent = json); anything else closes 4002 "Unknown encoding".
// - compress=zlib-stream|zstd-stream (absent = none); anything else closes 4002
//   "Unknown compression". zlib keeps one sync-flushed context per connection; zstd keeps
//   one streaming context, so a frame never ends the zstd frame.
// - HELLO is op 10 { heartbeat_interval: 30000 }.
// - Op 1 Heartbeat and op 40 QoS Heartbeat both answer op 11 { d: {} }; neither counts
//   against the 120-command limit (the 240-frame limit still applies). More than 120
//   non-heartbeat commands per 60s closes 4008; 90s without a decoded frame or a wire
//   ping/pong closes 4009.
// - Op 41 Update Time Spent Session ID is accepted as a no-op.
// - Identify (op 2): intents default to every user bit for an account and to none for a
//   bot; a disallowed privileged intent closes 4014; a malformed shard closes 4010; a
//   second identify closes 4005. READY carries session_id and resume_gateway_url.
// - Resume (op 6 { token, session_id, seq }): session_id must be 32 hex chars and seq >= 0;
//   missed dispatches are replayed and finished with RESUMED; a rejected resume answers
//   op 9 { d: false } and leaves the socket open for a fresh identify.
// - A close with 1000/1001 is not resumable; any other close keeps the session resumable
//   for GatewayResumeStore.ResumeWindow.
// - Op 8 Request Guild Members is limited to one request per guild per session per 30s and
//   answers with a RATE_LIMITED event ({ opcode: 8, retry_after, meta }).
// - OAuth2 bearer tokens work for identify: SpacebarSessions strips a "Bearer " prefix.
//
// DEVIATIONS (documented, not fixable from this file - the wire rules live in
// Gateway/GatewayCodec.cs and Gateway/GatewayEndpoints.cs, outside this file's scope):
// 1. API version query: the docs name the parameter `v`; GatewayCodec.cs:27 reads only
//    `version` and accepts only "" or "8". `v` is ignored entirely, so the documented
//    ?v=9 connects (empty version), while ?version=9 closes 4012 "Invalid API version".
// 2. Inbound payload cap: the docs close anything over 15 KiB with 4002; the server's
//    GatewayCodec.MaxInbound is 64 KiB after decompression (GatewayEndpoints.cs:295).
// 3. Payload compression: `compress: true` in IDENTIFY (per-packet zlib) is never read;
//    only transport compression (zlib-stream / zstd-stream) is implemented.
// 4. ETF atom keys: the docs say atom keys close 4002; GatewayEtf's term reader accepts
//    atom map keys as well as binary string keys (permissive, not a close).
// 5. Heartbeats: the `d` sequence number is ignored and never validated; the server never
//    sends an op 1 heartbeat request and does not track heartbeat ACKs. Zombie detection
//    is replaced by the 90s inactivity timer.
// 6. Identify limits: there is no 1000-per-24h bot identify accounting and no session
//    start accounting; GET /gateway/bot returns fixed values
//    ({ 1000, 999, 14400000, 1 }) and shards = 1 (InstanceEndpoints.cs:94). The identify
//    rate window is 12/60s per user (60/60s per bot) and is answered with op 9 d:false
//    followed by close 4008, where the docs describe a per-5s concurrency limit answered
//    with op 9 Invalid Session.
// 7. Invalid intents: 4013 (invalid intents) and 4011 (sharding required) are never
//    emitted; unknown intent bits are accepted. Only 4014 and 4010 are produced.
// 8. Sharding: the shard array is validated but never used for routing; every connection
//    receives all of its subscribed guilds and GET /gateway/bot always recommends one shard.
// 9. Capabilities: `capabilities` is parsed (GatewayEndpoints.cs:534) but has no effect;
//    none of the 17 documented capability bits (including PRIORITIZED_READY_PAYLOAD and
//    CLIENT_STATE_V2) changes the payloads, and READY_SUPPLEMENTAL is always dispatched to
//    user connections.
// 10. Resume window: 90 seconds (GatewayResumeStore.ResumeWindow) versus the docs' "timeout
//     after a few minutes" for a connection that dropped without 1000/1001.
// 11. Op 9 payloads: the session-control frames send op 9 without `d`
//     (GatewayEndpoints.cs:354,377); the docs define `d` as the resumable boolean.
// 12. OAuth2 scopes: the token is only authenticated; the identify, gateway.connect and
//     voice scopes are not checked and intents/events are not scoped by them.
// 13. Resume URL: resume_gateway_url is the same configured gateway URL as the initial
//     connection (GatewayState.cs:294); there is no separate resume endpoint.
namespace Spacebar.Server;

public static class UsingGatewayDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // No gaps to fill: GET /gateway and GET /gateway/bot are mapped by MapInstance().
    }
}
