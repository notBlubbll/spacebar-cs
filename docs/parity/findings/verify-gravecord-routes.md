# Gravecord client route verification

Source: [`LoreanXavier/gravecord`](https://github.com/LoreanXavier/gravecord) `main`, shallow clone.
Server: `spacebar-cs-snapshot` `main` @ `52cc523`. Stack probed: backend `http://127.0.0.1:3002`
(proxy `3000`), authenticated with the local Phoenix Alice account.

## Method

1. Walked every non-test Rust file (1535) and extracted string literals that start with `/` and a
   known Discord API first segment (`users`, `guilds`, `channels`, `oauth2`, `store`, `quests`,
   `science`, `track`, `read-states`, `billing`, `applications`, `conjure`, ...), skipping CDN
   prefixes and SVG/local path noise. Templates (`{}`, `{name}`) were normalized to `:param`,
   query strings stripped. 1312 occurrences collapsed to **596 unique routes**.
2. The HTTP method came from the nearest call-site hint (`method: reqwest::Method::X`,
   `Method::X`, `Request::Fetch` = GET, `client.get/post/...`); where the client builds a route
   from a const the const's use site was used.
3. Each route was matched against the built server route table (4018 method/path entries) and
   probed with `curl.exe` + Alice's token: GET for the whole inventory, and the client's method
   with an empty JSON body for the 108 routes listed in `docs/parity/gravecord-missing-routes.md`.
4. Classification: `2xx/204` = OK; `405` = method mismatch (route exists); `404` with
   `{"code":404,"message":"Endpoint not found"}` = route missing; any other 404 = resource
   missing (route exists); other 4xx = expected validation/permission; `5xx` = bug.

## Probe classification (706 probes)

| Class | All | Inventory (596) | missing-routes doc (110 method probes over 108 routes) |
| --- | ---: | ---: | ---: |
| OK (2xx) | 338 | 255 | 83 |
| 405 method not allowed | 151 | 150 | 1 |
| 404 resource (route exists) | 139 | 121 | 18 |
| 404 endpoint not found | 45 | 45 | 0 |
| 400 validation / other 4xx | 28 | 20 | 8 |
| 403 permission | 4 | 4 | 0 |
| 400 auth (OAuth2 bearer expected) | 1 | 1 | 0 |
| 5xx | **0** | **0** | **0** |

Notes:

- `docs/parity/gravecord-missing-routes.md` is stale: 107 of its 108 routes already match the
  current server route table and all 108 answer from the running stack (no endpoint-404, no 5xx).
  Its only unserved route was `GET /users/@me/game-relationships/{user}/{application}` (the path
  served POST/PUT/DELETE only), fixed below.
- The 45 endpoint-404s from the raw inventory are dominated by false positives: client-side
  navigation paths (`/channels/@me`, `/channels/{guild}/@home`, `/discovery/applications`), web-app
  browser handoffs (`/billing/guild-boost`, `/billing/payment-sources/create`), suffix fragments
  (`/call/ring` is the tail of `/channels/{id}/call/ring`), test fixtures
  (`/channels/1/2/3`, `/channels/100/directory-entries/200`) and routes that only appear in the
  client's money-spending classifier (`/premium/subscriptions`, `/users/@me/billing/invoices`).
- No 5xx and no unexpected status was found; the 28 400s are documented validation errors
  (missing form fields, invalid provider ids, thread-only routes on a text channel).

## Real gaps fixed

All in the existing owning surfaces (client-internal partials plus the native game-relationship
controller):

| Route | Fix |
| --- | --- |
| `GET /guilds/{id}/creator-monetization/eligibility` | Eligibility payload computed from the guild row (size, NSFW level, MFA) in `GuildsMissing`. |
| `GET/PATCH /guilds/{id}/discoverable-content` | Persisted in `dbo.config` under `missing_guilds:{guild}:discoverable-content`; PATCH merges summaries/messages and echoes the stored document. |
| `POST /guilds/{id}/discoverable-content/summaries/{id}/remove` | Removes the channel from both stored lists and answers `{removed, summary_id, ...}`. |
| `GET /guilds/{id}/product-listings` | Lists the guild product listings already stored by `/products/listings/{id}`, honouring `published_only`. |
| `POST /guilds/{id}/roles/{id}/connections` | Assigns the linked role (same path as `/connections/assign`). |
| `POST /channels/{id}/directory-entries/{guild}` | Plural client form of the existing `/directory-entry/{id}` create (validates entity + MANAGE_GUILD, emits `GUILD_DIRECTORY_ENTRY_CREATE`). |
| `PUT /conjure/projects/{id}/install-scope` | Validates project ownership, persists the scope in `dbo.config`, echoes `{project_id, install_scope, guild_id}`. |
| `DELETE /users/@me/guilds/{id}/member/role-connections/{id}` | Deletes the caller's member-role link (guild-scoped, so a role of another guild cannot be removed). |
| `GET /users/@me/game-relationships/{user}/{application}` | Returns the single game relationship (or 404) in `AccountEndpoints.RelationshipsDocs`. |

Skipped, not Discord API calls: `/streaks/{id}` (Gravecord plugin service), browser handoffs,
client navigation paths. Provider-backed surfaces keep their documented shape-only answers.

## Contract

`Test/Spacebar.Server/contracts/gravecord_routes_contract.py` - **PASS: 36 checks**.

Existing contracts re-run: `missing_users_contract` PASS (275), `friend_invite_contract` PASS (11),
`guild_extras_contract` PASS (90), `route_coverage --strict --mounted` 359/359. Pre-existing
failures unrelated to this branch (also fail on a pristine `main` build): `missing_guilds_contract`
(invite `fixture` unknown), `missing_channels_contract` (`custom-call-sounds` unknown channel),
`missing_conjure_contract` (AI fix-grammar reads `content`, contract sends `text`).
