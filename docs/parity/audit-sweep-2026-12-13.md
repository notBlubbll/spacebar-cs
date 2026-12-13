# Upstream audit sweep (2026-12-13)

Finishing pass over the ten parity documents named by the audit-sweep task:
`desktop-client-routes.md`, `client-compat.md`, `permission-gaps.md`,
`oldcord-routes.md`, `missing-routes-evidence.md`,
`missing-routes-datamining.md`, `rustcord-missing-routes.md`,
`gravecord-missing-routes.md`, `serein-missing-routes.md`, `harmony-audit.md`.

## Method

- Extracted every route mention from the documents and matched it segment-wise
  (`:id`, `{id}`, `[id]`, numeric and snowflake segments all match one segment)
  against the native route table (`--list-routes`, 4,018 method/path entries).
  The deployed `local-instance/server-bin` table is byte-identical to the tree's.
- Probed all 488 unique paths of the missing-routes inventory against the live
  server (`http://127.0.0.1:3002`) with alice's token, using the documented
  method (GET preferred) and real ids from `test-account.json`.
- Probed the Harmony and desktop/client-compat routes the same way.
- Contracted the two remaining error paths that had no named assertion.

## Route inventory result

No route from any of the ten documents is absent from the live route table.

| Inventory | Routes | Live match |
| --- | --- | --- |
| missing-routes-evidence (489 unique) | 488 parsed (one row is a query variant) | 488/488 |
| Gravecord headings | 108 | 108/108 |
| RustCord call sites | 9 | 9/9 |
| Serein call sites | 21 | 21/21 (2 are client notation: `/api/vN`, `{assign,eligibility,unassign}`) |
| Oldcord fixture | 186 | 186/186 |
| Harmony logical operations | 4 routes + `GET /voice/regions` | all present |

Live probe of the 488 inventory paths (HEAD build): 324x200, 1x201, 36x204,
39x400, 75x404, 6x405, 4x409, 1x415, 2x500. Every 404 was an entity lookup
(`Unknown Application/Subscription/Order/...`) or a missing CDN object, not a
routing miss. The 405s were rows whose method is unknown in the sources (the
route exists under another method) plus the tutorial handler's deliberate
method rejection. The 409s were concurrent probe requests deadlocking in
serializable guild transactions; each succeeds when retried alone. The two
500s are fixed below.

Behaviour spot checks, all 200:

- `GET /api/users/{id}`, `GET /api/webhooks/{id}`, `GET /api/webhooks/{id}/{token}`
  (created a webhook, fetched by id and token, deleted it),
  `GET /api/users/@me/settings-proto/{1,2}` and `/json`, `GET /api/voice/regions`.
- `GET /assets/content/{hash}` and `/content-assets/{hash}` (same cached object),
  `GET /media/v1/collectibles-shop/{sku}/{static,animated}`,
  `GET /avatars/{unknown-user}/{hash}.webp` (default-avatar fallback),
  `/api/{summary,incidents,components,status}.json`, bare `/bad-hash-delta`.

## Already caught (verified, no change)

- **permission-gaps**: every row of the verified table is now satisfied.
  `GuildStore.Authority` maps a non-member to `404 10007`, with
  `AuthorityOrMissingAccess` kept only for the upstream 403 route (theme);
  `GuildMfa.RequireAsync`/`RequireMfa` is wired for roles, members (kick and
  role changes), channel create/patch, guild patch, soundboard and the
  missing-guild routes; the soundboard uses `CREATE_GUILD_EXPRESSIONS` with the
  `MANAGE_EMOJIS_AND_STICKERS` + MFA fallback; `space/widgets/hydrate` hides a
  disabled/unpublished hub (404) and `new-member-welcome/-actions/-action` answer
  `404 10007` for non-members; `GuildPerm.All` is `(1 << 53) - 1` here and in
  `AdminGuildResources`.
- **Harmony**: the four port-now items (public user profile, webhook by id,
  webhook by token, settings-proto reads) and `GET /voice/regions` are served
  and were probed live; `GET /voice/regions` is the documented deprecated route.
- **desktop-client-routes / client-compat**: content-asset alias, shop media,
  unknown-avatar fallback, status-page aliases and `/bad-hash-delta` are live.
- **oldcord**: 186/186 routes registered; contract passes.

## Newly fixed

### 1. Discarded `IResult` on five route registrations (ASP0016)

A bare method group that returns `Task<IResult>` binds to `RequestDelegate`,
which discards the result: the handler ran but every response was `200` with an
empty body, including errors and `204` paths. Fixed with an explicit
`(Func<HttpContext, Task<IResult>>)` cast (the pattern already used on
neighbouring routes):

| Route | File |
| --- | --- |
| `POST /oauth2/device/verify` | `OAuth2Routes.DeviceAndPartnerTokens.cs` |
| `POST /oauth2/device/finish` | `OAuth2Routes.DeviceAndPartnerTokens.cs` |
| `POST /users/@me/favorite-gifs/resolve` | `AccountEndpoints.UserDocs.cs` |
| `POST /users/@me/billing/payment-sources/validate-billing-address` | `UserClientEndpoints.BillingDocs.cs` |
| `POST /users/@me/billing/subscriptions` | `MissingClientRoutes.cs` |

The build now has zero ASP0016 warnings.

### 2. Bodyless JSON requests 500'd (NullReferenceException)

RequestDelegateFactory hands a non-nullable `JsonElement` body parameter a
null value; the unboxing threw before the handler ran. `Object`/`Text` now take
`JsonElement?` and the handlers answer their normal `400` field error:

`POST /auth/authorize-ip`, `POST /auth/one-time-login`,
`POST /auth/register/phone`, `POST /auth/reset`,
`POST /auth/handoff/exchange`, `PUT /users/@me/widgets`.

### 3. Contracts that were red or asserting nothing

- `missing_misc_contract.py` failed at HEAD for four public auth flows
  (`/auth/authorize-ip`, `/auth/register/phone`, `/oauth2/device/{finish,verify}`)
  that were wrongly expected to reject unauthenticated calls. They are public by
  design (login/registration helpers, RFC 8628 device grant) and are now listed
  as such. Its device `finish`/`verify` entries asserted a stub shape that never
  existed - the ASP0016 discard masked it - and now assert the real `400`
  `user_code` field error, plus empty-body `400` (never `500`) checks.
- `space_home_contract.py` now asserts `404 10007` for a non-member (a
  DISCOVERABLE lurker) on `GET new-member-welcome`, `GET new-member-actions`
  and `POST new-member-action/{channel_id}`.

## Verification

Build: `dotnet build Spacebar.sln --artifacts-path %TEMP%/opencode/audit-sweep-build`
- 0 errors, 0 ASP0016 warnings.

| Contract | Result |
| --- | --- |
| space_home | PASS 54 checks |
| missing_misc | PASS 21/21 routes (21 shape + 17 unauthenticated + 3 empty-body) |
| missing_users | PASS 275 checks |
| missing_billing | PASS 205 checks (68 routes) |
| auth_remainder | PASS 107 checks |
| admin_users_config | PASS 66 checks |
| harmony_routes | PASS 52 checks |
| oauth2 | PASS |
| accounts_apps_extra | PASS 36 + 9 checks |
| soundboard | PASS 39 checks + 2 gateway deliveries |
| guild_depth | PASS 300 checks |
| guild_extras | PASS 90 checks |
| oldcord | PASS 231 checks (43 routes) |
| cdn | PASS 210 checks |

Route coverage with the built DLL: `--strict --mounted` 359/359,
`--discord-oss` 849/849, `--discord-api` 250/250, `--oldcord` 186/186.
