# Rigel server → Spacebar C# route parity audit

- **Date:** 2026-12-12
- **Rigel source:** [rigelchat/server](https://github.com/rigelchat/server), pinned at `cca436a78bc856b183886076fdf67abcac5ecc52` (`v0.1.0-alpha.12`)
- **Native source:** local `spacebar-cs` checkout (`Spacebar.Server/Spacebar.Server.csproj`; there is no `Spacebar.API` project in this tree)
- **Method:** rigel `METHOD + path` pairs were extracted from the axum route registrations in `src/routes/**/*.rs` (`.route(...)`, method chains and `.nest(...)` prefixes composed). The native list came from `Spacebar.Server.dll --list-routes`. This is an audit only; no routes were implemented.

Both sides are compared on a normalized path: the `/api/v9` or `/api` prefix is stripped (rigel mounts the same router at both), path parameters (`{id}`, `{guildId:long}`, `{**path}`, `:id`) become `{}`, and trailing slashes are ignored.

## Totals

| Metric | Count |
| --- | ---: |
| Rigel route registrations (METHOD + path, incl. `/api` and `/api/v9` mirrors) | 335 |
| Rigel distinct normalized METHOD + path | 162 |
| Native METHOD + path endpoints | 1,303 |
| Shared normalized METHOD + path | 96 |
| **Missing natively (Discord-plausible)** | **42** |
| **Excluded (not Discord)** | **24** |

The native count includes admin, `CONNECT` and `HEAD` routes rigel does not have; only rigel → native gaps are recorded here. Native also serves the API at `/api` only (version segments are normalized in middleware), while rigel nests the same router under `/api` and `/api/v9`.

## Implementation status

All 42 rows below were implemented on 2026-12-12 (same day as the audit):

- Media 12 + discovery 3: commit `fc22266` / `bb8226b` (media aliases share the CDN handlers; discovery browse/preview/join in `Community/Discovery.cs`).
- Guild management 13 + expression metadata 3: commit `66115fe` (discovery application lifecycle, bulk/clone expressions, self member, hoist positions, ownership transfer).
- OAuth2 applications 8 + `users/check-tag`: commit `c230f59`.
- Thread self-membership 2 + `read-states/ack`: commit `76c2c6a` (`@me` routes already existed and were verified).
- Legacy boost apply body (`{}`) and unknown-guild 404: commit `8a83068`.
- Excluded-but-portable extras also landed: `/.well-known/fluxer`, username availability/suggestions, `/gifs/featured`, `/gifs/register-share`, Tenor/Klipy aliases, `/users/@me/applications`, favorite-GIF resolve, mobile-device register/unregister, profile-badge preview, sudo MFA methods.

Contracts: `rigel_guild_routes_contract.py` PASS 40, `discovery_routes_contract.py` PASS 35, `chat_depth_contract.py` PASS 195, `cdn_contract.py` PASS 210, `applications_admission_contract.py` PASS 212, `oldcord_contract.py` PASS 231. The excluded table below stays excluded.

## Missing (Discord-plausible)

| Method | Normalized path | Rigel source | What it does | Native equivalent / note |
| --- | --- | --- | --- | --- |
| DELETE | `/channels/{}/thread-members/@me` | `src/routes/api/channels/threads.rs:44` | Leave a thread as the current user. | Native only has PATCH /channels/{channelId}/thread-members/@me/settings. |
| PUT | `/channels/{}/thread-members/@me` | `src/routes/api/channels/threads.rs:44` | Join a thread as the current user. | Native only has PATCH /channels/{channelId}/thread-members/@me/settings. |
| GET | `/discovery/guilds` | `src/routes/api/discovery.rs:20` | Browse/search discoverable guilds. | Native covers discovery via /discovery/categories and /discoverable-guilds. |
| GET | `/discovery/guilds/{}/channels/{}` | `src/routes/api/discovery.rs:22` | Preview a channel of a discovery guild. | Native has no equivalent. |
| POST | `/discovery/guilds/{}/join` | `src/routes/api/discovery.rs:21` | Join a guild from the discovery browser. | Native has no direct equivalent (join goes through invites). |
| GET | `/emojis/{}/metadata` | `src/routes/api/emojis.rs:15` | Emoji metadata for an emoji id. | Native has GET /emojis/{id}/source and /emojis/{id}/guild. |
| DELETE | `/guilds/{}/discovery` | `src/routes/api/guilds/mod.rs:63` | Withdraw the guild discovery application. | Native exposes Discord-shaped /guilds/{id}/discovery-metadata. |
| GET | `/guilds/{}/discovery` | `src/routes/api/guilds/mod.rs:63` | Get the guild discovery application status. | Native exposes Discord-shaped /guilds/{id}/discovery-metadata + /discovery-requirements + /discovery-categories. |
| PATCH | `/guilds/{}/discovery` | `src/routes/api/guilds/mod.rs:63` | Edit the guild discovery application. | Native exposes Discord-shaped /guilds/{id}/discovery-metadata. |
| POST | `/guilds/{}/discovery` | `src/routes/api/guilds/mod.rs:63` | Apply for guild discovery. | Native exposes Discord-shaped /guilds/{id}/discovery-metadata. |
| POST | `/guilds/{}/emojis/bulk` | `src/routes/api/guilds/emojis.rs:27` | Bulk-create guild emojis. | Native only supports single-emoji create. |
| POST | `/guilds/{}/emojis/clone` | `src/routes/api/guilds/emojis.rs:31` | Clone an emoji from another guild. | Native has no equivalent. |
| GET | `/guilds/{}/members/@me` | `src/routes/api/guilds/members.rs:21` | Get the current user's member record for a guild. | Native has /users/@me/guilds/{id}/member and /guilds/{id}/members/{user_id}. |
| PATCH | `/guilds/{}/members/@me` | `src/routes/api/guilds/members.rs:21` | Update the current user's own member profile/nick. | Native has PATCH /guilds/{id}/members/{member_id}. |
| DELETE | `/guilds/{}/roles/hoist-positions` | `src/routes/api/guilds/roles.rs:28` | Reset role hoist positions. | Native updates positions through PATCH /guilds/{id}/roles. |
| PATCH | `/guilds/{}/roles/hoist-positions` | `src/routes/api/guilds/roles.rs:28` | Reorder role hoist positions. | Native updates positions through PATCH /guilds/{id}/roles. |
| POST | `/guilds/{}/stickers/bulk` | `src/routes/api/guilds/stickers.rs:27` | Bulk-create guild stickers. | Native only supports single-sticker create. |
| POST | `/guilds/{}/stickers/clone` | `src/routes/api/guilds/stickers.rs:32` | Clone a sticker from another guild. | Native has no equivalent. |
| POST | `/guilds/{}/transfer-ownership` | `src/routes/api/guilds/mod.rs:50` | Transfer guild ownership to another member. | Native has no equivalent endpoint. |
| GET | `/media/attachments/{}/{}/{}` | `src/routes/media.rs:43` | Serve message attachment media. | Native equivalent: GET /cdn/attachments/{channel}/{attachment}/{filename}. |
| GET | `/media/avatars/{}/{}` | `src/routes/media.rs:27` | Serve user avatar media. | Native equivalent: GET /cdn/avatars/{id}/{hash}. |
| GET | `/media/banners/{}/{}` | `src/routes/media.rs:29` | Serve user/guild banner media. | Native equivalent: GET /cdn/banners/{id}/{hash}. |
| GET | `/media/embed-splashes/{}/{}` | `src/routes/media.rs:31` | Serve guild embed splash media. | Native has no embed-splash route. |
| GET | `/media/emojis/{}` | `src/routes/media.rs:41` | Serve emoji media. | Native equivalent: GET /cdn/emojis/{id}. |
| GET | `/media/external/{}/{}` | `src/routes/media.rs:47` | Proxy signed external media. | Native equivalent: GET /external/{hash}/{*path} (at root). |
| GET | `/media/guilds/{}/users/{}/avatars/{}` | `src/routes/media.rs:33` | Serve guild member avatar media. | Native equivalent: GET /cdn/guilds/{guild}/users/{id}/avatars/{hash}. |
| GET | `/media/guilds/{}/users/{}/banners/{}` | `src/routes/media.rs:37` | Serve guild member banner media. | Native equivalent: GET /cdn/guilds/{guild}/users/{id}/banners/{hash}. |
| GET | `/media/icons/{}/{}` | `src/routes/media.rs:28` | Serve guild icon media. | Native equivalent: GET /cdn/icons/{id}/{hash}. |
| GET | `/media/role-icons/{}/{}` | `src/routes/media.rs:32` | Serve role icon media. | Native equivalent: GET /cdn/role-icons/{id}/{hash}. |
| GET | `/media/splashes/{}/{}` | `src/routes/media.rs:30` | Serve guild splash media. | Native equivalent: GET /cdn/splashes/{id}/{hash}. |
| GET | `/media/stickers/{}` | `src/routes/media.rs:42` | Serve sticker media. | Native equivalent: GET /cdn/stickers/{id}. |
| POST | `/oauth2/applications` | `src/routes/api/oauth2.rs:25` | Create an OAuth2/bot application. | Native OAuth2 is token/authorization oriented; only /oauth2/applications/@me overlaps. |
| DELETE | `/oauth2/applications/{}` | `src/routes/api/oauth2.rs:27` | Delete an application. | Native OAuth2 is token/authorization oriented; only /oauth2/applications/@me overlaps. |
| GET | `/oauth2/applications/{}` | `src/routes/api/oauth2.rs:27` | Get one of the user's applications. | Native OAuth2 is token/authorization oriented; only /oauth2/applications/@me overlaps. |
| PATCH | `/oauth2/applications/{}` | `src/routes/api/oauth2.rs:27` | Update an application. | Native OAuth2 is token/authorization oriented; only /oauth2/applications/@me overlaps. |
| PATCH | `/oauth2/applications/{}/bot` | `src/routes/api/oauth2.rs:34` | Update the bot profile for an application. | Native has no equivalent. |
| POST | `/oauth2/applications/{}/bot/reset-token` | `src/routes/api/oauth2.rs:38` | Reset an application's bot token. | Native has no equivalent. |
| GET | `/oauth2/applications/{}/public` | `src/routes/api/oauth2.rs:33` | Get public application info. | Native has no equivalent. |
| POST | `/oauth2/authorize/consent` | `src/routes/api/oauth2.rs:39` | Record OAuth2 authorize consent. | Native has GET/POST /oauth2/authorize instead. |
| GET | `/stickers/{}/metadata` | `src/routes/api/stickers.rs:16` | Sticker metadata for a sticker id. | Native has GET /stickers/{id} and /stickers/{id}/guild. |
| GET | `/stickers/{}/source` | `src/routes/api/stickers.rs:17` | Source guild of a sticker. | Native has GET /stickers/{id}/guild. |
| GET | `/users/check-tag` | `src/routes/api/users/mod.rs:21` | Check whether a username tag is available. | Native uses the /unique-username/* endpoints. |

## Excluded (not Discord)

These are Spacebar/Fluxer instance or vendor extras rather than Discord API surface. Most exist only on rigel; the GIF entries are a non-Discord provider proxy that the native port partially implements.

| Method | Normalized path | Rigel source | What it does |
| --- | --- | --- | --- |
| GET | `/.well-known/fluxer` | `src/routes/api/well_known_fluxer.rs:27` | Fluxer client instance config (registration mode, limits, premium traits). |
| GET | `/auth/username-availability` | `src/routes/api/auth.rs:22` | Check whether a username is free. |
| POST | `/auth/username-suggestions` | `src/routes/api/auth.rs:23` | Suggest a username from a display name. |
| GET | `/gifs/featured` | `src/routes/api/gifs.rs:26` | Featured GIFs from the configured provider (non-Discord GIF proxy). |
| POST | `/gifs/register-share` | `src/routes/api/gifs.rs:29` | Record a shared GIF with the provider (non-Discord). |
| GET | `/klipy/featured` | `src/routes/api/gifs.rs:26` | Deprecated vendor alias of the GIF proxy. |
| POST | `/klipy/register-share` | `src/routes/api/gifs.rs:29` | Deprecated vendor alias of the GIF proxy. |
| GET | `/klipy/search` | `src/routes/api/gifs.rs:25` | Deprecated vendor alias of the GIF proxy. |
| GET | `/klipy/suggest` | `src/routes/api/gifs.rs:28` | Deprecated vendor alias of the GIF proxy. |
| GET | `/klipy/trending` | `src/routes/api/gifs.rs:27` | Deprecated vendor alias of the GIF proxy. |
| GET | `/klipy/trending-gifs` | `src/routes/api/gifs.rs:36` | Deprecated vendor alias of the GIF proxy. |
| POST | `/read-states/ack` | `src/routes/api/read_states.rs:13` | Ack a single read state (native only has /read-states/ack-bulk). |
| GET | `/tenor/featured` | `src/routes/api/gifs.rs:26` | Deprecated vendor alias of the GIF proxy. |
| POST | `/tenor/register-share` | `src/routes/api/gifs.rs:29` | Deprecated vendor alias of the GIF proxy. |
| GET | `/tenor/search` | `src/routes/api/gifs.rs:25` | Deprecated vendor alias of the GIF proxy. |
| GET | `/tenor/suggest` | `src/routes/api/gifs.rs:28` | Deprecated vendor alias of the GIF proxy. |
| GET | `/tenor/trending` | `src/routes/api/gifs.rs:27` | Deprecated vendor alias of the GIF proxy. |
| GET | `/tenor/trending-gifs` | `src/routes/api/gifs.rs:36` | Deprecated vendor alias of the GIF proxy. |
| GET | `/users/@me/applications` | `src/routes/api/users/me.rs:41` | List the current user's applications. |
| POST | `/users/@me/favorite-gifs/resolve` | `src/routes/api/users/me.rs:42` | Resolve stored favorite-GIF URLs. |
| POST | `/users/@me/mobile-devices` | `src/routes/api/users/me.rs:44` | Register a mobile push device (204 stub). |
| POST | `/users/@me/mobile-devices/unregister` | `src/routes/api/users/me.rs:45` | Unregister a mobile push device (204 stub). |
| POST | `/users/@me/profile-badges/preview` | `src/routes/api/users/me.rs:35` | Preview profile badges. |
| GET | `/users/@me/sudo/mfa-methods` | `src/routes/api/users/me.rs:43` | List MFA methods available for sudo mode. |

## Behaviour differences on shared routes

- **Error envelope.** Rigel returns string codes with a flat error array: `{"code":"UNKNOWN_MESSAGE","message":"Unknown message","errors":[{"path":"...","code":"...","message":"..."}]}` (`src/error.rs`). Native returns Discord-style numeric codes with nested field errors: `{"code":10008,"message":"...","errors":{"field":{"_errors":[{"code":"...","message":"..."}]}}}` (`Util/Validation/ValidationErrors.cs`).
- **`GET /ping`.** Native's `instance` includes `id`; rigel's `Instance` omits it (`src/models/rest/ping.rs`).
- **`GET /.well-known/spacebar/client`.** Rigel advertises encoding `["json"]` and compression `["zstd-stream", null]`; native advertises `["etf","json"]` and `["zstd-stream","zlib-stream",null]`, plus an optional `admin` base URL (`src/routes/well_known_spacebar.rs` vs `InstanceEndpoints.cs`).
- **OAuth2 shape.** Native implements the token/authorization flow (`POST /oauth2/token`, `/oauth2/token/revoke`, `GET /oauth2/@me`, `/oauth2/tokens`, `/oauth2/userinfo`, `GET|POST /oauth2/authorize`). Rigel implements application management (`/oauth2/applications` CRUD, bot profile/token reset, `/oauth2/authorize/consent`). Only `/oauth2/applications/@me` overlaps.
- **Media base path.** Rigel serves assets under `/media/*`; native serves the same asset kinds under `/cdn/*` (and `/external/{hash}/{*path}` at the root). The 12 media rows above are path-shape gaps, not missing asset kinds.
- **Read states.** Native has `POST /read-states/ack-bulk` plus per-channel/message acks (`POST /channels/{channelId}/messages/ack`, `DELETE .../ack`, `POST /channels/{channelId}/messages/{messageId}/ack`). Rigel has `/read-states/ack` (single) and `/read-states/ack-bulk`, and acks at `/channels/{id}/messages/{message_id}/ack`.
- **Guild discovery.** Rigel exposes `/guilds/{id}/discovery` (status/apply/edit/withdraw); native exposes Discord-shaped `/guilds/{id}/discovery-metadata`, `/guilds/{id}/discovery-requirements` and `/guilds/{id}/discovery-categories/{id}`.

## Suggested implementation order (42 missing routes)

Grouped by area, highest client impact and lowest risk first:

1. **Media (12)** – `/media/*` asset routes. Native already has the equivalent handlers under `/cdn/*`, so this is mostly prefix/aliasing plus the missing embed-splash route.
2. **Guild management (13)** – discovery application (`GET/POST/PATCH/DELETE /guilds/{id}/discovery`, 4), emoji bulk/clone (2), sticker bulk/clone (2), self member (`GET/PATCH /guilds/{id}/members/@me`, 2), role hoist positions (2), ownership transfer (1).
3. **OAuth2 applications (8)** – application CRUD, public info, bot profile/token reset, authorize consent.
4. **Discovery browse (3)** – `GET /discovery/guilds`, join, channel preview.
5. **Expression metadata (3)** – emoji metadata, sticker metadata, sticker source.
6. **Thread self-membership (2)** – `PUT/DELETE /channels/{id}/thread-members/@me`.
7. **Username tag check (1)** – `GET /users/check-tag`.
