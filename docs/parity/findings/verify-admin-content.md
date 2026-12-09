# Verify: admin content, automod, reports, site pages

Snapshot: `spacebar-cs-snapshot` (server-cs layout). Reference: discord-oss `e9d908f3` / `5ca66ac3`.
Nothing was committed or pushed.

## Owned files

`AdminPublishing.cs`, `AdminHelp.cs`, `OfficialCommunications.cs`, `OfficialDeliveryWorker.cs`,
`StatusEndpoints.cs`, `StatusMetrics.cs`, `PublicSitePages.cs`, `AdminAutomod.cs`,
`AdminUsersAndConfig.cs`, `ReportIntake.cs`, `RaidProtection.cs`, `InstanceAutomod.cs`.

## Round 1: status surface

All in `StatusEndpoints.cs`.

| Feature | Upstream | Native before | Fix |
| --- | --- | --- | --- |
| Incident JSON | `serializeIncident` includes `components` and sorts `incident_updates` newest first | `components` missing, updates unsorted | Added both (the status page JS calls `incident.components.map`). |
| `GET /admin/status/components` | Bare component array | `{components}` | Bare array. |
| Component create | `position` defaults last+1; `validateComponentGroup` | Always 0; any group accepted | Default last+1; `ValidateGroup` (self, unknown, nested, has children) on create/patch; names/descriptions trimmed. |
| Component delete | Clears the id from incidents, un-groups children | Plain delete | Same. |
| `GET /admin/status/incidents` | `{total, incidents}` with limit/offset | `{incidents}` only | Added total + offset. |
| Incident create | `body`, `component_status`, filtered ids, `resolved_at` | `message`, no filtering, ignored component status | `body` (legacy `message` fallback), component_status, filtering, resolved_at. |
| Incident delete/resolve | `releaseComponents` | Components stayed | Release on delete and resolve. |
| `POST .../updates` | Append, move status, resolved_at, release/set components, return the incident (200) | Prepended, returned only the update (201) | Rewritten. |
| Summary | `page.url` = frontPage; empty updated_at = epoch | Origin; year 0001 | `FrontPage` setting; Unix epoch. |

## Round 2: raid, status metrics, branding

| Feature | Upstream | Native | Fix |
| --- | --- | --- | --- |
| Metrics mounting | `Server.ts` `api.use(recordApiResponseTime)`: only `/api` | Middleware ran for every request | `StatusMetrics.Timed` now requires `/api` (after version folding). |
| Metrics flush on read | `getStatusMetrics` reads stored buckets only | Force-flushed the open 5-minute bucket on every read | Removed; the 60s rotation timer flushes closed buckets. |
| Metrics DB handle | Always available | Only resolved on the metrics route | `App.Seen(http)` on each timed request. |
| Discovery | `buildInstanceDiscovery` | Literal version `"native"`, hard-coded age/approval, no regions | Assembly version, absolute icon URL with a version query, `minimum_age` (default 13), `approval_required`, `join_reason` (20..1000), configured voice regions, trimmed contact email. `max-age=300` kept. |
| Wordmark / email images | `instanceIcon()` = client.icon ?? general.image; `instanceLogo()` = client.logo | Always the embedded logo | `general_image` / `client_logo` (host config then dbo.config) used as a redirect when they are http(s) URLs; wordmark SVG now carries the icon like `wordmarkMarkup`. Embedded logo remains the fallback and for `/static/email/icon.png`. |
| Raid incident columns | `RaidIncident` (kind, user_ids, last_event_at, event_count, deleted_messages, invite_code, details, actions, ended_by) | Only type/status/started_at/paused_until/affected_users/metadata | `Spacebar.DbModel/Sql/0047_raid_schema.sql` adds the upstream columns (keeps the legacy ones; the contract seeds them). New writes fill both. |
| Raid admin JSON | `serializeIncidents`: kind, live (10 min idle), user_count, invite_code, details, actions, ended_by, users | No last_event_at/actions/details/ended_by; `live` = open only | Serializer emits the upstream fields (plus legacy `metadata`/`paused_until`) and `live` uses the 10-minute idle rule. GET keeps the native `incident` wrapper and adds the upstream top-level fields and `users`. |
| Raid actions | Appended to `incident.actions` | Only written to `instance_automod_log` | Appended to `actions` (and `deleted_messages` for message deletion). End stamps `ended_by`. |
| Join raid detection | `recordGuildJoin` on member join | `OnGuildJoinAsync` had no callers | Called from `GuildMembers.AddMember` (every join path: invite, discover, join request, auto-join) with the invite code. `RaidProtection` now also counts joins per invite (`InviteJoinThreshold`) and awaits incident logging on the shared connection. |

## Contracts

Run with `PYTHONPATH=...\pyfix`, disposable `ZircordCheck*` LocalDB only, against
`...\artifacts\verifycopy\bin\Spacebar.API\debug\Spacebar.Server.dll`.

| Contract | Result |
| --- | --- |
| `admin_content_contract.py` | **PASS: 193** |
| `admin_automod_contract.py` | **PASS: 122** |
| `user_safety_contract.py` | **PASS: 84** |
| `automod_policy_contract.py` | **PASS: 118** (the earlier 409 on `POST /guilds/{id}/roles` is gone) |
| `admin_staff_workers_contract.py` | **PASS: 66** (includes the new well-known assertions) |

The live snapshot could not be built for most of this pass: concurrent workers left
`PushDispatcher.cs`, `SpacebarEvents.cs` and `SpacebarSessions.cs` uncompilable at different
moments. To get a stable DLL I copied the snapshot to a temp tree and made two one-line compile
fixes there (an accessibility modifier on `PublishToGuild`, and `.Identity.UserId` in
`FindUserAsync`); nothing in the snapshot was edited for those. The copy was deleted afterwards.

## Remaining `unverified:`

- ~~`unverified:` DM raid detection~~ **stale**: `RaidProtection.OnDmSentAsync` is called from `Chat/MessageWrites.cs` `RecordDmSent` (one call per mutual guild), so DM raids are wired.
- ~~`unverified:` mention raid and spam-wave detection~~ **stale**: `Chat/MessageWrites.cs` `RecordMentionRaid` calls `RaidProtection.OnMentionSpamAsync` for a triggered guild MENTION_SPAM rule; `TypeMentionRaid`/`MentionRaidThreshold` are in use. `spam_wave` still has no producer.
- `unverified:` join-rate scaling (`joinThresholdScale`): the join threshold is not scaled by the guild's usual join rate or member count.
- `unverified:` `dbo.raid_events` has no upstream counterpart and is not written by the port.
- `unverified:` raid incident id/type mapping: `kind` is the legacy `type` column, `user_ids` is `affected_users`; there is no separate upstream-named column.
- `unverified:` invitation pause enforcement: the join path does not consult `RaidProtection.AreInvitesPaused` (upstream pauses through `guild.incidents_data`); detection now runs but the pause is advisory.
- `unverified:` `InstanceAutomod.CheckMessageAsync` is a custom 8-rule window engine rather than a port of `SpamDetector`/`matchAutomod`.
- `unverified:` `StatusMetrics` still records aborted requests (upstream hooks `finish`) and is resolved per request rather than at startup.
- `unverified:` file-path branding images (only http(s) URLs are served) and `/developers` activity host.
- `unverified:` announcement attachments/spool: native announcements are text-only.
- `unverified:` `AdminUsersAndConfig` experiments/settings/invite detail shapes (`admin_users_config_contract.py` was not run in this pass).
- `unverified:` `ReportIntake` resolver branches beyond the types `user_safety_contract.py` submits.

## Round 3: reusable slur predicate

- `InstanceAutomod.MatchesSlur(string? text, IReadOnlyCollection<string>? allowList = null, bool includeSoftA = true)` is now public. It delegates to the same private `MatchSlur` (NFKC folding, confusables, hard-r/soft-a regexes, allow-list subtraction) and records or acts on nothing, so report/automod behaviour is unchanged.
- `POST /api/admin/automod/test` also returns `slur: { matched }`, computed with the configured allow list and soft-a switch, so the registration join-reason check and the contract share one classification.
- `admin_automod_contract.py` now asserts the sample text is not a slur, that an obfuscated hard-r is classified, that adding it to the allow list clears the classification, and that a benign word is not classified.
- Contracts on the snapshot build (`admincontent3`): `admin_automod_contract.py` **PASS: 128**, `automod_policy_contract.py` **PASS: 118**, `admin_content_contract.py` **PASS: 193**.

## Round 4: E2EE revocation on admin session logout / password reset

- `AdminUsersAndConfig.LogoutUserSessions` now calls `E2eeEndpoints.RevokeStaleE2eeDevices(db, userId, services, ct)` after the session delete commits (when at least one session was removed), matching `admin/users/#user_id/sessions/index.ts:85`.
- `AdminUsersAndConfig.PasswordResetUser` does the same after commit when `revoke_sessions` is set, matching `password-reset.ts` `revokeSessions`.
- Admin MFA delete is unchanged: `mfa.ts` does not revoke devices.
- `admin_users_config_contract.py` now seeds an active E2EE device bound to the target's session, asserts it becomes `revoked` after an all-session admin logout, and seeds a second device to assert it becomes `revoked` after an admin password reset with `revoke_sessions`.
- Contracts: `admin_users_config_contract.py` **PASS: 63**, `admin_staff_workers_contract.py` **PASS: 66** (run on a frozen temp copy because concurrent guild refactors left the snapshot uncompilable; the copy's only foreign repairs were the two missing `VisibleChannels`/`SaveGuildImage` references).

## Round 5: SpamDetector port, raid scaling/events/pause, contact spam

Reference discord-oss `e9d908f3`: `src/util/util/SpamDetector.ts`, `src/api/util/utility/automod.ts`,
`safety.ts`, `spamGuard.ts`.

- **SpamDetector port**: `Spacebar.API/Util/Security/SpamDetector.cs` is a line-for-line port of
  `SpamDetector.ts` (fingerprint, everyone/mention/flood/link/duplicate/burst/attachment/DM rules,
  per-rule windows, cooldowns, sweeps). `AutomodEnforcer` trigger 3 now uses its
  `spamFingerprint`/`recentSameContent` (the custom 8-rule window engine there is gone), and
  `InstanceAutomod.CheckMessageAsync`/`CheckDmAsync` run `Inspect`/`Contact`. Native engine
  sections map onto the upstream spam config via `ToSpamSettings`.
- **Join-rate scaling**: `RaidProtection.JoinThresholdScale` ports `joinThresholdScale`
  (six-hour exponential memory, 3x headroom, 0.005 member share). `ComputeJoinThresholdScale`
  is the pure half, exposed through `POST /admin/automod/test` `join_scale` for seeded histories.
- **raid_events**: already exists in `0004_e2ee_security.sql`; every incident write now inserts
  one `raid_events` row per affected account (join, DM and mention). No migration `0073` was needed.
- **Injectable detection**: `RaidProtection.ApplyConfig`/`Config` and `InstanceAutomod.ApplyConfig`
  are applied by `PATCH /admin/automod/settings`, so a contract lowers thresholds in-process.
  `POST /admin/automod/test` gained a deterministic `raid` script (joins/DMs/mentions) and a
  `spam` script that feeds a fresh `SpamDetector`.
- **Invitation pause**: `AreInvitesPausedAsync` (memory then `guild_raid_state.invites_paused_until`),
  `PauseInvites` and `ResumeInvites` are in `RaidProtection`. The persisted pause is asserted by
  `raid_contract.py`. The join hook that still has to consult it is
  `Spacebar.API/Controllers/API/Guilds/GuildMembers.cs:130` (`AddMember` -> `OnGuildJoinAsync`);
  that file belongs to the channels worker, so it was not edited.
- **ACC-09 contact spam**: `InstanceAutomod.CheckDmAsync` now runs the upstream contact heuristics
  (new-account hourly DM limit with known-contact exemption, per-kind open/friend windows,
  exempt account age, action switch) and applies timeout/suspend/hold; non-`log` results stay 429.

Contracts on the isolated `raid-build2` artifacts:
- `raid_contract.py` **PASS: 42** (join-scale seeded histories, join/DM/mention incidents,
  `raid_events`, pause state, all nine SpamDetector triggers, ACC-09 open/action/exempt branches).
- `automod_policy_contract.py` **PASS: 118**.
- `route_coverage.py --strict --mounted` **359/359**; `--strict --discord-oss` **849/849**.

Re-run on the current tree (`raid-build3`): `chat_accounts_extra_contract.py` **PASS: 75**,
`raid_contract.py` **PASS: 42**, `user_safety_contract.py` **PASS: 97**, `chat_depth_contract.py` **PASS: 89**.

- `chat_accounts_extra_contract.py` group-DM 403 was correct: discord-oss
  `src/api/routes/users/@me/channels.ts:68` throws `CANNOT_MESSAGE_USER` for a blocked recipient
  before the group branch's `checkContactSpam` (`:94`). The contract now asserts the refusal,
  unblocks the user, then creates the group.
- `admin_automod_contract.py` remains blocked only by the concurrent scam-list private-network waiver.
