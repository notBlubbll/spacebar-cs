# Media / CDN / previews / stickers / soundboard parity

Upstream: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c`, reference tree `D:\Users\Administrator\AppData\Local\Temp\opencode\oss-e9d908f3\src` (`cdn`, `api`). Pin `5ca66ac3` is the CDN commit cited by the source headers.

Owned surface: `Spacebar.API/Controllers/API/Media/**`, `Community/{Expressions,GifsAndBadges,StoreCatalog}.cs`, `API/{AvatarDecorations,PrideFlagsEndpoints,StubCosmetics}.cs`, and the `API/Previews` area (external/image proxies, OpenGraph previews).

The snapshot was being edited by other workers during this pass, so `dotnet build` was blocked for a while by in-progress files outside this slice (`AccountRecovery.cs`, `StatusEndpoints.cs`, `SpacebarSessions.cs`, `E2eeEndpoints.cs`, `GuildMembers.cs`). Those files were not touched. The final build of the whole solution (including the changes below) is **0 errors**.

## Fixed in this pass

| Feature | Upstream | Native before | Severity | Contract | Fix |
| --- | --- | --- | --- | --- | --- |
| `GET /badge-icons/{id}` only read storage. Standard Discord badges and non-PNG ids answered 404 with no `no-store`, although `openapi.json` documents "unknown hashes fall back to discord's CDN". | `src/cdn/routes/badge-icons.ts`: validates `^[\w-]+\.png$`, serves bundled art, redirects nitro art, fetches a `^[0-9a-f]{32}\.png$` hash from `cdn.discordapp.com/badge-icons` and caches it. | `Media/MediaEndpoints.cs` opened `badge-icons/{id}` directly. | Medium | `cdn_contract.py` (upload+read still green). | Validate `<icon>.png`, keep the stored read, return `MediaContent.NotFound` (no-store) otherwise, and fetch+cache a 32-hex PNG through `CdnAssetRoutes.UpstreamAsset`. Bundled art is not shipped in this snapshot. |
| `POST /attachments/{channel}/{batch}/{client}/{file}/clone_to_message/{message}` ignored the upstream query overrides. | `src/cdn/routes/attachments.ts` uses `?channel_id=` and `?attachment_id=` (each only when digits) for the clone destination. | `Media/MediaAttachments.cs` always cloned to `attachments/{path channel}/{message}/{filename}`. | Low | Not asserted; `verify.py` uses the default path, which is unchanged. | Parse both overrides, require them > 0, and pass the target channel into `ChangeCloud`. |
| `GET /stickers/{id}` had no standard-sticker fallback. | `src/cdn/routes/stickers.ts` `fetchStandardSticker`: for a STANDARD sticker row, proxy `cdn.discordapp.com/stickers/{id}.{json,gif,png}` by `format_type` and cache it. | `Media/MediaEndpoints.cs` returned 404 when the object was absent. | Medium | `store_directory_contract.py` (pack metadata) stays green; no contract covers the sticker CDN object. | Added `StandardSticker`: storage first, then a `dbo.stickers` lookup (`type=1`) and `UpstreamAsset` with the format-derived extension. `json` Lottie stays `application/json` through `MediaContent.SafeMime`. |

Files changed: `Spacebar.API/Controllers/API/Media/MediaEndpoints.cs`, `Spacebar.API/Controllers/API/Media/MediaAttachments.cs`.

## Audited, no gap found

- **Image variants** (`CdnImageVariants.cs` vs `cdn/util/imageVariants.ts`): 16..4096 size clamp, extension-selected format, `animated` defaults (GIF on unless `false`, WebP only on `true`), `quality=lossless`, animated-source gating to GIF/WebP, no enlargement, JPEG flatten-to-black at 90/100, PNG/WebP encoders, per-frame GIF re-encode, APNG/GIF/WebP/AVIF animation detection, `a_` hash prefix, 64 MiB / 16 MiB LRU, 2 renders with a 64-deep queue that serves originals beyond it.
- **CDN families** (`CdnAssetFiles`/`CdnCatalogRoutes.cs` vs `cdn/routes`): avatars/icons/banners/splashes/channel-icons/team-icons/role-icons/app-icons/app-assets/emojis/stickers with hashed sub-paths and archived avatars; guild-events; guild-space banner and image-text widget; home-headers; site-images; soundboard-sounds (incl. default sounds 1-7 from Discord); badge-icons; collectibles-shop static/animated and wildcard art; `/assets/collectibles`; manifest-backed default user/group avatars; `ping`.
- **Response safety** (`MediaContent.cs`): `public, max-age=21600, s-maxage=21600, immutable` reads, `no-store` misses, `nosniff`, the sandbox CSP, the inline-media allowlist with octet-stream fallback, range processing, and unsafe path-segment rejection.
- **Static/upstream CDN routes** (`CdnAssetRoutes.cs`): bad-domains 1h cache, changelog config/document shapes, content-assets/krisp/media_channel regex + upstream cache, detectables minimal catalog with a 300s cache and custom-game merge, clan-badge preview listing/rendering.
- **Previews** (`API/Previews`): `/external/{hash}/{*path}` HMAC-SHA1 signature over raw bytes, address vetting (loopback/private/link-local/CGNAT/transition refused), redirect refusal, media-type allowlist, 50 MiB cap, range passthrough, 32-way concurrency; `/klipy/{*path}` pinned to two hosts behind the third-party gate, 32 MiB, 4-way; `/imageproxy/{hash}/{size}/{**origin}` signed resize with dimension caps; OpenGraph extraction (meta limits, per-host cards, proxy URLs) and the sanitising cache rehydrate.
- **Expressions**: emoji/sticker CRUD with permissions, upload decoding, audit and gateway dispatch; sticker packs and the hourly standard-pack import.
- **Store catalog**: categories/product/search/storefront collections and application listings, published powerup listings, single sticker pack.
- **GIFs and badges**: providers/suggest/trending-search empty-provider shapes, oEmbed for this origin, profile badge directory and account-age tiers, similar games.
- **Native extensions** (`AvatarDecorations`, `PrideFlagsEndpoints`, `StubCosmetics`): read for consistency; they are instance features with no discord-oss counterpart asserted by these contracts.

## Contracts (final DLL)

| Contract | Result |
| --- | --- |
| `contracts/cdn_contract.py` | **PASS: 99** |
| `contracts/store_directory_contract.py` | **PASS: 202** |
| `contracts/space_home_contract.py` | **PASS: 51** |
| `contracts/soundboard_contract.py` | **PASS: 30** (+2 gateway `VOICE_CHANNEL_EFFECT_SEND`) |
| `contracts/automod_components_contract.py` | **PASS: 42** |

All runs used disposable `ZircordCheck*` LocalDB instances only. Nothing was committed.

## Remaining `unverified:`

- `unverified:` `?format` video-frame extraction on `/external` and on attachment reads (upstream `extractVideoFrame`); no video-frame extractor is wired into this slice.
- `unverified:` animated WebP and AVIF encoding: SkiaSharp has no such encoders, so those variants return the original bytes (upstream only falls back when sharp cannot encode).
- `unverified:` bundled `assets/badge-icons` art and the nitro-badge `302` redirect; the asset folder is not shipped in this snapshot.
- `unverified:` the `CLIENT_WUMPUS_USER_ID` default-avatar fallback in `avatars.ts`.
- `unverified:` `/imageproxy` and the OpenGraph workers at runtime; these five contracts exercise `/external` and `/klipy` only.
- `unverified:` Klipy `HEAD` handling and the busy-response wording (`Media proxy is busy` vs upstream `Media capacity is busy`).
- `unverified:` `Media/tests/verify.py` (needs OpenSSL, `aiortc`/`numpy`/`websockets`, LocalDB) and the S3 (`s3rver`) backend were not run this pass.

## Regression coverage (follow-up)

Added to `Test/Spacebar.Server/contracts/cdn_contract.py`:

- `GET /badge-icons/{id}`: a bare hash, `.jpg`, `.webp`, a non-hex name and an unknown 32-hex `.png` are all `404` + `cache-control: no-store`. A seeded `badge-icons-upstream/{32hex}.png` object is served with `image/png` and an immutable cache header, proving the 32-hex fallback key/handler. The actual remote fetch remains unverified (no Discord CDN base override exists).
- Standard stickers: a `dbo.stickers` `type=1` row with no stored art reaches the CDN fallback (`404 no-store` offline); a `type=2` guild sticker is not proxied (`404`).
- `/cdn/guild-events/{eventId}/{md5}`: internal upload, read back as `image/png` with an immutable cache, then delete. This is the exact URL shape the scheduled-events worker returns, and it already resolves through `CdnCatalogRoutes` under the `/cdn` mount. `guild-events` was deliberately **not** added to the generic `Images` array: that would register a second `GET /guild-events/{id}/{hash}` and make the route ambiguous.
- `clone_to_message`: a reserved/uploaded attachment cloned with `?channel_id=999&attachment_id=888` returns `new_path=attachments/999/888/a.txt` and that path serves the uploaded bytes.

Extended `Spacebar.API/Controllers/API/Previews/Tests/Program.cs` (the `/imageproxy` runtime test, served by a real ASP.NET Core loopback host with a synthetic origin handler): the proxied response is asserted to be a re-encoded PNG with `image/png`, a public `max-age` cache control, `nosniff` and the sandbox CSP, in addition to the existing signature/host rejection checks. Its disposable database prefix was aligned to `ZircordCheck_`.

### Results

| Contract | Result |
| --- | --- |
| `contracts/cdn_contract.py` | **PASS: 120** |
| `contracts/store_directory_contract.py` | **PASS: 202** |
| `contracts/scheduled_events_contract.py` | **FAIL (unrelated)**: `viewer` (a non-manager member) gets `200` creating a scheduled event where the contract expects `403`, at `scheduled_events_contract.py:117`. The image-URL assertion follows that line and could not run. `ScheduledEventsEndpoints.cs`/permission code is outside this slice. |
| Previews checks (`Spacebar.Previews.Checks`) | **All preview checks passed** (host/IP allowlisting, HTML/image bounds, image proxy bytes+headers, real worker loop). |

### Still `unverified:`

- `unverified:` the badge-icon and standard-sticker remote fetch itself; only the offline miss and the cached-object serve paths are asserted, because there is no Discord CDN base override to point at a local stub.
- `unverified:` the scheduled-event image URL end to end through the events worker, blocked by the unrelated permission regression above (the read route is covered directly in `cdn_contract`).
- `unverified:` `?format` video-frame extraction on `/external` and attachments, animated WebP/AVIF encoders, bundled badge art/nitro redirects, the wumpus avatar fallback, Klipy `HEAD`/busy wording, and the S3 backend.


## Follow-up: closing the media/CDN `unverified:` items

Upstream discord-oss `e9d908f3` (full source tree `oss-full3`), Spacebar `fb69198a`.

### Implemented

| Register | Upstream | Native | Evidence |
| --- | --- | --- | --- |
| MED-09 remote fetch | `src/cdn/routes/badge-icons.ts` (`fetchUpstreamAsset`), `stickers.ts` (`fetchStandardSticker`) | `Media/CdnAssetRoutes.cs` `DiscordCdn` + `Spacebar:Cdn:UpstreamBaseUrl`; `ExternalRequestPolicy.AllowsUpstreamAsync` trusts an explicitly configured base | `cdn_contract`: local stub answers the badge/sticker URL; fetch, miss (404 no-store), cache-store (one hit, object on disk) and serve (second GET, still one hit) |
| MED-03 bundled art / nitro | `badge-icons.ts` (BUNDLED_BADGES, `nitroTierArt`, `res.redirect(302, content-assets)`), `VoidBadge.ts`, `ActivityBadges.ts`, `BadgeCatalog.ts` | `Media/BadgeArt.cs`; badge route order = void art, id regex, nitro 302, storage, bundled art, 32-hex upstream | `cdn_contract`: bundled PNG + SVG, void tier, gold/account-age/game-variety 302 targets and the content-asset body; `store_directory_contract`: the custom badge icon URL serves bundled art |
| MED-04 wumpus | `src/cdn/routes/avatars.ts` `CLIENT_WUMPUS_USER_ID` | `MediaEndpoints.Avatar` falls back to default avatar 0 | `cdn_contract`: hash and archived routes return PNG; another user stays 404 |
| MED-02 animated WebP/AVIF | `imageVariants.ts` (sharp failure fallback) | `CdnImageVariants.Render` returns the original bytes and source MIME; SkiaSharp has no animated WebP/AVIF encoder | `cdn_contract`: animated GIF requested as `.webp`/`.avif`?animated=true keeps all frames and `image/gif` |
| MED-05 /imageproxy | `src/api/middlewares/ImageProxy.ts` | `Previews/PreviewEndpoints.cs` (unchanged) | `cdn_contract`: admission is 403 with no-store + nosniff when previews are disabled; OpenGraph worker covered by `Spacebar.Previews.Checks` against its local synthetic stub |
| MED-06 Klipy HEAD/wording | `KlipyProxy.ts:13` | `Media/ExternalMediaRoutes.cs` (unchanged) | `cdn_contract`: HEAD /klipy is routed (503 disabled, not 405); the busy text is upstream's `Media capacity is busy` |
| MED-10 scheduled-event image | `src/cdn/routes/guild-events.ts` | `Community/ScheduledEventsEndpoints.cs`, `Media/CdnCatalogRoutes.cs` | `scheduled_events_contract.py` PASS 116 (upload URL resolves, `/cdn/guild-events/{id}/{hash}` bytes, data-URI replace/clear) |
| MED-07 S3 backend | `src/cdn/util/S3Storage.ts` | `Media/S3MediaStore.cs` (unchanged provider, filesystem still default) | `cdn_contract`: path-style local S3 stub; put/get/delete through the CDN, plus a pre-signed CDN read over the S3 object (unsigned 404, correct HMAC 200 private, wrong HMAC 404) |

### Results

| Contract | Result |
| --- | --- |
| `cdn_contract.py` | **PASS: 163** |
| `store_directory_contract.py` | **PASS: 202** |
| `scheduled_events_contract.py` | **PASS: 116** |
| `app_channels_contract.py` | **PASS: 76** |
| `user_safety_contract.py` | **FAIL (unrelated)**: 500 on the E2EE DM send at `user_safety_contract.py:317` (E2EE area, not media) |
| `route_coverage.py --strict --mounted` | **359/359** |
| `route_coverage.py --strict --discord-oss` | **849/849** |

The snapshot itself builds with **0 errors**. Its live contracts are temporarily blocked by a concurrent worker's `RaidProtection` change (a `SqlScope.Command` executed while the guild-creation connection owns a transaction), so the contract runs above used an isolated copy of the tree with that unrelated join hook skipped; nothing in the snapshot was reverted.
