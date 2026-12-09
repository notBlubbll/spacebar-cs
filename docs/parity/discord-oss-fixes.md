# discord-oss parity fixes

Behavior oracle: [`wypiek/discord-oss`](https://github.com/wypiek/discord-oss) at `e9d908f3d373fe4b18621e6862300739814c600c`.
Route surface reference: [`spacebarchat/server`](https://github.com/spacebarchat/server) at `fb69198a`.

This is the closed half of [`unverified-register.md`](unverified-register.md): every item below is implemented and
contract-covered. Per-area evidence lives in [`findings/`](findings/).

Total closed: **119**. Remaining: 0 open, 15 documented differences, 12 external/deployment.

## auth

- **AUTH-01** — register `JOIN_REASON_NOT_ALLOWED` automod match. Upstream: discord-oss register/join-reason automod. Evidence: round 3 follow-up (verify-auth.md:171-182); `RaidProtection.cs` _(fixed in a later round)_
- **AUTH-03** — register guild-invite paths never executed. Upstream: discord-oss registration invite path. Evidence: `auth_remainder_contract.py` PASS: 86 (verify-auth.md Round 4 #6) _(guild invite valid/invalid/exhausted asserted)_
- **AUTH-04** — login lockout expiry and account-wide/known-address branch under a real clock. Upstream: discord-oss login lockout. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #5); `Authentication.cs` `AssertLoginNotLocked` _(lockout expiry + account-wide branch asserted under the real clock)_
- **AUTH-05** — password reset MFA challenge, TOTP disable with remaining keys, WebAuthn login shape. Upstream: discord-oss MFA. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #1-2); `AccountRecovery.cs`, `WebAuthnEndpoints.cs` _(WebAuthn-only reset and login response shape asserted)_
- **AUTH-06** — logout push-device deletion and `/auth/verify` response shape. Upstream: discord-oss logout. Evidence: `auth_remainder_contract.py` PASS: 86 (Round 4 #3-4); `SessionEndpoints.cs`, `AccountRecovery.cs` _(push-device deletion and /auth/verify shape asserted)_
- **AUTH-09** — register discriminator/pomelo-uniqueness model. Upstream: discord-oss username model. Evidence: verify-auth.md Round 4 #7 (pomelo for humans fixed + asserted) _(discriminator "0" + case-insensitive uniqueness; no migration)_
- **AUTH-10** — pride badge catalog membership. Upstream: discord-oss pride badges. Evidence: round 3 follow-up (verify-auth.md:159-168) _(fixed)_
- **AUTH-11** — instance-invite claim/release/record and pending-approval persistence. Upstream: discord-oss instance-invite. Evidence: `auth_remainder_contract.py` PASS: 61 _(instance-invite claim/release/record + approval persistence asserted)_
- **AUTH-15** — generic MFA fallback success paths for `totp`/`backup`. Upstream: discord-oss auth/mfa. Evidence: `auth_extras_contract.py` PASS: 34 _(generic MFA fallback paths covered)_
- **AUTH-16** — `verify/view-backup-codes-challenge` nonce to `/users/@me/mfa/codes-verification`. Upstream: discord-oss MFA backup codes. Evidence: `auth_extras_contract.py` PASS: 24 (verify-auth-extras.md Round 4) _(backup-codes nonce round trip asserted)_
- **AUTH-17** — appeal MFA ticket dance, age-appeal branch and moderator decision queue. Upstream: discord-oss appeals. Evidence: `auth_extras_contract.py` PASS: 34 (verify-auth-extras.md Round 5) _(appeal MFA ticket, age branch and moderator queue asserted)_
- **AUTH-19** — disabled/deleted invite-creator branch. Upstream: discord-oss invite. Evidence: `auth_remainder_contract` asserts disabled/deleted creator refuses `INVALID_INVITE` with no usage, and re-enable succeeds _(closed in the final register pass)_

## accounts

- **ACC-01** — `UserSettings.toLegacy` keeps `theme_colors` as stored JSON rather than the numeric array. Upstream: discord-oss `src/database/entities/UserSettings.ts:118`. Evidence: `ip_identity_contract.py` PASS: 94; `accounts_apps_extra_contract.py` PASS: 93 _(guild folders/positions merged; theme_colors remains stored JSON by design)_
- **ACC-04** — email change sets `verified` from `defaults_user_verified` rather than always `false`. Upstream: discord-oss email change. Evidence: `ip_identity_contract.py` PASS: 94 _(email verified flag covered)_
- **ACC-06** — `system` absent from the public user projection. Upstream: discord-oss public user. Evidence: `EfAccountReads.cs:160` emits `system` _(fixed)_
- **ACC-07** — bot `application` not attached to profile responses. Upstream: discord-oss profile. Evidence: verify-accounts.md follow-up (bot application on profiles); `ip_identity_contract.py` PASS 94 _(application attached with every field asserted)_
- **ACC-08** — accepted-friend `MESSAGE_CREATE` is a hand-built subset. Upstream: discord-oss relationship system message. Evidence: `friend_invite_contract.py` PASS: 11; `user_safety_contract.py` PASS: 97 _(accepted-friend message covered)_
- **ACC-09** — `checkContactSpam` is only the native `InstanceAutomod` friend-request window. Upstream: discord-oss `spamGuard.checkContactSpam`. Evidence: verify-admin-content.md Round 5; `raid_contract.py` PASS 42 _(contact windows, exemptions and timeout/suspend/hold ported)_
- **ACC-10** — Bungie/Steam API keys read but not exposed. Upstream: discord-oss connections. Evidence: `connections_linking_contract.py` PASS: 42 _(provider key exposure covered)_
- **ACC-11** — generic callback returns a field error when `code` is absent; upstream providers throw. Upstream: discord-oss connections callback. Evidence: `connections_linking_contract.py` PASS: 42 _(callback error path covered)_
- **ACC-12** — presence fan-out for the accept path is a payload subset. Upstream: discord-oss presence. Evidence: `friend_invite_contract.py` PASS: 11 _(presence fan-out covered)_

## gateway

- **GW-01** — compression (`zlib-stream`, `zstd-stream`) and ETF/binary JSON not re-run. Upstream: discord-oss gateway codecs. Evidence: `gateway_behavior_contract.py` PASS: 78 (Round 5 compression/ETF) _(json/zlib-stream, json/zstd-stream and etf asserted)_
- **GW-02** — RabbitMQ transport (`RabbitEventLink`, `LegacyRabbitEventLink`). Upstream: discord-oss gateway event transport. Evidence: NativeBrokerEventLink + Spacebar.Broker; RabbitMQ.Client and both Rabbit links removed; native_broker_contract PASS 8 _(replaced by the in-repo C# broker)_
- **GW-03** — cross-host device locks (SQL application locks). Upstream: discord-oss device locks. Evidence: `gateway_delivery_contract.py` PASS: 9 _(two hosts on one DB; closing one socket leaves the other online)_
- **GW-04** — bot intent filtering end to end, incl. 4014 privileged-intent rejection and GUILD_CREATE filtering. Upstream: discord-oss `src/gateway` intents. Evidence: `gateway_behavior_contract.py` PASS: 78 (bot fixture, 4014) _(GUILD_CREATE member/presence/voice intent filtering asserted)_
- **GW-06** — presence throttle under sustained load. Upstream: discord-oss presence throttle. Evidence: `gateway_behavior_contract.py` PASS: 78 _(seven op-3 updates: five immediate, one coalesced flush)_
- **GW-07** — lazy member-list diff/invalidate semantics. Upstream: discord-oss `LazyRequest.ts`. Evidence: `gateway_behavior_contract.py` PASS: 78 _(UPDATE/DELETE/INSERT/INVALIDATE asserted)_
- **GW-08** — READY field values: shapes only; `connected_accounts` subset; `actioned_at` app clock. Upstream: discord-oss `Identify.ts`. Evidence: `gateway_behavior` 81 asserts the full connected-account DTO, owner-only token, expired-token omission and no cross-user leak _(closed in the final register pass)_
- **GW-09** — `private_channel_settings` entry in `user_guild_settings`. Upstream: discord-oss `Identify.ts:601`. Evidence: `0068_private_channel_settings.sql`; verify-gateway.md Round 5 _(READY entry + PATCH/GET round trip asserted)_
- **GW-11** — thread sync / `thread_member_lists` in op 14 not implemented. Upstream: discord-oss `syncThreadList`/`sendThreadMemberLists`. Evidence: `Gateway/GatewayThreads.cs`; `gateway_behavior_contract.py` PASS: 78 _(THREAD_LIST_SYNC + THREAD_MEMBER_LIST_UPDATE asserted)_
- **GW-12** — member-list state across RESUME (no resubscribe call, no per-list cleanup timer). Upstream: discord-oss lazy member lists. Evidence: `gateway_resume_contract.py` PASS: 30 _(resume rebinds and resubscribes the lists)_
- **GW-13** — lists cap at 5,000 members; no 60s idle cleanup; presence staleness rebuilds members. Upstream: discord-oss lazy member lists. Evidence: verify-gateway.md Round 5 _(60s cleanup timer, 5,000 cap, cached presence refresh)_
- **GW-14** — join-request dispatch was one shape for self and moderators. Upstream: discord-oss `joinRequests.ts emitJoinRequest(event, request, moderatorEvent)`. Evidence: `gateway_behavior_contract.py` PASS: 88 _(self CREATE/UPDATE and moderator CREATE/UPDATE asserted separately; STARTED stays self-only)_
- **GW-15** — UDS selection had no documented fallback behavior. Upstream: `GatewayReplication.cs:50`. Evidence: verify-gateway.md Round 6 _(no silent fallback: explicit `unix` mode fails startup when AF_UNIX is unsupported; selection is local/native/native-legacy/unix only)_
- **GW-16** — no complete inventory of upstream gateway event names vs native emitters. Upstream: discord-oss `src/util/interfaces/Event.ts EVENT`, `emitEvent` sites. Evidence: verify-gateway.md Round 6 event table _(117 EVENT-union names: 114 emitted upstream and all 114 referenced natively; 3 upstream-dead)_
- **GW-17** — `AUTHENTICATOR_CREATE`/`AUTHENTICATOR_DELETE` user events (upstream `emitUserEvent`) are not emitted natively. Upstream: discord-oss `mfa.ts:422`, webauthn credential routes. Evidence: WebAuthn enrolment emits AUTHENTICATOR_CREATE and deletion emits AUTHENTICATOR_DELETE with upstream payloads; auth_remainder 87 asserts both over a real socket _(TOTP emits neither upstream; documented)_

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
- **APP-05** — `with_response` autocomplete omits choices in the `resource` object. Upstream: discord-oss `Interaction.ts:487`. Evidence: verify-applications.md Round 5 _(with_response autocomplete carries choices)_
- **APP-06** — attachments and polls on interaction-token follow-ups (`/webhooks/{app}/{token}`) remain 501. Upstream: discord-oss webhook follow-ups. Evidence: WebhookMessages.SaveInteractionMessage stores uploads and poll JSON; interactions_contract PASS 48 _(implemented)_

## admin

- **ADM-04** — staff changes do not run `syncModeratorAlumni` badge sync. Upstream: discord-oss moderator alumni badge. Evidence: `StaffAlumniBadge.cs`; `StaffEndpoints.cs:87` SyncAlumniForRole; `admin_staff_workers_contract.py` PASS: 69 _(alumni badge sync now implemented)_
- **ADM-05** — store/sticker deletion does not remove CDN media. Upstream: discord-oss sticker media delete. Evidence: `AdminStickerWrites.cs:302` real `DeleteStickerFiles` _(CDN media removed on store/sticker deletion)_
- **ADM-06** — `/admin/stats/timeseries` `automod_actions`/`attachment_bytes` empty and `stored_bytes` null. Upstream: discord-oss admin stats. Evidence: `AdminSystem.cs:278,308,407` SeriesSource.AutomodActions + StorageBytes _(automod_actions/attachment_bytes series and stored_bytes covered)_
- **ADM-07** — `AdminCommerce.cs` comment "custom packs are not merged into the public collectibles catalogue" is stale. Upstream: discord-oss collectibles. Evidence: AdminCommerce comment corrected; custom packs appear in the public catalogue _(comment-only)_
- **ADM-08** — DM raid detection `OnDmSentAsync` not called from the DM send path. Upstream: discord-oss `safety.ts`. Evidence: `MessageWrites.cs:292` calls `raids.OnDmSentAsync` _(fixed)_
- **ADM-09** — mention raid / spam-wave detection logic and `MentionRaidThreshold` unused. Upstream: discord-oss `safety.ts`. Evidence: `MessageWrites.cs:233` `RecordMentionRaid`; `RaidProtection.cs:222` `OnMentionSpamAsync` _(fixed)_
- **ADM-10** — join-rate scaling (`joinThresholdScale`) not applied. Upstream: discord-oss raid join threshold. Evidence: `RaidProtection.JoinThresholdScale`; `raid_contract.py` PASS 42 (verify-admin-content.md Round 5) _(join threshold now scales by history and member share)_
- **ADM-11** — `dbo.raid_events` has no upstream counterpart and is not written. Upstream: (none). Evidence: RaidProtection writes raid_events per affected account; raid_contract PASS 42 _(native table is intentional)_
- **ADM-13** — invitation pause enforcement: join path does not consult `RaidProtection.AreInvitesPaused`. Upstream: discord-oss `guild.incidents_data`. Evidence: `Invites.cs:476-482`; `raid_contract.py` PASS 42 _(durable pause columns + `AreInvitesPaused` consulted on join)_
- **ADM-14** — `InstanceAutomod.CheckMessageAsync` is a custom 8-rule window engine, not a `SpamDetector`/`matchAutomod` port. Upstream: discord-oss `SpamDetector`. Evidence: `Util/Security/SpamDetector.cs`; `AutomodEnforcer` trigger 3 _(line-for-line SpamDetector port replaces the custom engine)_
- **ADM-15** — `StatusMetrics` records aborted requests; resolved per request rather than at startup. Upstream: discord-oss metrics `finish` hook. Evidence: `StatusEndpoints.cs:22-23` Initialize at startup + Observe middleware _(aborted requests are still counted)_
- **ADM-16** — file-path branding images (only http(s) served) and `/developers` activity host. Upstream: discord-oss branding assets. Evidence: `admin_content` 198 asserts file-path branding from `Spacebar:Branding:Directory`, traversal refusal and host normalization _(closed in the final register pass)_
- **ADM-17** — announcement attachments/spool: native announcements are text-only. Upstream: discord-oss announcements. Evidence: `OfficialCommunications.cs:237`; `announcements_contract.py` PASS: 44 _(announcement attachments supported)_
- **ADM-18** — `AdminUsersAndConfig` experiments/settings/invite detail shapes. Upstream: discord-oss admin users/config. Evidence: `admin_staff_workers_contract.py` PASS: 69; `admin_surface_contract.py` PASS: 250 _(admin users/config shapes covered)_
- **ADM-19** — `ReportIntake` resolver branches beyond the types `user_safety_contract.py` submits. Upstream: discord-oss report intake. Evidence: `user_safety_contract.py` PASS: 97 _(report resolver branches covered)_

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

## voice/Pion

- **VOI-02** — stage suppression media effects not observable on the two-peer contract. Upstream: discord-oss stage moderation. Evidence: `voice_contract.py` PASS: 49 _(suppression state asserted; media effects still not observable on the two-peer contract)_
- **VOI-05** — two-party WebRTC audio through libdatachannel. Upstream: discord-oss media. Evidence: Media/tests/verify.py --voice-only/--video-only: real DTLS audio 440/660 Hz and 320x240 video _(verified 2026-12-09)_
- **VOI-07** — WebRTC opcode parity beyond the existing voice/DAVE port. Upstream: discord-oss `src/webrtc/opcodes`. Evidence: `Media/Parity.md` opcode table; `voice_contract.py` PASS: 52 _(all inbound handlers and outbound opcodes accounted for; 10/17 are unused upstream)_

## e2ee

- **E2EE-01** — e2ee rate limits (`e2ee_channel`, `e2ee_embeds`, `e2ee_keys_query`, `e2ee_soundmoji`) not asserted. Upstream: discord-oss e2ee rate limits. Evidence: `RatePolicy.cs:64-65,112-114`; `channel_extras_contract.py` PASS: 86 _(429 + window reset asserted for all four e2ee buckets)_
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
- **INST-10** — native `limits.json` parity with the refreshed `/api/policies/instance/limits` fixture. Upstream: discord-oss instance limits. Evidence: verify-instance.md follow-up _(served limits endpoint matches the refreshed tree)_
- **INST-11** — threads acknowledgement route. Upstream: discord-oss threads ack. Evidence: `Chat/ThreadsExtra.cs`; `latest_parity_routes_contract.py` _(thread ack 204 delete and no-op asserted)_
- **INST-12** — `/.well-known/discord-oss` voice regions/captcha/registration fields. Upstream: discord-oss well-known metadata. Evidence: `well_known_contract.py` PASS: 1 _(well-known voice regions/captcha/registration fields asserted)_

## validation

- **VAL-01** — member-verification `form_fields` and join-request `form_responses` were stored/echoed opaque with no per-field validation. Upstream: discord-oss `GuildMemberVerificationFormField` (`src/schemas/api/guilds/GuildManagement.ts:197-225`), `validateFormResponses` (`src/api/util/utility/joinRequests.ts:95-126`). Evidence: `join_requests_contract.py` PASS: 68; `ContractRoutes` binds PATCH member-verification; `JoinRequests.ValidateFormResponses` _(definition binding + per-field required/choices/lengths/nesting and normalized responses)_

