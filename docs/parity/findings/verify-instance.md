# Instance, protocol and public pages parity sweep

Upstream reference: discord-oss `e9d908f3` (pin `5ca66ac3`), checkout at
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`. Work was confined to
`spacebar-cs-snapshot`; the old-layout tree was not touched. Nothing was committed or pushed.

Owned files swept: `InstanceEndpoints.cs`, `InstancePolicy.cs`, `ApiVersionPath.cs`,
`ClientCompatibility.cs`, `UserClientEndpoints.cs`, `ReportEndpoints.cs`,
`Community/PublicBlog.cs`, `Community/PublicSupport.cs`, `Util/Validation/**`,
`Util/Operations/**`.

## Fixed in this pass

| Area | Upstream | Native before | Fix |
| --- | --- | --- | --- |
| `GET /api/policies/instance` | `policies/instance/index.ts` returns `Config.get().general` verbatim: `instanceName, serverName, instanceDescription, frontPage, tosPage, privacyPage, guidelinesPage, correspondenceEmail, correspondenceUserID, image, instanceId` (`GeneralConfiguration.ts`) | Hand-built subset with `autoCreateBotUsers` and `serverName` defaulted to the public origin authority | `InstanceEndpoints.General` now emits every general field in declaration order and returns `serverName` raw |
| `GET /api/policies/instance/config` | `authentication:"optional"`: OPERATOR session gets the whole general config; any other session gets an empty body; anonymous gets the public subset, with `register_dateOfBirth_required` hardcoded `false` | Anonymous subset only, from the startup configuration snapshot; no session branch | `InstancePolicy.Config`: optional session, OPERATOR -> `General`, other session -> `Results.Empty`, anonymous -> subset read from live `InstanceSettings.PublicSettings`; limits recomputed per request through the DB-layered template |
| `GET /api/policies/instance/domains` | `api: (endpointPublic + "/api/").replace("//api/", "/api/")` | No normalization | Same `.Replace("//api/", "/api/")` |
| `GET /api/updates`, `GET /api/download` | `assertMaxLength("platform", platform, 32)` before the required check (one array value max); missing -> `BASE_TYPE_REQUIRED`; `ClientRelease.findOneOrFail` -> `{code:404,message:"ClientRelease could not be found",request}`; download `res.redirect(release.url)` verbatim | No max-length check; 404 was `{message:"Not found",code:404}`; download rejected non-http(s) URLs with a 500 problem | `LatestRelease` now reads the raw query values, emits `BASE_TYPE_BAD_LENGTH` ("Must be 32 or fewer in length." / "Must have 1 or fewer values."), the upstream 404 body, and redirects to the stored URL without scheme validation |
| `GET /api/policies/stats` | `rights.hasThrow("VIEW_SERVER_STATS")` -> plain `HTTPError(403)` | `{code:50013,message:"Missing Permissions"}` | `{code:403,message:"You are missing the following rights VIEW_SERVER_STATS",request}` |
| `POST /api/reporting/user` | Accepts `user_id` **or** `reported_user_id`; only demands `user_id` when both are absent. `INVALID_REPORT_TYPE` message names the received type | Always demanded `reported_user_id`; message omitted the received type | `ReportEndpoints`: user report has no unconditional field, the either/or check runs after the switch, and the message is `Expected report type {type} but got {name}` |
| Validation contract | `Route.ts` keys `errors` by `instancePath.slice(1).replaceAll("/", ".")`; `maxLength`/`maxItems` -> `BASE_TYPE_MAX_LENGTH` "Must be N or fewer in length."; `minLength`/`minItems` -> `BASE_TYPE_MIN_LENGTH` "Must be N or more in length."; other keywords keep their Ajv code; `_ajvErrors` are camelCase Ajv objects and there is no `_ajvResolved` | Slash-joined keys, raw keyword codes and Ajv wording for length failures, PascalCase diagnostics, extra `_ajvResolved` | `ValidationErrors.cs` (and the Validation README) now match the upstream mapping and response shape |
| Rate buckets | `RateLimit.ts`: ip bucket `onlyAnonymous`, global bucket `onlyUsers`, error bucket `onlyIp` + `global:true` | Ip and global charged for every request; error header not marked global | `RateWindows.BeginAsync` charges ip only for anonymous callers and global only for authenticated ones; the error bucket reports the global header |

## Still open

These were found while reading the reference but are not fixed here; each is a real divergence from `e9d908f3`.

| Feature | Upstream | Native now | Why not fixed |
| --- | --- | --- | --- |
| `/.well-known/spacebar` | Current reference serves `/.well-known/discord-oss` from `buildInstanceDiscovery` (name, description, icon/logo, theme colour, version, support URL, captcha, API/CDN/gateway/voice endpoints) with `Cache-Control: public, max-age=300` | Serves `/.well-known/spacebar` and `/.well-known/spacebar/client` with the small legacy bodies | The checked-in `upstream-http.json` fixture and existing clients pin the `spacebar` path; `buildInstanceDiscovery` lives outside the owned files |
| `GET /api/experiments` | Optional auth: authenticated callers omit `fingerprint` and get `getUserExperiments` assignments; anonymous callers echo `X-Fingerprint` or generate `{snowflake}.{base64url(20)}` | Fixed `{fingerprint:"", assignments:[], guild_experiments:[]}` | No experiment engine is exposed in the owned files (the apex catalog is in `AdminUsersAndConfig.cs`) |
| `GET /api/scheduled-maintenances/upcoming.json` | `getStatusSummary()` filtered to `status === "scheduled"`, with `scheduled_maintenances` an array | `{page:{}, scheduled_maintenances:{}}` (object) | The real Status helper is private to `StubCosmetics.cs`, which is outside the owned files; `active.json` already uses it |
| `GET /api/collectibles-categories` (+ `/v2`) | Returns `Collectibles.categories()`; v2 returns `{categories, collections:[]}` | `[]`; v2 is not registered | No collectibles catalogue is wired into the owned files |
| Per-route rate table | `RateLimit.ts` `topLevelRouteLimits` (/, /healthz, /readyz, /static, /.well-known, /_spacebar/api..., /widget, public pages), anonymous buckets (/- , /experiments, /science, /track, /gateway, /download, /updates, /incidents, /scheduled-maintenances, /status, /policies, /auth/pride-badges, /auth/instance-invite, ...), writes-only expression/application/interaction/oauth2/report/read-state/stream/connection/attachment, self-only user writes, channel bucket for /stage-instances, user bucket for /messages, login bucket shared by appeal/mfa/forgot/reset/verify | Only the resource families and the buckets the rate contract observes are classified (`OperationRoutes.Classify`) | The 19k-line route table is large; changing every mount would need a dedicated pass and risks the currently passing buckets |

## Contracts

Run against the DLL built from this working tree (`artifacts/instance/.../Spacebar.Server.dll`) with
`PYTHONPATH=D:\Users\Administrator\AppData\Local\Temp\opencode\pyfix`, disposable
`ZircordCheck*` LocalDB instances only.

| Contract | Result |
| --- | --- |
| `admin_staff_workers_contract.py` | **PASS: 68** admin staff/site/worker HTTP checks |
| `admin_content_contract.py` | **PASS: 193** admin-content HTTP checks (includes public blog, support, Atom feed, votes) |
| `background_sweeps_contract.py` | **PASS: 7** background sweep observations |
| `latest_parity_routes_contract.py` | Passed on one run; a later run stopped at `POST /guilds/{id}/roles` with 409 `Conflicting guild operation` while a peer was editing guild roles (not an owned file) |
| `rate_limit_contract.py` | Login, register and guild-create buckets pass; the message-send assertion expects a 429 on the 11th send, but ten sends take ~15-19 s on this LocalDB, longer than the upstream 5 s window, so the window resets. This is a timing limitation of the environment, not a bucket-shape difference |

The checked-in `Test/Spacebar.Server/fixtures/upstream-http.json` was captured at
`fb69198` and still records the older `/api/policies/instance` (with `autoCreateBotUsers`),
`/config` (`register_dateOfBirth_required: true`), `/experiments` and
`/scheduled-maintenances/upcoming.json` bodies. `smoke.py --reference` will therefore report those
four entries after this pass; the fixture needs a fresh capture against `e9d908f3`.

The solution built successfully after the instance/validation edits (`0 errors`). A later full build
was blocked by concurrent peer edits in `AccountLifecycle.cs` / `UserEndpoints.cs` (outside this
worker's ownership), not by any owned file.

## Remaining `unverified:`

- `unverified:` `RateLimit.ts` per-route buckets beyond the six buckets the rate contract observes (the table above lists the known families).
- `unverified:` exact `limits.json` template keys versus the current `LimitConfigurations.ts` sub-configurations (only the top-level families were compared).
- `unverified:` public blog/support/help/status/legal/developer HTML beyond what `admin_content_contract.py` and the public-page checks assert.
- `unverified:` `ClientCompatibility` store/partner/hub-waitlist fixtures against fresh upstream captures (they come from embedded fixtures).
- `unverified:` Cloudflare / `X-Forwarded-For` trust-chain edge cases beyond `Util/Operations/ClientAddress.cs`.
- `unverified:` the `latest_parity_routes_contract` 409 (re-run once peers' guild-role edits settle).


---

# Follow-up: fixture refresh and deterministic rate contract

## Fixture refresh

`reference_responses.py` cannot be executed in this environment: the `e9d908f3` checkout
(`discord-oss-full`) has no `dist/api/Server.js` or `node_modules`, and there is no PostgreSQL
(`initdb`/`pg_ctl`). Its `REVISION` pin was updated from `fb69198` to
`e9d908f3d373fe4b18621e6862300739814c600c` so a future capture targets the current upstream.

The fixture was therefore updated by hand from the exact `e9d908f3` source in
`discord-oss-full` (git checkout), keeping every existing top-level path key and adding one:

| Fixture key | Change |
| --- | --- |
| `/api/policies/instance` | GeneralConfiguration now: `instanceName:"Discord OSS"`, `serverName:"localhost"`, `instanceDescription:null`, `privacyPage`/`guidelinesPage:null`, no `autoCreateBotUsers` |
| `/api/v9/policies/instance/config` | Current anonymous subset: `maxGuilds:200`, `maxCharacters:4000`, `register_dateOfBirth_required:false`, `register_password_required:true` (the rest unchanged) |
| `/api/policies/instance/limits` (added) and `/api/v9/policies/instance/limits` | Current `LimitConfigurations` defaults (user.maxGuilds 200, message.maxCharacters 4000, application only maxEmojis 100, channel.maxName 100, `rate.identify`, no age*/games routes, absoluteRate.register disabled, ...) |
| `/api/scheduled-maintenances/upcoming.json` | `page:{id,name,url,updated_at:"1970-01-01T00:00:00.000Z"}`, `scheduled_maintenances:[]` |
| `/api/updates` (added) | 400 `BASE_TYPE_REQUIRED` for `platform`, same body as `/api/download` |
| `/api/download`, `/api/policies/instance/domains`, `/api/policies/stats` | Unchanged; already match `e9d908f3` |

Not refreshed: `/api/experiments` (the anonymous `fingerprint` is random per request, so it cannot
be a stable fixture) and the `/.well-known/*` entries (the route is now `/.well-known/discord-oss`
with a `buildInstanceDiscovery` body). `upstream-routes.json` still pins `fb69198`, so
`route_coverage.py --mounted` cannot be pointed at `e9d908f3` without a fresh route inventory.

The refreshed fixture now exposes native gaps that the old fixture hid: native `limits.json`
still has `user.maxGuilds 1048576`, `message.maxCharacters 1048576`, `application.maxTesters`,
`channel.maxName 32`, `message.maxEmbeds 20`, `maxBulkDelete 1000`, no `rate.identify` and extra
age*/games routes; native branding is "Spacebar Instance" rather than "Discord OSS"; native
`upcoming.json` still returns an empty object for `page` and `scheduled_maintenances`. Those are
in `Resources/Assets/limits.json`, `InstanceSettings.cs` and `InstanceEndpoints.cs` respectively
(the first two outside this worker's ownership).

## Deterministic rate contract

`rate_limit_contract.py` keeps every upstream count and assertion, but the disposable host now
sets longer windows so a slow LocalDB cannot roll a window over mid-probe:
`Spacebar__Limits__Rate__Routes__Channel__Window=300`,
`...Routes__Ping__Window=300`, `...Routes__Cap__Window=300`,
`...Routes__Auth__Login__Window=600`. A `limited()` helper asserts the same rejection shape for
every bucket: status 429, a `retry_after` value, and `global: false`.

## Contracts (verified build)

Built from a detached worktree of `HEAD` plus this worker's six owned files, at
`artifacts\instance-verify` (the shared tree was mid-edit by other workers and did not compile).
All runs used disposable `ZircordCheck*` LocalDB instances.

| Contract | Result |
| --- | --- |
| `rate_limit_contract.py` | **PASS 6 checks** |
| `admin_staff_workers_contract.py` | **PASS: 68** |
| `latest_parity_routes_contract.py` | **PASS: 31 observations** |
| `background_sweeps_contract.py` | **PASS: 7** on the shared-tree build earlier; on the isolated `HEAD`+owned-files build it timed out waiting for the insights rollup ("insights rollup did not record the previous day") and one run hit a sqlcmd/LocalDB login timeout. The insights worker is outside this worker's ownership, so its in-progress fixes were not in the isolated build |

## Remaining `unverified:`

- `unverified:` a true `reference_responses.py` capture at `e9d908f3` (blocked: no built upstream, no PostgreSQL); the fixture above is source-derived.
- `unverified:` `route_coverage.py --mounted` against `e9d908f3` (its `upstream-routes.json` is still the `fb69198` capture).
- `unverified:` `/api/experiments` and `/.well-known/*` fixtures.
- `unverified:` native `limits.json` parity with the refreshed `/api/policies/instance/limits` fixture.


---

# Follow-up: limits asset and instance discovery

## `Resources/Assets/limits.json`

`/api/policies/instance/limits` is built from this embedded asset
(`InstancePolicy.Template()` reads `Spacebar.Server.API.Resources.Assets.limits.json`, then the
configuration/DB overlay runs), so the asset is the authoritative default source. It was
regenerated from the `e9d908f3` `LimitConfigurations`:

- `user.maxGuilds` 1048576 -> 200; `message.maxCharacters` 1048576 -> 4000;
  `message.maxEmbeds` 20 -> 10; `message.maxBulkDelete` 1000 -> 100; added
  `message.maxEmbedCharacters` 6000.
- `application` now only `maxEmojis: 100` (removed `maxTesters`, `commandLimits`).
- `channel`: `maxName` 32 -> 100, added `allowSlowmodeBypass`, `maxGroupDmRecipients`,
  `maxStaffGroupDmRecipients`.
- `rate`: added `identify {count:12, bot:60, window:60}`; removed the `ageAppealStatus`,
  `ageWallet` and `gamesDetectable` route entries (they are hardcoded anonymous limits, not part of
  `LimitConfigurations`).
- `absoluteRate.register.enabled` true -> false.

The embedded resource name is unchanged.

## Fixture-backed limits check

`admin_staff_workers_contract.py` now calls `check_limits_fixture()`: it parses the embedded
`limits.json` and asserts it equals `upstream-http.json["/api/policies/instance/limits"]["body"]`.
No live upstream or database is needed; with an empty configuration overlay the endpoint body is
exactly the template. It passes as part of the 68 checks.

## `/.well-known/discord-oss`

Already served in `PublicSitePages.cs:55` -> `Discovery` (`:169`) in this snapshot, outside this
worker's ownership. Its body already follows `buildInstanceDiscovery` (software/protocol/instance/
api/gateway/cdn/voice/registration/e2ee/links, `Cache-Control: public, max-age=300`). Remaining
field deltas against `e9d908f3`: `software.version` is `"native"` instead of `packageVersion()`;
`instance.icon` is `/static/logo.png` instead of `brandImageUrls().icon ?? appIconUrl(512)`;
`registration.minimum_age` is hardcoded 13 instead of `register.dateOfBirth.minimum`;
`join_reason` is null instead of the configured object; `approval_required` is false instead of
`register.requireApproval`; `voice.regions` is empty instead of `regions.available`;
`contact_email` is not trimmed. `captcha` is null, which is acceptable without a vendor. Not
edited because another worker owns that file.

## Contracts (verified build)

Rebuilt from the detached `HEAD` worktree plus this worker's owned files (and the regenerated
`limits.json`) at `artifacts\instance-verify`.

| Check | Result |
| --- | --- |
| `admin_staff_workers_contract.py` | **PASS: 68** (includes the limits fixture check) |
| `rate_limit_contract.py` | **PASS 6 checks** on the rerun; the first attempt hit a 500 when the disposable LocalDB instance was lost |
| `route_coverage.py --strict` | **355/356** documented method/path pairs; missing `DELETE /api/channels/{channel_id}/threads/ack` (threads area, outside this worker's ownership) |

## Remaining `unverified:`

- `unverified:` a true `reference_responses.py` capture at `e9d908f3` (no built upstream, no PostgreSQL here).
- `unverified:` `route_coverage.py --mounted` against `e9d908f3` (the route inventory is still the `fb69198` capture).
- `unverified:` the threads acknowledgement route above.
- `unverified:` `/.well-known/discord-oss` voice regions/captcha/registration fields listed above.
- `unverified:` `/api/experiments` fixture (random anonymous fingerprint).


---

# Follow-up: instance `unverified:` items (subagent pass)

Built from `HEAD` + this worker's files at `artifacts\subagent-iso` (0 errors). Disposable
`ZircordCheck*` LocalDB instances only; nothing committed or pushed.

| Item | Upstream | Result |
| --- | --- | --- |
| INST-02 / INST-10 limits key tree | `LimitConfigurations.ts` and every `subconfigurations/limits/*.ts` | `latest_parity_routes_contract.py` deep-compares the embedded `limits.json` to the refreshed `upstream-http.json` limits body and the served endpoint to the same tree (with this host's `rate.enabled=false`). Every key matches: application.maxEmojis; user.{maxGuilds,maxUsername,maxFriends,maxBio,maxPronouns}; guild.{maxRoles,maxEmojis,maxStickers,maxMembers,maxChannels,maxBulkBanUsers,maxChannelsInCategory}; message.{maxCharacters,maxTTSCharacters,maxReactions,maxAttachments,maxAttachmentSize,maxBulkDelete,maxEmbedDownloadSize,maxPreloadCount,maxEmbeds,maxEmbedCharacters}; channel.{allowSlowmodeBypass,maxPins,maxTopic,maxWebhooks,maxName,maxGroupDmRecipients,maxStaffGroupDmRecipients}; rate.{enabled,ip,global,error,identify,routes.*,auth.*}; absoluteRate.{register,sendMessage}; e2ee.*; gateway.* |
| INST-03 public page families | `routes_toplevel/{blog,support,help,status,terms,privacy,guidelines,developers}.ts` | `latest_parity_routes_contract.py` renders `/blog`, `/support`, `/support/search`, `/guidelines`, `/terms`, `/privacy`, `/tos` and asserts HTML plus `Cache-Control: no-cache`. `admin_staff_workers_contract.py` already covers `/status`, `/developers` and its assets. |
| INST-04 ClientCompatibility fixtures | `src/api/routes/store/**` | Blocked/deployment-only. See the capture command below. |
| INST-05 X-Forwarded-For trust chain | `src/gateway/util/ClientAddress.ts`, `src/util/util/networking/Cloudflare.ts` | New `client_address_contract.py`: with the default loopback-trusted list each forwarded address gets its own `/api/ping` bucket and the right-most untrusted hop wins over a forged prefix; with `TrustedProxies=10.0.0.0/8` the loopback peer is untrusted and every spoofed header shares the peer bucket. **PASS: 4 + 4 checks**. |
| INST-06 `latest_parity_routes_contract` 409 | route inventory | Re-ran after the guild-role work: **PASS: 40 latest-parity route observations**. |
| INST-07 true fixture capture | `e9d908f3` | Deployment-only (no built upstream, no PostgreSQL here). Exact command below. |
| INST-08 `route_coverage --mounted` at `e9d908f3` | `e9d908f3` route inventory | Still blocked: `upstream-routes.json` is the `fb69198` capture. `--strict --mounted` against that capture is **359/359**; `--strict --discord-oss` is **849/849**. |
| INST-09 `/api/experiments` | `src/api/routes/experiments.ts:8-18` | Seeded `X-Fingerprint` is echoed; without it a `{snowflake}.{base64url(20)}` fingerprint is generated; an authenticated caller omits the fingerprint and gets `getUserExperiments`. Asserted in `latest_parity_routes_contract.py`. The fixture stays uncaptured because the generated value is random by design. |
| INST-11 threads acknowledgement | `fb69198` inventory: `DELETE /api/channels/:channel_id/threads/ack`; body semantics from `src/api/routes/channels/#channel_id/messages/index.ts:449-467` | Registered in `Chat/ThreadsExtra.cs`. `latest_parity_routes_contract.py` asserts a thread read state is deleted with 204, and an unsupported version/type is a 204 no-op that leaves the row (matching upstream `messages/ack`). |
| INST-12 `/.well-known/discord-oss` fields | `src/api/util/utility/instanceDiscovery.ts:35-87`, `src/api/routes_toplevel/%2Ewell-known/discord-oss.ts:17-37` | New `well_known_contract.py` (`PASS: 1`): voice regions filter deprecated rows and mark `regions.default`; `registration.captcha` is `{service:"cap", sitekey, endpoint}` from `capEndpoint()/capSitekey()`; `approval_required`, `minimum_age` and `join_reason` follow `RegisterConfiguration`; `Cache-Control: public, max-age=300`. |

## Deployment-only captures

`reference_responses.py` at `e9d908f3` (INST-07) needs an isolated, built upstream checkout and a
PostgreSQL toolchain, neither of which exists here:

    python Test/Spacebar.Server/reference_responses.py <built-e9d908f3-checkout> Test/Spacebar.Server/fixtures/upstream-http.json
    python Test/Spacebar.Server/reference_responses.py <built-e9d908f3-checkout> Test/Spacebar.Server/fixtures/upstream-routes.json --routes-only

The checkout must be at `e9d908f3d373fe4b18621e6862300739814c600c` with `npm run build:src` already run,
and `initdb`/`pg_ctl` on `PATH`. No capture was faked.

The ClientCompatibility store fixtures (INST-04) live in
`Spacebar.API/Resources/Assets/store.json` and are served by `ClientCompatibility.cs`. A fresh capture
needs a running `e9d908f3` instance with a session token:

    curl -H "Authorization: <token>" https://<instance>/api/v9/store/published-listings/skus/<sku>                    > skuListing.json
    curl -H "Authorization: <token>" https://<instance>/api/v9/store/published-listings/applications/<app>          > applicationListing.json
    curl -H "Authorization: <token>" https://<instance>/api/v9/store/published-listings/applications/<app>/subscription-plans > applicationPlans.json
    curl -H "Authorization: <token>" https://<instance>/api/v9/store/published-listings/skus/<sku>/subscription-plans      > skuPlans-<sku>.json

Merge them under the existing `skuListing`, `applicationListing`, `applicationPlans` and `skuPlans`
keys. `/partners/{guild_id}/requirements` and `/hub-waitlist/signup` are computed, not fixtures, and
are covered by the existing HTTP checks.

