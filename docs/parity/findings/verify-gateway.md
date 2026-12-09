# Gateway parity sweep (discord-oss e9d908f3 / 5ca66ac3)

Scope: `Spacebar.API/Gateway/**` (including `Replication/`) in the reordered `spacebar-cs-snapshot`.
Reference tree read from `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss` (`src/gateway/**`,
`src/util/util/Intents.ts`, `src/util/util/Presence.ts`, `src/database/voice/VoiceChannels.ts`,
`src/database/entities/Session.ts`). No commit or push. `SpacebarSessions.cs` was not modified.

## Build

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway`

First attempts were blocked by concurrent edits outside this scope (`Util/Security/RaidProtection.cs`,
`Controllers/API/Applications/Interactions.cs`). Those were fixed by their owners during the sweep; the final
build is **0 errors** (warnings only).

## Contracts (all against the built `Spacebar.Server.dll`)

`PYTHONPATH=D:\Users\Administrator\AppData\Local\Temp\opencode\pyfix`

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 10** (op 36, READY experiments, op 43 voice_start_time, 4008 command limit, 90s presence expiry) |
| `gateway_delivery_contract.py` | **PASS: 6 checks** (guild audience/dedup, right-gated event, op 8 limit, local + cross-process 4006) |
| `gateway_resume_contract.py` | **PASS: 24 checks** (op 9 on bad resume, replay, access re-check, sequence continuity, live-after-resume, double-resume rejection, ops 28/31) |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** (room update/connect/leave/hide/guild-leave/disabled) |
| `web_push_contract.py` | **PASS** (unconfigured + configured VAPID, delivery, unregister) |

The room contract is timing-sensitive: it keeps sockets open ~50s without sending heartbeats, while both this
implementation and the reference arm a 45s heartbeat deadline at connection. It passed against the final DLL but
had failed on an earlier slower run with `4009 Session timed out`. No gateway semantics were changed for it.
Running it with `Logging__LogLevel__Default=Warning` (lower per-op latency) is recommended.

## Gaps found and fixed

| Area | Reference | Gap | Fix |
| --- | --- | --- | --- |
| Intents / bot dispatch | `gateway/util/GatewayIntents.ts`, `util/util/Intents.ts`, `Identify.ts:151-157` | `intents` was ignored entirely; no 4014; no per-event filtering; GUILD_CREATE never filtered members/presences/voice_states; READY_SUPPLEMENTAL sent to bots. | New `Gateway/GatewayIntents.cs` ports `botIntentsAllowed` and `filterBotDispatch` (intent→event maps, message-content projection, THREAD_MEMBERS_UPDATE self filtering, GUILD_CREATE/UPDATE member/presence/voice filtering, READY_SUPPLEMENTAL drop). `GatewayEndpoints.Identify` parses/defaults intents (user all-ones, bot 0), loads bot flag/application flags/guild count and closes **4014** when a privileged intent is not allowed. Filter is applied in `GatewayConnection.Dispatch`. |
| Intents on subscriptions | `RequestGuildMembers.ts:56-58`, `GuildSync.ts:51,71` | Bot full-list op 8 and guild-sync presences ignored intents; non-moderator full list with a limit was not capped at 100. | `GatewayMembers.cs` gates full-list op 8 on GUILD_MEMBERS, presences on GUILD_PRESENCES, caps non-bot/non-moderator full lists at 100, and applies the same gates to op 12. |
| Intents across resume | `Resume.ts:44` | A RESUMEd socket lost `intents`, `large_threshold` and bot identity. | Stored on `SpacebarEvents.Subscription` and restored in `GatewayEndpoints.Resume`. |
| READY sessions | `Identify.ts:704`, `Presence.ts:299`, `Session.ts` | READY listed every DB session (including offline) with the auth device id. | `GatewayState.Sessions` now lists only connected sessions (status not offline, `last_seen` within 90s) and reports the identifying connection as its gateway `session_id`. |
| READY presences | `Identify.ts:867` | `presences` was always `[]`; friend presences only appeared in the supplemental. | READY carries friend presences unless the client sets capability bit 10 (prioritized payload). |
| READY_SUPPLEMENTAL friends | `Identify.ts:941-958` | Entries carried a full `user` object. | Projected to `{user_id, status, activities, client_status}`. |
| READY country_code | `Identify.ts:769` | Used the raw locale (`en-US`). | Region extracted and upper-cased, `US` fallback. |
| RESUME seq | `Resume.ts:30` | Rejected `seq >= NextSequence`, which the reference accepts (only `seq < droppedThrough` is invalid). | Removed the extra upper bound in `GatewayResumeStore.TryResume`. |
| Reconnect payload | `Connection.ts:53`, `listener.ts:470-476` | op 7 omitted `s`. | Shutdown and `SB_SESSION_CLOSE` op 7 frames now advance and include `s`. |
| Identify rate limit | `Identify.ts:140-142` | Closed 4008 without the preceding `{op:9,d:false}` and with the generic reason. | Sends op 9 false, then closes 4008 `You are identifying too fast.` |
| DM call join | `VoiceStateUpdate.ts canJoin` | A DM call could be joined by a blocked pair. | `GatewayVoice.RequireVoice` rejects a type-1 DM when either side has blocked the other. |
| Op 37 bulk | `GuildSubscriptionsBulk.ts` | Rejected >250 subscriptions; reference slices to 100. | Processes the first 100 entries and ignores the rest. |

Files: `GatewayEndpoints.cs`, `GatewayMembers.cs`, `GatewayState.cs`, `GatewayVoice.cs`, `GatewayResumeStore.cs`,
`SpacebarEvents.cs`, new `GatewayIntents.cs`.

## Known remaining differences (not fixed)

| Area | Detail | Why |
| --- | --- | --- |
| Presence fan-out | Reference `broadcastPresence` emits PRESENCE_UPDATE to every guild the subject belongs to (audience re-check per receiver). Native only targets friends/DM peers plus explicit member-list watches. | Changing it adds a second delivery path and duplicate frames; no contract asserts it. |
| Lazy member list (op 14) | Reference keeps a per-socket, diffed member-list view (INVALIDATE/INSERT/DELETE/UPDATE, persisted state across requests). Native always answers with SYNC ranges. | Large stateful redesign; the contract only asserts a SYNC listing. |
| READY `merged_members` / `merged_presences.guilds` | Reference sends full per-member/per-presence arrays; native sends the self member and empty supplemental arrays. | Needs the guild-presence hydration path; not contract-covered. |
| READY `auth`, `required_actions`, `notification_settings`, `consents`, `connected_accounts`, `guild_join_requests` | Reference populates them from the account tables; native uses placeholders (`{} / 0 / false / []`) or omits `auth`. | Requires account-side helpers (e.g. `Policy`, `AuthenticatorTypes`) not reachable from the Gateway module. |
| `user_guild_settings` | Reference filters members with settings version > 0 and appends a private-channel entry; native returns every membership. | Projection detail, no contract. |
| Op 8 large-guild shortcut | Native returns only the caller for guilds > 75k members; the discord-oss reference has no such shortcut. | Deliberate native safeguard against unbounded queries; removing it risks very large hydrations. |
| Voice | No `user_limit` check, no member mute/deaf/suppress assignment on move, no `awaitsVerification` gate. | Needs policy/verification helpers and extra channel columns; not contract-covered. |
| Presence throttle | Reference throttles op 3 to 5 saves / 20s per socket and has a presence grace window on close; native saves immediately and disconnects immediately. | Timing-only behavior; no contract. |
| Filtered dispatch sequence | The reference increments `s` at the call site before the bot filter drops the event, leaving gaps. Native filters before assigning `s`, so bots see a contiguous sequence. | Deliberate: gaps would force spurious resumes. |

## Remaining `unverified:`

- `unverified:` Compression (`zlib-stream`, `zstd-stream`) and ETF/binary JSON were not re-run in this sweep; they are covered by `Gateway/tests/gateway_smoke.py`, which uses `(localdb)\MSSQLLocalDB` and a non-`ZircordCheck` database, so it was not executed under the disposable-database rule.
- `unverified:` RabbitMQ transport (`RabbitEventLink`, `LegacyRabbitEventLink`) needs a broker; only the Unix transport is exercised by the delivery contract.
- `unverified:` Device-lock behavior across hosts (SQL application locks) beyond what the delivery contract's cross-process 4006 check covers.
- `unverified:` Bot intent filtering end-to-end: no contract registers a bot application, so the ported filter is compile-checked and source-diffed only. User-account flows are unaffected (filtering only runs for bots).
- `unverified:` Sharding (`4011`) and invalid-intent (`4013`) close codes: the reference never emits them either (`4011`/`4013` are unused in `src/gateway`), so only `4014` was added.


---

# Round 2 (remaining gateway gaps)

Same owned files (`Spacebar.API/Gateway/**`). Reference read from the discord-oss tree again.
No commits or pushes.

## Contracts (against the rebuilt `Spacebar.Server.dll`)

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway` -> **0 errors**.

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 21** (was 10) |
| `gateway_delivery_contract.py` | **PASS: 6 checks** |
| `gateway_resume_contract.py` | **PASS: 24 checks** |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** |
| `web_push_contract.py` | **PASS** (3 + 11 HTTP checks) |

## Fixed in round 2

| Area | Reference | Fix |
| --- | --- | --- |
| PRESENCE_UPDATE guild fan-out | `util/util/Presence.ts` `broadcastPresence` emits the presence to the user route and to every guild the subject belongs to, with `guild_id`. | `GatewayMembers.DistributePresence` now also calls `SpacebarEvents.PublishGuild` per membership (a new overload that keeps the identifying socket out during IDENTIFY). Guild receivers are resolved from current membership by the existing audience rule. |
| Presence throttling | `opcodes/PresenceUpdate.ts`: 5 saves / 20s per socket, then one coalesced save when the window frees. | `GatewayConnection.Presence` keeps a per-socket window, writes the session row every time, and coalesces the broadcast; a scheduled flush applies the latest pending payload. Op 3 now also emits `SESSIONS_REPLACE` like the reference save path. |
| READY `merged_members` | `Identify.ts:560-580`. | The self entry now carries `guild: {id}` (and no `settings`), with role ids already excluding @everyone. |
| READY guild `presences` | `Identify.ts:437,600`. | New `GatewayState.GuildPresences` (joined members with a connected session, bounded to 1,000) fills each guild's `presences` for user accounts; empty for the prioritized payload. |
| READY_SUPPLEMENTAL `merged_presences.guilds` | `Identify.ts:941-958`. | Populated per guild as `{user_id, status, activities, client_status}`. |
| Op 8 large-guild shortcut | `RequestGuildMembers.ts` has no 75k shortcut and no `large_threshold` member filter. | Removed both from `GatewayMembers.RequestMembers`; an explicit request pages the real result set. New contract check asserts a prefix query returns every matching member. |
| Compression / ETF | `events/{Connection,Message}.ts`, `util/Etf.ts`. | New contract section connects with `json/zlib-stream`, `json/zstd-stream` and `etf` (uncompressed), does its own zlib/zstd/ETF work, IDENTIFYs, and asserts READY + READY_SUPPLEMENTAL decode. |
| Voice user limit | `VoiceStateUpdate.ts canJoin`: reject a full channel unless MOVE_MEMBERS. | `GatewayVoice.RequireVoice` checks `user_limit` against occupancy for a new channel (skipped when staying put or holding `1<<4`). |
| Voice mute/deaf/suppress | `VoiceStateUpdate.ts` sets them from the member row / stage type on a channel change. | The voice-state UPSERT now assigns them on a move (`mute/deaf` from `dbo.members`, `suppress` for stage channels; 0 for DMs). |

Files: `GatewayEndpoints.cs`, `GatewayMembers.cs`, `GatewayState.cs`, `GatewayVoice.cs`, `SpacebarEvents.cs`,
`Test/Spacebar.Server/contracts/gateway_behavior_contract.py`, `Test/Spacebar.Server/contracts/gateway_delivery_contract.py`.

## Not done / remaining

| Area | State | Why |
| --- | --- | --- |
| Stateful lazy member-list diffs (op 14 / 37) | **Not ported.** Native still answers with `SYNC` ranges every time. | The reference keys a shared per-guild/per-list state across sockets, keeps per-socket `views` of loaded rows, emits `INVALIDATE`/`INSERT`/`UPDATE`/`DELETE` diffs from `diffEntries`/`planListOps`, refreshes on member/role/permission staleness, and resyncs when the list id changes. That is a multi-file subsystem (LazyRequest.ts, state sharing, timers, cleanup) rather than a local edit; no contract currently asserts the diff ops. |
| READY account-derived fields | **Partial.** `auth.authenticator_types`, `required_action`, `notification_settings.flags`, `consents.personalization`, `connected_accounts`, `guild_join_requests` are still placeholders or absent. | Their sources are account-side helpers (`Policy`, `AuthenticatorTypes`, `ConnectedAccount`, `GuildJoinRequest`) not reachable from the Gateway module; changing them means editing account files outside this scope. |
| READY_SUPPLEMENTAL `merged_members` | Still empty per guild. | Needs the full online-member projection per guild; `merged_presences.guilds` is now populated instead. |
| `user_guild_settings` | Still every membership; reference keeps version > 0 and appends a private-channel entry. | Projection detail with no contract. |

## Remaining `unverified:`

- `unverified:` Bot intent filtering end to end (no bot application fixture), including the 4014 privileged-intent rejection and GUILD_CREATE member/presence/voice filtering.
- `unverified:` Presence throttle under sustained load (only a single op-3 update is asserted by the fan-out check).
- `unverified:` RabbitMQ transport and cross-host device locks (delivery contract covers Unix + the cross-process 4006 path only).
- `unverified:` Lazy member-list diff/invalidate semantics (not implemented).


---

# Round 3 (READY payload completion)

Same owned files (`Spacebar.API/Gateway/**`). No commits or pushes.

## Build

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway` -> **0 errors**.

## Contracts

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 38** |
| `gateway_delivery_contract.py` | **PASS: 6 checks** |
| `gateway_resume_contract.py` | **PASS: 24 checks** |
| `web_push_contract.py` | **PASS** (3 + 11 HTTP checks) |

## Fixed

| Area | Reference | Fix |
| --- | --- | --- |
| `READY.auth.authenticator_types` | `Identify.ts:798`, `SecurityKey.authenticatorTypes`. | `Gateway/GatewayAccountAccess.cs` (new partial of `AccountEndpoints`) exposes the existing private `AuthenticatorTypes`; READY now carries `auth: { authenticator_types }`. |
| `READY.required_action` | `Identify.ts:777`, `RequiredAction.ts`. | Present as `REQUIRE_VERIFIED_EMAIL` only when `login_requireVerification` is on and the user is an unverified human; omitted otherwise. The policy is read through a new accessor over `Policy`. |
| `READY.notification_settings.flags` | `Identify.ts:874-877`. | Read from the shared `account_preferences` blob via the new accessor (`notification_flags`). |
| `READY.consents.personalization` | `Identify.ts:773-779`. | `consented` now reflects `account_preferences.consents.personalization` instead of a hardcoded `false`. |
| `READY.connected_accounts` | `Identify.ts:806-825`. | Uses `EfAccountReads.ConnectedAccounts` and emits `{id,user_id,type,name,verified,metadata_}`. |
| `READY.guild_join_requests` | `Identify.ts:803,868`, `GuildJoinRequest.activeForUser`/`toJSON("self")`. | Queries `dbo.join_requests` for STARTED/SUBMITTED/REJECTED or unseen APPROVED, newest first, with the self JSON (`join_request_id`, ISO timestamps, snowflake-derived `actioned_at`). |
| `READY_SUPPLEMENTAL.merged_members` | `Identify.ts:1036-1058`. | Per guild: public member + roles for members with a connected session (same bounded presence set), `user` replaced by `user_id`. |
| `user_guild_settings` | `Identify.ts:601-606`, `Member.ts userGuildSettingsEntry`. | Only members whose stored settings have `version > 0`; entries merge `DefaultUserGuildSettings`, translate `message_notifications == 3` to the guild default, and emit `channel_overrides` as a list with `channel_id`. |
| Contract | - | `gateway_behavior_contract.py` now asserts every new READY field exists with the right shape, that `user_guild_settings` entries all have a positive version, and that supplemental `merged_members` has one entry per guild. |

Also fixed in the delivery harness: its Socket now sends a transparent op-1 keepalive, because the contract can hold a socket past the reference's 45s heartbeat timeout (a real client heartbeats).

## Remaining / unverified

- `unverified:` READY field values: the contract asserts shapes only (empty security keys/accounts/join requests in a fresh DB). `connected_accounts` is the native subset (`metadata_`; no `access_token`/`visibility`/`integrations`), and `actioned_at` uses the app clock through SQL.
- `unverified:` `private_channel_settings` entry in `user_guild_settings`: the native schema has no such column, so it is not appended.
- `unverified:` Bot intent filtering end to end (no bot fixture).
- `unverified:` Lazy member-list diff/invalidate semantics (still not ported; native answers SYNC ranges).
- `unverified:` Presence throttle under sustained load, RabbitMQ transport, cross-host device locks.


---

# Round 4 (stateful lazy member lists)

Same owned files (`Spacebar.API/Gateway/**`). No commits or pushes.

## Build

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway` -> **0 errors**.

## Contracts

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 46** |
| `gateway_delivery_contract.py` | **PASS: 6 checks** |
| `gateway_resume_contract.py` | **PASS: 24 checks** |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** |
| `web_push_contract.py` | **PASS** (3 + 11 HTTP checks) |

## Implemented (`Gateway/GatewayMemberLists.cs` + hooks)

- **Shared list state per (guild, list id):** ordered entries built from members visible on the channel (per-member `VIEW_CHANNEL`), grouped by hoisted roles (position desc), then `online`, then `offline`, each sorted by display name then id. `member_count`, `online_count` and `groups` (id/count) match the reference layout. `getListId` is the full port (everyone VIEW grant + sorted allow/deny MurmurHash keys).
- **Per-socket views:** each subscription keeps `ranges`, the list key and up to 32 `MemberListView`s (base list + held rows), surviving a resume because they hang off `SpacebarEvents.Subscription`.
- **Ops:** `SYNC`, `INVALIDATE` for previously loaded windows, `INSERT`/`UPDATE`/`DELETE` from a verbatim port of `diffEntries`/`planListOps`, with `MAX_OPS` fallback to reset, `FILL_LIMIT` syncs and the `PLACEHOLDER_ITEM` update before a delete.
- **Ranges:** `normalizeRanges` (max 5 ranges, 100 wide), first channel only, `channels` validation as in the reference.
- **Staleness refresh:** member-list-affecting dispatches (`PRESENCE_UPDATE`, `GUILD_MEMBER_ADD/UPDATE/REMOVE`, `GUILD_ROLE_*`, `CHANNEL_UPDATE`) mark the guild's lists stale and a debounced (500 ms) refresh rebuilds and delivers diffs to every subscriber; a changed list id drops the state and resyncs. Presence staleness keeps the member cache in the reference; here both rebuild, which is only a cost difference.
- **Op 15:** accepted as a legacy range request (a LazyRequest body, or `{channel_id, ranges}`).

Contract coverage added to `gateway_behavior_contract.py`: op 14 returns a SYNC window with group/member entries; a member rename yields `UPDATE` at that member's index; a leave yields `DELETE` at its index; a join yields `INSERT` with the new id; switching to a second list and back yields `INVALIDATE`.

## Remaining `unverified:`

- `unverified:` op 15 has no handler in the reference (`Constants.ts` calls it Lobby_Connect); the native alias is inferred, not reference-checked.
- `unverified:` thread sync / `thread_member_lists` in op 14 are not implemented (the reference calls `syncThreadList`/`sendThreadMemberLists`).
- `unverified:` member-list state across RESUME (views persist, but there is no resubscribe call and no per-list cleanup timer).
- `unverified:` lists cap at 5,000 loaded members; no 60s idle-list cleanup; presence-staleness rebuilds members instead of reusing the cache.
- `unverified:` Bot intent filtering end to end; RabbitMQ transport; cross-host device locks.

---

# Round 5 (remaining gateway unverified items)

Same owned files (`Spacebar.API/Gateway/**` and the gateway contracts). Reference discord-oss `e9d908f3`
(tree `5ca66ac3`), read by raw fetch. No commits or pushes.

## Build

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway-sub` -> **0 errors**
(30 warnings). The contracts below ran against that DLL.

## Contracts

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 78** |
| `gateway_delivery_contract.py` | **PASS: 9 checks** |
| `gateway_resume_contract.py` | **PASS: 30 checks** |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** |
| `web_push_contract.py` | **PASS** (3 + 11 HTTP checks) |
| `route_coverage.py --strict --mounted` | **359/359** |
| `route_coverage.py --discord-oss` | **849/849** |

## Closed

| Item | Reference | What changed / asserted |
| --- | --- | --- |
| Bot intent filtering end to end | `Identify.ts:151-157`, `GatewayIntents.ts`, `util/util/Intents.ts` | The contract builds a bot fixture (registered user promoted in SQL plus an `applications` row), asserts GUILD_CREATE members are self-only, presences/voice_states follow the intent bits, an unapproved privileged intent closes **4014**, a normal user is unaffected, and member/presence/voice dispatches reach an all-intents bot but not a GUILDS-only bot. Fixed `applicationFlags`: `flags` is an int column, so `is long` always missed and every bot looked unapproved (`GatewayEndpoints.cs`). |
| Compression / ETF | `gateway/events/{Connection,Message}.ts`, `util/Etf.ts` | Existing socket contract covers `json/zlib-stream`, `json/zstd-stream` and `etf` uncompressed; it now also asserts the decoded READY identity and guild equality. |
| Presence throttling | `opcodes/PresenceUpdate.ts:8-9,43-60` | Seven op-3 updates: exactly five immediate broadcasts in the 20s window, then one coalesced flush carrying the latest status. |
| Thread member lists | `util/ThreadSync.ts:11-63,65-119`, `LazyRequest.ts:500-501` | New `Gateway/GatewayThreads.cs`: `threads:true` sends THREAD_LIST_SYNC (once per socket+guild, parent VIEW, private-thread membership/MANAGE_THREADS), `thread_member_lists` sends THREAD_MEMBER_LIST_UPDATE (10 threads, 100 members, member + presence). Contract asserts both payloads. |
| Member-list lifecycle | `LazyRequest.ts:185-198,370-422,477-479` | Resume re-binds and resubscribes the lists (`Resume.ts:52-53`); a 60s cleanup timer drops idle states; the 5,000-member cap stays; a presence-only refresh reuses cached member rows and reloads on a members mark; a forced rebuild never reuses an in-flight stale build, and a newer staleness mark is not cleared by an older refresh. Resume contract asserts the subscription survives RESUME and delivers the disconnected change. |
| Op 15 | `util/Constants.ts:17` | Confirmed **no reference handler**: `opcodes/index.ts` maps no op 15 (`Lobby_Connect` is only the enum name). The native alias (LazyRequest body or `{channel_id,ranges}`) is harmless and documented `unverified:` at the handler. |
| 4011 / 4013 | `util/Constants.ts:45,47` | Neither close code is emitted anywhere in `src/gateway`: `Identify.ts:156` uses **4014** for a disallowed privileged intent and `Identify.ts:167-170` uses **4010** for invalid sharding. The contract asserts 4014 only. |
| Cross-host device locks | `GatewayDeviceLocks` / `sp_getapplock` | Delivery contract now runs two hosts on one disposable DB with two live sockets for the same device; closing one host's socket leaves the other's session online and responsive (9 checks total). |
| Private channel settings | `Identify.ts:799-802,843-845`; `User.ts:301-302`; `Member.ts:609-640,669-676`; `users/@me/guilds/#guild_id/settings.ts:7,22-27,41-60` | Migration `0068_private_channel_settings.sql` adds `users.private_channel_settings`; READY appends the private entry; GET/PATCH `@me`/`null` and the bulk route persist/merge it (defaults, per-channel override merge, version bump, USER_GUILD_SETTINGS_UPDATE). Contract asserts the PATCH/GET round-trip and the READY entry. |
| Member-list refresh after a rename | `LazyRequest.ts:185-198` | `GatewayMemberLists.Build` no longer clears staleness or returns a shared in-flight result for a forced rebuild; the contract renames to a same-prefix nick so the diff stays an UPDATE/INSERT at that member and all other op-14 assertions (DELETE, INSERT, INVALIDATE) still pass. |

## Blocked / still unverified

- `unverified:` RabbitMQ transport (`RabbitEventLink`, `LegacyRabbitEventLink`): no broker is available in this environment, so only the Unix transport is exercised. The Rabbit classes are real clients, not stubs; a broker-backed run is deployment-only.
- `unverified:` the 60s idle-list cleanup is implemented but has no external observable assertion (no test hook is exposed).


---

# Round 6 (gateway event coverage inventory)

Same owned files (`Spacebar.API/Gateway/**`, gateway contracts). Reference discord-oss `e9d908f3`
(`src/gateway/**`, `src/util/interfaces/Event.ts`, every `emitEvent`/`Send` dispatch site). No commits or pushes.

## Build

The main tree was being edited concurrently by other workers, so the first builds failed on
`Media/CdnAssetRoutes.cs` and `Accounts/WebAuthn/WebAuthnStore.cs` (both outside this ownership). To get a
deterministic build, `git archive HEAD` was extracted to a disposable directory, this round's four changed
files were copied over it, and that tree was built with an isolated artifacts path:

`dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\gateway-events-clean` -> **0 errors** (30 warnings).

The main tree later built **0 errors** with `--artifacts-path ...\artifacts\gateway-events`; its merged
`gateway_behavior_contract.py` run then hit a `500` on `PATCH /guilds/{id}/scheduled-events/{event_id}` inside
`ScheduledEventsEndpoints.Patch` (`SaveChangesAsync`), a file outside gateway ownership that is being edited by
another worker. The gateway counts below are from the clean HEAD + this round's changes tree.

## Contracts

| Contract | Result |
| --- | --- |
| `gateway_behavior_contract.py` | **PASS: 88** (Round 6 adds seven join-request dispatch checks) |
| `gateway_delivery_contract.py` | **PASS: 9 checks** |
| `gateway_resume_contract.py` | **PASS: 30 checks** |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** |
| `web_push_contract.py` | **PASS** (3 + 11 HTTP checks) |
| `route_coverage.py --strict --mounted` | **359/359** |
| `route_coverage.py --discord-oss` | **849/849** |

The delivery/resume/room/web-push contracts use `tempfile.mkdtemp`; LocalDB cannot create its `.mdf` in the
default 0700 directory on Windows, so they were run with a `sitecustomize.py` that grants the local Users group
access to the fresh temp directory (a harness ACL issue, not a gateway behavior change).

## Join-request dispatch: four-way split

`src/api/util/utility/joinRequests.ts emitJoinRequest(event, request, moderatorEvent = event)` sends two
independent dispatches: the applicant gets `{guild_id,status,request:<self view>}` under `event`, and every
moderator (KICK_MEMBERS) gets `{guild_id,status,request:<moderator view>}` under `moderatorEvent` once the
request is no longer `STARTED`. `submitJoinRequest` is the case where the names differ: the applicant's view is
`UPDATE` when the row already existed, while the moderators' first view is `CREATE` unless they had already seen a
`SUBMITTED` request. `JoinRequests.cs` now carries both names through `EmitJoinRequest`, and `AckByGuildUser`/
`StartJoinRequest` use the same envelope instead of a bare request row. `startJoinRequest`'s stale-request
`GUILD_JOIN_REQUEST_DELETE` is addressed to the guild (moderators), matching upstream, not to the applicant.

The contract asserts: `STARTED` is a self-only `CREATE`; submitting yields self `UPDATE` + moderator `CREATE`
and nothing to a plain member; approval yields `UPDATE` to both.

## Event inventory (upstream `EVENT` union, 117 names)

Status: `covered` = upstream emits it and native has an emitter/reference; `upstream-dead` = declared upstream but
never emitted. `Dispatch` means the shared gateway dispatch pipeline (bot intent filter in `GatewayIntents.cs`,
then recipient/audience rules in `GuildAudience.cs` / `ReplicationRouter.cs`) is the handler; individual
opcode handlers are noted in the earlier rounds.

| Event | Upstream source (first emit) | Native emitter (first reference) | Native subscriber/handler | Status |
| --- | --- | --- | --- | --- |
| `READY` | `src\gateway\listener\listener.ts` | `Spacebar.API\Gateway\Replication\ReplicationRouter.cs` | Dispatch | covered |
| `OAUTH2_TOKEN_CREATE` | `src\api\routes\oauth2\authorize.ts` | `Spacebar.API\Controllers\API\Applications\BotsAndAuthorization.cs` | Dispatch | covered |
| `OAUTH2_TOKEN_DELETE` | `src\api\routes\oauth2\tokens.ts` | `Spacebar.API\Controllers\API\Applications\OAuth2Routes.cs` | Dispatch | covered |
| `USER_APPLICATION_UPDATE` | `src\api\routes\oauth2\authorize.ts` | `Spacebar.API\Controllers\API\Applications\BotsAndAuthorization.cs` | Dispatch | covered |
| `USER_APPLICATION_REMOVE` | `src\api\routes\oauth2\tokens.ts` | `Spacebar.API\Controllers\API\Applications\OAuth2Routes.cs` | Dispatch | covered |
| `CHANNEL_CREATE` | `src\api\routes\admin\guilds\#guild_id\channels\index.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `CHANNEL_UPDATE` | `src\api\routes\admin\guilds\#guild_id\channels\#channel_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `CHANNEL_DELETE` | `src\api\routes\channels\#channel_id\index.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `CHANNEL_PINS_UPDATE` | `src\api\routes\channels\#channel_id\messages\pins\index.ts` | `Spacebar.API\Controllers\API\Chat\ReactionsAndPins.cs` | Dispatch | covered |
| `CHANNEL_RECIPIENT_ADD` | `src\api\routes\channels\#channel_id\recipients.ts` | `Spacebar.API\Controllers\API\Chat\DirectMessages.cs` | Dispatch | covered |
| `CHANNEL_RECIPIENT_REMOVE` | `src\api\util\utility\accountRemoval.ts` | `Spacebar.API\Controllers\API\Accounts\Lifecycle\AccountLifecycle.cs` | Dispatch | covered |
| `GUILD_CREATE` | `src\api\routes\guilds\#guild_id\members\#member_id\index.ts` | `Spacebar.API\Controllers\API\Applications\BotsAndAuthorization.cs` | Dispatch | covered |
| `GUILD_UPDATE` | `src\api\routes\guilds\#guild_id\index.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `GUILD_DELETE` | `src\api\routes\admin\guilds\#guild_id\index.ts` | `Spacebar.API\Controllers\Admin\AdminGuilds.cs` | Dispatch | covered |
| `GUILD_BAN_ADD` | `src\api\util\utility\bans.ts` | `Spacebar.API\Controllers\Admin\AdminGuilds.cs` | Dispatch | covered |
| `GUILD_BAN_REMOVE` | `src\api\routes\admin\guilds\#guild_id\bans\#user_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuilds.cs` | Dispatch | covered |
| `GUILD_PRUNE_UPDATE` | `src\api\routes\guilds\#guild_id\prune.ts` | `Spacebar.API\Controllers\API\Guilds\GuildMiscExtra.cs` | Dispatch | covered |
| `GUILD_BULK_BAN_UPDATE` | `src\api\routes\guilds\#guild_id\bulk-ban.ts` | `Spacebar.API\Controllers\API\Guilds\GuildMiscExtra.cs` | Dispatch | covered |
| `GUILD_EMOJIS_UPDATE` | `src\api\routes\admin\guilds\#guild_id\emojis\#emoji_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `GUILD_STICKERS_UPDATE` | `src\api\routes\admin\guilds\#guild_id\stickers\#sticker_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `GUILD_SOUNDBOARD_SOUND_CREATE` | `src\api\routes\guilds\#guild_id\soundboard-sounds.ts` | `Spacebar.API\Controllers\API\Community\GuildSoundboard.cs` | Dispatch | covered |
| `GUILD_SOUNDBOARD_SOUND_UPDATE` | `src\api\routes\admin\guilds\#guild_id\soundboard-sounds\#sound_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `GUILD_SOUNDBOARD_SOUND_DELETE` | `src\api\routes\admin\guilds\#guild_id\soundboard-sounds\#sound_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `GUILD_SOUNDBOARD_SOUNDS_UPDATE` | `(never emitted)` | `Spacebar.API\Gateway\GatewayIntents.cs` | Dispatch | upstream-dead |
| `SOUNDBOARD_SOUNDS` | `src\gateway\opcodes\RequestSoundboardSounds.ts` | `Spacebar.API\Gateway\Replication\ReplicationRouter.cs` | Dispatch | covered |
| `VOICE_CHANNEL_EFFECT_SEND` | `src\api\routes\channels\#channel_id\send-soundboard-sound.ts` | `Spacebar.API\Controllers\API\Community\GuildSoundboard.cs` | Dispatch | covered |
| `GUILD_ROOM_UPDATE` | `src\api\routes\guilds\#guild_id\rooms\#room_id\index.ts` | `Spacebar.API\Controllers\API\Guilds\GuildRooms.cs` | Dispatch | covered |
| `GUILD_ROOM_DISCONNECT` | `src\database\voice\VoiceChannels.ts` | `Spacebar.API\Controllers\API\Guilds\GuildRooms.cs` | Dispatch | covered |
| `GUILD_INTEGRATIONS_UPDATE` | `src\api\routes\applications\#application_id\index.ts` | `Spacebar.API\Controllers\API\Community\GuildIntegrationDirectory.cs` | Dispatch | covered |
| `GUILD_MEMBER_ADD` | `src\database\entities\Member.ts` | `Spacebar.API\Controllers\API\Applications\BotsAndAuthorization.cs` | Dispatch | covered |
| `GUILD_MEMBER_REMOVE` | `src\api\util\utility\bans.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `GUILD_MEMBER_UPDATE` | `src\api\routes\admin\guilds\#guild_id\members\#member_id.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `GUILD_MEMBER_SPEAKING` | `(never emitted)` | `(none)` | Dispatch | upstream-dead |
| `GUILD_MEMBERS_CHUNK` | `src\gateway\opcodes\RequestGuildMembers.ts` | `Spacebar.API\Gateway\GatewayMembers.cs` | Dispatch | covered |
| `GUILD_MEMBER_LIST_UPDATE` | `src\gateway\opcodes\LazyRequest.ts` | `Spacebar.API\Gateway\GatewayMemberLists.cs` | Dispatch | covered |
| `GUILD_ROLE_CREATE` | `src\api\routes\admin\guilds\#guild_id\roles\index.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `GUILD_ROLE_DELETE` | `src\api\routes\guilds\#guild_id\roles\#role_id\index.ts` | `Spacebar.API\Controllers\API\Guilds\GuildRoles.cs` | Dispatch | covered |
| `GUILD_ROLE_UPDATE` | `src\api\routes\admin\guilds\#guild_id\roles\#role_id.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `INVITE_CREATE` | `src\api\routes\admin\guilds\#guild_id\invites\index.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `INVITE_DELETE` | `src\api\routes\admin\guilds\#guild_id\invites\#code.ts` | `Spacebar.API\Controllers\Admin\AdminGuildResources.cs` | Dispatch | covered |
| `MESSAGE_CREATE` | `src\api\routes\channels\#channel_id\messages\#message_id\crosspost.ts` | `Spacebar.API\Controllers\Admin\OfficialCommunications.cs` | Dispatch | covered |
| `MESSAGE_UPDATE` | `src\api\routes\channels\#channel_id\messages\#message_id\crosspost.ts` | `Spacebar.API\Controllers\Admin\OfficialCommunications.cs` | Dispatch | covered |
| `MESSAGE_DELETE` | `src\api\routes\admin\reports\#report_id\index.ts` | `Spacebar.API\Controllers\Admin\OfficialCommunications.cs` | Dispatch | covered |
| `MESSAGE_DELETE_BULK` | `src\api\routes\channels\#channel_id\messages\bulk-delete.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `MESSAGE_POLL_VOTE_ADD` | `src\api\routes\channels\#channel_id\polls\#poll_id\answers\@me.ts` | `Spacebar.API\Controllers\API\Chat\Polls.cs` | Dispatch | covered |
| `MESSAGE_POLL_VOTE_REMOVE` | `src\api\routes\channels\#channel_id\polls\#poll_id\answers\@me.ts` | `Spacebar.API\Controllers\API\Chat\Polls.cs` | Dispatch | covered |
| `MESSAGE_REACTION_ADD` | `src\api\routes\channels\#channel_id\messages\#message_id\reactions.ts` | `Spacebar.API\Controllers\API\Chat\ReactionsAndPins.cs` | Dispatch | covered |
| `MESSAGE_REACTION_BULK_ADD` | `(never emitted)` | `(none)` | Dispatch | upstream-dead |
| `MESSAGE_REACTION_REMOVE` | `src\api\routes\channels\#channel_id\messages\#message_id\reactions.ts` | `Spacebar.API\Controllers\API\Chat\ReactionsAndPins.cs` | Dispatch | covered |
| `MESSAGE_REACTION_REMOVE_ALL` | `src\api\routes\channels\#channel_id\messages\#message_id\reactions.ts` | `Spacebar.API\Controllers\API\Chat\ReactionsAndPins.cs` | Dispatch | covered |
| `MESSAGE_REACTION_REMOVE_EMOJI` | `src\api\routes\channels\#channel_id\messages\#message_id\reactions.ts` | `Spacebar.API\Controllers\API\Chat\ReactionsAndPins.cs` | Dispatch | covered |
| `PRESENCE_UPDATE` | `src\api\routes\users\@me\relationships.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `TYPING_START` | `src\api\routes\channels\#channel_id\typing.ts` | `Spacebar.API\Controllers\API\Chat\MessageWrites.cs` | Dispatch | covered |
| `USER_UPDATE` | `src\api\routes\admin\announcements\official.ts` | `Spacebar.API\Controllers\Admin\AdminUserDirectory.cs` | Dispatch | covered |
| `USER_DELETE` | `src\api\util\utility\accountRemoval.ts` | `Spacebar.API\Controllers\API\Accounts\Lifecycle\AccountLifecycle.cs` | Dispatch | covered |
| `USER_CONNECTIONS_UPDATE` | `src\api\routes\connections\#connection_name\callback\index.ts` | `Spacebar.API\Controllers\API\Integrations\BlueskyLinking.cs` | Dispatch | covered |
| `USER_REQUIRED_ACTION_UPDATE` | `src\util\util\RequiredAction.ts` | `Spacebar.API\Gateway\EventProducers.cs` | Dispatch | covered |
| `USER_NOTE_UPDATE` | `src\api\routes\users\@me\notes.ts` | `Spacebar.API\Controllers\API\Accounts\UserEndpoints.cs` | Dispatch | covered |
| `NOTIFICATION_SETTINGS_UPDATE` | `src\api\routes\users\@me\notification-settings.ts` | `Spacebar.API\Controllers\API\Accounts\NotificationPrefs.cs` | Dispatch | covered |
| `SAVED_MESSAGE_CREATE` | `src\api\routes\users\@me\saved-messages\#channel_id\#message_id.ts` | `Spacebar.API\Controllers\API\Chat\SavedMessages.cs` | Dispatch | covered |
| `SAVED_MESSAGE_DELETE` | `src\api\routes\users\@me\saved-messages\#channel_id\#message_id.ts` | `Spacebar.API\Controllers\API\Chat\SavedMessages.cs` | Dispatch | covered |
| `WEBHOOKS_UPDATE` | `src\api\routes\channels\#channel_id\followers.ts` | `Spacebar.API\Controllers\API\Applications\Webhooks.cs` | Dispatch | covered |
| `INTERACTION_CREATE` | `src\api\routes\interactions\index.ts` | `Spacebar.API\Controllers\API\Applications\Interactions.cs` | Dispatch | covered |
| `INTERACTION_SUCCESS` | `src\api\routes\interactions\index.ts` | `Spacebar.API\Controllers\API\Applications\InteractionCallbacks.cs` | Dispatch | covered |
| `INTERACTION_FAILURE` | `src\api\util\handlers\Interaction.ts` | `Spacebar.API\Controllers\API\Applications\InteractionRegistry.cs` | Dispatch | covered |
| `INTERACTION_MODAL_CREATE` | `src\api\util\handlers\Interaction.ts` | `Spacebar.API\Controllers\API\Applications\InteractionCallbacks.cs` | Dispatch | covered |
| `EMBEDDED_ACTIVITY_UPDATE_V2` | `src\database\voice\ActivityInstances.ts` | `Spacebar.API\Controllers\API\Community\EmbeddedActivities.cs` | Dispatch | covered |
| `APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE` | `src\api\util\handlers\Interaction.ts` | `Spacebar.API\Controllers\API\Applications\InteractionCallbacks.cs` | Dispatch | covered |
| `GUILD_APPLICATION_COMMAND_INDEX_UPDATE` | `src\api\util\handlers\ApplicationCommands.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `APPLICATION_COMMAND_PERMISSIONS_UPDATE` | `src\api\util\handlers\ApplicationCommands.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `VOICE_STATE_UPDATE` | `src\database\voice\VoiceChannels.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `VOICE_SERVER_UPDATE` | `src\database\voice\VoiceChannels.ts` | `Spacebar.API\Gateway\GatewayVoice.cs` | Dispatch | covered |
| `STREAM_CREATE` | `src\gateway\opcodes\StreamCreate.ts` | `Spacebar.API\Gateway\GatewayVoice.cs` | Dispatch | covered |
| `STREAM_SERVER_UPDATE` | `src\gateway\opcodes\StreamCreate.ts` | `Spacebar.API\Gateway\GatewayVoice.cs` | Dispatch | covered |
| `STREAM_DELETE` | `src\database\voice\StreamPreviews.ts` | `Spacebar.API\Gateway\GatewayVoice.cs` | Dispatch | covered |
| `STREAM_UPDATE` | `src\database\voice\StreamPreviews.ts` | `Spacebar.API\Controllers\API\Chat\Calls.cs` | Dispatch | covered |
| `CALL_CREATE` | `src\database\voice\PrivateCalls.ts` | `Spacebar.API\Controllers\API\Chat\Calls.cs` | Dispatch | covered |
| `CALL_UPDATE` | `src\database\voice\PrivateCalls.ts` | `Spacebar.API\Controllers\API\Chat\Calls.cs` | Dispatch | covered |
| `CALL_DELETE` | `src\database\voice\PrivateCalls.ts` | `Spacebar.API\Gateway\EventProducers.cs` | Dispatch | covered |
| `VOICE_CHANNEL_STATUS_UPDATE` | `src\api\routes\channels\#channel_id\voice-status.ts` | `Spacebar.API\Controllers\API\Chat\Calls.cs` | Dispatch | covered |
| `VOICE_CHANNEL_START_TIME_UPDATE` | `src\database\voice\VoiceChannels.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `STAGE_INSTANCE_CREATE` | `src\database\voice\StageInstances.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `STAGE_INSTANCE_UPDATE` | `src\database\voice\StageInstances.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `STAGE_INSTANCE_DELETE` | `src\database\voice\StageInstances.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_CREATE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_UPDATE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_DELETE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_USER_ADD` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsEndpoints.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_USER_REMOVE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsUsers.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_EXCEPTION_CREATE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsExceptions.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_EXCEPTION_UPDATE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsExceptions.cs` | Dispatch | covered |
| `GUILD_SCHEDULED_EVENT_EXCEPTION_DELETE` | `src\api\routes\guilds\#guild_id\scheduled-events.ts` | `Spacebar.API\Controllers\API\Community\ScheduledEventsExceptions.cs` | Dispatch | covered |
| `APPLICATION_COMMAND_CREATE` | `src\gateway\listener\listener.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `APPLICATION_COMMAND_UPDATE` | `src\gateway\listener\listener.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `APPLICATION_COMMAND_DELETE` | `src\gateway\listener\listener.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `MESSAGE_ACK` | `src\api\routes\channels\#channel_id\messages\#message_id\ack.ts` | `Spacebar.API\Controllers\API\Chat\DirectMessages.cs` | Dispatch | covered |
| `RECENT_MENTION_DELETE` | `src\api\routes\users\@me\mentions.ts` | `Spacebar.API\Controllers\API\Accounts\MentionsInbox.cs` | Dispatch | covered |
| `RELATIONSHIP_ADD` | `src\api\routes\users\@me\relationships.ts` | `Spacebar.API\Controllers\API\Accounts\RelationshipEndpoints.cs` | Dispatch | covered |
| `RELATIONSHIP_REMOVE` | `src\api\routes\users\@me\relationships.ts` | `Spacebar.API\Controllers\API\Accounts\RelationshipEndpoints.cs` | Dispatch | covered |
| `RELATIONSHIP_UPDATE` | `src\api\routes\users\@me\relationships.ts` | `Spacebar.API\Controllers\API\Accounts\RelationshipEndpoints.cs` | Dispatch | covered |
| `SESSIONS_REPLACE` | `src\gateway\listener\listener.ts` | `Spacebar.API\Gateway\GatewayEndpoints.cs` | Dispatch | covered |
| `USER_SETTINGS_PROTO_UPDATE` | `src\api\routes\users\@me\settings-proto\2.ts` | `Spacebar.API\Controllers\API\Accounts\UserSettings.cs` | Dispatch | covered |
| `USER_GUILD_SETTINGS_UPDATE` | `src\database\entities\Member.ts` | `Spacebar.API\Controllers\API\Guilds\GuildClientRemainder.cs` | Dispatch | covered |
| `THREAD_CREATE` | `src\api\util\handlers\Thread.ts` | `Spacebar.API\Controllers\API\Community\Threads.cs` | Dispatch | covered |
| `THREAD_UPDATE` | `src\api\util\handlers\Thread.ts` | `Spacebar.API\Controllers\API\Chat\ThreadArchiver.cs` | Dispatch | covered |
| `THREAD_DELETE` | `src\api\routes\channels\#channel_id\index.ts` | `Spacebar.API\Admin\AdminMutations.cs` | Dispatch | covered |
| `THREAD_LIST_SYNC` | `src\gateway\util\ThreadSync.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `THREAD_MEMBER_UPDATE` | `src\api\routes\channels\#channel_id\thread-members.ts` | `Spacebar.API\Controllers\API\Community\ThreadsMembers.cs` | Dispatch | covered |
| `THREAD_MEMBERS_UPDATE` | `src\api\util\handlers\Thread.ts` | `Spacebar.API\Controllers\API\Chat\MessageWrites.cs` | Dispatch | covered |
| `AUTO_MODERATION_RULE_CREATE` | `src\api\routes\guilds\#guild_id\auto-moderation\rules.ts` | `Spacebar.API\Controllers\API\Community\Automod.cs` | Dispatch | covered |
| `AUTO_MODERATION_RULE_UPDATE` | `src\api\routes\guilds\#guild_id\auto-moderation\rules.ts` | `Spacebar.API\Controllers\API\Community\Automod.cs` | Dispatch | covered |
| `AUTO_MODERATION_RULE_DELETE` | `src\api\routes\guilds\#guild_id\auto-moderation\rules.ts` | `Spacebar.API\Controllers\API\Community\Automod.cs` | Dispatch | covered |
| `AUTO_MODERATION_ACTION_EXECUTION` | `src\api\util\utility\automod.ts` | `Spacebar.API\Controllers\API\Community\AutomodEnforcer.cs` | Dispatch | covered |
| `AUTO_MODERATION_MENTION_RAID_DETECTION` | `src\api\util\utility\safety.ts` | `Spacebar.API\Gateway\Replication\GuildAudience.cs` | Dispatch | covered |
| `GUILD_JOIN_REQUEST_CREATE` | `src\api\util\utility\joinRequests.ts` | `Spacebar.API\Controllers\API\Guilds\JoinRequests.cs` | Dispatch | covered |
| `GUILD_JOIN_REQUEST_UPDATE` | `src\api\util\utility\joinRequests.ts` | `Spacebar.API\Controllers\API\Guilds\JoinRequests.cs` | Dispatch | covered |
| `GUILD_JOIN_REQUEST_DELETE` | `src\api\util\utility\joinRequests.ts` | `Spacebar.API\Controllers\API\Guilds\JoinRequests.cs` | Dispatch | covered |
| `INVALIDATED` | `(custom, internal)` | `n/a` | n/a | upstream-dead: declared only; TODO in listener.ts |
| `RATELIMIT` | `(custom, IPC)` | `n/a` | n/a | internal IPC, never a client dispatch |
| `SB_GUILD_CACHE_INVALIDATE` | `(custom, IPC)` | `n/a` | n/a | internal guild-cache invalidation, never a client dispatch |
| `SB_SESSION_REMOVE / SB_SESSION_CLOSE` | `(custom)` | `PublishToSession` | SessionControl | covered (session-control op 9/op 7) |
| `E2EE_LINK_REQUEST / E2EE_LINK_RESPONSE` | `(dynamic, e2ee/link.ts)` | `E2eeEndpoints.cs:1031` | Dispatch | covered |
| `REMOTE_AUTH_PENDING_TICKET / PENDING_LOGIN / CANCEL` | `(dynamic, remote-auth)` | `RemoteAuth.cs` | separate /remote-auth socket | covered on its own endpoint, not gateway dispatch |
| `AUTHENTICATOR_CREATE / AUTHENTICATOR_DELETE` | `(dynamic, mfa.ts emitUserEvent)` | `(none)` | Dispatch | account-scope gap: only AUTHENTICATOR_UPDATE is emitted natively |

Custom/non-union events:

| Event | Upstream | Native | Status |
| --- | --- | --- | --- |
| `INVALIDATED` | declared in the custom event union; listener has a TODO and never emits it | n/a | upstream-dead |
| `RATELIMIT` | internal IPC used by the rate-limit middleware | n/a | internal, never a client dispatch |
| `SB_GUILD_CACHE_INVALIDATE` | internal IPC guild-cache invalidation | n/a | internal, never a client dispatch |
| `SB_SESSION_REMOVE` / `SB_SESSION_CLOSE` | native-to-socket session control | `PublishToSession` | covered (op 9 / op 7) |
| `E2EE_LINK_REQUEST` / `E2EE_LINK_RESPONSE` | dynamic in `users/@me/e2ee/link.ts` | `E2eeEndpoints.cs:1031` | covered |
| `REMOTE_AUTH_PENDING_TICKET` / `PENDING_LOGIN` / `CANCEL` | dynamic in `remote-auth/*` | `RemoteAuth.cs` | covered on the separate `/remote-auth` socket, not gateway dispatch |
| `AUTHENTICATOR_CREATE` / `AUTHENTICATOR_DELETE` | dynamic `emitUserEvent` calls in the MFA/WebAuthn routes | none (only `AUTHENTICATOR_UPDATE`) | **open**: account/MFA controllers are outside gateway ownership (register GW-17) |

**Upstream-dead** (in the union but never emitted by `e9d908f3`): `GUILD_SOUNDBOARD_SOUNDS_UPDATE`,
`GUILD_MEMBER_SPEAKING`, `MESSAGE_REACTION_BULK_ADD`. The soundboard opcode emits `SOUNDBOARD_SOUNDS` instead;
`GUILD_MEMBER_SPEAKING` and `MESSAGE_REACTION_BULK_ADD` exist only as enum/type members (the latter is a TODO comment).
No meowcord-only events were added.

## UDS fallback

`GatewayReplication.StartAsync` selects one transport explicitly: `local`/`process` (no transport),
`unix`, `native`, or `native-legacy`; an unknown value throws. There is **no silent fallback**: when `unix` is
configured and the OS lacks AF_UNIX, `GatewayReplication.cs:50` throws `PlatformNotSupportedException` instead of
quietly switching to local delivery or the native broker. The same applies to a missing/relative/non-existent
`EVENT_SOCKET_PATH` directory (throws) and to an invalid broker URL in native mode (throws).

## Remaining `unverified:`

- `unverified:` `AUTHENTICATOR_CREATE`/`AUTHENTICATOR_DELETE` (GW-17): emitted by upstream's MFA/WebAuthn routes, but those controllers are outside gateway ownership.
- `unverified:` merged-tree `gateway_behavior_contract.py`: blocked by the concurrent `ScheduledEventsEndpoints.Patch` 500 described above (the clean HEAD + gateway-changes tree passes 88).
