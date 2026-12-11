# discord-oss behaviour gap audit 2

Second behaviour pass over the native C# server against discord-oss **e9d908f3**
(`wypiek/discord-oss`, full checkout of `e9d908f3` used as the oracle). Route registration is
out of scope: `route_coverage --discord-oss` is already 849/849. This pass asks whether a
registered route (or gateway path) actually does what upstream does.

- Native tree: this repository (`spacebar-cs-snapshot`, main).
- Upstream: `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss-e9d908f3-src`
  (the pre-existing `discord-oss-e9d908f3` directory had lost its files; re-cloned at
  e9d908f3d373fe4b18621e6862300739814c600c).
- Pinned tree for diffing: `D:\temp\discord-oss-src` (5ca66ac).

## Method

1. Enumerated native handlers returning a constant `{}` / `[]` / 204
   (`Results.Ok(new {})`, `Results.Json(Array.Empty<object>())`, `Results.NoContent()`) and
   checked each against its upstream handler.
2. Cross-checked the client-internal fallback table in `Extras/MissingClientRoutes.cs` against
   the full upstream route tree by path matching: **487 patterns, 548 upstream routes, 0 overlaps**
   (so the empty-shape fallback family is genuinely client-internal).
3. Diffed the pinned tree (5ca66ac) against e9d908f3 for `src/api/routes`, `src/api/util`,
   `src/gateway`, `src/webrtc`, `src/cdn` and verified each in-scope upstream change in the
   native port (bulk role, guild rooms, embedded applications, app channels, invite activity,
   automod attachment counts, menu-action interactions, detectables, living-room flags).
4. Walked the remaining permission-audit `unverified` families (webhooks, invites, threads,
   prune, templates, bans, audit logs, emojis/stickers) against native gates.
5. Skipped rows already closed in `unverified-register.md`.

## Verdict table

| # | candidate | verdict | evidence / what changed |
| --- | --- | --- | --- |
| 1 | `PUT /guilds/{gid}/members/{member_id}` (bot adds a user via a `guilds.join` OAuth2 token) | **real gap - implemented** | Native rejected every non-`@me` target with `403 50026`. Upstream `members/#member_id/index.ts addMemberWithAccessToken` validates the bot caller, the access token (hash + application + expiry), the token owner and the `guilds.join` scope, gates `CREATE_INSTANT_INVITE`, then adds the member with roles/nick/mute/deaf and answers 201 (204 if already a member). Ported to `Guilds/GuildMembers.cs`; `AddMember`/`CheckGuildLimit`/`JoinedGuild` now take the target user. |
| 2 | `GET /channels/{cid}/messages/{mid}/reactions/{emoji}?limit=` | **real gap - implemented** | Upstream clamps `Math.min(Math.max(Number(x) || 25, 1), 100)`; native answered 422 for `0`/`101`/junk. Added `ClampNumber` and used it in `Chat/ReactionsAndPins.cs`. |
| 3 | `GET /users/@me/saved-messages/bookmarks?limit=` | **real gap - implemented** | Upstream uses `Number.isInteger` fallback 25 then clamps 1..100; native 422'd. `Chat/SavedMessages.cs` now uses `IntegerNumber`. |
| 4 | `GET /channels/{cid}/polls/{pid}/answers/{aid}?limit=` | **real gap - implemented** | Upstream clamps like reactions; native 422'd. `Chat/Polls.cs` now uses `ClampNumber`. |
| 5 | `GET /users/{uid}/messages?limit=` | **real gap - implemented** | Upstream clamps against `limits.message.maxPreloadCount`; native 422'd. `Chat/MessageFeeds.cs` now uses `ClampNumber`. |
| 6 | `PUT /guilds/{gid}/members/@me` | already correct | JOIN_GUILDS right (bit 19), bot invite setting, DISCOVERABLE, ban, guild cap, lurker preview and hydrated GUILD_CREATE all match. |
| 7 | `GET /guilds/{gid}/member-verification?with_guild=true` | already correct | The `toInviteGuild()` summary plus both approximate counts is implemented in `GuildExtras.cs` (the file header comment still calls it a simplification - stale comment). |
| 8 | `POST /guilds/{gid}/bulk/role` | already correct | e9d908f3 addition; native `GuildRoles.BulkRole` ported it (ids caps, action enum, role authorization, per-member audit + GUILD_MEMBER_UPDATE, applied/unchanged/failed response). |
| 9 | `GET/POST /guilds/{gid}/rooms/{room_id}[/*]` | already correct | e9d908f3 addition; native `GuildRooms.cs` ports snapshot/connect/update/interactions/letters, including seat/position validation and 429 windows. |
| 10 | `GET /guilds/{gid}/embedded-applications` | already correct | Ported in `EmbeddedActivities.cs`: MANAGE_CHANNELS, channel_id existence + VIEW_CHANNEL, `surface=1` and the `items[].application.status` shape. |
| 11 | `PATCH /channels/{cid}` flags / GUILD_APP application_id | already correct | e9d908f3 change; native allows `LIVING_ROOM_DISABLED` only on voice channels and validates app-channel activities. |
| 12 | message create/edit/thread-create automod `attachment_count`/`applicationOnly` | already correct | `MessageWrites.EvaluateAutomod` passes attachments and the application-only flag; edit re-runs automod for the author. |
| 13 | `GET /games/autocomplete` `platform_availability` | already correct | `Games.cs` projects `GameCatalog.PlatformAvailability`. |
| 14 | `GET /invites/{code}?with_activity=true` | already correct | `Invites.InviteActivity` ports the e9d908f3 utility. |
| 15 | `POST /interactions` menu-action (26) values | already correct | `Interactions.cs` rejects select values on a menu action and skips min/max validation. |
| 16 | `GET /socket` gateway GUILD_ROOM_UPDATE/DISCONNECT audience | already correct | Room events are guild/channel-scoped through the native audience path. |
| 17 | `POST /stage-instances` / `GET /stage-instances` | already correct | Upstream collection is intentionally empty; create/get/patch/delete carry the real access checks. |
| 18 | `GET /guilds/{gid}/premium/subscriptions`, `/premium/subscription-slots`, `/channels/{cid}/directory-entries` | documented non-gap | Upstream has no such routes in e9d908f3; these are client-internal fixed shapes. |
| 19 | `POST /api/science`, `POST /api/track` | documented non-gap | Upstream handlers are TODO 204s. |
| 20 | `POST /warp/license` | documented non-gap | Upstream TODO 204. |
| 21 | `POST /connections/{name}/{id}/refresh` | documented non-gap | Upstream TODO 204. |
| 22 | gateway close codes 4011/4013 | documented non-gap | The e9d908f3 enum numbers `Invalid_shard` as 4010 and `Invalid_intent` as 4013, but only 4010/4014 are actually emitted; native matches. |
| 23 | gateway op 15 alias | documented non-gap | Upstream has no op-15 handler; native alias documented in `GatewayMembers.cs`. |
| 24 | UDS replication on Windows | documented non-gap | Explicit `unix` mode fails startup with a clear error; no silent fallback. |
| 25 | `GET /users/@me/mentions?limit=` error shape | documented non-gap | Upstream is 400 FieldErrors; native is 422 50035. Left as the native-wide field-error convention (single field, no `errors` tree), matching the documented VAL-01 note. |
| 26 | `POST /webhooks/{id}/{token}/github` | already correct | Every upstream event family (commit_comment, create, delete, fork, issue(s), member, public, pull_request*, push, release, watch, check_*, discussion*) plus the 204 fallback is ported. Only cosmetic embed fields differ (no `proxy_icon_url`, push author suffix); no contract observes them. |
| 27 | `GET /users/@me/library`, `/activities/statistics/applications`, billing fixtures | external / shape-only | Billing and storefront are provider-backed and intentionally shape-only. |
| 28 | `GET /users/@me/billing/country-code`, `/billing/location-info` | external | IPData provider; empty `{}` on failure matches upstream's own fallback. |
| 29 | safety-hub age appeal / google-wallet verification routes added in e9d908f3 | external | Age-verification providers; shape-only is intentional per scope. |
| 30 | `GET /oauth2/keys`, role-connection OAuth2 tokens | already correct | Covered by `oauth2_contract`. |

## Implemented changes

| file | change |
| --- | --- |
| `Spacebar.API/Controllers/API/Guilds/GuildMembers.cs` | `JoinGuild` now dispatches non-`@me` targets to `AddMemberWithAccessToken`; token hash via `OAuth2Routes.Hash`; ban/guild-cap/roles/@everyone checks; 201 member response; `AddMember`, `CheckGuildLimit` and `JoinedGuild` accept a target user so the join, raid check and GUILD_MEMBER_ADD/GUILD_CREATE go to the token owner. |
| `Spacebar.API/Controllers/API/Chat/ChatEndpoints.cs` | added `QueryNumber`, `ClampNumber`, `IntegerNumber` mirroring the JS `Number()`/`\|\|`/clamp idioms. |
| `Spacebar.API/Controllers/API/Chat/ReactionsAndPins.cs` | reactions user list clamps `limit`. |
| `Spacebar.API/Controllers/API/Chat/SavedMessages.cs` | bookmarks page clamps `limit` with the integer fallback. |
| `Spacebar.API/Controllers/API/Chat/Polls.cs` | poll voters clamp `limit`. |
| `Spacebar.API/Controllers/API/Chat/MessageFeeds.cs` | user message history clamps `limit` to maxPreloadCount. |
| `Test/Spacebar.Server/contracts/guild_depth_contract.py` | bot OAuth2 join: missing token 50035, bad token 50025, missing scope 50026, non-bot 50026, 201 join, member visible, repeat 204. |
| `Test/Spacebar.Server/contracts/chat_depth_contract.py` | reactions `limit=0/101/abc` clamp assertions. |
| `Test/Spacebar.Server/contracts/saved_scheduled_contract.py` | bookmarks `limit=0/abc` clamp assertions. |
| `Test/Spacebar.Server/contracts/chat_accounts_extra_contract.py` | user messages `limit=0` clamp assertion. |
| `Test/Spacebar.Server/contracts/interactions_contract.py` | poll voters list + `limit=0` clamp assertion. |

## Verification

- Build: `dotnet build Spacebar.sln -c Debug -o %TEMP%\opencode\oss-audit-build` - **0 errors**
  (40 warnings, all pre-existing).
- Affected contracts against the built DLL:
  - `guild_depth_contract`: **PASS 300** checks
  - `chat_depth_contract`: **PASS 188**
  - `saved_scheduled_contract`: **PASS 64**
  - `chat_accounts_extra_contract`: **PASS 76**
  - `interactions_contract`: **PASS 50**
- Coverage modes (all against the same DLL):
  - default upstream inventory: **356/356**
  - `--strict --mounted`: **359/359**
  - `--discord-oss`: **849/849**
  - `--discord-api`: **250/250**
  - `--oldcord`: **186/186**
- Deployment: build copied to `Rust/PhoenixWASM-local/local-instance/server-bin`, 3002 restarted
  from `start-server-3002.ps1` (readyz 200). No `Rust/` source was touched.

## Residual / unverified

- The bot join contract does not exercise `nick`, `roles`, `mute` or `deaf` on the OAuth path
  (each needs extra role fixtures); the permission/managed-role/position code is implemented but
  only the happy-path join is asserted.
- GitHub webhook embed cosmetics are not asserted by any contract.
- Age-verification and billing providers remain external by design.
