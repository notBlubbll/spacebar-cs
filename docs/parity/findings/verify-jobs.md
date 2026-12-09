# Background jobs and sweeps: discord-oss `5ca66ac3` / `e9d908f3` -> `spacebar-cs-snapshot`

Subagent slice: worker/sweep registration under `Spacebar.API/Util/Operations/`, `Controllers/Admin/StatusMetrics.cs`,
`Gateway/PresenceSweep.cs`, and new worker files. No route handler owned by another worker was edited.

## Reference and pin resolution (JOB-01)

- Pin `5ca66ac39edc4083cf2c20243ae1d5972e2a2577` is **resolvable**: fetched from `origin`
  (`https://github.com/wypiek/discord-oss.git`) into `...\Temp\opencode\discord-oss-full`; `git cat-file -t` = `commit`.
  It is dated 2026-11-27, "Merge pull request #82 from wypiek/feat/client-current".
- `e9d908f3d373fe4b18621e6862300739814c600c` is the newer snapshot (2026-12-04, "Merge pull request #86 from
  wypiek/codex/fix-admin-user-deletion") used by the rest of the parity work. The local clone is shallow, so the two
  are unrelated roots to `git merge-base`; they are compared as trees.
- `git diff --stat 5ca66ac3 e9d908f3` = **97 files, +3516 / -107**, almost all e9d-era features (age verification,
  app channels, guild rooms, client plugins). Of the job/sweep sources below only four differ: `RateLimit.ts`,
  `ScheduledMessages.ts`, `Token.ts` and the new `GuildRooms.ts`. The other **21 job sources are byte-identical**
  between the pin and `e9d908f3`, so their audit against `e9d908f3` carries over to the pin unchanged.
- All **77** native `.cs` files whose comments cite `5ca66ac3` were scanned; where their cited upstream sources
  differ between pin and e9d, native already tracks the newer e9d behaviour (for example `Invites.cs`
  `with_activity`, `AgeVerification.cs` `wallet_age_underage`, `StandingAndAppeals.cs` age restriction,
  `GuildRooms.cs`). None of the pin-cited job files regressed against the pin.

## Per-job audit

Cadence is the worker-host cadence from `workers/api/src/jobs.ts` (authoritative when the API's own
`setInterval` differs), then the in-process API cadence where it exists.

| Job | Upstream file:line | Native file:line | Cadence / batch / gate | Status |
| --- | --- | --- | --- | --- |
| scheduled-messages | `src/api/util/handlers/ScheduledMessages.ts:171` (jobs.ts:32) | `Controllers/API/Chat/ScheduledMessages.cs:212,227` | 15 s in-process; host 1 min, 10 s slice; due rows only. e9d adds `attachmentCount` to the send; `dbo.scheduled_messages` has no payload/attachments column, so not applicable natively | PORTED |
| scheduled-events | `src/database/voice/ScheduledEvents.ts:184,230` (jobs.ts:33) | `Controllers/API/Community/ScheduledEventsLifecycle.cs:132,136` | 30 s default; host 1 min, 5 s slice | PORTED |
| poll-expiry | `src/api/util/utility/polls.ts:248` (jobs.ts:34) | `Controllers/API/Chat/Polls.cs:207` | 5 s in-process; host 1 min, 5 s slice | PORTED |
| announcement-delivery | `src/api/util/utility/announcementDelivery.ts:160,177` (jobs.ts:35) | `Controllers/Admin/OfficialDeliveryWorker.cs:21,60,72` | 5 s tick (or wake), batch 16, concurrency 4, 10 min lease, 10 attempts, backoff 5 s -> 5 min. Upstream renews the lease every 30 s while delivering; native does not (sweeps are serialized in-process and a delivery is short - see remaining notes) | PORTED |
| thread-archiver | `src/api/util/handlers/Thread.ts:224,274` (jobs.ts:36) | `Controllers/API/Chat/ThreadArchiver.cs:35` | 10 s initial, 60 s; scan batch 500; skip PINNED; archive when idle >= auto_archive_duration (default 4320 min); claim-update then THREAD_UPDATE | PORTED |
| message-purge | `src/api/util/handlers/MessagePurge.ts:39,58` (jobs.ts:37) | `Controllers/API/Chat/MessagePurgeWorker.cs:31,41` | 5 s initial, 60 s; 500/batch, 10 s slice; queue row bumped while a full batch remains, else dropped; hourly `guild_entity_deletes` prune at 30 d horizon | PORTED |
| rate-limit-prune | `src/api/middlewares/RateLimit.ts:48,66` (jobs.ts:38) | `Util/Operations/RateLimitPruneWorker.cs:28,34`; `RateWindows.cs:55` | 60 s (host 5 s slice). The jobs host prunes unconditionally; only the API's own timer is inside the `limits.rate.enabled` branch (`RateLimit.ts:296`). Native worker prunes both `dbo.rate_windows` and legacy `dbo.rate_limits` regardless of `Spacebar:Limits:Rate:Enabled`; `RateWindows` still prunes lazily when enabled. Pin->e9d only changed per-route safety-hub limits, not `pruneRateLimits` | PORTED |
| attachment-files | `src/api/util/handlers/AttachmentFiles.ts:56,67` (jobs.ts:39) | `Controllers/API/Media/AttachmentFilesSweepWorker.cs:33,44` | 10 s initial, host 1 min (API 30 s); batch 200, 30 s grace; lease `attachment-files`; deletes only when no `attachments`/`attachment_holds` row (id and legacy channel/message/filename); queue row dropped on success, `created_at` bumped on failure | PORTED |
| image-files | `src/api/util/handlers/ImageFiles.ts:101,112` (jobs.ts:40) | `Controllers/API/Media/ImageFilesSweepWorker.cs:34,46` | 10 s initial, host 1 min (API 30 s); batch 200, 30 s grace; lease `image-files`; 14 reference patterns; unknown path kept; queue row dropped on success, bumped on failure | PORTED |
| temporary-sessions | `src/api/util/handlers/Instance.ts:9,27` (jobs.ts:41) | `Controllers/API/Accounts/TemporarySessionsWorker.cs:25,33` | 5 min; 500/batch, 5 s slice; `last_seen` = epoch and `created_at` < 1 h; `UPDLOCK, ROWLOCK` | PORTED |
| cloud-uploads | `src/api/util/handlers/CloudUploads.ts:65,76` (jobs.ts:42) | `Controllers/API/Media/CloudUploadsSweepWorker.cs:30,44` | 15 s initial, 5 min; batch 100, 10 s slice; 24 h TTL from snowflake id; lease `cloud-uploads`; file deleted, metadata row kept. Upstream also skips uploads named by a queued scheduled message's `payload.attachments[].uploaded_filename`; `dbo.scheduled_messages` has only id/user_id/channel_id/content/send_at/created_at (`ScheduledMessage.cs:8-27`), so no native row can hold an upload | PORTED, hold not applicable |
| discovery-index | `src/api/util/handlers/Discovery.ts:203,227` (jobs.ts:43) | `Controllers/API/Community/DiscoveryIndexWorker.cs:34,49` | 5 s initial, 10 min; batch 500, 15 s slice; lease held 10 min - 30 s; `DISCOVERABLE` unless `showAllGuilds`, `discovery_excluded`, terms rewritten only when changed | PORTED |
| insight-rollups | `src/database/insights/GuildInsights.ts:330` (`ROLLUP_EVERY` :13, `rollupPendingOnce` :315) (jobs.ts:44) | `Controllers/API/Guilds/GuildThemes.cs:261,299` | 15 s initial, every 60 min; one run at a time; catch up every unrolled day of the last 120; prune `guild_insights_activity` older than 120 d | PORTED |
| presence sweep | `src/gateway/util/Utils.ts:94,121` | `Gateway/PresenceSweep.cs:72,79` | 15 s; sessions not offline with `last_seen` null or older than 90 s are marked offline, then presence broadcast + SESSIONS_REPLACE | PORTED |
| startup call-state cleanup | `src/gateway/util/Utils.ts:45,65` | `Gateway/PresenceSweep.cs:31` | Once before listen; call state cleared only in local/process event mode; presences expired with no broadcast | PORTED |
| activity-instance sweep | `src/database/voice/ActivityInstances.ts:157`, called `src/api/activities/index.ts:260` | `Gateway/PresenceSweep.cs:31` (SQL inside `Wipe`) | Once at activity init; delete orphan participants, then empty instances; every event mode | PORTED |
| game-time sampler | `src/gateway/util/GameTimeSampler.ts:20` | `Gateway/PresenceSweep.cs:135,142` | 60 s; one credit per user, merged games, only personalization-consented users | PORTED |
| scam-list refresh | `src/api/util/utility/scamGuard.ts:85,94` | `Controllers/Admin/ScamListRefresh.cs:34,46` | 60 s tick; refresh when URL changes or due, `max(15, remoteListRefreshMinutes or 360)` min; 20 s timeout, 8 MiB cap, public-address only | PORTED |
| status sampling | `src/api/util/utility/statusMetrics.ts:99,114` | `Controllers/Admin/StatusMetrics.cs:40,89,141` | 5 min buckets; 60 s rotation; 2000-sample reservoir; day/week/month aggregation; 32 d retention, hourly prune; untimed `/status /science /metrics /track` (only `/api` routes are timed, matching the API-router mount) | PORTED (rotation timer and idle-flush observation added) |
| voice AFK mover | `src/webrtc/util/AfkMover.ts:10` | `Controllers/API/Media/VoiceMaintenance.cs:51,57` | 15 s; guild voice, not ended/resumed/speaking/producing video; move after `afk_timeout`, reset activity first | PORTED |
| stream-time sampler | `src/webrtc/util/StreamTimeSampler.ts:36` | `Controllers/API/Media/VoiceMaintenance.cs:101,105` | 60 s; credit owner only when another viewer watches; native keeps the in-process tally and persists `dbo.user_activity_stats.streaming_seconds` for consenting users (`UserActivityStat.cs:14`) | PORTED |
| stage empty timer | `src/database/voice/StageInstances.ts:8,44` | `Controllers/API/Media/StageInstances.cs:259,263` | Upstream per-channel 5 min `setTimeout` when no speakers; native 15 s sweep of empty stages | PORTED, different mechanism |
| guild-room cache expiry | `src/database/voice/GuildRooms.ts:34` (new in e9d; absent at the pin) | `Controllers/API/Guilds/GuildRooms.cs` (`RoomLifetime` 1 h) | In-memory room keep-alive | OUT OF SLICE, not re-audited |
| push dispatcher | `src/api/util/utility/webPush.ts:85` | `Controllers/API/Community/PushDispatcher.cs:55` | 10 s poll over mentions; VAPID-gated on `enabled && externalRequests.thirdParty` (`VapidSettings.Read`, `WebPushDevices.cs:328-344`); RFC 8188 aes128gcm payload encryption and ES256 VAPID signing are implemented in the same file (`WebPushPayload`, `VapidToken`). Its header comment still says encryption is not implemented - stale comment, not behaviour | PORTED |
| token file check / collectibles refresh | `src/util/util/Token.ts:426`, `src/util/util/Collectibles.ts:403` | not audited in this slice | 60 s / catalog TTL. e9d adds `age_restricted_until` to the token select and sign-in block; native already implements it (`AgeVerification.cs`, `0031_latest_parity.sql`) | OUT OF SLICE |

## Round 2 (gating gaps)

1. **rate-limit-prune gating.** Upstream's jobs host calls `pruneRateLimits()` with no enabled check; only the API process gates its own timer (`RateLimit.ts:296`, inside the `if (!enabled) return` of `initRateLimits`). Native therefore keeps the worker always on and now also runs `DELETE FROM dbo.rate_windows WHERE expires_at <= SYSUTCDATETIME()`, so both stores are pruned when `Spacebar:Limits:Rate:Enabled=false`. `background_sweeps_contract.py` seeds an expired `rate_windows` row with rate limiting disabled and asserts it is gone.
2. **Idle status-metrics flush.** `StatusMetrics.EnsureRotation` runs a timer every rotation period; `FlushDue` persists any bucket whose start + bucket length has passed, even with no later request. Bucket length and rotation are now configurable (`Spacebar:Status:MetricsBucketSeconds`, `MetricsRotationSeconds`; defaults 300 s / 60 s). The contract sets 2 s / 1 s, makes one timed `/api/v9/gateway` request, then waits for a `dbo.api_response_metrics` row without any further traffic.
3. **Cloud-upload scheduled-message hold.** Not applicable: `ScheduledMessage` has no payload/attachments column, so no scheduled row can name an upload (table row above).
4. **Game/stream badge tallies.** Every upstream sampler job exists natively: the game-time sampler writes `user_activity_stats`, and the stream-time sampler runs but only keeps seconds in-process. No job is missing. Persisting stream seconds belongs to `VoiceMaintenance.cs`, outside this round's owned files.

## Registration wiring checked

- `Util/Operations/SpacebarOperations.cs:31` -> `RateLimitPruneWorkerRegistration.Register`.
- `Controllers/API/Media/MediaEndpoints.cs:16-18` -> attachment, image, cloud sweepers.
- `Controllers/API/Chat/ChatEndpoints.cs:73` -> message purge (thread archiver and poll expiry start from the same map).
- `Controllers/API/Community/CommunityEndpoints.cs:19` -> discovery indexer.
- `Controllers/API/Accounts/AccountEndpoints.cs:18` -> temporary sessions.
- `Gateway/GatewayEndpoints.cs:18` -> presence sweep and game-time sampler.
- `Program.cs:34-40` -> push dispatcher, AFK mover, stream sampler, official delivery, scheduled messages, insights rollup, raid cleanup.
- `StartupCallState.Wipe` is awaited from `Program.cs:168` before the host listens.

## Jobs found / missing / ported

- Named jobs audited: **14/14 present** (attachment, image, cloud, message purge, thread archiver, rate-limit prune,
  temporary sessions, official delivery, presence, activity-instance, game-time, scam-list, status sampling, discovery).
- Missing: **0**.
- Ported this pass: **2** - the 60 s status-metrics rotation timer (`StatusMetrics.EnsureRotation`,
  `StatusMetrics.cs:125`), which upstream `startStatusMetrics` owns and native lacked, and the hourly
  guild-insights catch-up (`GuildInsightsRollupService.RollupPendingAsync`, `GuildThemes.cs:299`) replacing the
  midnight-only run. Both keep the in-process gate used by the other sweeps.
- Test hook: `Spacebar:Insights:RollupIntervalSeconds` / `RollupInitialSeconds` override the 60 min / 15 s defaults; the
  contract sets 2 s / 0 so it can observe two ticks.

## Files

- Modified by this pass: `Spacebar.API/Controllers/Admin/StatusMetrics.cs` (rotation timer, idle-flush
  config overrides), `Spacebar.API/Controllers/API/Guilds/GuildThemes.cs` (hourly catch-up rollup),
  `Spacebar.API/Util/Operations/RateLimitPruneWorker.cs` (prunes `rate_windows` too), and
  `Test/Spacebar.Server/contracts/background_sweeps_contract.py` (+5 observations).
- No new worker file was needed; every named job already had one.
- No route handler owned by another worker was changed. Other files in `git status` are concurrent workers' edits.

## Contracts

DLL: `D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\jobs\bin\Spacebar.API\debug\Spacebar.Server.dll`
(`dotnet build Spacebar.sln --artifacts-path ...\artifacts\jobs`: **0 errors**, 31 warnings), with
`PYTHONPATH=D:\Users\Administrator\AppData\Local\Temp\opencode\pyfix`. All runs used disposable `ZircordCheck*` LocalDB instances.

| Contract | Result |
| --- | --- |
| `background_sweeps_contract.py` | **PASS: 12** background sweep observations (message purge, temporary sessions, legacy rate-limit row, stored rate window with limits disabled, discovery terms, attachment held/unheld, image referenced/unreferenced, cloud file kept row, rollup ledger/prune/second tick, idle status-metrics flush) |
| `admin_staff_workers_contract.py` | **PASS: 66** admin staff/site/worker HTTP checks |
| `guild_depth_contract.py` | **PASS: 160** guild depth HTTP checks (round 1; not re-run this round) |

An earlier rebuild failed while concurrent subagents had `AccountRecovery.cs`, `StatusEndpoints.cs` and
`GuildClientRemainder.cs` mid-edit; after they settled the solution built cleanly and all three contracts were
re-run against the rebuilt DLL with the status-metrics and rollup changes in place.

Pin-resolution pass (JOB-01, 2026-12-09): no code was changed and no contract was re-run; the only changes are
to this finding and `.opencode-findings/unverified-register.md` (copied to `docs/parity/`).

## Round 3 (jobs closure, 2026-12-09)

Pin (JOB-01): `5ca66ac3` is resolvable in `...\Temp\opencode\discord-oss-full`. Diffing
`workers/api/src/jobs.ts` and every job source cited above between `5ca66ac3` and `e9d908f3` gives
two changed files and no job-list change:
  * `src/api/middlewares/RateLimit.ts` - safety-hub age-verification exemptions and their anonymous
    limits (the prune body is identical);
  * `src/api/util/handlers/ScheduledMessages.ts` - one `attachmentCount` argument on the send path
    (native scheduled messages carry no payload attachments, see the cloud-uploads row).
No job was added, removed or re-cadenced at the pin, so the per-job table above holds for both trees.

Media queue producers: `Util/Operations/SweepProducers.cs`, ensured by the attachment and image sweep
workers, installs the upstream-equivalent triggers - AFTER DELETE on `attachments` and
`attachment_holds`, and one UPDATE/DELETE trigger per image column in upstream's IMAGES list plus
`users.recent_avatars`. The contract deletes a real attachment and replaces a real avatar, follows the
queued path and asserts the files are swept while the current avatar is kept. Known difference: SQL
Server does not fire triggers for foreign-key cascades, so an attachment removed by the message cascade
is not queued; that path needs `Spacebar.DbModel/Sql/0002_delete_actions.sql` (parent-owned).

Announcement lease renewal: `OfficialDeliveryWorker` renews `next_retry_at` on a separate connection
every `Spacebar:Announcements:DeliveryHeartbeatSeconds` (default 30 s) against a
`DeliveryLeaseSeconds` claim (default 600 s), mirroring the heartbeat in `announcementDelivery.ts`.
The contract holds a TABLOCKX on `messages`, lets a delivery block past the initial 3 s lease, and
asserts the token and attempt count do not change and the lease is still in the future; after the lock
releases the announcement is delivered exactly once.

Contracts (artifacts `...\artifacts\jobs3`, disposable `ZircordCheck*`):
`background_sweeps_contract.py` **PASS: 24** (was 16). New observations: attachment producer, image
producer (old file removed, current kept), scam-list refresh from a loopback stub (official host
filtered, `FetchedAt` set), announcement lease not taken over, heartbeat renewed, delivered once.

Other contracts re-run against the same DLL: `voice_powerups_contract.py` **PASS: 64**,
`admin_surface_contract.py` **PASS: 254** (47 routes), `gateway_delivery_contract.py` **PASS: 9**
(with the pyfix `PYTHONPATH` for the LocalDB temp-directory ACL), route coverage
`--strict --mounted` **359/359** and `--strict --discord-oss` **849/849**.
`scheduled_events_contract.py` initially failed at line 129 on guild visibility
(outsider 404/10007 vs 403); after concurrent guild edits settled it passes 116 checks.

## Trigger/OUTPUT regression fix (2026-12-09)

The queue-producer triggers made SQL Server reject every `OUTPUT` without `INTO` that targets a
triggered table (error 334). Fixed without dropping producer coverage:

- `Spacebar.DbModel/SpacebarDbContext.SchemaGapClosure.cs`: six more `HasTrigger` annotations
  (Attachment, Member, Role, Application, Webhook, GuildScheduledEvent), so EF's SaveChanges uses
  `OUTPUT ... INTO` on those tables.
- 18 raw statements converted to `DECLARE @out TABLE(...); ... OUTPUT ... INTO @out ...; SELECT ... FROM @out;`:
  AccountRecovery 4, AuthHardening 4, Authentication 1, TotpManagement 1, StandingAndAppeals 1,
  WebAuthnEndpoints 1, BackupCodes 1, ThreadsMembers 1, MessageWrites 1, BotsAndAuthorization 2.
  (The two E2eeEndpoints channel statements were already converted by another worker.)
- `Util/Operations/SweepProducers.cs`: every `image_file_deletes` insert is now
  `SELECT ... FROM (SELECT DISTINCT ...) candidate WHERE NOT EXISTS (...)`, so two triggers or an
  UPDATE+DELETE cannot insert the same path twice (duplicate `pk_image_file_deletes`).

Re-run against the same DLL: `background_sweeps` **PASS: 24**, `scheduled_events` **PASS: 116**,
`admin_users_config` **PASS: 63**, `ip_identity` **PASS: 93**, `cdn` **PASS: 176**,
`chat_depth` **PASS: 89**, `user_safety` **PASS: 97**, route coverage **359/359** and **849/849**.
`guild_depth` gets past `/mfa/finish` (the error-334 site) and now fails only at line 571: an
MFA-level guild kick without a second factor returns 204 where the contract expects 403/60003.
That is a Guilds permission-gate difference in another worker's area, not a jobs/trigger change.

## Remaining `unverified:`

- Pin `5ca66ac3` is **resolved** (JOB-01): fetched into `...\Temp\opencode\discord-oss-full`, `git cat-file -t` =
  `commit`. Every job source cited here was re-compared against that tree; the four named jobs (official delivery,
  status metrics, push dispatcher, voice maintenance) have byte-identical sources at the pin and `e9d908f3`.
- `unverified:` cross-process job leases. Native workers use an in-process gate; upstream uses `job_leases` /
  `pg_try_advisory_xact_lock` per job. Multi-host double-work was not exercised.
- `unverified:` the exact 60-minute rollup default (the contract overrides it to 2 s) and the multi-host lease for
  rollups (upstream's jobs host wraps the run in an advisory lock; native uses an in-process gate).
- Stream-time badge persistence is resolved (register JOB-04): `VoiceStreamTimeSampler` now writes
  `dbo.user_activity_stats.streaming_seconds` for consenting users and `voice_powerups_contract.py` asserts it. The
  game-time sampler's `user_activity_stats` write is still not contract-asserted.
- Scam-list refresh is resolved (register JOB-05): the contract serves the list from a loopback stub and
  asserts the parsed domains, the official-host filter and `FetchedAt`.
- `unverified:` presence broadcast fan-out details (the gateway behavior contract was not in this slice's run set).
- Push dispatcher payload encryption and gating are resolved (register JOB-07): `PushDispatcher.cs` implements
  aes128gcm encryption + ES256 VAPID, and `VapidSettings.Read` gates on `externalRequests.thirdParty` and
  `security.webPush.enabled`; `web_push_contract.py` covers it. Its header comment claiming encryption is absent is stale.
- Rate-limit prune gating is resolved: the jobs host prunes unconditionally and the contract asserts both tables are pruned with rate limiting disabled. The API's own timer remains enabled-gated, as upstream.
- Announcement lease renewal is resolved: the worker renews every 30 s (configurable) and the contract
  asserts no takeover past the initial lease. Remaining differences: one delivery at a time (upstream
  runs four) and the cross-process leases for the scheduled-messages, poll-expiry and thread-archiver
  jobs (`jobs.ts` wraps each in an advisory lock; native runs them unleased in every host).
