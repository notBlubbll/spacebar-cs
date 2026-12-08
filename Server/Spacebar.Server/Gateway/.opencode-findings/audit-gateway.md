# Gateway Parity Audit: C# Implementation vs Upstream TypeScript

**Audit Date**: 2026-11-28  
**Upstream Reference**: `spacebarchat/server` at `fb69198a`  
**Native Implementation**: `Server/Spacebar.Server/Gateway/`

## Executive Summary

The C# gateway implementation provides **good coverage** of core Discord gateway functionality, including IDENTIFY, READY, heartbeat, presence, member requests, voice signaling, and streaming. Several minor features and edge cases are unimplemented or differ from upstream.

---

## 1. Gateway Opcodes Coverage

### Full OPCODES enumeration from upstream (Constants.ts:19-64):

| Opcode | Name | Upstream | C# Status | Severity |
|--------|------|----------|-----------|----------|
| 0 | Dispatch | ✅ Sends events | ✅ `Dispatch()` | — |
| 1 | Heartbeat | ✅ `Heartbeat.ts:36-59` | ✅ `GatewayEndpoints.cs:217-222` | — |
| 2 | Identify | ✅ `Identify.ts:81-992` | ✅ `Identify()` / `HydrateReady()` | — |
| 3 | Presence_Update | ✅ `PresenceUpdate.ts:25-68` | ✅ `GatewayMembers.cs:120-154` | — |
| 4 | Voice_State_Update | ✅ `VoiceStateUpdate.ts:30-181` | ✅ `GatewayVoice.cs:113-159` | — |
| 5 | Voice_Server_Ping | — Not implemented upstream | ❌ Not implemented | Low |
| 6 | Resume | ✅ `Resume.ts:22-30` returns `{op:9,d:false}` | ✅ `GatewayEndpoints.cs:224` | — |
| 7 | Reconnect | ✅ Sent by server on shutdown | ✅ `GatewayEndpoints.cs:119` | — |
| 8 | Request_Guild_Members | ✅ `RequestGuildMembers.ts:27-239` | ✅ `GatewayMembers.cs:209-231` | — |
| 9 | Invalid_Session | ✅ Sent on auth failure | ✅ `GatewayEndpoints.cs:160-161` | — |
| 10 | Hello | ✅ `Connection.ts:161-166` | ✅ `GatewayEndpoints.cs:116` | — |
| 11 | Heartbeat_ACK | ✅ Sends `{op:11,d:{}}` | ✅ `GatewayEndpoints.cs:221` | — |
| 12 | Guild_Sync | ✅ `GuildSync.ts:30-101` | ✅ `GatewayMembers.cs:169-179` | — |
| 13 | DM_Update | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 14 | Lazy_Request | ✅ `LazyRequest.ts:177-303` | ✅ `GatewayMembers.cs:234-283` | — |
| 15-17 | Lobby opcodes | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 18 | Stream_Create | ✅ `StreamCreate.ts:25-145` | ✅ `GatewayVoice.cs:162-224` | — |
| 19 | Stream_Delete | ✅ `StreamDelete.ts:25-117` | ✅ `GatewayVoice.cs:189-198` | — |
| 20 | Stream_Watch | ✅ `StreamWatch.ts:26-119` | ✅ `GatewayVoice.cs:200-217` | — |
| 21 | Stream_Ping | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 22 | Stream_Set_Paused | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 23-35 | Various (LFG, Commands, etc.) | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 36 | Request_Channel_Statuses | ✅ `RequestChannelStatuses.ts:22-39` | ✅ `GatewayMembers.cs:194` | — |
| 37 | Guild_Subscriptions_Bulk | ✅ `GuildSubscriptionsBulk.ts:6-39` | ✅ `GatewayMembers.cs:180-186` | — |
| 38 | Guild_Channels_Resync | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 39 | Request_Channel_Member_Count | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 40 | QoS_Heartbeat | ✅ Same as op 1 (`Heartbeat.ts:41-43`) | ✅ `GatewayEndpoints.cs:217` | — |
| 41 | Update_Time_Spent_Session_Id | ✅ No-op (`index.ts:57`) | ✅ `GatewayEndpoints.cs:227` | — |
| 42 | Lobby_Voice_Server_Ping | ❌ Not implemented upstream | ❌ Not implemented | Very Low |
| 43 | Request_Channel_Info | ✅ `RequestChannelInfo.ts:24-54` | ✅ `GatewayMembers.cs:195-206` | — |

---

## 2. READY Payload Structure Comparison

### Upstream (Identify.ts:745-801):

| Field | Upstream | C# Implementation | Gap |
|-------|----------|-------------------|-----|
| `v` | ✅ 9 | ✅ `["v"] = 9` | — |
| `application` | ✅ For bots | ✅ `GatewayState.cs:155-156` | — |
| `user` | ✅ Private user with rights | ✅ `GatewayState.cs:55-56` | — |
| `user_settings` | ✅ | ✅ `GatewayState.cs:143` | — |
| `user_settings_proto` | ✅ Base64 protobuf | ✅ `GatewayState.cs:157-161` | — |
| `user_settings_proto_json` | ✅ JSON representation | ✅ `GatewayState.cs:160` | — |
| `guilds` | ✅ Full guilds or unavailable for bots | ✅ `GatewayState.cs:94-139` | — |
| `relationships` | ✅ | ✅ `GatewayState.cs:59-63` | — |
| `read_state` | ✅ `{entries, partial, version}` | ✅ `GatewayState.cs:85, 145` | — |
| `user_guild_settings` | ✅ `{entries, partial, version}` | ✅ `GatewayState.cs:86-116, 146` | — |
| `private_channels` | ✅ DMs with recipients | ✅ `GatewayState.cs:65-83, 147` | — |
| `presences` | ✅ Empty array | ✅ Empty in C# | — |
| `session_id` | ✅ | ✅ `GatewayState.cs:147` | — |
| `country_code` | ✅ From location or locale | ✅ Uses locale only | Minor |
| `users` | ✅ Deduplicated related users | ✅ `GatewayState.cs:148` | — |
| `merged_members` | ✅ | ✅ `GatewayState.cs:103-104, 148` | — |
| `sessions` | ✅ All user sessions | ✅ `GatewayState.cs:142, 148` | — |
| `resume_gateway_url` | ✅ | ✅ `GatewayState.cs:149` | — |
| `required_action` | ✅ `REQUIRE_VERIFIED_EMAIL` | ❌ Missing | Medium |
| `consents` | ✅ | ✅ `GatewayState.cs:149` | — |
| `experiments` | ✅ Empty | ✅ Empty | — |
| `guild_join_requests` | ✅ Empty | ✅ Empty | — |
| `connected_accounts` | ✅ Empty | ✅ Empty | — |
| `guild_experiments` | ✅ Empty | ✅ Empty | — |
| `geo_ordered_rtc_regions` | ✅ Empty | ✅ Empty | — |
| `api_code_version` | ✅ 1 | ✅ | — |
| `friend_suggestion_count` | ✅ 0 | ✅ | — |
| `analytics_token` | ✅ Empty string | ✅ | — |
| `tutorial` | ✅ null | ✅ | — |
| `session_type` | ✅ "normal" | ✅ | — |
| `auth_session_id_hash` | ✅ SHA256 of session ID | ✅ `GatewayState.cs:153` | — |
| `notification_settings` | ✅ `{flags: 0}` | ✅ | — |
| `game_relationships` | ✅ Empty | ✅ | — |
| `auth_token` | ✅ Optional refresh token | ❌ Missing | Low |
| `_trace` | ✅ Performance trace | ❌ Missing | Very Low |

### READY_SUPPLEMENTAL (Identify.ts:941-958):

| Field | Upstream | C# Implementation | Gap |
|-------|----------|-------------------|-----|
| `guilds` | ✅ `{id, voice_states, embedded_activities, activity_instances}` | ✅ `GatewayState.cs:165` | — |
| `merged_members` | ✅ Empty per guild | ✅ | — |
| `merged_presences.friends` | ✅ Friend presences | ✅ `GatewayState.cs:163-165` | — |
| `merged_presences.guilds` | ✅ Empty per guild | ✅ | — |
| `lazy_private_channels` | ✅ Empty | ✅ | — |
| `disclose` | ✅ Empty (or `["pomelo"]`) | ✅ Empty | — |
| `game_invites` | ✅ Empty | ✅ | — |

---

## 3. Compression and Encoding

### Upstream (Connection.ts:130-157, Message.ts:36-67, Send.ts:52-69):

| Feature | Upstream | C# Implementation | Gap |
|---------|----------|-------------------|-----|
| JSON encoding | ✅ | ✅ `GatewayCodec.cs:46` | — |
| ETF encoding | ✅ harmony-erlpack | ✅ `GatewayEtf.cs` | — |
| zlib-stream compression | ✅ fast-zlib | ✅ `GatewayCodec.cs:31-33, 48-54` | — |
| zstd-stream compression | ✅ @toondepauw/node-zstd level 6 | ✅ `GatewayCodec.cs:36-39, 55` | — |
| Uncompressed on compressed connection | ✅ Accepted | ✅ `GatewayCodec.cs:67` | — |
| Version parameter | ✅ `v=8` required | ✅ Accepts 8, also works with 9 | — |

---

## 4. Session Management

### Upstream (Connection.ts, Heartbeat.ts, Close.ts):

| Feature | Upstream | C# Implementation | Gap |
|---------|----------|-------------------|-----|
| Session ID generation | ✅ | ✅ `identity.DeviceId` | — |
| Heartbeat interval | ✅ Configurable (default varies) | ✅ 30000ms | — |
| Heartbeat timeout | ✅ Configurable | ✅ 45s timeout | — |
| Initial identify timeout | ✅ Configurable | ✅ 30s | — |
| Session last_seen update | ✅ On heartbeat | ✅ `GatewayMembers.cs:149-152` | — |
| Sequence numbers | ✅ Incrementing per dispatch | ✅ `sequence++` | — |
| Presence grace delay | ✅ 10s delay before offline | ❌ Immediate cleanup | Low |
| Auth token revalidation | ✅ On heartbeat | ✅ `CheckIdentity()` on heartbeat | — |

### Resume Tokens (Resume.ts):

| Feature | Upstream | C# Implementation | Gap |
|---------|----------|-------------------|-----|
| Resume validation | ✅ Always returns `{op:9,d:false}` | ✅ Same behavior | — |
| Event replay buffer | ❌ Not implemented | ❌ Not implemented | — |

---

## 5. Rate Limiting

### Upstream (noted as TODO in Connection.ts:36-38):

| Feature | Upstream | C# Implementation | Gap |
|---------|----------|-------------------|-----|
| Per-opcode rate limiting | ❌ Not implemented (TODO) | ❌ Not implemented | — |
| Connection rate limiting | ❌ Not implemented | ❌ Not implemented | — |
| Payload size limit | ❌ Not explicitly checked | ✅ 64KB limit | — |

---

## 6. Lazy Guild Loading / Member Chunking

### Upstream (LazyRequest.ts, RequestGuildMembers.ts):

| Feature | Upstream | C# Implementation | Gap |
|---------|----------|-------------------|-----|
| Lazy channel subscriptions | ✅ Per-channel ranges | ✅ `GatewayMembers.cs:248-283` | — |
| Member presence subscriptions | ✅ Direct user IDs | ✅ `events.Watch()` | — |
| Role/offline grouping | ✅ MurmurHash3 list ID | ✅ `ListId()` MurmurHash3 | — |
| GUILD_MEMBER_LIST_UPDATE | ✅ Full structure | ✅ | — |
| REQUEST_GUILD_MEMBERS chunking | ✅ 1000 per chunk | ✅ 1000 per chunk | — |
| `not_found` user IDs | ✅ First chunk only | ✅ | — |
| `nonce` passthrough | ✅ | ✅ | — |
| `presences` optional | ✅ | ✅ | — |
| Large guild optimization (>75000) | ✅ Returns only self | ✅ `GatewayMembers.cs:218` | — |
| Query prefix search | ✅ Case-insensitive | ✅ | — |

---

## 7. Dispatch Event Types

### Events Handled in listener.ts:

| Event | Upstream | C# Implementation | Gap |
|-------|----------|-------------------|-----|
| READY | ✅ | ✅ | — |
| READY_SUPPLEMENTAL | ✅ | ✅ | — |
| GUILD_CREATE | ✅ Subscription management | ✅ Via `RemoteAccess` | — |
| GUILD_UPDATE | ✅ | ✅ | — |
| GUILD_DELETE | ✅ Unsubscribe | ✅ | — |
| CHANNEL_CREATE | ✅ Permission check + subscribe | ✅ | — |
| CHANNEL_UPDATE | ✅ Permission check | ✅ | — |
| CHANNEL_DELETE | ✅ Unsubscribe | ✅ | — |
| MESSAGE_CREATE | ✅ VIEW_CHANNEL check | ✅ | — |
| MESSAGE_UPDATE | ✅ | ✅ | — |
| MESSAGE_DELETE | ✅ | ✅ | — |
| MESSAGE_DELETE_BULK | ✅ | ✅ | — |
| MESSAGE_REACTION_* | ✅ | ✅ | — |
| CHANNEL_PINS_UPDATE | ✅ | ✅ | — |
| TYPING_START | ✅ VIEW_CHANNEL check | ✅ | — |
| PRESENCE_UPDATE | ✅ | ✅ | — |
| VOICE_STATE_UPDATE | ✅ VIEW_CHANNEL check | ✅ | — |
| GUILD_MEMBER_ADD | ✅ Subscribe presence | ✅ | — |
| GUILD_MEMBER_REMOVE | ✅ Unsubscribe presence | ✅ | — |
| GUILD_MEMBER_UPDATE | ✅ | ✅ | — |
| GUILD_MEMBERS_CHUNK | ✅ | ✅ | — |
| GUILD_MEMBER_LIST_UPDATE | ✅ | ✅ | — |
| GUILD_ROLE_CREATE/UPDATE/DELETE | ✅ | ✅ | — |
| GUILD_EMOJIS_UPDATE | ✅ | ✅ | — |
| GUILD_BAN_ADD/REMOVE | ✅ BAN_MEMBERS check | ✅ | — |
| INVITE_CREATE/DELETE | ✅ MANAGE_GUILD check | ✅ | — |
| WEBHOOKS_UPDATE | ✅ MANAGE_WEBHOOKS check | ✅ | — |
| GUILD_INTEGRATIONS_UPDATE | ✅ MANAGE_GUILD check | ✅ | — |
| USER_UPDATE | ✅ | ✅ | — |
| RELATIONSHIP_ADD/REMOVE | ✅ | ✅ | — |
| SESSIONS_REPLACE | ✅ | ✅ | — |
| GUILD_SYNC | ✅ | ✅ | — |
| CHANNEL_STATUSES | ✅ Empty response | ✅ Empty response | — |
| CHANNEL_INFO | ✅ Partial (no voice_start_time) | ✅ Partial | — |
| STREAM_CREATE | ✅ | ✅ | — |
| STREAM_DELETE | ✅ | ✅ | — |
| STREAM_SERVER_UPDATE | ✅ | ✅ | — |
| VOICE_SERVER_UPDATE | ✅ | ✅ | — |
| SB_SESSION_CLOSE | ✅ Internal | ✅ | — |
| SB_SESSION_REMOVE | ✅ Internal | ✅ | — |

---

## 8. Identified Gaps

### Critical (None)

No critical missing functionality that would prevent basic client operation.

### High Severity (None)

All core Discord gateway features are implemented.

### Medium Severity

| Gap | Upstream Location | Description |
|-----|-------------------|-------------|
| `required_action` in READY | `Identify.ts:777` | Missing `REQUIRE_VERIFIED_EMAIL` for unverified users |
| Intents filtering | `Identify.ts:140`, various | Intents parameter accepted but not used to filter events |

### Low Severity

| Gap | Upstream Location | Description |
|-----|-------------------|-------------|
| `auth_token` refresh | `Identify.ts:803-805` | Token refresh for older token formats not implemented |
| Presence grace delay | `Close.ts:37-67` | Upstream waits 10s before marking offline; C# is immediate |
| Voice_Server_Ping (op 5) | `Constants.ts:25` | Never used by Discord clients |
| Country code from geolocation | `Identify.ts:769` | C# uses locale only, not IP geolocation |

### Very Low Severity

| Gap | Upstream Location | Description |
|-----|-------------------|-------------|
| `_trace` performance data | `Identify.ts:808-891` | Debug/monitoring data, not client-visible |
| DM_Update (op 13) | `Constants.ts:33` | Not implemented anywhere |
| Lobby opcodes (15-17, 42) | `Constants.ts:35-37,62` | Not implemented upstream either |
| Stream_Ping/Set_Paused (21-22) | `Constants.ts:41-42` | Not implemented upstream |
| Various unused opcodes (23-35, 38-39) | `Constants.ts:43-59` | Not implemented upstream |
| QoS telemetry storage | `Heartbeat.ts:41-43` | QoS data received but not stored |
| Typing/activities subscription flags | `LazyRequest.ts:196` | Accepted but not used |

---

## 9. Implementation Quality Notes

### Strengths of C# Implementation

1. **Deadlock fix**: Proper handling of concurrent IDENTIFY via `SelfMember()` point lookup
2. **ETF codec**: Complete bidirectional ETF support with proper BigInteger handling
3. **Compression**: Both zlib-stream and zstd-stream fully functional
4. **Voice signaling**: Complete VOICE_STATE_UPDATE and VOICE_SERVER_UPDATE flow
5. **Go Live streaming**: Full STREAM_CREATE/DELETE/WATCH lifecycle
6. **Member list MurmurHash3**: Exact algorithm match for permission-based list IDs
7. **Cross-process delivery**: RabbitMQ and Unix socket replication support

### Areas Matching Upstream Exactly

- Heartbeat ACK format: `{op:11,d:{}}`
- Resume behavior: Always `{op:9,d:false}`
- HELLO format: `{op:10,d:{heartbeat_interval:30000}}`
- READY payload structure
- READY_SUPPLEMENTAL structure
- GUILD_MEMBER_LIST_UPDATE format with role grouping
- GUILD_MEMBERS_CHUNK with nonce/not_found/presences

---

## 10. Recommendations

1. **Add `required_action`**: Check `user.verified` and include `required_action: "REQUIRE_VERIFIED_EMAIL"` when false
2. **Consider presence grace delay**: Low priority, but could reduce spurious offline flicker
3. **Document intents**: Either implement intent filtering or document that all events are delivered regardless

---

## Appendix: Opcode Handler Mapping

| Opcode | Upstream Handler | C# Handler Location |
|--------|------------------|---------------------|
| 1 | `Heartbeat.ts:36-59` | `GatewayEndpoints.cs:217-222` |
| 2 | `Identify.ts:81-992` | `GatewayEndpoints.cs:242-270` |
| 3 | `PresenceUpdate.ts:25-68` | `GatewayMembers.cs:120-154` via `GatewayEndpoints.cs:233` |
| 4 | `VoiceStateUpdate.ts:30-181` | `GatewayVoice.cs:113-159` via `GatewayEndpoints.cs:236-237` |
| 6 | `Resume.ts:22-30` | `GatewayEndpoints.cs:224` |
| 8 | `RequestGuildMembers.ts:27-239` | `GatewayMembers.cs:209-231` via `GatewayEndpoints.cs:234-235` |
| 12 | `GuildSync.ts:30-101` | `GatewayMembers.cs:169-179` via `GatewayEndpoints.cs:234-235` |
| 14 | `LazyRequest.ts:177-303` | `GatewayMembers.cs:234-283` via `GatewayEndpoints.cs:234-235` |
| 18 | `StreamCreate.ts:25-145` | `GatewayVoice.cs:162-224` via `GatewayEndpoints.cs:236-237` |
| 19 | `StreamDelete.ts:25-117` | `GatewayVoice.cs:162-224` via `GatewayEndpoints.cs:236-237` |
| 20 | `StreamWatch.ts:26-119` | `GatewayVoice.cs:162-224` via `GatewayEndpoints.cs:236-237` |
| 36 | `RequestChannelStatuses.ts:22-39` | `GatewayMembers.cs:194` via `GatewayEndpoints.cs:234-235` |
| 37 | `GuildSubscriptionsBulk.ts:6-39` | `GatewayMembers.cs:180-186` via `GatewayEndpoints.cs:234-235` |
| 40 | `Heartbeat.ts:36-59` (same as op 1) | `GatewayEndpoints.cs:217` |
| 41 | `index.ts:57` (no-op) | `GatewayEndpoints.cs:227` |
| 43 | `RequestChannelInfo.ts:24-54` | `GatewayMembers.cs:195-206` via `GatewayEndpoints.cs:234-235` |
