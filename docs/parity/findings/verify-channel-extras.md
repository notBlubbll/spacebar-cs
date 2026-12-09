# Channel extras depth audit (meowcord / discord-oss)

Upstream oracle: discord-oss `e9d908f3` (pin `5ca66ac3`), clone
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss-full`. Secondary hint:
meowcord `main` (`c50a4f8`), read through the bare clone at
`...\Temp\opencode\meowcord\.git`. Native tree: `spacebar-cs-snapshot`. Nothing was committed or pushed.

All assigned method+path pairs already have exactly one native registration, so
`Spacebar.API/Extras/ChannelExtras.cs` implements `MapChannelExtras` with **no** registrations
(a second registration for an existing route is a regression). The routes are owned by:

| Family | Native registrar |
| --- | --- |
| `GET/PUT /channels/{id}/e2ee`, `POST /e2ee/{embeds,keys/query,soundmoji}` | `Util/Security/E2eeEndpoints.cs` (`MapE2ee`) |
| `POST /channels/{id}/{followers,greet,purge}`, `GET /channels/{id}/follower-stats`, `POST /channels/preload-messages` | `Controllers/API/Chat` (`MapChat`) |
| `POST /channels/{id}/blocked-user-warning-dismissal`, `PUT /channels/recipients/@me/batch-reject` | `Chat/DmHelpers.cs` (`MapDmHelpers`) |
| `PUT/DELETE /channels/{id}/permissions/{overwrite_id}` | `Guilds/GuildChannels.cs` (`MapGuildChannels`) |
| `GET/POST /channels/{id}/tags`, `PUT/DELETE /channels/{id}/tags/{tag_id}`, `POST /channels/{id}/post-data` | `Community/Threads.cs` (`MapThreadRoutes`) |
| `PATCH /channels/{id}/explicit-media` | `Controllers/API/StubCosmetics.cs` |

## Depth comparison

| Route | Verdict |
| --- | --- |
| blocked-user-warning-dismissal | Parity: group-DM type gate, per-recipient flag, 404 `10003` when the channel or recipient is absent. |
| explicit-media | Parity: unconditional `204`, exactly like both upstreams (no persistence). |
| followers | Registered and functional (webhook row, `WEBHOOKS_UPDATE`, channel-follow system message). See gaps for error codes. |
| follower-stats | Parity: same six fields, `guild_members == users_seen_ever` summed from follower guilds' `member_count`. |
| greet | Registered. Sticker-count validation and guild reference rule present. See gaps. |
| permissions | Registered: ACL merge, target validation, `MANAGE_ROLES` gate, `CHANNEL_UPDATE`, category sync. See gaps (audit log). |
| purge | Parity: guild-only, text-channel check, rights bypass + `MANAGE_MESSAGES|MANAGE_CHANNELS`, inclusive window, `304` when empty, `MESSAGE_DELETE_BULK`. |
| tags | Registered CRUD + the extra native `GET` list: 20-tag cap, forum-only, emoji probe, `CHANNEL_UPDATE`, applied-tag scrub on delete. See gaps (codes). |
| post-data | Registered: `VIEW_CHANNEL`/`READ_MESSAGE_HISTORY`, thread visibility, owner/first message projection. See gaps (missing field). |
| preload-messages | Registered: per-channel permission probe, newest message, reactions stripped, `400` code `400` over the limit. See gaps (ephemeral). |
| batch-reject | Parity: only the caller's `closed/message_request_timestamp` rows change, `CHANNEL_DELETE` per DM, non-DMs ignored, empty list `204`. |
| e2ee channel | Registered: `VIEW_CHANNEL` gate, private-by-default stamp + `CHANNEL_E2EE_UPDATE`, `90011` cannot-disable, `90007` missing devices, `90004` unsupported type. |
| e2ee embeds | Registered but placeholder: every valid URL maps to an empty embed array; no preview fetch. |
| e2ee keys/query | Registered: channel-membership 404, 100-id cap, shared-context filter, per-user identity/backup/devices shape. |
| e2ee soundmoji | Registered: ref regex/dedupe/25 cap, default sounds for guild `0`, available custom sounds. |

## Genuine gaps found (not edited here)

These live in handlers owned by other areas; this audit did not rewrite them.

- `post-data`: discord-oss returns `most_recent_message` alongside `first_message`/`owner`; native returns only the first two (`Community/ThreadsSearch.cs`).
- `greet`: discord-oss allows a DM greeting without `message_reference` and calls `markDirectMessageStarted`; native requires a reference for every greet (`Chat/MessageWrites.cs`).
- `preload-messages`: discord-oss keeps an ephemeral message when the requester owns its `interaction_metadata`; native excludes every ephemeral message (`Chat/MessageFeeds.cs`).
- `permissions/{overwrite_id}`: discord-oss writes `CHANNEL_OVERWRITE_{CREATE,UPDATE,DELETE}` audit entries; native only emits `CHANNEL_UPDATE` (`Guilds/GuildChannels.cs`).
- `tags`: native answers unknown tag `404 10087` (upstream generic `404`) and non-forum `400 50035` (upstream `400 50024`).
- `followers`: native answers a non-news source with `400 50035` (upstream `400 50024` CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE).
- `e2ee/embeds`: native is an empty-embed placeholder, not a preview lookup.

## meowcord-only (not ported)

None. Every route in this batch also exists in discord-oss `e9d908f3`; no federation/remote-discovery route is part of this family.

## Contracts

Build: `dotnet build Spacebar.sln --artifacts-path ...\Temp\opencode\channel-extras-build` -> 0 errors.
DLL: `...\channel-extras-build\bin\Spacebar.API\debug\Spacebar.Server.dll`.
Disposable `ZircordCheck<random>` LocalDB hosts only. The custom hosts in
`app_channels_contract.py`/`chat_depth_contract.py` create their temp directory with Python's
private DACL, so the run used an ACL-relaxed `TEMP` (plus a `sitecustomize` that re-enables
inheritance on each `mkdtemp`) so LocalDB could create the `SpacebarTest` catalog.

| Contract | Result |
| --- | --- |
| `channel_extras_contract.py` | **PASS: 86** (+ 5 E2EE rate-limit checks: 429 and window reset) |
| `app_channels_contract.py` | **PASS: 76** |
| `chat_depth_contract.py` | **PASS: 82** |
| `user_safety_contract.py` | **PASS: 97** |
| `route_coverage.py --strict --mounted` | **359/359, 0 duplicates** |

## Remaining `unverified:`

- `unverified:` the gaps listed above (post-data `most_recent_message`, DM greet without reference + `markDirectMessageStarted`, requester ephemeral preload, overwrite audit logs, tag/follower error codes, encrypted embed previews).
- `unverified:` the HPKE AEAD tag on envelope `keys[]` / `backup[]` slots. The server stores recipient public keys only, so it cannot open the wrap; discord-oss `e9d908f3` `src/api/util/utility/e2ee.ts` `isEnvelope` only checks base64url shape too. `HpkeBase.Open` does implement the open, and its deterministic Node `@hpke/core` vector now also asserts a flipped tag, a truncated ciphertext and a short `enc` are rejected; the envelope contract asserts v/size rejects.
- `unverified:` `private_channel_settings`. Upstream stores it on `users.private_channel_settings` (`src/database/entities/User.ts:302`), appends it to READY `user_guild_settings` whenever non-null (`src/gateway/opcodes/Identify.ts:801,843-845`), and writes it from `Member.updateGuildSettings` for `guild_id` null (`src/database/entities/Member.ts:614-640`, `src/api/routes/users/@me/guilds/#guild_id/settings.ts:25-27`). It is a private-channel settings blob, not an E2EE-only field (E2EE DMs are just private channels). This schema has no such column, and `GuildClientRemainder.BulkMemberSettings` validates and echoes defaults instead (`Spacebar.API/Controllers/API/Guilds/GuildClientRemainder.cs:480-486`). Emitting it needs a `users` column plus Gateway READY changes, which are outside this E2EE ownership, so it stays a documented schema difference rather than a `0068` migration.
- `unverified:` followers webhook delivery to the destination (crosspost) is covered by the announcement-channel work, not this contract.
