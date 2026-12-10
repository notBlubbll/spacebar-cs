# Harmony audit (MelodyChat/Harmony)

Research-only sweep of [MelodyChat/Harmony](https://codeberg.org/MelodyChat/Harmony) against the
native server. No server code, contract or test was modified.

## Identity

| Field | Value |
| --- | --- |
| Repository | https://codeberg.org/MelodyChat/Harmony |
| Local clone | `D:\\Users\\Administrator\\AppData\\Local\\Temp\\opencode\\harmony` |
| Default branch | `main` |
| HEAD | `c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d` (`c5f02e7`) |
| HEAD commit | `delete bad migration`, 2026-12-01 14:24:21 -0600 |
| License | AGPL-3.0-only (`COPYING`, `package.json`) |
| Kind | **Server** (Discord-compatible backend), not a client or library |
| Stack | Node.js + TypeScript (Express 5, TypeORM, ws), package `harmony-server` |
| Base | Spacebar-derived Discord backend. Source files carry "Spacebar: A FOSS re-implementation and extension of the Discord.com backend. Copyright (C) 2023 Spacebar and Spacebar Contributors" and the README badges still point at `spacebar.chat`/`fosscord`. The shallow clone has no upstream pin. |

The README describes it as "a Discord backend re-implementation and extension" that aims to stay
backwards compatible with Discord clients and bots. It ships an HTTP API (`src/api`), a gateway
(`src/gateway`), a CDN (`src/cdn`) and a WebRTC service (`src/webrtc`).

## Method

- Shallow clone at the SHA above, then a static inventory.
- Route pairs were parsed from `router.<method>("...")" registrations under `src/api/routes/**`
  (334 registrations, 201 unique method+path shapes after parameter normalisation).
- Native routes come from `dotnet Spacebar.Server.dll --list-routes` (1,165 entries; the built
  DLL under `Spacebar.API/bin/Debug/net11.0`).
- Reference sets: `Test/Spacebar.Server/fixtures/discord-oss-routes.json` (849 pairs, discord-oss
  `e9d908f3`) and `discord-api-spec-routes.json` (250 pairs, discord-api-spec
  `654230017d4f5ee3e6a59a769ffc40cf61001e3f`).
- Models: `src/util/entities/*.ts` (53) against `Spacebar.DbModel/Entities/**` (125 files).
- Gateway: `src/gateway/opcodes/index.ts` handler table against the native opcode dispatch.

## Delta counts

| Surface | Harmony | Result vs native |
| --- | --- | --- |
| REST route pairs | 201 unique (334 registrations) | 97 unmatched in the normalized native table; **6 pairs / 4 logical operations are genuinely absent**, the other 91 are native path-shape aliases or Harmony extensions |
| DB entities | 53 | every entity maps to a native concept (42 by name, 11 by alias); no missing Discord model |
| Schemas / DTOs | 200 files (`api` 43, `responses` 50, `gateway` 8, `uncategorised` 90, `webrtc` 4) | no schema family needed beyond the 4 routes below |
| Gateway opcode handlers | 18 (ops 1, 2, 3, 4, 6, 8, 12, 14, 18, 19, 20, 31, 36, 37, 40, 41, 43) | all covered natively; native also dispatches 13, 15, 22, 28 |
| Gateway event names | 107 dispatched | native covers the discord-oss EVENT union (GW-16 in the register) |

Of the 97 route deltas, 3 are in the canonical Discord OpenAPI spec, 3 more are documented Discord
endpoints outside that spec subset, and the rest are either served natively under a concrete path
(e.g. `GET /gifs/providers` vs a bare `GET /gifs`, `/users/@me/devices/*` sub-routes,
auto-moderation rules, polls, safety-hub, store listings, scheduled maintenances, partners,
`thread-members/@me/settings`) or are Harmony/Spacebar extensions.

## Classification

### Real Discord features we lack (gap table)

| # | Item | What it does | Harmony file:line | Discord API surface | Native status | Recommendation | Effort |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `GET /users/{user_id}` (also `@me`) | Public profile: `UserProfileResponse` with public user projection, visible connected accounts, mutual guilds/friends/count, guild member, `premium_guild_since` | `src/api/routes/users/#user_id/profile.ts:27` | REST, spec `GET /users/{user_id}` | Only `PATCH /api/users/{userId}/profile` and `POST /api/users/{userId}/delete`; no GET | **Port now** | Small (projection and member reads already exist) |
| 2 | `GET /webhooks/{webhook_id}` | Fetch a webhook by id; `MANAGE_WEBHOOKS` in the guild or owner-only, returns `APIWebhook` + `url` | `src/api/routes/webhooks/#webhook_id/index.ts:8` | REST, spec `GET /webhooks/{webhook.id}` | No GET webhook route at all (DELETE/PATCH/POST exist) | **Port now** | Small |
| 3 | `GET /webhooks/{webhook_id}/{token}` | Token-authenticated webhook fetch (no auth), validates token, returns `APIWebhook` + `url` | `src/api/routes/webhooks/#webhook_id/#token/index.ts:9` | REST, spec `GET /webhooks/{webhook.id}/{webhook.token}` | Absent | **Port now** | Small |
| 4 | `GET /users/@me/settings-proto/{1,2}` and `/json` | Read the stored user settings proto (base64 `settings`, JSON variant), `atomic` query | `src/api/routes/users/@me/settings-proto/1.ts:29` (and `2.ts:29`, JSON at :83) | REST, documented `GET /users/@me/settings-proto/{proto}` | PATCH only (`/settings-proto/1`, `/2`, `/3`, `/json`) | **Port now** | Small (read path over existing storage) |
| 5 | `GET /voice/regions` | List voice regions (`APIGuildVoiceRegion[]`) for the client | `src/api/routes/voice/regions.ts:24` | REST, documented (deprecated) `GET /voice/regions` | Only `GET /api/guilds/{guild}/regions` | **Document** (deprecated by Discord; low value) | Trivial |

### Harmony/Spacebar extensions (reject, no Discord counterpart)

Billing and payment sources (`/users/@me/billing/**`), collectibles/store marketing, `/warp`
licenses, `/teams`, `/beaker`, `/science`, `/track`, `/stop`, hub waitlist `/signup`,
guild automations (`/guilds/automations/**`), internal WebRTC (`/internal/webrtc/**`), the
Spacebar well-known/discovery documents (`/-/.well-known/spacebar`, `/-/_spacebar/api`),
`/policies/instance/**`, the Spacebar-style `/auth/**`, `/connections/**`, `/oauth2/**` provider
flow, `/mfa`, `/reporting/**` and the root `POST /` tracking endpoints. Not proposed for porting.

### Federation / remote discovery

None. Harmony is instance-local; no `/federation/**` or cross-instance discovery routes were found.

### Upstream-dead or test-only

`template.ts.disabled`, opcode 41 ("Update Time Spent Session ID", a no-op), opcode 12
(`GUILD_SYNC`, marked "technically deprecated" in the comment), opcode 40 (heartbeat alias).
Native already has op 12 and treats 40 like 1.

### Models and functions

Harmony's 53 entities all map to native concepts: 42 share a name, and the rest are aliases
(`BackupCodes`→`BackupCode`, `Categories`→`Category`, `Config`→`ConfigEntry`,
`ConnectionConfigEntity`→`ConnectionConfig`, `OAuth2Grant`→`OAuth2Authorization`/`OAuth2Token`,
`Device`→`PushDevice`/`Session`, `Encryption`→`E2ee*`, `Stream`→`StreamSession`/`VoiceStream`,
`UserSettings`→`UserSetting`, `UserSettingsProtos`→`UserSettingsProto`,
`ValidRegistrationTokens`→`ValidRegistrationToken`, `Migration`→EF migrations, `RunningPolls`→
native poll answer storage). There is no Harmony model, column or utility function worth
harvesting beyond the routes above.

## Register check

No row in `docs/parity/unverified-register.md` or `.opencode-findings/harvest-registry.md`
mentions Harmony, so nothing here duplicates a closed item. Related closed rows:
ACC-06 (public user projection), APP-06 (webhook interaction-token follow-ups) and INST-12
(well-known voice regions) do not cover items 1-5.

## Recommendation

1. Port `GET /users/{user_id}` and the two `GET /webhooks/*` routes (canonical spec, small).
2. Port `GET /users/@me/settings-proto/{1,2}[/json]` (documented, read path only).
3. Document `GET /voice/regions` as a deprecated Discord endpoint unless a client needs it.
4. Reject the billing, store, warp, teams, WebRTC, well-known and Spacebar OAuth/auth families.
