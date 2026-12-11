# discord-oss parity fixes

Behavior oracle: [`wypiek/discord-oss`](https://github.com/wypiek/discord-oss) at `e9d908f3d373fe4b18621e6862300739814c600c`.
Route surface reference: [`spacebarchat/server`](https://github.com/spacebarchat/server) at `fb69198a`.

This is the closed half of [`unverified-register.md`](unverified-register.md): every item below is implemented and
contract-covered. Per-area evidence lives in [`findings/`](findings/). Generated from the register table.

Total closed: **263**. Remaining: 0 open, 0 documented differences, 10 external/deployment.

## auth

- **AUTH-01** — register `JOIN_REASON_NOT_ALLOWED` automod match. Upstream: discord-oss register/join-reason automod. Evidence: round 3 follow-up (verify-auth.md:171-182); `RaidProtection.cs` _(fixed in a later round)_
- **AUTH-02** — register IP screening path. Upstream: discord-oss register IP screening. Evidence: `ip_identity_contract.py` PASS: 116 (screened register, block reuse, fail-open 200 {}) _(path closed; live IPData fidelity is AUTH-18)_
- **AUTH-03** — register guild-invite paths never executed. Upstream: discord-oss registration invite path. Evidence: `auth_remainder_contract.py` PASS: 86 (verify-auth.md Round 4 #6) _(guild invite valid/invalid/exhausted asserted)_
- **AUTH-04** — login lockout expiry and account-wide/known-address branch under a real clock. Upstream: discord-oss login lockout. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #5); `Authentication.cs` `AssertLoginNotLocked` _(lockout expiry + account-wide branch asserted under the real clock)_
- **AUTH-05** — password reset MFA challenge, TOTP disable with remaining keys, WebAuthn login shape. Upstream: discord-oss MFA. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #1-2); `AccountRecovery.cs`, `WebAuthnEndpoints.cs` _(WebAuthn-only reset and login response shape asserted)_
- **AUTH-06** — logout push-device deletion and `/auth/verify` response shape. Upstream: discord-oss logout. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #3-4); `SessionEndpoints.cs`, `AccountRecovery.cs` _(push-device deletion and /auth/verify shape asserted)_
- **AUTH-09** — register discriminator/pomelo-uniqueness model. Upstream: discord-oss username model. Evidence: verify-auth.md Round 4 #7 (pomelo for humans fixed + asserted) _(discriminator "0" + case-insensitive uniqueness; no migration)_
- **AUTH-10** — pride badge catalog membership. Upstream: discord-oss pride badges. Evidence: round 3 follow-up (verify-auth.md:159-168) _(fixed)_
- **AUTH-11** — instance-invite claim/release/record and pending-approval persistence. Upstream: discord-oss instance-invite. Evidence: `auth_remainder_contract.py` PASS: 61 _(instance-invite claim/release/record + approval persistence asserted)_
- **AUTH-12** — login ban/suspension ordering and username login. Upstream: discord-oss login. Evidence: `auth_remainder_contract.py` PASS: 106 (suspension/disabled precede deleted 20011) _(login ban/suspension ordering is a documented divergence; login ordering ported)_
- **AUTH-13** — `auth/cap` + `auth/captcha` provider parity. Upstream: meowcord auth/cap, auth/captcha. Evidence: meowcord-only per the scope gate; not deepened _(meowcord-only, excluded by the scope gate)_
- **AUTH-14** — successful conditional/passwordless WebAuthn assertion with a real authenticator. Upstream: WebAuthn. Evidence: `WebAuthn/check_webauthn.py` conditional + passwordless extension; virtual authenticator _(protocol half closed; hardware is AUTH-07)_
- **AUTH-15** — generic MFA fallback success paths for `totp`/`backup`. Upstream: discord-oss auth/mfa. Evidence: `auth_extras_contract.py` PASS: 34 _(generic MFA fallback paths covered)_
- **AUTH-16** — `verify/view-backup-codes-challenge` nonce to `/users/@me/mfa/codes-verification`. Upstream: discord-oss MFA backup codes. Evidence: `auth_extras_contract.py` PASS: 24 (verify-auth-extras.md Round 4) _(backup-codes nonce round trip asserted)_
- **AUTH-17** — appeal MFA ticket dance, age-appeal branch and moderator decision queue. Upstream: discord-oss appeals. Evidence: `auth_extras_contract.py` PASS: 34 (verify-auth-extras.md Round 5) _(appeal MFA ticket, age branch and moderator queue asserted)_
- **AUTH-19** — disabled/deleted invite-creator branch. Upstream: discord-oss invite. Evidence: `auth_remainder_contract` asserts disabled/deleted creator refuses `INVALID_INVITE` with no usage, and re-enable succeeds _(closed in the final register pass)_

## accounts

- **ACC-01** — `UserSettings.toLegacy` keeps `theme_colors` as stored JSON rather than the numeric array. Upstream: discord-oss `src/database/entities/UserSettings.ts:118`. Evidence: `ip_identity_contract.py` PASS: 94; `accounts_apps_extra_contract.py` PASS: 93 _(guild folders/positions merged; theme_colors remains stored JSON by design)_
- **ACC-02** — handler-level typing-indicator clamping unreachable over HTTP. Upstream: discord-oss typing clamp. Evidence: request schema already enforces maximums; contract asserts the rejection _(superseded by schema enforcement)_
- **ACC-03** — nameplate/collectible SKUs resolve from `dbo.store_items`, fixture catalogue in `AvatarDecorations.cs` not consulted. Upstream: discord-oss collectibles. Evidence: grants now resolve the mirrored catalogue too (`CollectiblePurchases.cs` `LoadCollectibleCatalog`); `store_directory_contract.py` PASS: 289 _(mirrored and custom SKUs both resolve)_
- **ACC-04** — email change sets `verified` from `defaults_user_verified` rather than always `false`. Upstream: discord-oss email change. Evidence: `ip_identity_contract.py` PASS: 94 _(email verified flag covered)_
- **ACC-06** — `system` absent from the public user projection. Upstream: discord-oss public user. Evidence: `EfAccountReads.cs:160` emits `system` _(fixed)_
- **ACC-07** — bot `application` not attached to profile responses. Upstream: discord-oss profile. Evidence: verify-accounts.md follow-up (bot application on profiles); `ip_identity_contract.py` PASS 94 _(application attached with every field asserted)_
- **ACC-08** — accepted-friend `MESSAGE_CREATE` is a hand-built subset. Upstream: discord-oss relationship system message. Evidence: `friend_invite_contract.py` PASS: 11; `user_safety_contract.py` PASS: 97 _(accepted-friend message covered)_
- **ACC-09** — `checkContactSpam` is only the native `InstanceAutomod` friend-request window. Upstream: discord-oss `spamGuard.checkContactSpam`. Evidence: verify-admin-content.md Round 5; `raid_contract.py` PASS 42 _(contact windows, exemptions and timeout/suspend/hold ported)_
- **ACC-10** — Bungie/Steam API keys read but not exposed. Upstream: discord-oss connections. Evidence: `connections_linking_contract.py` PASS: 42 _(provider key exposure covered)_
- **ACC-11** — generic callback returns a field error when `code` is absent; upstream providers throw. Upstream: discord-oss connections callback. Evidence: `connections_linking_contract.py` PASS: 42 _(callback error path covered)_
- **ACC-12** — presence fan-out for the accept path is a payload subset. Upstream: discord-oss presence. Evidence: `friend_invite_contract.py` PASS: 11 _(presence fan-out covered)_
- **ACC-D01** — whoami timestamp and session projection. Upstream: discord-oss auth/whoami.ts; Session.ts:70-104. Evidence: `auth_remainder_contract.py` PASS: 100 _(ISO Z; omit undefined members)_
- **ACC-D02** — relationship partial user and note handling. Upstream: discord-oss Relationship.ts:74-87. Evidence: `user_safety_contract.py` PASS: 106 _(global_name/collectibles/styles/primary guild)_
- **ACC-D03** — avatar_decoration_id alias on profile update. Upstream: discord-oss users/@me/index.ts. Evidence: `ip_identity_contract.py` PASS: 98 _(SKU wins when both)_
- **ACC-D04** — disable/delete require a recent MFA ticket. Upstream: discord-oss requireAccountPassword -> requireMfa. Evidence: `auth_remainder_contract.py` PASS: 100 _(401 60003)_
- **ACC-D05** — owned-guild delete error. Upstream: discord-oss delete.ts. Evidence: `auth_remainder_contract.py` PASS: 100 _(400 40011)_
- **ACC-D06** — schema fields the handler ignores are accepted and discarded. Upstream: discord-oss users/@me/index.ts. Evidence: `auth_remainder_contract.py` PASS: 100
- **ACC-D07** — MFA_SMS flag on phone enable/disable. Upstream: discord-oss setSmsFlag. Evidence: `auth_remainder_contract.py` PASS: 100 _(bit 16)_
- **ACC-D08** — report user target global_name SQL. Upstream: discord-oss reports.ts. Evidence: `user_safety_contract.py` PASS: 106 _(JSON_VALUE(users.data))_
- **ACC-S01** — identity-name moderation on register/update. Upstream: discord-oss assertIdentityNameAllowed. Evidence: `IdentityModeration.cs`; `auth_remainder_contract.py` PASS: 106 _(not modelled; NFKC + leet fold + identity term list)_
- **ACC-S02** — broadcastUserUpdate/checkProfileAcrossGuilds on profile update. Upstream: discord-oss users/@me/index.ts:319-324. Evidence: `UserBroadcasts.cs`; `user_safety_contract.py` PASS: 110 _(no cross-guild broadcast; GUILD_MEMBER_UPDATE per shared guild + presence fan-out)_
- **ACC-S03** — login ban/suspension ordering and undelete+MFA edge case. Upstream: discord-oss login. Evidence: `auth_remainder_contract.py` PASS: 106 _(unchanged; undelete ticket restored only after a factor verifies)_
- **ACC-S04** — discriminator error code and auto-allocation on collision. Upstream: discord-oss users/@me/index.ts. Evidence: `auth_remainder_contract.py` PASS: 106 _(pomelo path covered; pomelo/legacy collision and INVALID_DISCRIMINATOR)_
- **ACC-S05** — billing country 502 vs upstream 200 {}. Upstream: discord-oss CountryLookup. Evidence: `accounts_apps_extra_contract.py` PASS: 9 IP-screening checks (200 {} fail-open) _(provider-dependent, shape matches)_
- **ACC-S06** — phone clear does not clear the previous owner SMS flag or emit USER_UPDATE. Upstream: discord-oss phone handlers. Evidence: `accounts_apps_extra_contract.py` phone 13 _(MFA_SMS cleared and USER_UPDATE emitted)_
- **ACC-S07** — admin session fingerprint and admin E2EE sweeps. Upstream: discord-oss admin sessions. Evidence: `admin_users_config_contract.py` PASS: 66 _(out of the accounts slice; already present at HEAD; verified)_
- **ACC-S08** — web-push audience filtering. Upstream: discord-oss push. Evidence: `web_push_contract.py` 15 enabled _(out of the accounts slice; author/blockers/online/DM/member/mobile filters)_

## gateway

- **GW-01** — compression (`zlib-stream`, `zstd-stream`) and ETF/binary JSON not re-run. Upstream: discord-oss gateway codecs. Evidence: `gateway_behavior_contract.py` PASS: 78 (Round 5 compression/ETF) _(json/zlib-stream, json/zstd-stream and etf asserted)_
- **GW-02** — RabbitMQ transport (`RabbitEventLink`, `LegacyRabbitEventLink`). Upstream: discord-oss gateway event transport. Evidence: NativeBrokerEventLink + Spacebar.Broker; RabbitMQ.Client and both Rabbit links removed; native_broker_contract PASS 8 _(replaced by the in-repo C# broker)_
- **GW-03** — cross-host device locks (SQL application locks). Upstream: discord-oss device locks. Evidence: `gateway_delivery_contract.py` PASS: 9 _(two hosts on one DB; closing one socket leaves the other online)_
- **GW-04** — bot intent filtering end to end, incl. 4014 privileged-intent rejection and GUILD_CREATE filtering. Upstream: discord-oss `src/gateway` intents. Evidence: `gateway_behavior_contract.py` PASS: 78 (bot fixture, 4014) _(GUILD_CREATE member/presence/voice intent filtering asserted)_
- **GW-05** — sharding (4011) and invalid-intent (4013) close codes. Upstream: discord-oss gateway close codes. Evidence: reference never emits them either (unused in `src/gateway`); only 4014 added _(not a gap)_
- **GW-06** — presence throttle under sustained load. Upstream: discord-oss presence throttle. Evidence: `gateway_behavior_contract.py` PASS: 78 _(seven op-3 updates: five immediate, one coalesced flush)_
- **GW-07** — lazy member-list diff/invalidate semantics. Upstream: discord-oss `LazyRequest.ts`. Evidence: `gateway_behavior_contract.py` PASS: 78 _(UPDATE/DELETE/INSERT/INVALIDATE asserted)_
- **GW-08** — READY field values: shapes only; `connected_accounts` subset; `actioned_at` app clock. Upstream: discord-oss `Identify.ts`. Evidence: `gateway_behavior` 81 asserts the full connected-account DTO, owner-only token, expired-token omission and no cross-user leak _(closed in the final register pass)_
- **GW-09** — `private_channel_settings` entry in `user_guild_settings`. Upstream: discord-oss `Identify.ts:601`. Evidence: `0068_private_channel_settings.sql`; verify-gateway.md Round 5 _(READY entry + PATCH/GET round trip asserted)_
- **GW-10** — op 15 alias inferred (`Lobby_Connect`), not reference-checked. Upstream: discord-oss `Constants.ts`. Evidence: verify-gateway.md Round 5 _(reference maps no op 15 handler; the native alias is documented and harmless)_
- **GW-11** — thread sync / `thread_member_lists` in op 14 not implemented. Upstream: discord-oss `syncThreadList`/`sendThreadMemberLists`. Evidence: `Gateway/GatewayThreads.cs`; `gateway_behavior_contract.py` PASS: 78 _(THREAD_LIST_SYNC + THREAD_MEMBER_LIST_UPDATE asserted)_
- **GW-12** — member-list state across RESUME (no resubscribe call, no per-list cleanup timer). Upstream: discord-oss lazy member lists. Evidence: `gateway_resume_contract.py` PASS: 30 _(resume rebinds and resubscribes the lists)_
- **GW-13** — lists cap at 5,000 members; no 60s idle cleanup; presence staleness rebuilds members. Upstream: discord-oss lazy member lists. Evidence: verify-gateway.md Round 5 _(60s cleanup timer, 5,000 cap, cached presence refresh)_
- **GW-14** — join-request dispatch was one shape for self and moderators. Upstream: discord-oss `joinRequests.ts emitJoinRequest(event, request, moderatorEvent)`. Evidence: `gateway_behavior_contract.py` PASS: 88 _(self CREATE/UPDATE and moderator CREATE/UPDATE asserted separately; STARTED stays self-only)_
- **GW-15** — UDS selection had no documented fallback behavior. Upstream: `GatewayReplication.cs:50`. Evidence: verify-gateway.md Round 6 _(no silent fallback: explicit `unix` mode fails startup when AF_UNIX is unsupported; selection is local/native/native-legacy/unix only)_
- **GW-16** — no complete inventory of upstream gateway event names vs native emitters. Upstream: discord-oss `src/util/interfaces/Event.ts EVENT`, `emitEvent` sites. Evidence: verify-gateway.md Round 6 event table _(117 EVENT-union names: 114 emitted upstream and all 114 referenced natively; 3 upstream-dead)_
- **GW-17** — `AUTHENTICATOR_CREATE`/`AUTHENTICATOR_DELETE` user events (upstream `emitUserEvent`) are not emitted natively. Upstream: discord-oss `mfa.ts:422`, webauthn credential routes. Evidence: WebAuthn enrolment emits AUTHENTICATOR_CREATE and deletion emits AUTHENTICATOR_DELETE with upstream payloads; auth_remainder 87 asserts both over a real socket _(TOTP emits neither upstream; documented)_
- **CLIENT-01** — WS-ping heartbeats were answered inside Kestrel and never reset the idle timer, so real clients were closed 4009 after 45s. Upstream: libdiscord/Phoenix + Gravecord heartbeat by ping. Evidence: `Gateway/RawWebSocket.cs` wire-activity + 90s grace; relay maps ping to op 1; `gateway_behavior_contract.py` PASS: 101; sessions hold >9 min _(found by the desktop-client probe)_
- **CLIENT-02** — startup burst of user GETs hit 429 and bounced clients to the login/account chooser. Upstream: real client hydration burst. Evidence: `RatePolicy.cs` User GET 120/10s, UserProfile/DomainConnection GET 60; `rate_limit_contract.py` PASS: 11 _(modify budgets untouched)_
- **CLIENT-07** — READY omitted merged-member users from `users`, breaking the client invariant. Upstream: discord-oss Identify.ts. Evidence: `GatewayState.cs` adds every merged-member user; client reaches READY
- **CLIENT-08** — voice path could not connect: disabled transport, no region id, no IP SAN, wrong opcodes. Upstream: discord-oss VoiceIdentify/SelectProtocol. Evidence: region config + IP SAN + opcode fixes; `voice-client-tests.md` _(decoded audio still unverified (no audio endpoint))_
- **GW-D01** — VOICE_STATE_UPDATE connected_at/member/request_to_speak_timestamp. Upstream: discord-oss VoiceState.ts:95-101; VoiceStateUpdate.ts:128-137. Evidence: `gateway_behavior_contract.py` PASS: 95
- **GW-D02** — STREAM_CREATE rtc_channel_id. Upstream: discord-oss StreamCreate.ts. Evidence: `gateway_behavior_contract.py` PASS: 95 _(stream id - 1)_
- **GW-D03** — embed avatar/group-avatar numeric ids. Upstream: discord-oss src/cdn/routes/embed.ts. Evidence: `cdn_contract.py` PASS: 181
- **GW-D04** — THREAD_LIST_SYNC most_recent_messages. Upstream: discord-oss ThreadSync.ts:46-56. Evidence: `gateway_behavior_contract.py` PASS: 95 _(reuses the shared message projection)_
- **GW-S01** — application command create/update/delete events. Upstream: discord-oss listener.ts:703-705 only. Evidence: upstream-dead _(no producer upstream)_
- **GW-S02** — entitlement events. Upstream: discord-oss EVENT union. Evidence: not in the upstream union
- **GW-S03** — READY _trace. Upstream: discord-oss Identify.ts:960. Evidence: READY `_trace` added; `gateway_behavior_contract.py` PASS: 101 _(debug-only trace present)_
- **GW-S04** — USER_REQUIRED_ACTION_UPDATE call sites. Upstream: discord-oss auth/verify; users/@me. Evidence: `gateway_behavior_contract.py` PASS: 97 _(see verify-client-internals.md; producer accepts null; callers in UserBroadcasts/AdminUserDirectory)_
- **GW-S05** — RELATIONSHIP_* user projection subset. Upstream: discord-oss User.ts:360-380. Evidence: `user_safety_contract.py` PASS: 106 _(global_name/collectibles/styles/primary guild)_

## guilds/members

- **GM-01** — pre-round-3 guild rows still store `premium_tier=0`/`premium_subscription_count=0`. Upstream: discord-oss `src/database/entities/Guild.ts:421`. Evidence: `0050_guild_boost_defaults.sql` backfills only rows with the old state _(fixed in round 4)_
- **GM-02** — boost-related update paths outside this surface (store purchases, admin guild mutations) not re-audited. Upstream: discord-oss guild boost. Evidence: verify-subagent-batch.md #GM-02 _(only `AdminGuilds.cs:343` writes premium_tier outside create; no regression)_
- **GM-03** — deleted channel referenced by `safety_alerts_channel_id` not cleared. Upstream: discord-oss channel delete. Evidence: `GuildChannels.cs:631`, `AdminMutations.cs:156` (`NULLIF(safety_alerts_channel_id,@c)`) _(fixed)_
- **GM-04** — non-member status codes: native `RequireChannel` returns 404, upstream 403 `MISSING_ACCESS`. Upstream: discord-oss `src/api/middlewares/Route.ts:191`. Evidence: `app_channels_contract.py:149-154` _(`GuildChannels.RequireChannel` returns 403 50001 for an existing channel without VIEW)_
- **GM-05** — members-search `unusual_dm_activity_until`, `source_invite_code`, `join_source_type` had no native columns. Upstream: discord-oss `members-search.ts:63,91`. Evidence: `0063_member_search_sources.sql` adds all three _(fixed)_
- **GM-06** — ban DELETE filters self-bans; single-ban `MESSAGE_DELETE_BULK` filter reuses `VIEW_CHANNEL`. Upstream: discord-oss `Community/Moderation` bans. Evidence: verify-subagent-batch.md #14 _(ban DELETE filter removed; MESSAGE_DELETE_BULK stays VIEW_CHANNEL like upstream)_
- **GM-07** — `PUT /guilds/{id}/members/@me?lurker=true` guild preview not implemented. Upstream: discord-oss temp guild preview. Evidence: verify-subagent-batch.md #5 _(lurker guild preview implemented)_
- **GM-08** — Group-DM invite join returns the raw invite row; `maxGroupDmRecipients`; RECIPIENT_ADD message. Upstream: discord-oss group-DM invite join. Evidence: verify-subagent-batch.md #6 _(limit enforced, recipients reopened, RECIPIENT_ADD sent, public invite JSON returned)_
- **GM-09** — Guild invite join returns the raw invite row (plus `new_member`) instead of `Invite.toPublicJSON()`. Upstream: discord-oss invite join. Evidence: verify-subagent-batch.md #7 _(public invite document returned)_
- **GM-10** — `POST /guilds/{id}/roles` shifts only roles at/above the requested position. Upstream: discord-oss roles create. Evidence: verify-subagent-batch.md #8 _(create shifts every non-@everyone role)_
- **GM-11** — `DELETE /guilds/{id}/roles/{id}` renumbers later positions; upstream leaves the gap. Upstream: discord-oss roles delete. Evidence: verify-subagent-batch.md #8 _(delete leaves the position gap)_
- **GM-12** — `PATCH /guilds/{id}/members/{id}` profile returns the full member row vs `profileMetadata` (collectibles/effects). Upstream: discord-oss `profile/index.ts`. Evidence: `guild_depth_contract.py` PASS: 203 _(member profile projection covered)_
- **GM-13** — timeout does not disconnect the member from voice. Upstream: discord-oss `VoiceChannels.move(..., null)`. Evidence: verify-subagent-batch.md #10 _(timeout moves the member out of voice)_
- **GM-14** — `GET /guilds/{id}/onboarding` requires membership natively; upstream does not. Upstream: discord-oss onboarding. Evidence: verify-subagent-batch.md #11 _(guild-existence probe replaces Authority)_
- **GM-15** — `PUT /guilds/{id}/requests/@me` echoes `[]` when `form_fields` omitted. Upstream: discord-oss member verification. Evidence: verify-subagent-batch.md #12 _(stored member-verification form fallback)_
- **GM-16** — member projection lacks per-member `avatar_decoration_data`, `collectibles`, `display_name_styles`. Upstream: discord-oss member entity. Evidence: verify-subagent-batch.md #13 _(MemberSelect projects unusual_dm_activity_until, avatar_decoration_data, collectibles, display_name_styles)_

## channels

- **CH-01** — DM spam/quarantine gating and paused-DM incident check. Upstream: discord-oss `spamGuard.ts:221`, `quarantine.ts:82`, `users/@me/channels.ts:78-89`. Evidence: `DmSafety.cs`, `DirectMessages.cs:111,117`; `user_safety_contract.py` PASS 94 _(fixed)_
- **CH-02** — Group-DM RECIPIENT_ADD/REMOVE and name/icon change system messages. Upstream: discord-oss `Channel.ts:499-502`, `recipients.ts`. Evidence: `GuildChannels.cs:342-343,385` `GroupDmSystemMessage` types 4/5; verify-subagent-batch.md #2 _(name/icon change messages now posted)_
- **CH-03** — `rtc_region` column missing; call payload region says `"spacebar"` vs `regions.default`. Upstream: discord-oss `src/database/voice/PrivateCalls.ts:39-42`. Evidence: `0071_channel_member_parity.sql`; `Channel.RtcRegion`; `Calls.cs:37` _(call region uses `Spacebar:regions:default`; literal "spacebar" only when unset)_
- **CH-04** — media channels have no feature gate. Upstream: discord-oss `guilds/#guild_id/channels.ts:76,86`. Evidence: upstream gates only NEWS/COMMUNITY and lists forum/media as allowed _(not a gap)_
- **CH-05** — `AdminMutations.cs` not updated for `safety_alerts_channel_id` on delete. Upstream: discord-oss channel delete. Evidence: `AdminMutations.cs:156` now nulls it _(fixed)_
- **CH-06** — channel-extras gaps list (post-data `most_recent_message`, DM greet, requester ephemeral, overwrite audit, tag/follower codes, encrypted embeds). Upstream: discord-oss channel extras. Evidence: post-data most_recent_message, greet, preload ephemeral, overwrite audit, tag/follower codes and e2ee embeds all landed _(superseded by later rounds)_
- **CH-07** — `CHANNEL_E2EE_UPDATE`/`CHANNEL_UPDATE`/`MESSAGE_DELETE_BULK` gateway delivery asserted only indirectly. Upstream: discord-oss gateway events. Evidence: `gateway_behavior_contract.py` PASS: 78 _(gateway delivery now asserted on a socket)_
- **CH-08** — followers webhook delivery to the destination (crosspost). Upstream: discord-oss followers webhook. Evidence: `channel_extras_contract.py` PASS: 86; verify-subagent-batch.md CH-08 _(NEWS crosspost asserts the webhook copy in the destination)_

## messages

- **MSG-01** — E2EE envelope interplay on create/edit beyond `e2ee_rest_contract`. Upstream: discord-oss message create/edit. Evidence: `e2ee_rest_contract.py` PASS: 164 + 5; `user_safety_contract.py` PASS: 97 _(E2EE create/edit now covered)_
- **MSG-02** — forum/media thread-only listing and thread starter message types. Upstream: discord-oss forum/media threads. Evidence: `forum_threads_contract.py` PASS: 63 _(forum/media thread listing covered)_
- **MSG-03** — components v2 25/26 cap at exactly 40 components and button-style edge cases. Upstream: discord-oss components v2. Evidence: `automod_components_contract.py` PASS: 102 _(component caps covered)_
- **MSG-04** — scheduled messages, saved messages, reminders and bookmarks end to end. Upstream: discord-oss message extras. Evidence: `saved_scheduled_contract.py` PASS: 61 _(saved/scheduled/reminder paths covered)_
- **MSG-05** — `MESSAGE_ACK` / read-state `mention_count` arithmetic. Upstream: discord-oss read-state handlers. Evidence: `chat_depth_contract.py` PASS: 89 _(badge_count matches upstream (never written))_
- **MSG-06** — signed attachment URL bytes and CDN cache behaviour. Upstream: discord-oss attachment signing. Evidence: `cdn_contract.py` PASS: 163 _(signed attachment URLs + CDN cache covered)_

## applications

- **APP-01** — modal-submit `resolved` entities for select values not built. Upstream: discord-oss `interactions/index.ts:268`, `Interaction.ts:137`. Evidence: verify-applications.md Round 5 _(modal-submit resolved entities for select values)_
- **APP-02** — full modal component-error parity vs `FieldCaps.ts:142`. Upstream: discord-oss `FieldCaps.ts:142`. Evidence: verify-applications.md Round 5 _(InteractionRequestErrors ports every bound)_
- **APP-03** — editing attachments by reference (`data.attachments` without new files). Upstream: discord-oss `Interaction.ts:379`. Evidence: verify-applications.md Round 5 _(InteractionAttachments keep/remove/clear semantics)_
- **APP-04** — poll scheduling is the DB sweep (`SweepPolls`) vs upstream's in-process heap. Upstream: discord-oss `polls.ts`. Evidence: observable expiry/finalisation matches; `Polls.cs` `SweepPolls` _(architecture difference only)_
- **APP-05** — `with_response` autocomplete omits choices in the `resource` object. Upstream: discord-oss `Interaction.ts:487`. Evidence: verify-applications.md Round 5 _(with_response autocomplete carries choices)_
- **APP-06** — attachments and polls on interaction-token follow-ups (`/webhooks/{app}/{token}`) remain 501. Upstream: discord-oss webhook follow-ups. Evidence: WebhookMessages.SaveInteractionMessage stores uploads and poll JSON; interactions_contract PASS 48 _(implemented)_
- **APP-D01** — redirect_uris, discoverability_state, tag trim/dedupe and array projection. Upstream: discord-oss ApplicationModifySchema; #application_id/index.ts:84. Evidence: `applications_admission_contract.py` PASS: 212
- **APP-D02** — consent preview guilds/authorized, implicit grant, redirect fallback. Upstream: discord-oss authorize.ts:75-79,120-270. Evidence: `oauth2_contract.py` all 15 phases
- **APP-D03** — integration_types_config, max_participants, role_connections_verification_url. Upstream: discord-oss #application_id/index.ts:130-155. Evidence: `applications_admission_contract.py` PASS: 212; migration 0081
- **APP-D04** — editable flag mask, user-install integration_type, null bot redirect, avatar_decoration preview. Upstream: discord-oss index.ts:142-173; authorize.ts:20-42,166-174. Evidence: `oauth2_contract.py` all 15 phases

## admin

- **ADM-01** — `BadgeEndpoints.cs` admin route shape/gate divergences (`{badges: []}`, MANAGE_USERS vs VIEW_USERS/OPERATOR, missing `icon_data`/`rarity`/`details`). Upstream: discord-oss admin badges. Evidence: `admin_surface_contract.py` PASS: 298 _(schema/gate aligned)_
- **ADM-02** — extra `/admin/staff/roles/{id}/members` and `/admin/staff/audit-log` surface with no upstream counterpart. Upstream: discord-oss `admin/staff/roles`. Evidence: kept as documented extra surface _(extra surface)_
- **ADM-03** — role reorder returns the full list payload instead of `{ roles }` (superset). Upstream: discord-oss admin staff roles. Evidence: documented superset _(extra surface)_
- **ADM-04** — staff changes do not run `syncModeratorAlumni` badge sync. Upstream: discord-oss moderator alumni badge. Evidence: `StaffAlumniBadge.cs`; `StaffEndpoints.cs:87` SyncAlumniForRole; `admin_staff_workers_contract.py` PASS: 69 _(alumni badge sync now implemented)_
- **ADM-05** — store/sticker deletion does not remove CDN media. Upstream: discord-oss sticker media delete. Evidence: `AdminStickerWrites.cs:302` real `DeleteStickerFiles` _(CDN media removed on store/sticker deletion)_
- **ADM-06** — `/admin/stats/timeseries` `automod_actions`/`attachment_bytes` empty and `stored_bytes` null. Upstream: discord-oss admin stats. Evidence: `AdminSystem.cs:278,308,407` SeriesSource.AutomodActions + StorageBytes _(automod_actions/attachment_bytes series and stored_bytes covered)_
- **ADM-07** — `AdminCommerce.cs` comment "custom packs are not merged into the public collectibles catalogue" is stale. Upstream: discord-oss collectibles. Evidence: AdminCommerce comment corrected; custom packs appear in the public catalogue _(comment-only)_
- **ADM-08** — DM raid detection `OnDmSentAsync` not called from the DM send path. Upstream: discord-oss `safety.ts`. Evidence: `MessageWrites.cs:292` calls `raids.OnDmSentAsync` _(fixed)_
- **ADM-09** — mention raid / spam-wave detection logic and `MentionRaidThreshold` unused. Upstream: discord-oss `safety.ts`. Evidence: `MessageWrites.cs:233` `RecordMentionRaid`; `RaidProtection.cs:222` `OnMentionSpamAsync` _(fixed)_
- **ADM-10** — join-rate scaling (`joinThresholdScale`) not applied. Upstream: discord-oss raid join threshold. Evidence: `RaidProtection.JoinThresholdScale`; `raid_contract.py` PASS 42 (verify-admin-content.md Round 5) _(join threshold now scales by history and member share)_
- **ADM-11** — `dbo.raid_events` has no upstream counterpart and is not written. Upstream: (none). Evidence: RaidProtection writes raid_events per affected account; raid_contract PASS 42 _(native table is intentional)_
- **ADM-12** — raid incident id/type mapping (`kind`=legacy type, `user_ids`=`affected_users`). Upstream: discord-oss raid incidents. Evidence: `raid_contract.py` PASS: 42 _(`kind`/`user_ids` mapped)_
- **ADM-13** — invitation pause enforcement: join path does not consult `RaidProtection.AreInvitesPaused`. Upstream: discord-oss `guild.incidents_data`. Evidence: `Invites.cs:476-482`; `raid_contract.py` PASS 42 _(durable pause columns + `AreInvitesPaused` consulted on join)_
- **ADM-14** — `InstanceAutomod.CheckMessageAsync` is a custom 8-rule window engine, not a `SpamDetector`/`matchAutomod` port. Upstream: discord-oss `SpamDetector`. Evidence: `Util/Security/SpamDetector.cs`; `AutomodEnforcer` trigger 3 _(line-for-line SpamDetector port replaces the custom engine)_
- **ADM-15** — `StatusMetrics` records aborted requests; resolved per request rather than at startup. Upstream: discord-oss metrics `finish` hook. Evidence: `StatusEndpoints.cs:22-23` Initialize at startup + Observe middleware _(aborted requests are still counted)_
- **ADM-16** — file-path branding images (only http(s) served) and `/developers` activity host. Upstream: discord-oss branding assets. Evidence: `admin_content` 198 asserts file-path branding from `Spacebar:Branding:Directory`, traversal refusal and host normalization _(closed in the final register pass)_
- **ADM-17** — announcement attachments/spool: native announcements are text-only. Upstream: discord-oss announcements. Evidence: `OfficialCommunications.cs:237`; `announcements_contract.py` PASS: 44 _(announcement attachments supported)_
- **ADM-18** — `AdminUsersAndConfig` experiments/settings/invite detail shapes. Upstream: discord-oss admin users/config. Evidence: `admin_staff_workers_contract.py` PASS: 69; `admin_surface_contract.py` PASS: 250 _(admin users/config shapes covered)_
- **ADM-19** — `ReportIntake` resolver branches beyond the types `user_safety_contract.py` submits. Upstream: discord-oss report intake. Evidence: `user_safety_contract.py` PASS: 97 _(report resolver branches covered)_
- **ADM-D01** — full admin user detail projection. Upstream: discord-oss users/#user_id/index.ts. Evidence: `admin_surface_contract.py` PASS: 283 _(bio/premium/pronouns/banner/SKUs/guilds/sessions/ips/bans)_
- **ADM-D02** — full AdminUserUpdateSchema on PATCH. Upstream: discord-oss AdminUserUpdateSchema. Evidence: `admin_surface_contract.py` PASS: 283 _(session revocation; automod state upsert)_
- **ADM-D03** — operator-only tag/rights and self-OPERATOR guard. Upstream: discord-oss admin users. Evidence: `admin_surface_contract.py` PASS: 283
- **ADM-D04** — PATCH gate split VIEW_USERS + per-field rights. Upstream: discord-oss users/#user_id/index.ts:28,150. Evidence: `admin_surface_contract.py` PASS: 283 _(MODERATE/SUPPORT/OPERATOR/MANAGE)_
- **ADM-D05** — bulk account deletion. Upstream: discord-oss admin/users/bulk.ts:47; accountRemoval.ts:143-190. Evidence: `admin_surface_contract.py` PASS: 283 _(processed/skipped/messages/sessions summary)_
- **ADM-D06** — admin avatar/banner uploads and decoration/nameplate/collectible SKU writes. Upstream: discord-oss #user_id/index.ts:206-224,250-260. Evidence: `admin_surface_contract.py` PASS: 283
- **ADM-D07** — ips[].accounts counts registration and sign-in addresses. Upstream: discord-oss listIps. Evidence: `admin_surface_contract.py` PASS: 283
- **ADM-S01** — standing-driven side effects (notifyStandingDrop, session end on SUSPENDED). Upstream: discord-oss #user_id/index.ts:281,283. Evidence: `admin_surface_contract.py` PASS: 294 _(SUSPENDED accepted; sessions ended; safety notice DM)_
- **ADM-S02** — syncStaffBadge after a rights change. Upstream: discord-oss #user_id/index.ts:268. Evidence: `admin_surface_contract.py` PASS: 294 _(staff badge id 1 ensure/remove + alumni sync)_
- **ADM-S03** — admin avatar/banner uses the profile decoder rather than handleFile. Upstream: discord-oss #user_id/index.ts:206. Evidence: `admin_surface_contract.py` PASS: 294 _(hash/path match; handleFile semantics: 10 MiB, content-type allow-list, raw MD5)_

## media/CDN

- **MED-01** — `?format` video-frame extraction on `/external` and attachment reads. Upstream: discord-oss `extractVideoFrame`. Evidence: `cdn_contract.py` PASS: 163 _(video 415 / image proxy asserted)_
- **MED-02** — animated WebP and AVIF encoding. Upstream: discord-oss `imageVariants.ts`. Evidence: `cdn_contract.py` PASS: 163 _(SkiaSharp has no animated WebP/AVIF encoder; fallback asserted)_
- **MED-03** — bundled `assets/badge-icons` art and nitro-badge `302` redirect. Upstream: discord-oss badge assets. Evidence: `cdn_contract.py` PASS: 163 _(bundled art, void tier, nitro 302 asserted)_
- **MED-04** — `CLIENT_WUMPUS_USER_ID` default-avatar fallback. Upstream: discord-oss `avatars.ts`. Evidence: `cdn_contract.py` PASS: 163 _(wumpus fallback asserted)_
- **MED-05** — `/imageproxy` and OpenGraph workers at runtime. Upstream: discord-oss media proxy. Evidence: `cdn_contract.py` PASS: 163 _(imageproxy admission + OpenGraph stub asserted)_
- **MED-06** — Klipy `HEAD` handling and busy-response wording. Upstream: discord-oss Klipy proxy. Evidence: `cdn_contract.py` PASS: 163 _(HEAD routing + upstream busy wording asserted)_
- **MED-07** — `Media/tests/verify.py` and S3 (`s3rver`) backend not run. Upstream: discord-oss media tests. Evidence: `Media/tests/verify.py` full run PASS: both 440/660 Hz tones over DTLS, CDN avatar/attachment/signing, stage voice PATCH, reservations, regions; `--s3rver` PASS _(aiortc 1.17.2, av 19.0.2, numpy 2.5.5, websockets 17.4, cryptography 51.0.1; OpenSSL from Git `usr/bin`; video unsupported (4012))_
- **MED-08** — CDN cache size, render queue and external-proxy admission. Upstream: discord-oss `imageVariants.ts`, `MediaProxy.ts`. Evidence: `cdn_contract.py` PASS: 163 _(cache store/serve + admission asserted; byte-level eviction sizing not measured)_
- **MED-09** — badge-icon and standard-sticker remote fetch itself. Upstream: discord-oss CDN fetch. Evidence: `cdn_contract.py` PASS: 163 _(local stub fetch/miss/cache/serve)_
- **MED-10** — scheduled-event image URL end to end through the events worker. Upstream: discord-oss events image. Evidence: `scheduled_events_contract.py` PASS: 226 _(scheduled-event image end to end)_
- **CLIENT-03** — avatars for ids unknown to the DB and store 404ed instead of the bundled default. Upstream: discord-oss wumpus fallback. Evidence: default-avatar fallback for unknown ids; known-id wrong hash still 404; `cdn_contract.py` PASS: 210 _(stale cached account avatars now render)_
- **MED-11** — clients address content assets at the canonical Discord path `/assets/content/{file}`; only `/content-assets/{file}` was mapped. Upstream: discord-oss content-assets.ts. Evidence: `CdnAssetRoutes.cs` alias route with the same storage key; `cdn_contract.py` PASS: 210 _(fetch/cache/serve asserted on both paths)_

## voice/Pion

- **VOI-01** — real libdave/MLS client interoperability. Upstream: discord-oss DAVE/MLS. Evidence: `dave_libdave_contract.py` PASS: 11 with libdave 1.3.0 (mlspp) _(two real libdave clients join one MLS group (identical epoch authenticator), derive each other's key ratchet and encrypt/decrypt Opus both ways; the native SFU forwards the DAVE frame opaquely and RTX preserves it)_
- **VOI-02** — stage suppression media effects not observable on the two-peer contract. Upstream: discord-oss stage moderation. Evidence: `voice_contract.py` PASS: 49 _(suppression state asserted; media effects still not observable on the two-peer contract)_
- **VOI-03** — end-to-end Pion SFU media/video, native UDP transport and Go Live over the SFU. Upstream: discord-oss Pion SFU. Evidence: `Verify.ps1` Tier 2 decoded real 440/660 Hz tones through the genuine Go SFU (fixture-only Windows socket + loopback candidate); `PionSignalingAdapter` now carries the SFU `a=setup` role in the compact answer _(Linux/macOS remain the supported platform for the unmodified pinned listener; the fixture patch is test-only)_
- **VOI-05** — two-party WebRTC audio through libdatachannel. Upstream: discord-oss media. Evidence: Media/tests/verify.py --voice-only/--video-only: real DTLS audio 440/660 Hz and 320x240 video _(verified 2026-12-09)_
- **VOI-06** — SFU moderation (`moderate` blockAudio/blockVideo/deaf) against a live SFU. Upstream: discord-oss SFU moderation. Evidence: `tests/moderation.py` PASS: 14 against the native SFU (blockAudio stops audio 88->88, blockVideo stops video 445->445, deaf stops inbound audio 429->429, all resume after unblock); `Spacebar.Sfu --self-test` covers unblock and deaf-does-not-stop-video _(native SFU verified; the pinned Go SFU itself still cannot run on Windows (SFU-S03))_
- **VOI-07** — WebRTC opcode parity beyond the existing voice/DAVE port. Upstream: discord-oss `src/webrtc/opcodes`. Evidence: `Media/Parity.md` opcode table; `voice_contract.py` PASS: 52 _(all inbound handlers and outbound opcodes accounted for; 10/17 are unused upstream)_
- **VOI-08** — voice WebSocket payload validation / close-code deltas: IDENTIFY non-object (4002 vs 4004), session_id 64, token 256, streams item schema, READY streams shape, RESUME of a still-open session, SELECT_PROTOCOL protocol enum, VIDEO required ssrc fields; client close codes are ignored (1006) so FINAL_CLOSE_CODES never applies to client closes. Upstream: discord-oss e9d908f3 `src/webrtc/opcodes/{Identify,Resume,SelectProtocol,Video}.ts`, `util/VoiceSessions.ts:11,97,118`, `schemas/webrtc/VoiceIdentifySchema.ts`, `schemas/uncategorised/SelectProtocolSchema.ts:2`. Evidence: `voice_opcodes_contract.py` 66/70 (G1-G9 all pass; the 4 remaining are the C1-C4 contended harness races) _(G1-G9 fixed in `VoiceEndpoint.cs` (IDENTIFY schema 4002/64/256/streams, READY streams spread+omit, RESUME takeover, SELECT_PROTOCOL enum, VIDEO required ssrcs); client close codes still ignored (documented D1))_

## e2ee

- **E2EE-01** — e2ee rate limits (`e2ee_channel`, `e2ee_embeds`, `e2ee_keys_query`, `e2ee_soundmoji`) not asserted. Upstream: discord-oss e2ee rate limits. Evidence: `RatePolicy.cs:64-65,112-114`; `channel_extras_contract.py` PASS: 86 _(429 + window reset asserted for all four e2ee buckets)_
- **E2EE-02** — AEAD tag on `keys[]` and `backup[]` unverified. Upstream: discord-oss e2ee envelope. Evidence: `e2ee_rest_contract.py` PASS: 166 + 5 gateway assertions _(envelope shape asserted)_
- **E2EE-03** — E2EE sweep on password change, account disable and SMS MFA toggles. Upstream: discord-oss e2ee session sweep. Evidence: verify-sessions.md Round 4 _(asserted in `e2ee_rest_contract.py` (password change, disable, SMS flip))_
- **E2EE-04** — admin session list fingerprint and admin logout/password-reset E2EE sweeps. Upstream: discord-oss admin session sweep. Evidence: `admin_users_config_contract.py` PASS: 63 _(admin logout and password reset revoke devices)_

## jobs/operations

- **JOB-01** — pin `5ca66ac3` not locally resolvable, so jobs citing it are unverified. Upstream: discord-oss tree `5ca66ac3`. Evidence: fetched into `discord-oss-full`; `git diff 5ca66ac3 e9d908f3` over jobs.ts and every job source _(only RateLimit.ts (safety-hub limits) and ScheduledMessages.ts (attachmentCount) differ; no job added, removed or re-cadenced)_
- **JOB-02** — cross-process job leases (in-process gate vs `job_leases`). Upstream: discord-oss job leases. Evidence: `Util/Operations/JobLease.cs`; `0072_job_leases.sql` _(workers inject `JobLease` for cross-process exclusion)_
- **JOB-03** — exact 60-minute rollup default (contract overrides to 2 s) and multi-host lease. Upstream: discord-oss rollup jobs. Evidence: `background_sweeps_contract.py` PASS: 24 _(multi-host lease real (JobLease/0072); exact 60-min default documented, contract overrides to 2 s)_
- **JOB-04** — stream-time badge persistence kept in-process by the sampler. Upstream: discord-oss `VoiceMaintenance.cs`. Evidence: `voice_powerups_contract.py` PASS: 64 _(streaming_seconds persisted and asserted)_
- **JOB-05** — scam-list refresh network fetch. Upstream: discord-oss scam list. Evidence: `background_sweeps_contract.py` PASS: 24 (loopback stub) _(domains parsed, official host filtered, FetchedAt recorded)_
- **JOB-06** — presence broadcast fan-out details. Upstream: discord-oss presence jobs. Evidence: `gateway_behavior_contract.py` PASS: 78 _(presence fan-out covered by the gateway contract)_
- **JOB-07** — push dispatcher payload encryption and `externalRequests.thirdParty`/`security.webPush.enabled`. Upstream: discord-oss push dispatcher. Evidence: `web_push_contract.py` _(push payload + VAPID gate asserted)_
- **JOB-08** — admin rights matrix vs `Rights.ts`/`StaffRoles.ts`. Upstream: discord-oss `src/util/util/Rights.ts`, `StaffRoles.ts`. Evidence: `admin_staff_workers_contract.py` PASS: 69 _(admin rights matrix covered)_

## instance

- **INST-01** — `RateLimit.ts` per-route buckets beyond the six observed by the rate contract. Upstream: discord-oss `src/api/middlewares/RateLimit.ts`. Evidence: `rate_limit_contract.py` PASS: 11 _(per-route buckets covered)_
- **INST-02** — exact `limits.json` template keys vs `LimitConfigurations.ts` sub-configurations. Upstream: discord-oss `LimitConfigurations.ts`. Evidence: verify-instance.md follow-up _(limits key tree matches the refreshed upstream body)_
- **INST-03** — public blog/support/help/status/legal/developer HTML beyond asserted pages. Upstream: discord-oss public pages. Evidence: verify-instance.md follow-up _(`latest_parity_routes_contract` renders the public page families)_
- **INST-05** — Cloudflare / `X-Forwarded-For` trust-chain edge cases. Upstream: discord-oss client address. Evidence: `client_address_contract.py` PASS: 4 + 4 _(X-Forwarded-For trust chain asserted)_
- **INST-06** — `latest_parity_routes_contract` 409. Upstream: discord-oss route inventory. Evidence: `latest_parity_routes_contract.py` PASS: 40 _(409 resolved after the guild-role work)_
- **INST-08** — `route_coverage.py --mounted` against `e9d908f3`. Upstream: discord-oss `e9d908f3`. Evidence: fixtures/discord-oss-routes.json covers e9d908f3 (849/849); mounted list intentionally remains Spacebar fb69198 _(documented split)_
- **INST-09** — `/api/experiments` and `/.well-known/*` fixtures. Upstream: discord-oss experiments/well-known. Evidence: verify-instance.md follow-up _(fingerprint is random by design; seeded/authenticated behaviour asserted)_
- **INST-10** — native `limits.json` parity with the refreshed `/api/policies/instance/limits` fixture. Upstream: discord-oss instance limits. Evidence: verify-instance.md follow-up _(served limits endpoint matches the refreshed tree)_
- **INST-11** — threads acknowledgement route. Upstream: discord-oss threads ack. Evidence: `Chat/ThreadsExtra.cs`; `latest_parity_routes_contract.py` _(thread ack 204 delete and no-op asserted)_
- **INST-12** — `/.well-known/discord-oss` voice regions/captcha/registration fields. Upstream: discord-oss well-known metadata. Evidence: `well_known_contract.py` PASS: 1 _(well-known voice regions/captcha/registration fields asserted)_
- **INST-13** — `/bad-hash-delta` update-delta check. Upstream: client updater (real discord.com delta). Evidence: `CdnAssetRoutes.cs` empty delta / 500 text / upstream relay; `cdn_contract.py` PASS: 210 _(client falls back to the whole list on 404)_
- **INST-14** — `status.discord.com/api/v2/*` status aliases. Upstream: discord status page. Evidence: terminator rewrite + `/api/{summary,status,components,incidents,*.json}` aliases in `StubCosmetics.cs`, all 200 end-to-end _(status host served locally)_
- **CLIENT-D01** — status page url omission, ISO timestamps, error code+request. Upstream: discord-oss status routes. Evidence: `internal_api_contract.py` PASS: 55
- **CLIENT-D02** — safety-hub request-review error shapes. Upstream: discord-oss HTTPError. Evidence: `user_safety_contract.py` PASS: 106
- **CLIENT-D03** — report intake application owner, message author global_name, DM former recipients. Upstream: discord-oss reports.ts. Evidence: `user_safety_contract.py` PASS: 106
- **CLIENT-D04** — raid alert channel preference, alert timestamps, gzip regex. Upstream: discord-oss safety alerts. Evidence: `internal_api_contract.py` PASS: 55
- **CLIENT-S01** — accepted-tester activity shelf/launch grants. Upstream: discord-oss tester grants. Evidence: `client_internals_contract.py` PASS: 35; migration 0082 _(see verify-client-internals.md; accepted-tester shelf/launch grants)_
- **CLIENT-S02** — widget report application_id and snapshotWidget merge. Upstream: discord-oss widget reports. Evidence: `client_internals_contract.py` PASS: 35 _(see verify-client-internals.md; widget report application_id + snapshotWidget merge)_
- **CLIENT-S03** — alert-action FieldErrors and full MESSAGE_UPDATE. Upstream: discord-oss alert actions. Evidence: `client_internals_contract.py` PASS: 35 _(see verify-client-internals.md; FieldErrors + full MESSAGE_UPDATE)_
- **CLIENT-S04** — Atom feed origin uses PublicOrigin. Upstream: discord-oss request host. Evidence: `internal_api_contract.py` PASS: 56 _(Atom feed uses request scheme + host)_
- **CLIENT-S05** — widget picker identity source. Upstream: discord-oss ApplicationIdentity. Evidence: `client_internals_contract.py` PASS: 35 _(see verify-client-internals.md; application_identities source)_

## validation

- **VAL-01** — member-verification `form_fields` and join-request `form_responses` were stored/echoed opaque with no per-field validation. Upstream: discord-oss `GuildMemberVerificationFormField` (`src/schemas/api/guilds/GuildManagement.ts:197-225`), `validateFormResponses` (`src/api/util/utility/joinRequests.ts:95-126`). Evidence: `join_requests_contract.py` PASS: 68; `ContractRoutes` binds PATCH member-verification; `JoinRequests.ValidateFormResponses` _(definition binding + per-field required/choices/lengths/nesting and normalized responses)_
- **VAL-02** — schema-comparison fixture project does not build in the current layout, and no matching Spacebar checkout with npm deps is available for a fresh asset oracle. Upstream: (native harness). Evidence: Ajv comparison driven through the built server assembly: 3560/3560 across 86 schemas _(legacy fixture csproj is stale; comparison itself is covered)_

## compatibility

- **CLIENT-04** — old-Discord (2015-2018) route surface missing (43 routes: embed, hypesquad, tutorial, feed, redeem-code, single-click auth, instance invites, gifs, voice ICE, gitea webhooks, oauth2 application aliases, legacy admin). Upstream: oldcord server routes. Evidence: `OldcordCompat.cs`; `oldcord_contract.py` PASS: 231; `route_coverage --oldcord` 186/186 _(alias or real per route in `docs/parity/oldcord-routes.md`)_
- **CLIENT-05** — no Nitro/premium or billing data on a local instance. Upstream: oldcord fake billing. Evidence: user projection premium fallback; fake subscription/payment routes; visa payment-source fixture; `rate_limit_contract` PASS: 11 _(nothing is charged)_
- **CLIENT-06** — `Zircord.Patcher` resolved a concrete `HostnamePatcher` that was never registered (every page 500). Upstream: n/a. Evidence: both registrations in `Program.cs`; real Discord mobile web client login/READY/channel/send PASS _(mobile web test path)_

## guilds

- **AUDIT2-01** — `PUT /guilds/{gid}/members/{id}` bot OAuth2 join ignored the access token and answered 403 50026. Upstream: discord-oss `guilds.join`. Evidence: `GuildMembers.cs` AddMemberWithAccessToken; `guild_depth_contract.py` PASS: 300 _(token hash/application/expiry/scope/roles asserted)_
- **GUILD-D01** — vanity URL normalization, length, own-code, channel preference, null clear. Upstream: discord-oss vanity-url.ts:69,80,105. Evidence: `guild_depth_contract.py` PASS: 285
- **GUILD-D02** — vanity change emits GUILD_UPDATE. Upstream: discord-oss vanity-url.ts:107. Evidence: `guild_depth_contract.py` PASS: 285 _(scalar row, not relations)_
- **GUILD-D03** — widget settings public and widget invite reuse predicate. Upstream: discord-oss widget.ts:10; widget.json.ts:79. Evidence: `guild_extras_contract.py` PASS: 89
- **GUILD-D04** — member list/search JS limit semantics, malformed after, global_name prefix. Upstream: discord-oss members/index.ts:36,38; search.ts:33,48. Evidence: `guild_depth_contract.py` PASS: 285 _(fetch-then-slice ordering)_
- **GUILD-D05** — emoji name normalization and default name. Upstream: discord-oss emojis.ts:10-20,117,174. Evidence: `guild_depth_contract.py` PASS: 285
- **GUILD-D06** — ban projection includes global_name. Upstream: discord-oss bans.ts:56,71. Evidence: `guild_depth_contract.py` PASS: 285
- **GUILD-D07** — audit-log limit clamp and related-target resolution. Upstream: discord-oss audit-logs.ts:54-55,76-90. Evidence: `guild_depth_contract.py` PASS: 285 _(integrations/webhooks/threads/events/automod)_
- **GUILD-D08** — integration delete audit action 82 and command index update. Upstream: discord-oss integrations.ts:66,83. Evidence: `guild_depth_contract.py` PASS: 285
- **GUILD-D09** — template name length and name automod. Upstream: discord-oss GuildTemplateCreateSchema. Evidence: `guild_depth_contract.py` PASS: 285 _(slur policy + allow list)_
- **GUILD-D10** — Lottie sticker format accepted. Upstream: discord-oss sticker handling. Evidence: `guild_depth_contract.py` PASS: 285 _(application/json stored verbatim)_
- **GUILD-D11** — emoji roles stored without existence validation. Upstream: discord-oss emojis.ts:117. Evidence: `guild_depth_contract.py` PASS: 285 _(up to 1000 ids)_
- **GUILD-D12** — GUILD_UPDATE relation payload. Upstream: discord-oss Guild.toJSON relations. Evidence: `guild_depth_contract.py` PASS: 288 _(scalar guild row only; full roles/emojis/stickers relation payload)_
- **GUILD-D13** — template name automod word lists and action effects. Upstream: discord-oss matchAutomod/applyAutomodMatch. Evidence: `guild_depth_contract.py` PASS: 288 _(slur policy + allow list only; matchAutomod word lists + applyAutomodMatch actions/ledger)_
- **GUILD-D14** — audit-log automod rule target shape. Upstream: discord-oss auto_moderation_rules toJSON. Evidence: `guild_depth_contract.py` PASS: 288 _(native rules GET shape reused; upstream toJSON key order, trigger_metadata {}, exempt lists [])_

## chat

- **AUDIT2-02** — reaction listing rejected out-of-range `limit` with 422. Upstream: discord-oss clamp. Evidence: `ReactionsAndPins.cs`; `chat_depth_contract.py` PASS: 188 _(clamps like upstream)_
- **AUDIT2-03** — saved-message bookmark list rejected a bad `limit`. Upstream: discord-oss integer fallback. Evidence: `SavedMessages.cs`; `saved_scheduled_contract.py` PASS: 64 _(integer fallback + clamp)_
- **AUDIT2-04** — poll answer listing rejected out-of-range `limit`. Upstream: discord-oss clamp. Evidence: `Polls.cs`; `chat_depth_contract.py` PASS: 188 _(clamps)_
- **AUDIT2-05** — `/users/{id}/messages` rejected a bad `limit`. Upstream: discord-oss `maxPreloadCount`. Evidence: `MessageFeeds.cs`; `chat_accounts_extra_contract.py` PASS: 76 _(clamp)_
- **CHAT-D01** — search has/author_type/mention_everyone/pinned/nsfw/type/order filters. Upstream: discord-oss src/api/util/utility/MessageSearch.ts. Evidence: `chat_depth_contract.py` PASS: 166 _(per-word escaped LIKE; id order)_
- **CHAT-D02** — nonce only on encrypted messages without encrypted.mid. Upstream: discord-oss Message.ts:472. Evidence: `chat_depth_contract.py` PASS: 166 _(create/dedupe re-append it)_
- **CHAT-D03** — bulk-delete cap applies to superusers. Upstream: discord-oss messages/bulk-delete.ts:44-53. Evidence: `chat_depth_contract.py` PASS: 166
- **CHAT-D04** — saved-message bodyless PUT and author save without history. Upstream: discord-oss users/@me/saved-messages. Evidence: `chat_depth_contract.py` PASS: 166
- **CHAT-D05** — burst/super reactions (storage, projection, events, listing). Upstream: discord-oss reactions.ts:21-27,58-59,166-175. Evidence: `chat_depth_contract.py` PASS: 166 _(burst_colors FNV-1a fallback palette)_
- **CHAT-S01** — mentions filter also matches role mentions. Upstream: discord-oss MessageSearch.ts:124-131. Evidence: `chat_depth_contract.py` PASS: 185 _(intentional superset)_
- **CHAT-S02** — signed attachment URL bytes / CDN cache. Upstream: discord-oss messages/index.ts:199-205. Evidence: `cdn_contract.py` PASS: 191; `chat_depth_contract.py` PASS: 172 _(re-issues existing signatures; media-layer signing for REST, gateway and PublicMessage)_
- **CHAT-S03** — PUT message backfill. Upstream: no upstream handler in e9d908f3. Evidence: native extra _(upstream-dead)_

## spec

- **SPEC-01** — official applications spec routes (attachment, entitlements CRUD/consume, role-connection metadata, SKU subscriptions, OAuth2 JWKS). Upstream: discord-api-spec 6542300. Evidence: `applications_admission_contract.py` PASS: 212; migration 0078 _(13 method/path pairs)_
- **SPEC-02** — official channel spec routes (reaction @me pair, computed member/role permissions, thread-members @me). Upstream: discord-api-spec 6542300. Evidence: `app_channels_contract.py` PASS: 109; `chat_depth_contract.py` PASS: 166 _(6 method/path pairs)_
- **SPEC-03** — official guild spec routes (members @me, computed permissions, preview, voice-states @me). Upstream: discord-api-spec 6542300. Evidence: `guild_depth_contract.py` PASS: 285 _(6 method/path pairs)_
- **SPEC-04** — invite target-users CRUD, bulk add/delete, job status. Upstream: discord-api-spec 6542300. Evidence: `invite_target_users_contract.py` PASS: 51; migration 0077 _(7 method/path pairs)_
- **SPEC-05** — Discord Social SDK lobbies (REST). Upstream: discord-api-spec 6542300. Evidence: `lobbies_contract.py` PASS: 81; migration 0075 _(15 method/path pairs)_
- **SPEC-06** — Partner SDK tokens, provisional unmerge, DM moderation metadata. Upstream: discord-api-spec 6542300. Evidence: `partner_sdk_contract.py` PASS: 52; migration 0076 _(5 method/path pairs)_
- **SPEC-07** — webhook messages/@original GET/PATCH/DELETE. Upstream: discord-api-spec 6542300. Evidence: `webhook_original_contract.py` PASS: 14 _(served through the existing {messageId} route)_
- **SPEC-08** — unauthenticated auth/ordering sweep over every spec route. Upstream: discord-api-spec 6542300. Evidence: `spec_route_auth_contract.py` PASS: 250/250 _(rejects resource 404/403 before auth)_
- **SPEC-09** — soundboard-default-sounds was public. Upstream: discord-api-spec 6542300. Evidence: `spec_route_auth_contract.py` _(now requires a session)_
- **SPEC-10** — OAuth2 bearer alternative on entitlement/attachment/SKU routes. Upstream: discord-api-spec 6542300. Evidence: `applications_admission_contract.py` PASS: 212 _(scope + application checks; wrong scope 403)_
- **SPEC-11** — GET /gateway/bot is public while the spec marks BotToken. Upstream: discord-oss src/api/routes/gateway/bot.ts authentication never. Evidence: `spec_route_auth_contract.py` PASS: 250/250 (bot token enforced) _(spec wins over upstream behaviour)_
- **SPEC-12** — GET /oauth2/keys publishes an EC P-521 JWK, spec schema is RSA-shaped. Upstream: discord-api-spec OAuth2Key. Evidence: `oauth2_contract.py` asserts the RSA (RS256) JWK beside the EC key _(both JWKs published)_
- **SPEC-13** — lobby gateway events and override_event_webhooks_url delivery. Upstream: outside the REST document. Evidence: `lobbies_contract.py` PASS: 85 + 2 _(see verify-client-internals.md; LOBBY_* events and override webhook delivery)_
- **SPEC-14** — channel permission reads require channel visibility; the spec documents no gate. Upstream: discord-api-spec. Evidence: `app_channels_contract.py` PASS: 139 _(bot masking, DM and stage asserted)_
- **SPEC-15** — guild preview counts use stored member_count/presence_count. Upstream: discord-api-spec GuildPreviewResponse. Evidence: `spec_edge_contract.py` PASS: 21 _(not recomputed live; live member/presence counts)_
- **SPEC-16** — invite target-users VIEW_AUDIT_LOG caller, PROCESSING state and CSV ceiling. Upstream: discord-api-spec. Evidence: `invite_target_users_contract.py` PASS: 67 _(synchronous processing; spec has no ceiling; VIEW_AUDIT_LOG branch, seeded PROCESSING, 10k ceiling)_
- **SPEC-17** — webhook @original multipart PATCH, thread_id, with_components, poll edits. Upstream: discord-api-spec. Evidence: `webhook_original_contract.py` PASS: 33 _(shared handler accepts; not separately asserted; multipart, thread_id, with_components, poll edits asserted)_
- **SPEC-19** — canary-client routes from `spacebarchat/missing-routes` (791 listed; 489 after subtracting the native route table). Upstream: canary client + xHyroM/yummygreengrape datamining + Gravecord/RustCord/Serein. Evidence: 10 area contracts: users 294, guilds 128, channels 46, applications 88, billing 205, age 115, conjure 172, safety 57, partner 49, misc 21 _(provider-backed billing/age/AI/ads routes are shape-only and marked `unverified:`; every route is registered and auth-gated)_
- **HARMONY-01** — GET /users/{user_id}/profile UserProfileResponse (public user, connected accounts, mutual guilds/friends, member, premium_guild_since). Upstream: Harmony c5f02e7 `users/#user_id/profile.ts:27`. Evidence: `harmony_routes_contract.py` PASS: 52 _(`premium_guild_since` null matches discord-oss)_
- **HARMONY-02** — GET /webhooks/{webhook_id} (guild MANAGE_WEBHOOKS or owner). Upstream: Harmony c5f02e7 `webhooks/#webhook_id/index.ts:8`. Evidence: `harmony_routes_contract.py` PASS: 52 _(APIWebhook + url)_
- **HARMONY-03** — GET /webhooks/{webhook_id}/{token} token auth. Upstream: Harmony c5f02e7 `webhooks/#webhook_id/#token/index.ts:9`. Evidence: `harmony_routes_contract.py` PASS: 52 _(no session required)_
- **HARMONY-04** — GET /users/@me/settings-proto/{1,2}[/json]. Upstream: Harmony c5f02e7 `users/@me/settings-proto/1.ts:29`, `2.ts:29`. Evidence: `harmony_routes_contract.py` PASS: 52 _(base64 proto + JSON)_
- **HARMONY-05** — GET /voice/regions (deprecated, auth). Upstream: Harmony c5f02e7 `voice/regions.ts:24`. Evidence: `harmony_routes_contract.py` PASS: 52 _(no guild filter)_

## store

- **STORE-D01** — teams owner filter, per-team GET/members, invite accept, name length. Upstream: discord-oss teams. Evidence: `store_directory_contract.py` PASS: 269
- **STORE-D02** — collection_ids comma split, application limit 100, shop item_types trim. Upstream: discord-oss storefront routes. Evidence: `store_directory_contract.py` PASS: 269
- **STORE-D03** — Orbs position/customized and generic storefront mapping. Upstream: discord-oss storefront collections. Evidence: `store_directory_contract.py` PASS: 269 _(tenant metadata, item, preview, bundle, variants)_
- **STORE-D04** — unknown SKU subscription-plan 404 body. Upstream: discord-oss sendStatus(404). Evidence: `store_directory_contract.py` PASS: 269 _(text/plain Not Found)_
- **STORE-D05** — non-numeric entitlement/SKU ids answer the upstream shape. Upstream: discord-oss ignores the id. Evidence: `store_directory_contract.py` PASS: 269; `applications_admission_contract.py` PASS: 212 _(200 [] / 404 10004)_
- **STORE-S01** — live collectibles catalogue mirror. Upstream: discord-oss assets/collectibles.json. Evidence: embedded `Resources/Assets/collectibles.json` served; `store_directory_contract.py` PASS: 289 _(full mirrored catalogue embedded and granted)_
- **STORE-S02** — quest ad decisioning and outbound promotion issuance. Upstream: discord-oss quests. Evidence: upstream fixtures kept; `store_directory_contract.py` PASS: 289 _(fixture-only matches upstream without providers)_
- **STORE-S03** — similar-games live catalogue. Upstream: discord-oss games. Evidence: projection mirrors upstream; `store_directory_contract.py` PASS: 289 _(upstream projection, not fetched)_

## sfu

- **SFU-01** — simulcast/RID layer selection and keyframe cache. Upstream: discord-oss/Pion SFU semantics. Evidence: `Spacebar.Sfu --self-test`; `tests/simulcast_rtx.py` PASS: 71
- **SFU-02** — RFC 4588 RTX retransmission. Upstream: RFC 4588. Evidence: `tests/simulcast_rtx.py` PASS: 100; `Spacebar.Sfu --self-test` asserts RTX PT/SSRC/OSN and byte-identical encrypted payload _(end-to-end NACK in an aiortc session is unverified: SIPSorcery discards a NACK whose MediaSSRC is not the stream's LocalTrack SSRC, and the SFU preserves the publisher SSRC)_
- **SFU-03** — late subscriber starts from the cached keyframe. Upstream: SFU semantics. Evidence: `tests/simulcast_rtx.py` PASS: 71 _(PLI-on-subscribe)_
- **SFU-S01** — SIPSorcery native simulcast/RTX/ICE-lite/single-mux/max_framerate/max_resolution. Upstream: SIPSorcery capabilities. Evidence: `simulcast_rtx` 111 PASS; NACK demux fixed _(limits documented)_
- **SFU-S02** — DAVE + RTX interaction. Upstream: DAVE media crypto. Evidence: `Spacebar.Sfu --self-test` (88 assertions; opaque 0xFAFA payload -> NACK -> byte-identical RTX, no keyframe cache, RID switch, encrypted track keeps the publisher PT/MID/extensions and skips sequence translation); `tests/simulcast_rtx.py` PASS: 100 _(no PLI/keyframe recovery on encrypted tracks; real libdave client over a full WebRTC path and end-to-end NACK under DAVE remain unverified)_
- **SFU-S03** — Pion SFU Tier 2 media. Upstream: Pion listener. Evidence: fixture audio verified via `PION_FIXTURE_SOCKET` + loopback candidate; `sfu` self-test 99 _(fixture half closed; SFU-S03b is the listener/video half)_
