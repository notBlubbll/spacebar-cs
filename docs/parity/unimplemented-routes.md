# Unimplemented / failing client routes

Swept from `local-instance/logs/route-probe.log` (client traffic, native Phoenix). Counts are hits,
not requests. Rate-limit (429) and transport (PROXYERR) rows are excluded unless the route itself is
missing.

## Status (2026-12-13)

All rows below were re-probed against the deployed stack and now answer without the noted failure:
billing payments, outbound-promotion codes (added `/outbound-promotions/codes`), changelogs, bad-domains,
bad-hash-delta, favicon, sticker packs, app entitlements, referrals, message ack, typing, message create,
widget save, profile save, the v10 mount, games, storefront promotions/products, content inventory and
GIF trending all return 200/204. `GET /streams/{key}/preview` is 404 only for unknown stream keys.
GIF search/trending/suggest now have a local fallback when no provider is configured, so the picker no
longer shows an error state.
## Missing or stubbed routes

| Route | Status | Notes |
| --- | --- | --- |
| `GET /users/@me/billing/payments` | 404 | Payment history; Nitro billing page. |
| `GET /outbound-promotions/codes` | 404 | Promo code list; Shop/Nitro. |
| `GET /streams/{key}/preview` | 404 | Stream preview still for the voice channel. |
| `GET /api/changelogs/config_0.json` | 404 | Client changelog config (CDN path without /cdn). |
| `GET /api/bad-domains/current_revision.txt` | 404 | Bad-domain list revision. |
| `GET /bad-hash-delta` | 404 | Bad-domain hash delta without the `/api` prefix. |
| `GET /favicon.svg` | 404 | Only the admin page route exists. |
| `GET /sticker-packs/{packId}` | 404 | Known packs 404 from the single-pack route (collection is 200). |
| `GET /users/@me/applications/{app}/entitlements` | 400 | App entitlements reject the client query. |
| `GET /users/@me/referrals/eligibility` | 400 | Referral eligibility shape. |
| `POST /channels/{id}/messages/{messageId}/ack` | 400 | Message ack body. |
| `POST /channels/{id}/typing` | 400 | Typing body. |
| `POST /channels/{id}/messages` | 400 | Message create for the client's envelope. |
| `PUT /users/@me/widgets` | 400 | Widget save body. |
| `PATCH /users/@me` | 400/500 | Profile save still fails for some field sets. |
| `GET /api/v10/games/detectable` | 400 | v10 mount. |
| `GET /games` | 500 | Game list with ids. |
| `GET /storefront/promotions` | 500 | |
| `GET /storefront/products/skus` | 500 | |
| `GET /content-inventory/users/@me` | 500 | |
| `GET /gifs/trending` | 503 | External GIF provider; needs a local fallback. |

## Behaviour to verify

- Nitro: `billing/subscriptions`, `billing/payment-sources`, `premium/usage`, boost slots and
  entitlements must return the free-Nitro shapes, not empty stubs.
- Server boosts: `guilds/{id}/premium/subscriptions`, `guilds/{id}/premium/subscription-slots`,
  `guilds/{id}/entitlements`.
