# Oldcord (2015-2018) route compatibility

Source: `oldcord/Oldcord` at https://git.dere.net/oldcord/Oldcord,
revision `bc70d77a1453e003966d9fae0c19c239c40473fa` (checked out and read
directly; handler shapes below cite the upstream file). Route inventory:
`Test/Spacebar.Server/fixtures/oldcord-routes.json` (186 method/path pairs).
Implementation: `Spacebar.API/Controllers/API/Missing/OldcordCompat.cs`,
registered from `Spacebar.API/Program.cs` as `MapOldcordCompat()`.
Contract: `Test/Spacebar.Server/contracts/oldcord_contract.py`
(disposable LocalDB host; status/shape/auth per route).

Coverage after this change: `route_coverage.py --strict --oldcord` reports
**186/186**. The other four modes stay green (default 356/356, `--mounted`
359/359, `--discord-oss` 849/849, `--discord-api` 250/250). The 143 pairs
already registered before this work are untouched, including the
`permissions` field on guild responses (Gravecord composer fix).

Dispositions: **Real** = persisted behaviour against the existing tables;
**Alias** = thin adapter over the modern handler/tables with the oldcord
wire shape; **Fixture** = oldcord itself answers a fixed document, reproduced
verbatim. Anything guessed is marked **unverified:** (also in code comments).

Auth key: **session** = `InstanceEndpoints.RequireSession` (40001/400 when
absent); **admin** = session plus `AdminAccess.Gate(...)` with the modern
rights bitfield (403 `{code:50013}`), mapped from oldcord staff privilege
levels 1 Janitor / 2 Moderator / 3 Admin / 4 Owner; **public** = oldcord
mounts the route before its auth middleware.

| # | Route | Disposition | Auth | Notes / limits |
|---|-------|-------------|------|----------------|
| 1 | `DELETE /admin/messages/:messageid` | Real (alias of modern message delete) | admin `ManageMessages` | Oldcord 404s only via a thrown 500 for unknown ids and refuses DM messages; this port answers 404 `Unknown Message` and deletes DM messages too. Emits `MESSAGE_DELETE` to guild members. |
| 2 | `DELETE /admin/staff/:userid` | Real | admin `ManageStaff` | Clears staff rights bits and staff-role memberships; self/non-staff 404 `Unknown User` (oldcord). Audit history in `dbo.staff_audit_log` is kept (see #3). |
| 3 | `DELETE /admin/staff/:userid/audit-logs` | Real | admin `ManageStaff` | Deletes that actor's `dbo.staff_audit_log` rows; self/non-staff 404. |
| 4 | `DELETE /hypesquad/online` | Real | session | Clears house flag bits 64/128/256 on `users.flags` and the `data.hypesquad_house` marker; 204 (oldcord). |
| 5 | `DELETE /hypesquad/the-true-one` | Real (marker) | session | Oldcord clears an unused bit 4; here the persisted house marker is cleared instead. 204. |
| 6 | `DELETE /oauth2/applications/:applicationid` | Alias (modern application delete, simplified) | session (owner) | No MFA check and no guild-leave/command-index events (modern `/applications/{id}/delete` does those); bot user is soft-deleted and its memberships removed. 204. |
| 7 | `GET /admin/@me` | Alias | admin `AdminPanel` | `{id, username, email, staff_details{privilege, audit_log}, needs_mfa}`. Privilege derived from the rights bitfield (operator/ManageStaff=4, ManageUsers=3, ManageMessages=2, other staff=1). **unverified:** `needs_mfa` is always `false`; the snapshot has no `MFA_REQUIRED_FOR_ADMIN` instance flag. |
| 8 | `GET /admin/bots/:userid` | Alias | admin `ViewUsers` | Oldcord treats `:userid` as the *application* id (its own comment says so) and lists guilds for that id as a member; reproduced, with the modern application projection plus `guilds`. 404 `Unknown Application`. |
| 9 | `GET /admin/messages` | Real | admin `ManageMessages` | `channelId`/`messageId`/`cdnLink` context window (±25, sorted, deduped) like oldcord; no params -> 400 `{code:9000004, missing_params}`. **unverified:** `cdnLink` matches by attachment filename tail because attachments have no `url` column here. |
| 10 | `GET /admin/staff` | Alias | admin `ManageStaff` | Staff = rights-bit holders or staff-role members; shape `{id, username, discriminator, avatar, staff_details{privilege, audit_log}}` from `dbo.staff_audit_log`. |
| 11 | `GET /admin/staff/audit-logs` | Alias | admin `ViewAuditLog` | Flat entries across actors with `actioned_by`, newest first. |
| 12 | `GET /connections/:platform/callback` | Alias (fallback) | public (oldcord pending-token flow) | No pending-authorize capture store exists in this snapshot: the caller is resolved from `?token=` or the session header (401 `40001` without one), non-Twitch -> 400 `Unsupported platform`, Twitch -> 400 `Something went wrong...`. **unverified:** no live Twitch OAuth code exchange is implemented or exercised. |
| 13 | `GET /game-news` | Fixture (shape-only) | public | Two static article items in the oldcord shape. **unverified:** this instance publishes no game news; items are placeholders. |
| 14 | `GET /guilds/:guildid/embed` | Real | session | `guilds.widget_enabled/widget_channel_id` plus `member_count` from the guild row (oldcord returns only the first two; `member_count` is a task-specified addition). Unknown guild 404 `Unknown Guild`; any signed-in caller may read (modern widget GET semantics). |
| 15 | `GET /instance_invites` | Real | session | Old panel shape `{max_invites, invites:[{code,index,date,timestamp,used}]}` over `dbo.instance_invites` (creator = caller, `staff=0`, not revoked; `used = uses>0`). `max_invites` reuses the modern defaults (3 after a 7-day-old account, plus `bonus_invites`). **unverified:** `date` uses en-US `M/d/yyyy` for oldcord's locale `toLocaleDateString()`. |
| 16 | `GET /integrations/tenor/search` | Alias (`GifProviderManager` search) | session | Oldcord-shaped `{type:"gif",src,url,width,height}` rows from the configured provider (`?provider=` wins, default `tenor`); empty `[]` with no `q` or no configured provider, matching oldcord's no-key behaviour instead of the modern 503. **unverified:** no provider key is configured in the contract environment, so only the empty shape is exercised live. |
| 17 | `GET /oauth2/applications/` | Alias (modern `ListApps`) | session (owner) | Caller's applications with `owner`/`bot` summaries. |
| 18 | `GET /oauth2/applications/:applicationid` | Alias | session (owner) | Non-owner and unknown ids are indistinguishable 404 `Unknown Application` (oldcord). |
| 19 | `GET /tutorial/` | Fixture | session | Exact oldcord document (`indicators_suppressed: true` + the 10 confirmed indicators). **unverified:** per-user indicator state is not consulted; oldcord's GET is static too, and this port's suppress routes keep their own storage. |
| 20 | `GET /users/@me/activities` | Fixture | session | `[]`, exactly as oldcord (`users/me/index.ts`). |
| 21 | `GET /users/@me/feed` | Fixture | session | `[]`, exactly as oldcord. No feed data is derived; oldcord's feed route is an empty stub. |
| 22 | `GET /users/@me/feed/settings` | Fixture | session | `[]`, exactly as oldcord (an array, not an object). |
| 23 | `GET /voice/ice` | Alias (config) | public | `{servers:[{url,username,credential}]}` from `Spacebar:Voice:Ice:Servers` when configured, else the oldcord default `stun:stun.l.google.com:19302`. **unverified:** no TURN server/credentials exist in this snapshot's voice config. |
| 24 | `PATCH /guilds/:guildid/embed` | Real | session + `MANAGE_GUILD` | Merges only supplied fields onto the widget columns (modern widget PATCH semantics); oldcord's upsert instead resets absent fields (`channel_id ?? ''`, `enabled ?? false`) — deliberate deviation, noted here. Channel outside the guild -> 404 `Unknown Channel`. Response adds `member_count` (see #14). |
| 25 | `PATCH /guilds/{guild_id}/members/@me/nick` | Alias (modern self-nick) | session + `CHANGE_NICKNAME` | Legacy-only shape: body `{nick}` (required, nullable), answer `{nick}` (oldcord). A nick equal to the username clears to `null` (oldcord `updateMember`). Non-member 404 `Unknown Member`. Emits a minimal `GUILD_MEMBER_UPDATE`. |
| 26 | `PATCH /oauth2/applications/:applicationid` | Alias | session (owner) | Fields `name` (2-30), `description` (<=400), `icon` (empty clears, data URI stored via the modern `app-icons` image pipeline, bare hash passed through **unverified:**), `bot_public`, `bot_require_code_grant`. |
| 27 | `POST /admin/settings` | Alias (modern settings PATCH) | admin `Operator` | Nested modern sections map onto the same `dbo.config` keys as `PATCH /admin/settings` and answer 204 (oldcord) instead of the modern 200 payload; any other flat top-level keys are stored verbatim as `dbo.config` rows. **unverified:** flat oldcord `config.json` keys have no 1:1 mapping in this schema. (`GET /admin/settings` already existed and is unchanged.) |
| 28 | `POST /admin/staff` | Real | admin `ManageStaff` | `{user_id, privilege}` with privilege 1-3 only (4/Owner is DB-seeded in oldcord too; out-of-range -> 400 `{code:9000003}`); unknown user 404, already-staff 400. Grants the rights bits for the level. Answers 200 with the staff object (oldcord). |
| 29 | `POST /admin/staff/:userid` | Real | admin `ManageStaff` | Updates the level (rights bits replaced); self/non-staff 404. |
| 30 | `POST /admin/users/:userid/moderate/delete` | Alias (modern `AdminDeleteAccount`) | admin `ModerateUsers` | Requires `internal_reason`. Non-bot answers 200 with a `delete_user` audit entry (oldcord), bot answers 204 with no entry (oldcord). Self/staff targets 404. The heavy lifting (sessions, ownership guards, events) is the modern account-deletion pipeline. |
| 31 | `POST /admin/users/:userid/moderate/disable` | Real (modern disable columns) | admin `ModerateUsers` | Requires `disabled_until` (`FOREVER` or a future date) and `internal_reason` (missing -> 400 with `missing_field`, oldcord); already-disabled -> 403 `20013` (bots `20500`). Sets `disabled=1`, the `1<<18` disabled flag, `data.disabled_until/disabled_reason`, ends sessions, writes a `disable_user` staff audit entry and answers 200 with it. Self/staff targets 404. |
| 32 | `POST /auth/login/single-click` | Real | public | `{login}` -> user whose `data.single_click_login_hash` matches `sha256(login)`, then a normal `SpacebarSessions` token. Invalid/missing: 400 `{code:400, login:...}` (oldcord). Answer is `{token}` only (oldcord route). |
| 33 | `POST /auth/register/single-click` | Real | public | Creates a random-word user (oldcord word lists) with an unknown random password (bcrypt of a generated secret), a 50-char `login` secret whose sha256 is stored in `data.single_click_login_hash`, and a session token; answers 200 `{token, login}` (oldcord). Registration-policy/captcha gates of the modern register route are **not** applied here (**unverified:** oldcord checks only `NO_REGISTRATION` instance flags). |
| 34 | `POST /guilds/:guildid/ack` | Alias (modern guild ack) | session (member) | Membership check then 204; body ignored. Unknown guild 404, non-member 404 `Unknown Member`. (Oldcord's stub answers 204 to any signed-in caller; the membership check follows the modern ack handler.) |
| 35 | `POST /hypesquad/online` | Real | session | `{house_id}` 1=bravery(64)/2=brilliance(128)/3=balance(256) persisted on `users.flags` (other house bits cleared) plus `data.hypesquad_house`; unknown/missing house -> 400 `{code:400, message:"Invalid house ID (Expected: 1, 2, 3)"}` (oldcord). 204. |
| 36 | `POST /hypesquad/the-true-one` | Real (marker) | session | Persists `data.hypesquad_house="the-true-one"`; user flags unchanged (oldcord's POST is a flags no-op and defines no flag bit for it). 204. |
| 37 | `POST /oauth2/applications/` | Alias (modern `CreateApp`) | session | `{name}` 2-30 chars (oldcord schema), modern create defaults (`verify_key='IMPLEMENTME'` placeholder like modern, `redirect_uris=[]`). Answers 200 (oldcord), not the modern 201. |
| 38 | `POST /oauth2/applications/:applicationid/bot` | Alias (modern `CreateBot`) | session (owner) | Creates the bot user (id = application id, as in this schema) and answers 200 `{token}` like the modern route; already-a-bot -> 400 `{code:400, message:"This application has already been turned into a bot"}` (oldcord). Oldcord instead returns its bot row; the token is the useful half. |
| 39 | `POST /oauth2/applications/:applicationid/delete` | Alias | session (owner) | Same as #6: 204, application row deleted. |
| 40 | `POST /users/@me/entitlements/redeem-code` | Real (entitlement grant) | session | `{code}` must match `^[A-Za-z0-9-]+$` (<=64). Redeems an *existing* code: a `dbo.store_skus` row `gift-card:<CODE>` (what the billing gift-card grant seeds) or the hard-coded instance cards `ZIRCORD-GIFT-10/25`; grants via `AccountEndpoints.GrantEntitlement` (type 6) and answers 200 with a one-element array carrying `gift_code`, `application` and `sku` stubs (oldcord shape). Unknown code -> 404 `{code:10038}` (modern billing shape; oldcord accepts any well-formed code and fabricates an entitlement, which this port deliberately does not). |
| 41 | `POST /users/:userid/channels` | Alias (modern `OpenDm`) | session | Opens/finds the 1:1 (or group) DM for the union of the path user and any body `recipients`/`recipient_id` (oldcord validates recipients from the body and requires the path user to exist; the union keeps both client shapes working). Same participant-set reuse, `closed` semantics and a 200 channel DTO with the caller excluded from `recipients` (modern). No recipients -> 400 `{code:400, recipients:"Invalid recipients."}`; >9 others -> 400 group-limit message (oldcord). |
| 42 | `POST /webhooks/{id}/{token}/gitea` | Real (webhook message insert) | public (webhook token) | No `X-Gitea-Event` header -> 204 no-op before any lookup (oldcord). Unknown webhook 404 `Unknown Webhook`; bad token 401 `40001` (oldcord). Normalised body `{content<=2000, tts, nonce, embeds<=10}` (oldcord schema) is inserted through the same pseudo-user/message shape as the modern webhook execute handler, channel `last_message_id` advanced, `MESSAGE_CREATE` emitted, answer 204. Empty content+embeds -> 400 `{code:50006}`. Limits: no Gitea avatar import and no webhook-override rows (oldcord's `Gitea` username/avatar override is approximated by storing username `Gitea` on the message). |
| 43 | `PUT /guilds/:guildid/premium/subscriptions` | Real (count/tier) | session | Increments `premium_subscription_count`, recomputes tier at the oldcord thresholds (>=2/>=10/>=20 -> tiers 1/2/3, never lowering an existing tier) and grants the oldcord feature names into `guilds.features`; answers 200 `{id, guild_id, user_id, ended:false}` (oldcord). Limits: this snapshot has **no `dbo.guild_subscriptions` table**, so the subscription id is response-only (not stored, not listed by the existing GET route, not removable), and no boost system message/`GUILD_UPDATE` is emitted. Unknown guild 404. |

## Verification

- Build: `dotnet build Spacebar.API/Spacebar.API.csproj -o %TEMP%\opencode\oldcord-build` — 0 errors.
- Coverage (against that DLL): `--strict --oldcord` 186/186; default,
  `--mounted`, `--discord-oss` and `--discord-api` modes all pass `--strict`.
- Contract: `contracts/oldcord_contract.py --dll <built DLL>` passes
  (231 checks over a disposable ZircordCheck LocalDB): every route above at
  least once for status and shape, plus unauthenticated (400/401) gates,
  non-admin 403s, and state assertions in SQL (flags, disabled bit, config
  rows, premium count) and through the modern read routes.
- Live instance: the build was robocopied into the `server-bin` of the
  PhoenixWASM local instance and port 3002 restarted from it.