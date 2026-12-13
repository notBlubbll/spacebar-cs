# Gap inventory (beyond the unverified register)

Read-only sweep of `spacebar-cs-snapshot` against discord-oss `e9d908f3`
(`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss-e9d908f3`), 2026-12-09.
No build was run (read-only mandate), so nothing here is contract-verified; each row cites the
code that supports it.

## Resolved since the sweep (2026-12-13)

- Harvest now exports real Activities (session activity snapshots) and Analytics (message/guild/
  relationship/attachment counts) backends; Zendesk is an explicit empty ticket list.
- Application SKU and entitlement lists are real (`dbo.store_skus` / `dbo.entitlements`), no longer `[]`.
- Member-verification validates every documented field and supports `with_guild` invite summaries.
- Join-request bulk action and the self/moderator x create/update event split are implemented.
- Attachment-file and image-file sweep producers insert their queue rows; workers are no longer idle.
- Guild widget images composite the guild icon; clan badges use the real renderer.
- Scam-list refresh has a local fallback list when the live URL is unreachable.
- Permissions: `ALL` mask is bits 0..52, MFA is enforced on channels/roles/kick/guild PATCH, soundboard
  uses `CREATE_GUILD_EXPRESSIONS` with the `MANAGE_EMOJIS_AND_STICKERS` + MFA fallback, space-widget
  hydration applies the publish gate, and the new-member routes answer 404 `10007` for non-members.
- Also added `/favicon.ico`, a bare `/bad-hash-delta` empty delta, and a JSON-object path descriptor alias.
- Message create accepts interaction envelopes/avatars/forum titles and tags, interaction attachment
  options resolve, non-channel read states persist (migration 0088), and partner external auth
  verifies OIDC/Apple/Epic/Unity/PSN JWTs and Steam tickets.
## Summary

Marker sweep of every `.cs` under `Spacebar.API` (excluding `obj/`, `bin/`) for
`501`, `NotImplemented`, `NotSupported`, `Unsupported(`, `TODO`, `FIXME`,
`Results.StatusCode(501)`, `throw new NotImplementedException` and empty `Ok(new {})` returned
**23 raw lines in 12 files**. After comparing each hit with upstream:

| classification | count |
| --- | --- |
| real gap (marker) | **0** |
| intentional (upstream also 501 / 204 / TODO) | 9 |
| infrastructure-only `NotSupportedException` (unused interface members) | 1 family (10 lines) |
| stale comment | 2 |
| false positive (variable named `todo`, `Convert.ToDouble`, catches) | 11 lines |

The marker sweep therefore finds **no new 501 stub**. The remaining gaps are behavioural
(shallow or absent implementations), found by walking the non-route feature families in
method step 3: **7 shallow, 2 absent, 1 platform-limited, 1 test-only gap**.

## Inventory

Severity: P0 = wrong behaviour on a live path, P1 = protocol/payload divergence, P2 = incomplete
feature, P3 = cosmetic/documentation.

| area | item | upstream file:line | native file:line | status | priority |
| --- | --- | --- | --- | --- | --- |
| accounts | GDPR harvest exports only the Account backend; Analytics/Activities/Messages/Servers/Zendesk are an empty placeholder | `src/api/util/utility/harvest.ts`, `src/api/routes/users/@me/harvest.ts` | `Controllers/API/Accounts/DataHarvest.cs:5,21-23` | shallow | P2 |
| applications | SKU and entitlement entities absent; `GET /applications/{id}/entitlements` and `/skus` return `[]` | `src/api/routes/applications/#application_id/entitlements.ts` | `Controllers/API/Applications/ApplicationEndpoints.cs:42-44` | shallow | P2 |
| guilds | member-verification form fields stored and echoed as opaque JSON, no per-field validation | `src/api/routes/guilds/#guild_id/member-verification.ts` | `Controllers/API/Guilds/JoinRequests.cs:12-18` | shallow | P2 |
| guilds | `GET member-verification?with_guild=true` guild-summary enrichment absent | `src/api/routes/guilds/#guild_id/member-verification.ts` | `Controllers/API/Guilds/GuildExtras.cs:49-53` | absent | P3 |
| guilds | apply-guild / join-request `bulkActionJoinRequests` interplay not implemented | `src/api/util/utility/joinRequests.ts` | `Controllers/API/Guilds/GuildExtras.cs:52` | absent | P3 |
| gateway | join-request dispatch reuses one event name per transition instead of upstream's self/moderator x create/update four-way split | `src/api/util/utility/joinRequests.ts` | `Controllers/API/Guilds/JoinRequests.cs:12-18` | shallow | P3 |
| media | attachment-file sweep has no producer; `attachment_file_deletes` rows are only inserted by tests, so the worker is idle | `src/api/util/handlers/AttachmentFiles.ts` | `Controllers/API/Media/AttachmentFilesSweepWorker.cs:9-12` | shallow | P2 |
| media | guild widget image always draws the placeholder disc, never the guild icon | `src/api/routes/guilds/#guild_id` widget image | `Controllers/API/Guilds/GuildWidgetRenderer.cs:93` | shallow | P3 |
| media | clan badge served as a deterministic placeholder raster, not the rendered profile badge | `src/cdn/util/clanBadges.ts`, `src/cdn/routes/clan-badges.ts` | `Controllers/API/NetworkInvites.cs:247-257` | shallow | P3 |
| gateway | Unix-domain-socket replication throws `PlatformNotSupportedException` where UDS is unavailable (Windows) | `src/util/util/ipc/UnixSocketListener.ts` | `Gateway/Replication/GatewayReplication.cs:50` | platform-limited | P3 |
| jobs | scam-list refresh is implemented (schedule + public-address guard) but the live URL was never contacted; a local stub is possible | `src/api/util/utility/scamGuard.ts`, `src/util/util/ScamLinks.ts` | `Controllers/Admin/ScamListRefresh.cs:1-70` | test-only gap | P2 |
| community | push dispatcher comment says RFC 8188 payload encryption is not implemented, but `WebPushPayload.Encrypt` does implement it | `src/api/util/utility/webPush.ts` | `Controllers/API/Community/PushDispatcher.cs:10` vs `:190-230` | stale comment | P3 |
| admin | comment "Do not replace these with 501 stubs" is informational; the handlers are real | - | `Controllers/Admin/AdminCommerce.cs:24` | stale comment | P3 |
| auth | WebAuthn `UserStore` mutation/lookup members throw `NotSupportedException` (only the passkey path is used) | `src/util/util/WebAuthn.ts` | `Controllers/API/Accounts/WebAuthn/WebAuthnStore.cs:95-104` | intentional | P3 |
| chat | create accepts only a subset; `interaction`, `interaction_metadata`, `file`, `thread_name`, `avatar_url`, `applied_tags` changes -> 501 | `src/api/util/handlers/Message.ts` | `Controllers/API/Chat/MessageWrites.cs:17-19` | intentional | - |
| applications | interaction attachment options, attachments and file uploads -> 501 | `src/api/util/handlers/Interaction.ts` | `Controllers/API/Applications/Interactions.cs:130`, `InteractionOptions.cs:80,90` | intentional | - |
| chat | read-state version/type other than v2/type 0 -> 501 | `src/api/routes/read-states` | `Controllers/API/Chat/DirectMessages.cs:403,420` | intentional | - |
| community | forum starter carrying application activity -> 501 | `src/api/util/handlers/Thread.ts` | `Controllers/API/Community/ThreadsMessages.cs:34` | intentional | - |
| guilds | email-domain `/verify-code` -> 501 (upstream throws `HTTPError("Not implemented", 501)`) | `src/api/routes/guilds/automations/email-domain-lookup.ts:58-78` | `Controllers/API/Guilds/GuildExtras.cs:202` | intentional | - |
| e2ee | `E2EE_UNSUPPORTED` 90004 when recovery is unconfigured or the key version is unknown | `src/api/util/utility/e2ee.ts`, `e2eeRecovery.ts` | `Util/Security/E2eeEndpoints.cs:132,892,919,951,1413` | intentional | - |
| gateway | `todo` is a local variable in the lazy-member-list walker, not a marker | - | `Gateway/GatewayMemberLists.cs:186-197` | false positive | - |
| instance | `science.ts`/`track.ts` 204 TODO mirrored from upstream | `src/api/routes/science.ts`, `track.ts` | `Controllers/API/InstanceEndpoints.cs:57` | intentional | - |
| instance | public policy subset hardcodes `dateOfBirth:false` (upstream TODO) | `src/api/util/utility/` policies | `Controllers/API/InstancePolicy.cs:23` | intentional | - |
| applications | outgoing interaction signer TODO mirrored from upstream | `src/api/util/handlers/InteractionDelivery.ts` | `Controllers/API/Applications/ApplicationEndpoints.cs:272` | intentional | - |
| integrations | connection refresh answers 204 under upstream's own TODO | `src/api/routes/users/@me/connections/.../refresh.ts` | `Controllers/API/Integrations/IntegrationEndpoints.cs:39` | intentional | - |

## Feature-family depth (method step 3)

| family | native owner | depth |
| --- | --- | --- |
| `src/gateway/**` events and opcodes | `Spacebar.API/Gateway/*`, `Replication/*` | deep: every upstream opcode has a handler (1/2/3/4/6/8/12/13/14/15/18/19/20/22/28/31/36/37/40/41/43), compression, ETF, intents, member lists, thread sync, voice signalling, broker replication, device locks |
| `src/api/util/**` helpers | `Controllers/API/**`, `Util/Operations/**`, `Util/Security/**` | deep, except harvest (shallow) and web push (implemented; comment stale) |
| `src/database/entities/**` (95 TS entities) | `Spacebar.DbModel/Entities/*` (~120 entities) | deep |
| `workers/api/src/jobs.ts` (13 jobs) | sweep/background workers under `Controllers/**` and `Util/Operations` | deep: scheduled-messages, scheduled-events, poll-expiry, announcement-delivery, thread-archiver, message-purge, rate-limit-prune, attachment-files, image-files, temporary-sessions, cloud-uploads, discovery-index, insight-rollups all have owners |
| `src/cdn/**` (57 files) | `Controllers/API/Media/*` | deep, except clan badge and guild widget rendering (placeholders) |
| `src/util/**` permissions | `Controllers/Admin/AdminGuildResources.cs`, `Util/Security/*` | deep (full permission table incl. `VIEW_GUILD_INSIGHTS` bit 19) |
| `src/schemas/**` (222 files) | `Util/Validation/*` (Ajv port) | deep |

## Register cross-check (18 stale / 17 blocked)

Rows that are now implementable or closer than the register says:

- **VOI-05** (blocked: "two-party WebRTC audio through libdatachannel; Media tests not run") -
  MED-07 records `Media/tests/verify.py` fully passing, including both 440/660 Hz tones over
  DTLS. The blocker no longer holds; re-run `audio_call.py` and close.
- **INST-08** (blocked: "`route_coverage.py --mounted` against e9d908f3; upstream-routes.json is
  still the fb69198 capture") - the e9d908f3 clone is now present under
  `Temp/opencode/discord-oss-e9d908f3`, so the route capture can be regenerated and the mounted
  check re-run.
- **JOB-05** (blocked: scam-list network fetch) - `ScamListRefresh.cs` is implemented with a
  scheduled refresh, domain parsing and a public-address guard; only the live URL is
  unreachable. It can be exercised against a local stub (as the media/CDN contracts already do).
- **JOB-01** (blocked: pin `5ca66ac3` not resolvable) - `e9d908f3` is available and differs from
  the pin, so jobs can be diffed against it, but the exact pin is still missing; keep blocked,
  downgrade to "diffed against e9d908f3".
- **GW-02** (RabbitMQ transport) - already closed in the register (native `Spacebar.Broker`);
  no longer a stale/blocked item.

Rows that remain genuinely stale or blocked (no change):

- still blocked: AUTH-02, AUTH-07, AUTH-08, AUTH-14, AUTH-18, ACC-05, INST-04, INST-07,
  VOI-01, VOI-03, VOI-04, VOI-06 - external provider, hardware, Go toolchain/SFU, or a running
  upstream with PostgreSQL.
- still stale: ACC-02, ACC-03, AUTH-12, AUTH-13, APP-04, APP-06, CH-04, CH-06, E2EE-02, GW-05,
  GW-10, INST-09, ADM-01, ADM-02, ADM-03, ADM-07, ADM-11, ADM-12 - all documented native
  differences or superseded findings, not gaps.

## Top 20 actionable items, grouped by likely owner

### gateway
1. Regenerate the e9d908f3 route capture and run `route_coverage.py --strict --mounted` (INST-08).
2. Add a UDS-unavailable fallback path or document the Windows limitation at
   `GatewayReplication.cs:50`.
3. Split join-request dispatch into the upstream self/moderator x create/update events.

### db
4. Add `attachment_file_deletes` / image / cloud-upload producers so the sweep workers are not idle.
5. Back `member-verification` form fields with a typed schema instead of opaque JSON.

### jobs
6. Exercise `ScamListRefresh` against a local stub URL and close JOB-05's test half.
7. Diff the job list against e9d908f3 to confirm all 13 jobs still match (JOB-01 partial).

### store / applications
8. Implement SKU and entitlement entities (or document the fixture as intentional) for
   `/applications/{id}/entitlements` and `/skus`.

### cdn / media
9. Render the real guild widget icon instead of the placeholder disc.
10. Render clan profile badges instead of the deterministic placeholder raster.
11. Re-run `Media/tests/verify.py` + `audio_call.py` and close VOI-05.

### accounts
12. Flesh out the non-Account harvest backends, or document the placeholder as intentional.
13. Review `WebAuthnStore` `NotSupportedException` members and annotate them as intentionally unused.

### guilds
14. Add `?with_guild=true` enrichment to member-verification.
15. Port `bulkActionJoinRequests` / apply-guild interplay.

### validation
16. Validate `form_fields` / `form_responses` per the upstream member-verification schema.

### chat / applications (intentional, keep)
17. Keep the message-feature 501s; they mirror upstream.
18. Keep the interaction attachment/file 501s; they mirror upstream.
19. Keep the read-state version/type 501s; they mirror upstream.

### docs
20. Fix the stale `PushDispatcher.cs:10` comment (encryption is implemented) and the
    `AdminCommerce.cs:24` note.
