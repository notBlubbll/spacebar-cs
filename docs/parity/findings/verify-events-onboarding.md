# Events / Stage / Onboarding parity sweep

Upstream: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c` (pin `5ca66ac3`), read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`: `scheduled-events.ts`,
`onboarding.ts`, `onboarding-responses.ts`, `database/voice/{ScheduledEvents,StageInstances}.ts`,
`database/entities/{Guild,GuildScheduledEvent}.ts`, `cdn/routes/guild-events.ts`,
`schemas/api/guilds/GuildManagement.ts`, `schemas/api/users/Member.ts`, `api/util/utility/fieldCaps.ts`.

Native tree: `spacebar-cs-snapshot` only. Nothing committed or pushed by this sweep.

## Files

| File | State |
| --- | --- |
| `Spacebar.API/Controllers/API/Community/ScheduledEventsEndpoints.cs` | edited (image endpoint, non-numeric counts, audit `location`) |
| `Spacebar.API/Controllers/API/Community/ScheduledEventsUsers.cs` | edited (RSVP coercion, `with_member` projection, counts overload) |
| `Spacebar.API/Controllers/API/Guilds/Onboarding.cs` | edited (PUT merge, bounded `GUILD_UPDATE`, per-ID caps, audit removed) |
| `Test/Spacebar.Server/contracts/scheduled_events_contract.py` | edited (image checks; explicit non-manager precondition; delete-403 check) |
| `ScheduledEventsExceptions/Validation/Lifecycle.cs`, `Media/StageInstances.cs`, `DbModel` entities | reviewed, unchanged |

## Permission gate (media-worker report)

Upstream `scheduled-events.ts` `assertCanManage`:

- **create**: `MANAGE_EVENTS` **or** `CREATE_EVENTS`.
- **edit/delete**: `MANAGE_EVENTS` **or** (`CREATE_EVENTS` **and** `creator_id == caller`).

Native `ScheduledEventsEndpoints.Manage` (bits `1<<33` / `1<<44`) implements exactly this and is
called on create (no item), patch and delete (with item). **It was already correct; no server
change was needed.**

The media worker's `viewer` got 200 because upstream's default `@everyone` role itself carries
`CREATE_EVENTS`: `src/database/entities/Guild.ts:553` creates it with permissions
`2248473465835073` (bit 44 set; the native guild-create default now matches that upstream value,
documented in `verify-guilds-core.md`). The contract's "viewer is a non-manager" premise was stale,
not the server. The contract now clears bits 33/44 from `@everyone` before asserting 403 (so it
tests the gate, not the default role), and also asserts a `CREATE_EVENTS` non-creator gets 403 on
DELETE of another creator's event.

## Earlier fixes in this sweep

| Feature | Fix |
| --- | --- |
| Event image upload | `POST /guilds/:id/scheduled-events/:event_id/images` (multipart) writes `guild-events/{eventId}/{md5}` through `MediaStore`, stores the hash on the event, dispatches `GUILD_SCHEDULED_EVENT_UPDATE` + audit `101`, returns `{id,content_type,size,url}`; GET/list expose `image`. |
| Onboarding PUT | Merges the body over the stored onboarding row (upstream semantics) instead of resetting omitted fields. |
| Onboarding `GUILD_UPDATE` | Emitted with a bounded single-query `dbo.guilds` projection when `features` change (full `LoadGuild` payload timed out). |
| Counts with a non-numeric event id | Unconstrained route returns `200 {guild_scheduled_event_count:0, guild_scheduled_event_exception_counts:{}}`. |
| RSVP response | Coerces like upstream (`Number(response) === 0 ? 0 : 1`). |
| `with_member` projection | Expanded to the public-member fields available in the schema + `user`. |
| Onboarding audit rows | Removed (upstream onboarding writes none). |
| Onboarding ID caps | 20-char per-ID cap enforced. |
| Event audit `location` | Diffs `entity_metadata.location` under the upstream `location` key. |

## Contracts (clean worktree at HEAD `0f6371f` + the contract edit above)

| Contract | Result |
| --- | --- |
| `scheduled_events_contract.py --capacity --sweep` | **PASS: 193** scheduled-event HTTP checks, plus concurrent RSVP/limit checks |
| `onboarding_contract.py` | **PASS: 38** |
| `space_home_contract.py` | **PASS: 51** |
| `guild_depth_contract.py` | **PASS: 173** |

Build: `dotnet build Spacebar.sln --artifacts-path ...\artifacts\events-verify3` - succeeded, 0 errors.
(The shared tree was being edited concurrently, so the run used a detached worktree of `HEAD`.)

CDN note (corrects the first version of this file): `guild-events` POST/GET/DELETE are already
registered in `Media/CdnCatalogRoutes.cs`, so the returned image URL resolves; no Media change is
needed.

## unverified:

- Gateway payload/order for `GUILD_SCHEDULED_EVENT_*`, `STAGE_INSTANCE_*`, `GUILD_MEMBER_UPDATE` and the bounded `GUILD_UPDATE` (no gateway contract asserts them).
- Recurrence `step`: all four upstream frequencies are implemented and were read against `ScheduledEvents.ts#step`; only `frequency: 3` is exercised by the contract.
- JSON `image` data URI on event create/patch still returns `501`; only the multipart endpoint stores images.
- `onboarding_responses_seen` value ranges, emoji-object caps, and partial-body onboarding merges have no HTTP assertion.
- Exception-ID strictness (native 404s and cleans occurrence RSVPs where upstream does not) is kept because the contract asserts the post-delete 404.

## Round 3

| Item | Result |
| --- | --- |
| JSON data-URI `image` on create/patch | `Apply` no longer rejects/clears it. `ApplyImage` decodes through `AccountEndpoints.SaveGuildImage(http,"guild-events",eventId,...)` (the same profile-image validator), writes `guild-events/{eventId}/{hash}`, stores the hash on the event and deletes a replaced/cleared file after the row saves. The multipart images endpoint now deletes its replaced file too. GET/list project the hash, and `/cdn/guild-events/{eventId}/{hash}` serves it (`CdnCatalogRoutes`), asserted end to end. |
| Recurrence execution | Upstream does **not** materialize occurrences. `step`/`nextOccurrence` are used only when a recurring event completes (`ScheduledEvents.setStatus` rolls the same row to the next future occurrence and resets to SCHEDULED/entity_id null) and to seed exception counts. Native matches: `ScheduledEventsLifecycle.SetStatus` + `ScheduledEventsValidation.Next/Step`. No expansion/scheduling of extra rows was added because upstream has none; only the stored rule is exposed. |
| Gateway assertions | `gateway_behavior_contract.py` now opens an owner socket, creates/edits/deletes an external event over HTTP and decodes `GUILD_SCHEDULED_EVENT_CREATE` (id/guild_id/creator_id/status/entity_type/entity_metadata/image/exceptions), `_UPDATE` (id/guild_id/name) and `_DELETE` (id/guild_id). |

### Contracts (shared tree build, artifacts `...\artifacts\events-r3`)

| Contract | Result |
| --- | --- |
| `scheduled_events_contract.py --capacity --sweep` | **PASS: 208** (the sweep poll loop makes the count vary run to run) |
| `gateway_behavior_contract.py` | **PASS: 38** (includes `PASS: GUILD_SCHEDULED_EVENT_CREATE/UPDATE/DELETE payloads`) |
| `onboarding_contract.py` | **PASS: 38** |

The shared tree compiled cleanly for this run (0 errors). The contract-side gateway change also required the concurrent gateway READY work present in the shared tree; a HEAD-only worktree lacks it.

### Round 3 `unverified:`

- Non-daily recurrence is still only read against upstream; the contract exercises `frequency: 3`.
- AVIF data-URI images are rejected because `MediaContent.Detect` cannot identify AVIF (same limitation as the rest of the media pipeline).
- The gateway assertion checks dispatch payload fields, not `GUILD_SCHEDULED_EVENT_USER_ADD/REMOVE` or exception dispatches.
- The data-URI size cap follows `cdn_maxAttachmentSize` through `DecodeProfileImage`; no oversized-upload assertion was added.


---

# Follow-up: recurrence, gateway dispatches and oversized image (subagent pass)

Built from `HEAD` + this worker's files at `artifacts\subagent-iso` (0 errors), disposable
`ZircordCheck*` only. Nothing committed or pushed.

| Item | Upstream | Result |
| --- | --- | --- |
| Recurrence `step` for every frequency | `src/database/voice/ScheduledEvents.ts:28-72` | `scheduled_events_contract.py` now rolls a recurring event on completion for daily (`frequency 3, interval 1`), weekly (`2/1`), biweekly (`2/2`), monthly (`1/1`) and yearly (`0/1`), asserting the exact next timestamp, the preserved one-hour duration, `status=1` and a future start. The client's 1-based labels map to the API's 0-based enum as 1 daily -> 3, 2 weekly -> 2, 3 biweekly -> 2/interval 2, 4 monthly -> 1. |
| `nextOccurrence` on completion | `src/database/voice/ScheduledEvents.ts:111-145` | Same block: each case is completed through SCHEDULED -> ACTIVE -> COMPLETED and read back; the daily event created earlier also asserts exactly +1 day. |
| Gateway dispatches | `src/api/routes/guilds/#guild_id/scheduled-events.ts:166-170,191,372,408,428,443` | `gateway_behavior_contract.py` now decodes `GUILD_SCHEDULED_EVENT_USER_ADD` (create RSVP and explicit PUT), `GUILD_SCHEDULED_EVENT_USER_REMOVE` (DELETE), and `GUILD_SCHEDULED_EVENT_EXCEPTION_CREATE/UPDATE/DELETE`, checking the payload ids and cancellation flag. **PASS** line: `GUILD_SCHEDULED_EVENT_CREATE/UPDATE/DELETE, USER_ADD/REMOVE and EXCEPTION_CREATE/UPDATE/DELETE payloads`. |
| Oversized data-URI image | `src/util/util/cdn.ts:87`, `src/util/config/types/CdnConfiguration.ts:8` | `scheduled_events_contract.py` lowers `cdn_maxAttachmentSize` to 1024 and asserts an otherwise valid PNG data URI is rejected with 400 before decoding, then restores the setting. |
| MED-10 image URL end to end | `cdn/routes/guild-events.ts` | Already asserted in the same contract: the upload's `url`, the stored hash on GET/list, and the raw `/cdn/guild-events/{event_id}/{hash}` bytes all resolve. |

## Contract results

| Contract | Result |
| --- | --- |
| `scheduled_events_contract.py` | **PASS: 116** scheduled-event HTTP checks, plus concurrent RSVP/limit checks |
| `scheduled_events_contract.py --capacity --sweep` | **PASS: 232** scheduled-event HTTP checks, plus concurrent RSVP/limit checks |
| `onboarding_contract.py` | **PASS: 38** |
| `gateway_behavior_contract.py` | The new scheduled-event dispatch block passes, but the full contract still exits 1 in the later bot-intent identification (`4014 Disallowed intent(s)`, `Gateway/**` outside this worker's ownership). |

## Remaining `unverified:`

- `unverified:` the full gateway contract run is red on the unrelated bot-intent 4014 (Gateway worker owns it); the scheduled-event dispatch assertions themselves pass.
- `unverified:` AVIF data-URI images are still rejected because `MediaContent.Detect` cannot identify AVIF (media pipeline limitation).

