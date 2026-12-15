# Canary hub route gaps

The hub in `Spacebar.API/Extras/MissingClientRoutes.cs` registers every remaining canary-client
route behind the generic default. This pass replaced the default on the whole surface with real
behaviour, then swept the contract suite for regressions the default had hidden.

## Route audit

- All 450 patterns in `MissingClientRoutes.Patterns` are answered by a handler, a native media
  route, or a hub-area implementation (`Handle`, `Register`, `Extra`, `MapGuildsAsset`).
- Remaining defaults were classified by client evidence (Phoenix `libdiscord.log` decode
  failures, Gravecord route probes) and every one of the five client-used defaults was implemented
  for real: achievements list/claim/ack/unread-state, game servers and regions, gift-code
  deliveries.
- A runtime sweep of all 450 patterns with real guild/channel ids returns zero 5xx.

## Implemented areas

| Area | Behaviour |
|---|---|
| Achievements | `dbo.achievements` / `dbo.user_achievements` (migration 0093), list split into unclaimed/claimed, claim and unread-ack timestamps, unread-state from rows |
| Library | `dbo.user_library` install flags/branch state, GET/PATCH/POST installed/DELETE |
| Game servers | `dbo.game_servers` CRUD, POST create from `game_server_name`/`game_server_region`, wake, regions |
| Notification settings | Declarative settings, muted games, snapshots create/get/restore/delete, per-guild game notification overrides, ack-dm-upsell settings |
| Billing shapes | History from entitlements, wallet, payment intents, Adyen/Apple shapes, subscription rewards/eligibility/reactivation |
| Gift surfaces | Recipient validation and batch lookup, intent dismissals, gift-code GET by id |
| Gravity / widgets | Multipart uploads, ICYMI shapes, clip upload |
| Connections / phone | Link-dispatch callback, support-ticket validation, TOTP enable resend/verify with a local TOTP verifier |
| Media | API-prefixed badge icons, user banners, avatar decoration presets and video-filter assets served as bytes |
| Channels | Directory entries now include the guild itself, counts `{count, guilds, users}`, partial entries carry `id`/`name`, DELETE answers `{id, deleted}`; custom-call-sounds and public-key routes accept the batch shapes |
| Store | Every legacy Nitro SKU answers its plan list as a `SubscriptionListing` object; unknown collectible SKUs answer a placeholder product |
| Badges | Orbs tier ids 17-20 seeded (migration 0094) |
| Remote auth | The web origin (`PublicOrigin`) is accepted alongside the socket host |
| Web | `/login`, `/register` and the verification pages serve the SPA |

## Behaviour fixes found by the suite

- Rate limit `Reset` used milliseconds as seconds (a 300 s window advertised ~7 days); the reset
  header and body now use the same seconds unit and the body `retry_after` is integral.
- Notification snapshot GET resolved through the video-filter asset store.
- Billing history read the entitlement `id` (bigint) as a string.
- `PATCH /users/@me` rejected `theme_colors`; the field (and the `primary_guild` object) is now in
  `UserModifySchema` and accepted on both self routes.
- Admin automod overview returned the lowercase UI shape while PATCH returned the engine shape;
  both now answer the engine shape.
- Admin collectible PATCH accepted unknown SKUs, nameplate/effect PATCH accepted unknown SKUs.
- `GET /games/detectable` and `GET /application-directory-static/categories` were anonymous;
  both are authenticated per the spec.
- `GET /sticker-packs/{id}` 404'd before the auth gate.
- Widget application entries for apps the instance never imported were silently kept; they now
  answer "This application has no profile widget."
- `/admin/staff/audit-log` (singular) was dropped; restored as an alias of `/audit-logs`.
- The gateway channel projection defaulted `linked_lobby`/`voice_hangout`/`most_recent_message` to
  `{}` and `game_id` to `"0"`, so the client showed every channel as "Text (Linked to Game)";
  the neutral defaults are now null (key omitted). Real links come from the channel row:
  `dbo.channels.linked_lobby` (JSON) and `game_id` (migration 0095), settable via
  `PATCH /channels/{id}` or `POST/PATCH/PUT /channels/{id}/linked-lobby` and surfaced on the
  REST and gateway channel shapes.
- READY hardcoded `flags`/`public_flags` to 2147483647 for every user, which set the
  client's PROVISIONAL_ACCOUNT and HAS_UNREAD_URGENT_MESSAGES bits (provisional banner and
  Urgent Message modal); READY now sends the stored flags. The public-user projection used by
  READY recipients also omitted `system`, so system accounts were not recognised as system DMs.
- Plaintext sends in an E2EE channel were refused even for clients without E2EE support
  (Gravecord); the author's active-device check now gates the 90002, so E2EE clients stay strict.
- The automod rule schema required `trigger_metadata` (the client omits it for suspected spam),
  capped exempt role/channel arrays at one item, and lacked `id`/`actions`; the rule handler now
  accepts the read-only `id`/`creator_id`/`guild_id` the client echoes back.
- `PATCH /guilds/{id}` rejected the guild's own immutable features echoed by the community
  onboarding (`BANNER`, `ANIMATED_ICON`, ...); they are now accepted and preserved, and the
  `rules_channel_id: "1"` create-channel sentinel works end-to-end.

## Contract harness fixes

- `disposable_host` grants the LocalDB service account access to its temp directory, waits for the
  instance to accept connections, and keeps `server.log` for diagnosis; own-host contracts
  (`age_verification`, `apex_plugins`, `games_invite`, `gateway_room_disconnect`) got the same
  grant.
- Voice key-package fixture writes a real leaf source byte, and peer joins match their own
  `user_id`.
- Stale expectations updated for the seeded defaults (apex Phoenix keys, directory categories,
  Orbs balance 1,000,000, admin badge list, automod overview casing).

## Evidence

- `python Test/Spacebar.Server/route_coverage.py` and the four reference flags stay green
  (250/250 spec, 356/356 default, 359/359 mounted, 849/849 discord-oss, 186/186 oldcord).
- The full contract directory (85 scripts) passes in one sequential run; the two scripts that print
  no PASS banner (`chat_contract`, `rate_limit_contract`) exit 0. The hub runtime sweep reports
  zero 5xx.
- Phoenix and Gravecord signed in with no decode failures or 4xx on the exercised surfaces; the
  remote-auth socket stays open with the web origin.
