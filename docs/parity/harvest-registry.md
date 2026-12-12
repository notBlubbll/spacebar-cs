# Harvest registry

Index of every feature/commit harvested into the C# port, plus everything deliberately excluded.
Append-only: never delete a row; change `status` and add a note instead. See
`COOKBOOK.md` for the workflow and `scripts/route_diff.py` for the route-level checks.

## Harvested features

| id | feature | source | commit | upstream paths | native paths | contract | status | evidence |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| _template_ | _one coherent behaviour_ | _discord-oss / spacebar / meowcord_ | _exact SHA_ | _route + handler + entity_ | _native file(s)_ | _area contract, PASS n_ | _queued / in-progress / done / partial / unverified_ | _docs / discord-oss:path / client_ |
| gw-member-lists | Stateful lazy member lists (op 14/15/37: SYNC/INVALIDATE/INSERT/UPDATE/DELETE, groups/online_count, 500 ms staleness; thread member lists and idle cleanup covered) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/gateway/opcodes/LazyRequest.ts` | `Spacebar.API/Gateway/GatewayMemberLists.cs`, `Gateway/GatewayEndpoints.cs`, `Gateway/SpacebarEvents.cs` | `gateway_behavior_contract.py` PASS: 78; `gateway_resume_contract.py` PASS: 30 | done | discord-oss:src/gateway/opcodes/LazyRequest.ts |
| gw-ready-fields | READY account-derived payload (auth.authenticator_types, required_action, notification_settings.flags, consents.personalization, connected_accounts, guild_join_requests, merged_members/presences, supplemental merged_presences) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/gateway/opcodes/Identify.ts` | `Spacebar.API/Gateway/GatewayEndpoints.cs`, `Gateway/GatewayAccountAccess.cs`, `Gateway/GatewayState.cs` | `gateway_behavior_contract.py` PASS: 46 | done | discord-oss:src/gateway/opcodes/Identify.ts |
| gw-user-guild-settings | user_guild_settings projection (version > 0 filter, default merge, channel_overrides list) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/gateway/opcodes/Identify.ts:601` | `Spacebar.API/Gateway/GatewayEndpoints.cs` | `gateway_behavior_contract.py` PASS: 78 | done: private_channel_settings persisted and appended | discord-oss:src/gateway/opcodes/Identify.ts |
| interactions-followups | Interaction callbacks and token follow-ups: multipart files, data.attachments, polls, resolved entities, component media, activity session adoption | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/util/handlers/Interaction.ts`, `src/api/util/utility/polls.ts` | `Spacebar.API/Controllers/API/Applications/InteractionCallbacks.cs`, `Controllers/API/Chat/Polls.cs` | `interactions_contract.py` PASS: 35 | done | discord-oss:src/api/util/handlers/Interaction.ts |
| dm-recipients-consent | DM message-request consent and close/leave: PUT/DELETE /channels/{id}/recipients/@me | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/channels/#channel_id/recipients.ts` | `Spacebar.API/Controllers/API/Chat/ChatEndpoints.cs`, `Controllers/API/Chat/DirectMessages.cs` | `chat_depth_contract.py` PASS: 85 | done | discord-oss:src/api/routes/channels/#channel_id/recipients.ts |
| dm-safety-gating | DM paused-incident refusal, contact-spam automod and quarantine on create/send (links, files, embeds, mentions) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/users/@me/channels.ts`, `src/api/util/utility/spamGuard.ts`, `src/api/util/utility/quarantine.ts` | `Spacebar.API/Controllers/API/Chat/DmSafety.cs`, `Controllers/API/Chat/DirectMessages.cs`, `Util/Operations/InstanceAutomod.cs` | `user_safety_contract.py` PASS: 94 | done | discord-oss:src/api/util/utility/quarantine.ts |
| dm-mention-raids | DM raid (OnDmSentAsync, unusual_dm_activity_until) and mention raid (recordMentionSpam, raid_incidents, AUTO_MODERATION_MENTION_RAID_DETECTION) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/util/utility/safety.ts` | `Spacebar.API/Util/Security/RaidProtection.cs`, `Controllers/API/Chat/MessageWrites.cs` | `user_safety_contract.py` PASS: 94 | done: thresholds have no contract assertion (defaults 10 DMs / 5 accounts) | discord-oss:src/api/util/utility/safety.ts |
| group-dm-system-messages | Group-DM RECIPIENT_ADD (type 1) / RECIPIENT_REMOVE (type 2) system messages, last_message_id and MESSAGE_CREATE | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/database/entities/Channel.ts:500`, `src/api/routes/channels/#channel_id/recipients.ts:140` | `Spacebar.API/Controllers/API/Chat/DirectMessages.cs` (DmSystemMessage) | `chat_depth_contract.py` PASS: 85 | done | discord-oss:src/database/entities/Channel.ts |
| members-search-sources | members-search source filters/projections: unusual_dm_activity_until, source_invite_code, join_source_type (migration 0063) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/members-search.ts`, `src/database/entities/Member.ts` | `Spacebar.API/Controllers/API/Guilds/GuildClientRemainder.cs`, `Spacebar.DbModel/Sql/0063_member_search_sources.sql`, `Spacebar.DbModel/Entities/Member.cs` | `guild_depth_contract.py` PASS: 178 | done | discord-oss:src/api/routes/guilds/#guild_id/members-search.ts |
| usersettings-tolegacy | UserSettings.toLegacy proto-only fields: activity restricted guilds, party privacy, passwordless, view_nsfw_commands, guild folders/positions | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/database/entities/UserSettings.ts:118` | `Spacebar.API/Controllers/API/Accounts/UserSettings.cs` (ApplyLegacyOnly) | `user_safety_contract.py` PASS: 94; `ip_identity_contract.py` PASS: 82 (proto overlay) | done | discord-oss:src/database/entities/UserSettings.ts |
| channel-post-data | GET /channels/{id}/post-data most_recent_message plus first_message/owner thread projection | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/channels/#channel_id/post-data.ts` | `Spacebar.API/Controllers/API/Community/ThreadsSearch.cs` | `channel_extras_contract.py` PASS: 80 | done | discord-oss:src/api/routes/channels/#channel_id/post-data.ts |
| channel-overwrite-audit | Channel permission overwrite PUT/DELETE writes CHANNEL_OVERWRITE_CREATE/UPDATE/DELETE audit rows | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/channels/#channel_id/permissions.ts` | `Spacebar.API/Controllers/API/Guilds/GuildChannels.cs` | `channel_extras_contract.py` PASS: 80 | done | discord-oss:src/api/routes/channels/#channel_id/permissions.ts |
| channel-tags-followers-codes | Tags/followers/greet error codes (50024, 10087, 50035) and channel validation | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/channels/#channel_id/tags.ts`, `src/api/routes/channels/#channel_id/followers.ts` | `Spacebar.API/Controllers/API/Community/Threads.cs`, `Controllers/API/Chat/ChatEndpoints.cs` | `channel_extras_contract.py` PASS: 80 | done | discord-oss:src/api/routes/channels/#channel_id/tags.ts |
| channel-e2ee-embeds | E2EE channel embed preview resolution (replacing the empty-embed placeholder) | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/e2ee/embeds.ts` | `Spacebar.API/Util/Security/E2eeEndpoints.cs` | `channel_extras_contract.py` PASS: 86 + 5 rate-limit checks | done | discord-oss:src/api/routes/e2ee/embeds.ts |
| channel-preload-ephemeral | preload-messages keeps the newest ephemeral message when the requester owns its interaction_metadata | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/channels/preload-messages.ts` | `Spacebar.API/Controllers/API/Chat/MessageFeeds.cs` | `chat_depth_contract.py` PASS: 85 | done | discord-oss:src/api/routes/channels/preload-messages.ts |
| guild-prune | Guild prune semantics: joined_at cutoff, include_roles exclusion, {pruned} response | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/prune.ts` | `Spacebar.API/Controllers/API/Community/Moderation.cs` | `guild_extras_contract.py` PASS: 83 | done | discord-oss:src/api/routes/guilds/#guild_id/prune.ts |
| guild-regions-discovery-member-ids | GET regions (existence only), discovery-requirements (auth only), role member-ids [] | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/regions.ts`, `discovery-requirements.ts`, `roles/#role_id/member-ids.ts` | `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs`, `Controllers/API/Community/Discovery.cs`, `Controllers/API/Guilds/GuildRoles.cs` | `guild_extras_contract.py` PASS: 83 | done | discord-oss:src/api/routes/guilds/#guild_id/regions.ts |
| guild-requests-params | GET /guilds/{id}/requests parseInt limit clamp 1..100, ignored non-snowflake cursors, truthy after flips sort ASC | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/requests/index.ts` | `Spacebar.API/Controllers/API/Guilds/JoinRequests.cs` | `guild_extras_contract.py` PASS: 83; `join_requests_contract.py` PASS: 57 | done | discord-oss:src/api/routes/guilds/#guild_id/requests/index.ts |
| guild-new-member-incident | new-member-action STARTED/COMPLETED flags + GUILD_MEMBER_UPDATE; incident-actions GUILD_UPDATE and system messages 36/37 | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/new-member-action.ts`, `incident-actions.ts` | `Spacebar.API/Controllers/API/Guilds/SpaceHome.cs` | `guild_extras_contract.py` PASS: 83 | done | discord-oss:src/api/routes/guilds/#guild_id/incident-actions.ts |
| guild-theme | GET/PATCH /guilds/{id}/theme: 404 unknown guild, 403 non-member, exact {theme,preset_id,custom_user_theme_settings,enabled} | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/guilds/#guild_id/theme.ts` | `Spacebar.API/Controllers/API/Guilds/GuildThemes.cs` | `guild_extras_contract.py` PASS: 83; `guild_depth_contract.py` PASS: 178 | done | discord-oss:src/api/routes/guilds/#guild_id/theme.ts |
| auth-depth | location-metadata defaults (country_code US fallback, promotional opt-in false), SMS MFA ticket gating + redaction, instance-invite creator checks | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/auth/location-metadata.ts`, `src/api/routes/auth/mfa/sms/send.ts`, `src/api/routes/auth/instance-invite.ts` | `Spacebar.API/Controllers/API/Accounts/AccountProviders.cs`, `Controllers/API/Accounts/AuthHardening.cs` | `auth_extras_contract.py` PASS: 19 | done | discord-oss:src/api/routes/auth/location-metadata.ts |
| auth-mfa-catchall | Generic POST /auth/mfa/{authenticator_type} fallback: unknown/password 60008, bad ticket 60006, regex excludes totp/backup/sms/webauthn | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/auth/mfa/#authenticator_type.ts` | `Spacebar.API/Extras/AuthExtras.cs` | `auth_extras_contract.py` PASS: 19; `auth_remainder_contract.py` PASS: 62 | done | discord-oss:src/api/routes/auth/mfa/#authenticator_type.ts |
| client-depth | Klipy GIF query caps/clamp, 503 no-provider and 502 provider-failure bodies, HEAD/busy wording, attachment refresh-urls auth/body errors and 50 x 2048 caps | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/gifs/search.ts`, `src/api/routes/attachments/refresh-urls.ts`, `src/api/util/utility/KlipyProxy.ts` | `Spacebar.API/Controllers/API/Integrations/KlipyGifs.cs`, `Controllers/API/Previews/ExternalMediaRoutes.cs`, `Controllers/API/Media/AttachmentIndex.cs` | `client_extras_contract.py` PASS: 48 | done | discord-oss:src/api/routes/gifs/search.ts |
| activities-depth | Activities shelf asset union, application-directory 64-bit offset, disclosures 404/204, application/guild/user entitlements | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/activities/shelf.ts`, `src/api/routes/application-directory-static/`, `src/api/routes/applications/#application_id/disclosures.ts` | `Spacebar.API/Controllers/API/Community/EmbeddedActivities.cs`, `Controllers/API/Community/ApplicationDirectory.cs`, `Admin/UApiDisclosures.cs` | `activities_extras_contract.py` PASS: 21 | done | discord-oss:src/api/routes/activities/shelf.ts |
| cdn-avif-detection | AVIF/AVIS animation detection by ISO-BMFF major brand (ftyp), not MP4 | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/cdn/util/imageVariants.ts:79` | `Spacebar.API/Controllers/API/Media/CdnImageVariants.cs` | `cdn_contract.py` PASS: 120 | done | discord-oss:src/cdn/util/imageVariants.ts |
| voice-depth | Voice ?v= lenient fallback/clamp, pre-IDENTIFY HEARTBEAT_ACK, stage suppression via ticket.Suppress, DAVE leave snapshot, stream-time persistence | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/webrtc/events/Connection.ts:45`, `src/webrtc/opcodes/Identify.ts:108`, `src/webrtc/dave/DaveSession.ts` | `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs`, `Media/VoiceDave.cs`, `Media/VoiceMaintenance.cs` | `voice_contract.py` PASS: 48; `voice_powerups_contract.py` PASS: 61 | done | discord-oss:src/webrtc/events/Connection.ts |
| admin-session-e2ee-revocation | Admin all-session logout and password reset (revoke_sessions) revoke bound E2EE devices after commit | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/admin/users/#user_id/password-reset.ts`, `src/api/routes/auth/reset.ts` | `Spacebar.API/Controllers/API/Community/AdminUsersAndConfig.cs` | `admin_users_config_contract.py` PASS: 63 | done | discord-oss:src/api/routes/admin/users/#user_id/password-reset.ts |
| automod-slur-predicate | Shared slur predicate for admin automod test, registration join-reason and report intake, with allow list and soft-a switch | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/util/utility/automod.ts` | `Spacebar.API/Controllers/API/Community/AdminAutomod.cs`, `Controllers/API/Accounts/Authentication.cs`, `Util/Operations/InstanceAutomod.cs` | `admin_automod_contract.py` PASS: 128; `automod_policy_contract.py` PASS: 118 | done | discord-oss:src/api/util/utility/automod.ts |
| accounts-e2ee-revocation | Profile/account fields (nameplate, collectible 50057, token rotation key, privacy tiers) and E2EE device revocation after password change/disable/SMS enable/disable | discord-oss | e9d908f3d373fe4b18621e6862300739814c600c | `src/api/routes/users/@me/index.ts`, `src/api/routes/users/@me/e2ee/index.ts` | `Spacebar.API/Controllers/API/Accounts/UserEndpoints.cs`, `Util/Security/E2eeEndpoints.cs`, `Spacebar.DbModel/Sql/0044_account_profile_fields.sql` | `e2ee_rest_contract.py` PASS: 164 + 5 gateway assertions; `user_safety_contract.py` PASS: 97; `ip_identity_contract.py` PASS: 82 | done | discord-oss:src/api/routes/users/@me/e2ee/index.ts |
| harvest-tooling | Parity harvest cookbook, registry and route_diff tool with Discord-authenticity gate; pinned discord-oss route fixture (849 pairs) and route_coverage --discord-oss | native | working-tree | `scripts/route_diff.py`, `.opencode-findings/COOKBOOK.md`, `.opencode-findings/harvest-registry.md` | `Test/Spacebar.Server/fixtures/discord-oss-routes.json`, `Test/Spacebar.Server/route_coverage.py` | `route_diff.py` 849/849 set equal to fixture; `route_coverage.py --discord-oss` 849 pairs | done | docs |
| harmony-user-get | GET /users/{user_id} public profile projection (public user, visible connected accounts, mutual guilds/friends/count, guild member, premium_guild_since) | harmony | c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d | `src/api/routes/users/#user_id/profile.ts:27` | `Spacebar.API/Controllers/API/Accounts/UserEndpoints.cs`, `Controllers/API/Accounts/EfAccountReads.cs` | harmony_routes_contract.py PASS: 52 | done | harmony:src/api/routes/users/#user_id/profile.ts |
| harmony-webhooks-get | GET /webhooks/{id} (guild MANAGE_WEBHOOKS or owner) and GET /webhooks/{id}/{token} (token auth) returning APIWebhook + url | harmony | c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d | `src/api/routes/webhooks/#webhook_id/index.ts:8`, `src/api/routes/webhooks/#webhook_id/#token/index.ts:9` | `Spacebar.API/Controllers/API/Applications/ApplicationEndpoints.cs`, `Controllers/API/Applications/Webhooks.cs` | harmony_routes_contract.py PASS: 52 | done | harmony:src/api/routes/webhooks/#webhook_id/index.ts |
| harmony-settings-proto-get | GET /users/@me/settings-proto/{1,2} and /json: stored settings proto as base64 settings (atomic query) | harmony | c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d | `src/api/routes/users/@me/settings-proto/1.ts:29`, `src/api/routes/users/@me/settings-proto/2.ts:29` | `Spacebar.API/Util/SettingsProto/SettingsProtoEndpoints.cs` | harmony_routes_contract.py PASS: 52 | done | harmony:src/api/routes/users/@me/settings-proto/1.ts |

| missing-client-routes | 489 canary-client routes from spacebarchat/missing-routes registered with auth + client-tolerated shapes; 10 area implementations and contracts | native | working-tree | `spacebarchat/missing-routes`, Gravecord/RustCord/Serein, xHyroM/yummygreengrape datamining, hackermondev constants | `Spacebar.API/Extras/MissingClientRoutes.cs`, `Spacebar.API/Controllers/API/Missing/*.cs` | `missing_*_contract` 1175 checks (users 294, guilds 128, channels 46, applications 88, billing 205, age 115, conjure 172, safety 57, partner 49, misc 21) | done | docs/parity/missing-routes-evidence.md |
Status values: `queued`, `in-progress`, `done`, `partial`, `unverified`, `excluded`.
Evidence values: `docs`, `discord-oss:<path>`, `client`, `excluded`.

Rules:

- Record the exact upstream SHA, not a branch name.
- `done` requires a named passing contract on the merged tree; put the pass count in the contract cell.
- `partial` / `unverified` must say what is missing.
- Excluded features belong in the table below and never get native paths.
- Update this file in the same change as the findings file and the contract.

## Excluded: meowcord-only

Route-level diff of meowcord `main` against the Discord oracle discord-oss `e9d908f3`.
These paths have no Discord evidence, so they are excluded from harvesting regardless of how
complete the meowcord implementation is. Source of the list: the 526-file `src/api/routes`
diff (23 paths), kept in sync with `MEOWCORD_EXCLUSIONS` in `scripts/route_diff.py`.

| path | reason | evidence |
| --- | --- | --- |
| `/admin/federation` | not a Discord feature | excluded |
| `/admin/federation/announce` | not a Discord feature | excluded |
| `/admin/federation/blocks` | not a Discord feature | excluded |
| `/admin/federation/blocks/:block_id` | not a Discord feature | excluded |
| `/admin/federation/delivery` | not a Discord feature | excluded |
| `/admin/federation/guilds` | not a Discord feature | excluded |
| `/admin/federation/guilds/:guild_id` | not a Discord feature | excluded |
| `/admin/federation/moves` | not a Discord feature | excluded |
| `/admin/federation/moves/:move_id` | not a Discord feature | excluded |
| `/admin/federation/refresh` | not a Discord feature | excluded |
| `/admin/federation/registry` | not a Discord feature | excluded |
| `/admin/federation/settings` | not a Discord feature | excluded |
| `/admin/federation/shadows` | not a Discord feature | excluded |
| `/admin/federation/usage` | not a Discord feature | excluded |
| `/admin/federation/verified` | not a Discord feature | excluded |
| `/federation/discovery` | not a Discord feature | excluded |
| `/federation/discovery/guilds/:guild_id` | not a Discord feature | excluded |
| `/federation/invites/:instance/:code` | not a Discord feature | excluded |
| `/federation/moves` | not a Discord feature | excluded |
| `/federation/objects` | not a Discord feature | excluded |
| `/federation/users/lookup` | not a Discord feature | excluded |
| `/guilds/:guild_id/global-discovery` | not a Discord feature | excluded |
| `/users/:user_id/remote-badges` | not a Discord feature | excluded |

Same policy, discovered when diffing `src/api/routes_toplevel` as well:
`/federation/v2/**` and `/.well-known/meowcord/**` (cross-instance federation and fork
instance-discovery metadata). They are prefix-excluded in `scripts/route_diff.py` as
`MEOWCORD_TOPLEVEL_EXCLUSIONS`.

## Excluded: storytable-server-patches

Source: createusernam/storytable-server-patches @ ddc1014 (a deployment script that rewrites compiled Spacebar JS, not a patch series; see docs/parity/storytable-server-patches.md).

| patch | reason | evidence |
| --- | --- | --- |
| Medooze SRTP profile rewrite | port uses Go Pion / native Spacebar.Sfu, not Medooze | excluded |
| Medooze DTLS a=setup:passive | same; the native SFU answers active by design | excluded |
