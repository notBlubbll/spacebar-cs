# Missing routes evidence (489)

Consolidated evidence for the 489 routes in `missing-segwise.json` (Discord client routes absent from the native route table). Research-only compilation: no methods or payload shapes are invented. Every unknown field is written as **unknown**.

## Sources and revisions

| Key | Source | Path | Revision | Routes covered |
|---|---|---|---|---|
| GC | Gravecord call sites | `app/src/**/*.rs` excerpts | LoreanXavier/gravecord `main`; excerpts in `docs/parity/gravecord-missing-routes.md` | 108 |
| DM | xHyroM/discord-datamining route table | `data/client/routes.json` | `4e44d7f4bb9a74c0cfec2ab3d7fcab4b5b4b8a8d` (2026-12-04) | 298 |
| GIST | hackermondev endpoint table | `https://gist.github.com/hackermondev/5c928ca12b4f4e6320100b11f798c23b` | `c0a2cb3648510d2c0f6caf268a1bed0fbb202c0c` (updated 2026-10-30) | 470 |
| YG | yummygreengrape/discord-datamining web API list | `data/web/apis.json` | `004c089e4e33b76bf80d5e50db7c85d10724bad3` (2026-12-10) | 237 |
| OAS | Official Discord HTTP API preview | `openapi_preview.json` (v10) | local copy `discord-openapi-preview.json` | 0 |
| EXP | xHyroM experiments | `data/client/experiments/experiments.json` | `4e44d7f4bb9a74c0cfec2ab3d7fcab4b5b4b8a8d` (451 experiments) | 0 (no literal route strings) |
| ORIG | Original Discord-Datamining commit notes | `Discord-Datamining/Discord-Datamining` | `fa0afd51c7c059d36d0efb3459e219a17557110c` (2026-12-10, build 692151) | 0 (commit notes list build scripts only, no endpoint table) |

Datamining paths are relative to `https://discord.com/api/v9`; the missing list is prefixed with `/api`. Matching is segment-wise (`:id`, `[arg]`, `{id}` all match one segment). Method lists from datamining drop `OPTIONS`/`HEAD` (CORS noise); the raw `allowed_methods` are kept in the JSON fixture.

## Summary

- Routes: **489** across **97** areas.
- Evidence depth: **8** with no evidence, **67** with one source, **414** with two or more sources.
- Priority buckets: P1 34, P2 135, P3 105, P4 215 (score = core area +5, Gravecord +3, datamining methods +2, gist +1, yummygreengrape +1, official schema +3, known method +1).
- Per source: GC 108, DM 298, GIST 470, YG 237, OAS 0.
- There is **no overlap** with the official HTTP API preview spec, and experiments.json contains no literal route references: these are internal client endpoints.

## Areas

- [users](#users-129) (129)
- [guilds](#guilds-47) (47)
- [channels](#channels-26) (26)
- [activities](#activities-3) (3)
- [ads](#ads-3) (3)
- [age-verification](#age-verification-14) (14)
- [ai](#ai-5) (5)
- [apex](#apex-1) (1)
- [application-directory](#application-directory-2) (2)
- [applications](#applications-16) (16)
- [applications-with-assets](#applications-with-assets-1) (1)
- [auth](#auth-6) (6)
- [avatar-decoration-presets](#avatar-decoration-presets-1) (1)
- [avatars](#avatars-1) (1)
- [badge-icons](#badge-icons-1) (1)
- [billing](#billing-24) (24)
- [branches](#branches-1) (1)
- [captcha](#captcha-1) (1)
- [checkpoint](#checkpoint-3) (3)
- [clips](#clips-2) (2)
- [conference-mode](#conference-mode-6) (6)
- [conjure](#conjure-11) (11)
- [conjuring](#conjuring-1) (1)
- [connections](#connections-1) (1)
- [consoles](#consoles-6) (6)
- [content-inventory](#content-inventory-4) (4)
- [debug](#debug-2) (2)
- [debug-logs](#debug-logs-2) (2)
- [discoverable-guilds](#discoverable-guilds-1) (1)
- [emoji-packs](#emoji-packs-1) (1)
- [emojis](#emojis-1) (1)
- [entitlements](#entitlements-3) (3)
- [family-center](#family-center-11) (11)
- [friend-finder](#friend-finder-1) (1)
- [friend-suggestions](#friend-suggestions-2) (2)
- [game-invite](#game-invite-2) (2)
- [game-organization-invites](#game-organization-invites-3) (3)
- [game-organizations](#game-organizations-5) (5)
- [games](#games-3) (3)
- [generated-pools](#generated-pools-2) (2)
- [giphy](#giphy-1) (1)
- [google-play](#google-play-3) (3)
- [gravity-content](#gravity-content-1) (1)
- [gravity-custom-channel-scores](#gravity-custom-channel-scores-1) (1)
- [gravity-custom-guild-score](#gravity-custom-guild-score-1) (1)
- [gravity-recommended-guilds](#gravity-recommended-guilds-1) (1)
- [gravity-topic-guilds](#gravity-topic-guilds-1) (1)
- [guild-events](#guild-events-2) (2)
- [guild-space](#guild-space-2) (2)
- [holidays](#holidays-1) (1)
- [index](#index-1) (1)
- [initiate-prompts](#initiate-prompts-1) (1)
- [integrations](#integrations-2) (2)
- [invites](#invites-1) (1)
- [klipy](#klipy-1) (1)
- [layouts](#layouts-1) (1)
- [messages-log](#messages-log-2) (2)
- [mod-report](#mod-report-2) (2)
- [networking](#networking-1) (1)
- [oauth2](#oauth2-7) (7)
- [orbs-arcade](#orbs-arcade-4) (4)
- [outbound-promotions](#outbound-promotions-1) (1)
- [partner-sdk](#partner-sdk-9) (9)
- [partners](#partners-2) (2)
- [phone-verifications](#phone-verifications-1) (1)
- [platform-application](#platform-application-1) (1)
- [private](#private-2) (2)
- [quests](#quests-18) (18)
- [referrals](#referrals-1) (1)
- [report](#report-1) (1)
- [reporting](#reporting-7) (7)
- [reports](#reports-2) (2)
- [roblox-applications-supplemental-data](#roblox-applications-supplemental-data-1) (1)
- [roles](#roles-1) (1)
- [safety-flows](#safety-flows-2) (2)
- [safety-hub](#safety-hub-3) (3)
- [soundboard-sounds](#soundboard-sounds-2) (2)
- [sso](#sso-1) (1)
- [sso-token](#sso-token-1) (1)
- [sticker-packs](#sticker-packs-1) (1)
- [store](#store-12) (12)
- [storefront](#storefront-4) (4)
- [streams](#streams-1) (1)
- [subscription-plans](#subscription-plans-2) (2)
- [surveys](#surveys-2) (2)
- [templates](#templates-2) (2)
- [tenor](#tenor-1) (1)
- [threads](#threads-1) (1)
- [tutorial](#tutorial-3) (3)
- [unfurler](#unfurler-1) (1)
- [user-offer-ids](#user-offer-ids-1) (1)
- [user-offers](#user-offers-4) (4)
- [voice](#voice-2) (2)
- [voice-hangouts](#voice-hangouts-1) (1)
- [webapp (non-HTTP)](#webapp-non-http-1) (1)
- [wishlist](#wishlist-1) (1)
- [wishlists](#wishlists-1) (1)

## Top 50 to implement first

1. **`/api/channels/:id/linked-lobby`** — `DELETE`; sources: GC DM GIST YG; P1 (13).
2. **`/api/channels/:id/safety-warning/report-false-positive`** — `POST`; sources: GC DM GIST YG; P1 (13).
3. **`/api/guilds/:id/creator-monetization/accept-terms`** — `POST`; sources: GC DM GIST YG; P1 (13).
4. **`/api/guilds/:id/creator-monetization/enable-requests`** — `POST`; sources: GC DM GIST YG; P1 (13).
5. **`/api/guilds/:id/creator-monetization/ownership-transfer/onboarding`** — `POST`; sources: GC DM GIST YG; P1 (13).
6. **`/api/guilds/:id/products/listings/:id/attachments/:id/download`** — `POST`; sources: GC DM GIST YG; P1 (13).
7. **`/api/guilds/:id/roles/:id/connections/eligibility`** — `GET`; sources: GC DM GIST YG; P1 (13).
8. **`/api/guilds/:id/roles/:id/connections/unassign`** — `POST`; sources: GC DM GIST YG; P1 (13).
9. **`/api/guilds/:id/skus/:id`** — `DELETE`/`POST`; sources: GC DM GIST YG; P1 (13).
10. **`/api/users/:id/sessions/:id/activities/:id/metadata`** — `GET`; sources: GC DM GIST YG; P1 (13).
11. **`/api/users/@me/billing/payments/:id/void`** — `POST`; sources: GC DM GIST YG; P1 (13).
12. **`/api/users/@me/billing/stripe/payment-intents/payments/:id`** — `GET`; sources: GC DM GIST YG; P1 (13).
13. **`/api/users/@me/billing/subscriptions/:id`** — `DELETE`/`GET`/`PATCH`/`POST`; sources: GC DM GIST YG; P1 (13).
14. **`/api/users/@me/billing/subscriptions/:id/preview`** — `GET`/`PATCH`; sources: GC DM GIST YG; P1 (13).
15. **`/api/users/@me/billing/subscriptions/preview`** — `DELETE`/`GET`/`PATCH`/`POST`; sources: GC DM GIST YG; P1 (13).
16. **`/api/users/@me/billing/user-offer/ack`** — `POST`; sources: GC DM GIST YG; P1 (13).
17. **`/api/users/@me/entitlements/gift-codes/:id`** — `DELETE`/`POST`; sources: GC DM GIST YG; P1 (13).
18. **`/api/users/@me/game-relationships/:id/:id`** — `DELETE`/`POST`/`PUT`; sources: GC DM GIST YG; P1 (13).
19. **`/api/users/@me/guilds/:id/member/ack-dm-upsell-settings`** — `POST`; sources: GC DM GIST YG; P1 (13).
20. **`/api/users/@me/guilds/premium/subscription-slots/:id/cancel`** — `GET`/`POST`; sources: GC DM GIST YG; P1 (13).
21. **`/api/users/@me/guilds/premium/subscription-slots/:id/uncancel`** — `POST`; sources: GC DM GIST YG; P1 (13).
22. **`/api/users/@me/library/:id/:id`** — `DELETE`/`PATCH`/`POST`; sources: GC DM GIST YG; P1 (13).
23. **`/api/users/@me/referrals/eligible-users`** — `POST`; sources: GC DM GIST YG; P1 (13).
24. **`/api/users/@me/affinities/v2/users`** — `GET`; sources: GC DM GIST; P1 (12).
25. **`/api/users/@me/billing/eligible-application-subscription-guilds`** — `GET`; sources: GC DM GIST; P1 (12).
26. **`/api/users/@me/billing/invoice`** — `POST`; sources: GC DM GIST; P1 (12).
27. **`/api/users/@me/billing/nitro-affinity`** — `GET`; sources: GC DM GIST; P1 (12).
28. **`/api/users/@me/billing/paypal/billing-agreement-tokens`** — `POST`; sources: GC DM GIST; P1 (12).
29. **`/api/users/@me/billing/user-offer`** — `GET`/`POST`; sources: GC DM GIST; P1 (12).
30. **`/api/users/@me/billing/user-offer/redeem`** — `POST`; sources: GC DM GIST; P1 (12).
31. **`/api/users/@me/gravity-icymi`** — `GET`; sources: GC DM GIST; P1 (12).
32. **`/api/users/@me/valid-collectibles-gift-recipient`** — `GET`; sources: GC DM GIST; P1 (12).
33. **`/api/users/@me/video-filters/assets`** — `GET`/`POST`; sources: GC DM GIST; P1 (12).
34. **`/api/users/@me/wishlists/:id/items/:id`** — `DELETE`/`POST`; sources: GC GIST YG; P1 (11).
35. **`/api/channels/:id/add-safety-warning`** — `POST`; sources: DM GIST YG; P2 (10).
36. **`/api/channels/:id/application-commands/search`** — `GET`; sources: DM GIST YG; P2 (10).
37. **`/api/channels/:id/custom-call-sounds`** — `POST`; sources: DM GIST YG; P2 (10).
38. **`/api/channels/:id/directory-entries/counts`** — `GET`; sources: DM GIST YG; P2 (10).
39. **`/api/channels/:id/directory-entries/list`** — `GET`; sources: DM GIST YG; P2 (10).
40. **`/api/channels/:id/directory-entries/search`** — `GET`; sources: DM GIST YG; P2 (10).
41. **`/api/channels/:id/directory-entry/:id`** — `DELETE`/`GET`/`PATCH`/`POST`; sources: DM GIST YG; P2 (10).
42. **`/api/channels/:id/follower-message-stats`** — `GET`; sources: DM GIST YG; P2 (10).
43. **`/api/channels/:id/integrations/:id`** — `DELETE`; sources: DM GIST YG; P2 (10).
44. **`/api/channels/:id/media-post-preview`** — `GET`; sources: DM GIST YG; P2 (10).
45. **`/api/channels/:id/safety-warnings`** — `DELETE`; sources: DM GIST YG; P2 (10).
46. **`/api/channels/:id/safety-warnings/ack`** — `POST`; sources: DM GIST YG; P2 (10).
47. **`/api/channels/:id/store-listing`** — `GET`; sources: DM GIST YG; P2 (10).
48. **`/api/channels/:id/store-listing/entitlement-grant`** — `POST`; sources: DM GIST YG; P2 (10).
49. **`/api/channels/:id/store-listings/:id`** — `GET`; sources: DM GIST YG; P2 (10).
50. **`/api/guilds/:id/creator-monetization/accept-new-terms-demonetized`** — `POST`; sources: DM GIST YG; P2 (10).

## Core profile/guild/channel evidence

Core areas (users, guilds, channels, relationships): **202** routes. Strong evidence: **50** with a Gravecord call site, **101** with datamining methods but no Gravecord call site, **51** with only gist/yummygreengrape evidence. Official schema: **0**.

### With a Gravecord call site (50)

- **`/api/channels/:id/linked-lobby`** — method `DELETE`; body: present (GC); response: **unknown**. GC `app\src\ui\channel_link.rs:58` (`/channels/{channel_id}/linked-lobby`). Other sources: DM GIST YG.
- **`/api/channels/:id/safety-warning/report-false-positive`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\safety_tools.rs:947` (`/channels/{channel_id}/safety-warning/report-false-positive`). Other sources: DM GIST YG.
- **`/api/guilds/:id/creator-monetization/accept-terms`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\server_monetization.rs:1579` (`/guilds/{gid}/creator-monetization/accept-terms`). Other sources: DM GIST YG.
- **`/api/guilds/:id/creator-monetization/enable-requests`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\server_monetization.rs:1665` (`/guilds/{gid}/creator-monetization/enable-requests`). Other sources: DM GIST YG.
- **`/api/guilds/:id/creator-monetization/ownership-transfer/onboarding`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\server_monetization.rs:930` (`/guilds/{guild_id}/creator-monetization/ownership-transfer/onboarding`). Other sources: DM GIST YG.
- **`/api/guilds/:id/products/listings/:id/attachments/:id/download`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\server_shop.rs:2289` (`/guilds/{gid}/products/listings/{pid}/attachments/{aid}/download`). Other sources: DM GIST YG.
- **`/api/guilds/:id/roles/:id/connections/eligibility`** — method `GET`; body: present (GC); response: **unknown**. GC `app\src\ui\role_connection_verify.rs:285` (`/guilds/{guild_id}/roles/{role_id}/connections/eligibility`). Other sources: DM GIST YG.
- **`/api/guilds/:id/roles/:id/connections/unassign`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\role_connection_verify.rs:31` (`/guilds/{guild_id}/roles/{role_id}/connections/unassign`). Other sources: DM GIST YG.
- **`/api/guilds/:id/skus/:id`** — method `DELETE`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\boost_page.rs:535` (`/guilds/{guild_id}/skus/{sku_id}`). Other sources: DM GIST YG.
- **`/api/users/:id/sessions/:id/activities/:id/metadata`** — method `GET`; body: **unknown**; response: **unknown**. GC `app\src\ui\user_activity_card.rs:219` (`/users/{user_id}/sessions/{session_id}/activities/{app}/metadata`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/payments/:id/void`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\settings\payment_sources.rs:1112` (`/users/@me/billing/payments/{payment_id}/void`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/stripe/payment-intents/payments/:id`** — method `GET`; body: present (GC); response: **unknown**. GC `app\src\ui\settings\payment_sources.rs:1122` (`/users/@me/billing/stripe/payment-intents/payments/{payment_id}`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/subscriptions/:id`** — method `DELETE`/`GET`/`PATCH`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:1844` (`/users/@me/billing/subscriptions/{sub_id}`), `app\src\ui\settings\nitro_mgmt.rs:1957` (`/users/@me/billing/subscriptions/{sub_id}`), `app\src\ui\settings\nitro_mgmt.rs:2687` (`/users/@me/billing/subscriptions/{sub_id}`), `app\src\ui\boost_purchase.rs:240` (`/users/@me/billing/subscriptions/{subscription_id}`), `app\src\ui\nitro_resubscribe.rs:117` (`/users/@me/billing/subscriptions/{subscription_id}`), `app\src\ui\server_subscriptions.rs:52` (`/users/@me/billing/subscriptions/{subscription_id}`), `app\src\ui\subscription_pause.rs:557` (`/users/@me/billing/subscriptions/{sub_id}`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/subscriptions/:id/preview`** — method `GET`/`PATCH`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:2462` (`/users/@me/billing/subscriptions/{sub_c}/preview`), `app\src\ui\boost_purchase.rs:181` (`/users/@me/billing/subscriptions/{id}/preview`), `app\src\ui\nitro_purchase.rs:743` (`/users/@me/billing/subscriptions/{subscription_id}/preview`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/subscriptions/preview`** — method `DELETE`/`GET`/`PATCH`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\boost_purchase.rs:185` (`/users/@me/billing/subscriptions/preview`), `app\src\ui\nitro_purchase.rs:763` (`/users/@me/billing/subscriptions/preview`), `app\src\ui\nitro_purchase.rs:7569` (`/users/@me/billing/subscriptions/preview`), `crates\dc-http\src\lib.rs:3272` (`/users/@me/billing/subscriptions/preview`). Other sources: DM GIST YG.
- **`/api/users/@me/billing/user-offer/ack`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\nitro.rs:1079` (`/users/@me/billing/user-offer/ack`). Other sources: DM GIST YG.
- **`/api/users/@me/entitlements/gift-codes/:id`** — method `DELETE`/`POST`; body: present (GC); response: **unknown**. GC `app\src\ui\settings\gift_inventory_page.rs:512` (`/users/@me/entitlements/gift-codes/{code_revoke}`). Other sources: DM GIST YG.
- **`/api/users/@me/game-relationships/:id/:id`** — method `DELETE`/`POST`/`PUT`; body: **unknown**; response: **unknown**. GC `app\src\ui\friend_request_notice.rs:55` (`/users/@me/game-relationships/{user}/{application}`). Other sources: DM GIST YG.
- **`/api/users/@me/guilds/:id/member/ack-dm-upsell-settings`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\chat_notices.rs:1743` (`/users/@me/guilds/{guild}/member/ack-dm-upsell-settings`). Other sources: DM GIST YG.
- **`/api/users/@me/guilds/premium/subscription-slots/:id/cancel`** — method `GET`/`POST`; body: present (GC); response: **unknown**. GC `app\src\ui\boost_cancel.rs:83` (`/users/@me/guilds/premium/subscription-slots/{slot_id}/cancel`). Other sources: DM GIST YG.
- **`/api/users/@me/guilds/premium/subscription-slots/:id/uncancel`** — method `POST`; body: present (GC); response: **unknown**. GC `app\src\ui\boost_uncancel.rs:51` (`/users/@me/guilds/premium/subscription-slots/{slot_id}/uncancel`). Other sources: DM GIST YG.
- **`/api/users/@me/library/:id/:id`** — method `DELETE`/`PATCH`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\library.rs:79` (`/users/@me/library/{app_id}/{branch_id}`). Other sources: DM GIST YG.
- **`/api/users/@me/referrals/eligible-users`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\nitro_trials_picker.rs:195` (`/users/@me/referrals/eligible-users`). Other sources: DM GIST YG.
- **`/api/users/@me/affinities/v2/users`** — method `GET`; body: **unknown**; response: **unknown**. GC `app\src\ui\plugin_hooks\implicit_relationships.rs:41` (`/users/@me/affinities/v2/users`), `app\src\ui\plugin_hooks\more_commands.rs:1157` (`/users/@me/affinities/v2/users`), `app\src\ui\active_now.rs:317` (`/users/@me/affinities/v2/users`), `app\src\ui\group_dm.rs:147` (`/users/@me/affinities/v2/users`). Other sources: DM GIST.
- **`/api/users/@me/billing/eligible-application-subscription-guilds`** — method `GET`; body: present (GC); response: **unknown**. GC `app\src\ui\app_storefront.rs:2028` (`/users/@me/billing/eligible-application-subscription-guilds?application_id={app_id}&sku_id={sku_id}`). Other sources: DM GIST.
- **`/api/users/@me/billing/invoice`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\billing_address.rs:334` (`/users/@me/billing/invoice`), `app\src\ui\billing_address.rs:1519` (`/users/@me/billing/invoice`). Other sources: DM GIST.
- **`/api/users/@me/billing/nitro-affinity`** — method `GET`; body: present (GC); response: **unknown**. GC `app\src\ui\nitro.rs:805` (`/users/@me/billing/nitro-affinity`). Other sources: DM GIST.
- **`/api/users/@me/billing/paypal/billing-agreement-tokens`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\nitro_purchase.rs:4243` (`/users/@me/billing/paypal/billing-agreement-tokens`). Other sources: DM GIST.
- **`/api/users/@me/billing/user-offer`** — method `GET`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\nitro.rs:45` (`/users/@me/billing/user-offer`), `app\src\ui\nitro.rs:3224` (`/users/@me/billing/user-offer`). Other sources: DM GIST.
- **`/api/users/@me/billing/user-offer/redeem`** — method `POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:424` (`/users/@me/billing/user-offer/redeem`). Other sources: DM GIST.
- **`/api/users/@me/gravity-icymi`** — method `GET`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\icymi.rs:77` (`/users/@me/gravity-icymi?refresh=true`), `app\src\ui\icymi.rs:79` (`/users/@me/gravity-icymi`). Other sources: DM GIST.
- **`/api/users/@me/valid-collectibles-gift-recipient`** — method `GET`; body: **unknown**; response: **unknown**. GC `app\src\ui\shop\data.rs:1879` (`/users/@me/valid-collectibles-gift-recipient?sku_id={sku_id}&recipient_id={recipient_id}`), `app\src\ui\shop\data.rs:3030` (`/users/@me/valid-collectibles-gift-recipient?sku_id=123&recipient_id=456`). Other sources: DM GIST.
- **`/api/users/@me/video-filters/assets`** — method `GET`/`POST`; body: **unknown**; response: **unknown**. GC `app\src\ui\settings\voice_camera\background.rs:67` (`/users/@me/video-filters/assets`), `app\src\ui\settings\voice_camera\background.rs:2167` (`/users/@me/video-filters/assets`). Other sources: DM GIST.
- **`/api/users/@me/wishlists/:id/items/:id`** — method `DELETE`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\shop\data.rs:1169` (`/users/@me/wishlists/{wishlist}/items/{sku}`). Other sources: GIST YG.
- **`/api/users/@me/achievements/:id/claim`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\orb_wallet.rs:216` (`/users/@me/achievements/{id}/claim`). Other sources: GIST YG.
- **`/api/users/@me/achievements/list?reward_type=orbs`** — method **unknown**; body: **unknown**; response: **unknown**. GC `app\src\ui\orb_wallet.rs:206` (`/users/@me/achievements/list?reward_type=orbs`). Other sources: GIST YG.
- **`/api/users/@me/achievements/unread-ack`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\orb_wallet.rs:226` (`/users/@me/achievements/unread-ack`). Other sources: GIST YG.
- **`/api/users/@me/achievements/unread-state`** — method **unknown**; body: present (GC); response: **unknown**. GC `app\src\ui\shop.rs:2896` (`/users/@me/achievements/unread-state`). Other sources: GIST YG.
- **`/api/users/@me/billing/subscriptions/:id/eligible-users`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:337` (`/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}`), `app\src\ui\settings\nitro_mgmt.rs:340` (`/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}&query={}`). Other sources: GIST YG.
- **`/api/users/@me/billing/subscriptions/:id/invites`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:357` (`/users/@me/billing/subscriptions/{sub_id}/invites`). Other sources: GIST YG.
- **`/api/users/@me/billing/subscriptions/:id/members/:id`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:384` (`/users/@me/billing/subscriptions/{sub_id}/members/{user_id}`). Other sources: GIST YG.
- **`/api/users/@me/billing/subscriptions/:id/members/:id/invite`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\nitro_mgmt.rs:373` (`/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite`). Other sources: GIST YG.
- **`/api/users/@me/embedded-survey/:id`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\research_survey.rs:120` (`/users/@me/embedded-survey/{survey_id}`). Other sources: GIST YG.
- **`/api/users/@me/embedded-surveys/:id/responses`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\research_survey.rs:130` (`/users/@me/embedded-surveys/{survey_id}/responses`). Other sources: GIST YG.
- **`/api/users/@me/game-server-regions`** — method **unknown**; body: **unknown**; response: **unknown**. GC `app\src\ui\shop\game_servers.rs:17` (`/users/@me/game-server-regions`). Other sources: GIST YG.
- **`/api/users/@me/game-servers`** — method **unknown**; body: **unknown**; response: **unknown**. GC `app\src\ui\shop\game_servers.rs:16` (`/users/@me/game-servers`). Other sources: GIST YG.
- **`/api/users/@me/game-servers/:id/wake`** — method **unknown**; body: **unknown**; response: **unknown**. GC `app\src\ui\shop\game_servers.rs:27` (`/users/@me/game-servers/{id}/wake`). Other sources: GIST YG.
- **`/api/users/@me/wishlist/items`** — method `DELETE`/`POST`; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\shop\data.rs:1160` (`/users/@me/wishlist/items`). Other sources: GIST.
- **`/api/users/@me/age-verification/reset`** — method **unknown**; body: present (GC); response: **unknown**. GC `app\src\ui\age_verification_modal.rs:213` (`/users/@me/age-verification/reset`), `app\src\ui\age_verification_modal.rs:1592` (`/users/@me/age-verification/reset`). Other sources: GIST.
- **`/api/users/@me/billing/payment-source-creation-context`** — method **unknown**; body: `json!` payload (GC); response: **unknown**. GC `app\src\ui\settings\payment_sources.rs:1032` (`/users/@me/billing/payment-source-creation-context`), `app\src\ui\settings\payment_sources.rs:2220` (`/users/@me/billing/payment-source-creation-context`). Other sources: GIST.

### Datamining method, no Gravecord call site (101)

| Route | Method | DM constant | Other sources |
|---|---|---|---|
| `/api/channels/:id/add-safety-warning` | `POST` | `ADD_SAFETY_WARNING` | GIST YG |
| `/api/channels/:id/application-commands/search` | `GET` | `APPLICATION_COMMANDS_SEARCH` | GIST YG |
| `/api/channels/:id/convert` | unknown | `CHANNEL_CONVERT` | GIST YG |
| `/api/channels/:id/custom-call-sounds` | `POST` | `CUSTOM_CALL_SOUNDS` | GIST YG |
| `/api/channels/:id/directory-entries/counts` | `GET` | `DIRECTORY_CHANNEL_CATEGORY_COUNTS` | GIST YG |
| `/api/channels/:id/directory-entries/list` | `GET` | `DIRECTORY_CHANNEL_LIST_BY_ID` | GIST YG |
| `/api/channels/:id/directory-entries/search` | `GET` | `DIRECTORY_ENTRIES_SEARCH` | GIST YG |
| `/api/channels/:id/directory-entry/:id` | `DELETE`/`GET`/`PATCH`/`POST` | `DIRECTORY_CHANNEL_ENTRY` | GIST YG |
| `/api/channels/:id/follower-message-stats` | `GET` | `CHANNEL_FOLLOWER_MESSAGE_STATS` | GIST YG |
| `/api/channels/:id/icons/:id.jpg` | unknown | `CHANNEL_ICON` | GIST YG |
| `/api/channels/:id/integrations/:id` | `DELETE` | `CHANNEL_INTEGRATION` | GIST YG |
| `/api/channels/:id/media-post-preview` | `GET` | `MEDIA_POST_RESHARE_GET_PREVIEW` | GIST YG |
| `/api/channels/:id/safety-warnings` | `DELETE` | `DELETE_SAFETY_WARNINGS` | GIST YG |
| `/api/channels/:id/safety-warnings/ack` | `POST` | `CHANNEL_SAFETY_WARNINGS_ACK` | GIST YG |
| `/api/channels/:id/store-listing` | `GET` | `CHANNEL_STORE_LISTING` | GIST YG |
| `/api/channels/:id/store-listing/entitlement-grant` | `POST` | `CHANNEL_ENTITLEMENT_GRANT` | GIST YG |
| `/api/channels/:id/store-listings/:id` | `GET` | `CHANNEL_STORE_LISTING_SKU` | GIST YG |
| `/api/guilds/:id/avatars/:id.:id` | unknown | `GUILD_RESOURCE_CHANNELS_ICON` | GIST |
| `/api/guilds/:id/banners/:id.:id` | unknown | `GUILD_BANNER` | GIST YG |
| `/api/guilds/:id/creator-monetization/accept-new-terms` | unknown | `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS` | GIST YG |
| `/api/guilds/:id/creator-monetization/accept-new-terms-demonetized` | `POST` | `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS_DEMONETIZED` | GIST YG |
| `/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms` | `POST` | `CREATOR_MONETIZATION_ACCEPT_TERMS` | GIST YG |
| `/api/guilds/:id/creator-monetization/marketing/onboarding` | `GET` | `CREATOR_MONETIZATION_MARKETING_ONBOARDING` | GIST YG |
| `/api/guilds/:id/creator-monetization/remove-monetization` | `POST` | `CREATOR_MONETIZATION_REMOVE_MONETIZATION` | GIST YG |
| `/api/guilds/:id/creator-monetization/requirements` | `GET` | `CREATOR_MONETIZATION_ELIGIBILITY` | GIST YG |
| `/api/guilds/:id/creator-monetization/restrictions` | `GET` | `CREATOR_MONETIZATION_RESTRICTIONS` | GIST YG |
| `/api/guilds/:id/directory-entries/broadcast` | `GET` | `DIRECTORY_ENTRIES_BROADCAST_INFO` | GIST YG |
| `/api/guilds/:id/discovery-splashes/:id.jpg` | unknown | `GUILD_DISCOVERY_SPLASH` | GIST |
| `/api/guilds/:id/home-headers/:id.jpg` | unknown | `GUILD_HOME_HEADER` | GIST |
| `/api/guilds/:id/icons/:id.:id` | unknown | `GUILD_ICON` | GIST |
| `/api/guilds/:id/integrations/:id/sync` | `POST` | `GUILD_INTEGRATION_SYNC` | GIST YG |
| `/api/guilds/:id/onboarding-prompts/:id` | `DELETE` | `GUILD_ONBOARDING_PROMPT` | GIST YG |
| `/api/guilds/:id/premium/subscriptions/:id` | `DELETE` | `APPLIED_GUILD_BOOST` | GIST YG |
| `/api/guilds/:id/products/attachments` | `POST` | `GUILD_PRODUCT_CREATE_ATTACHMENT_UPLOAD` | GIST YG |
| `/api/guilds/:id/products/listings/:id` | `DELETE`/`GET`/`PATCH` | `GUILD_PRODUCT_LISTINGS` | none |
| `/api/guilds/:id/role-subscriptions/group-listings/:id` | `DELETE`/`GET`/`PATCH` | `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTINGS` | none |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id` | `DELETE`/`PATCH` | `GUILD_ROLE_SUBSCRIPTION_LISTINGS` | none |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive` | `POST` | `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTING_ARCHIVE` | GIST YG |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial` | `PATCH` | `GUILD_ROLE_SUBSCRIPTION_LISTING_TRIAL` | GIST YG |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility` | `GET` | `GUILD_ROLE_SUBSCRIPTION_TRIAL_ELIGIBILITY` | GIST YG |
| `/api/guilds/:id/role-subscriptions/templates` | `GET` | `GUILD_ROLE_SUBSCRIPTION_LISTING_TEMPLATES` | GIST YG |
| `/api/guilds/:id/roles/:id/connections/assign` | `POST` | `GUILD_ROLE_CONNECTIONS_ASSIGN` | GIST YG |
| `/api/guilds/:id/splashes/:id.jpg` | unknown | `GUILD_SPLASH` | GIST |
| `/api/guilds/:id/users/:id/avatars/:id.:id` | unknown | `GUILD_MEMBER_AVATAR` | GIST YG |
| `/api/guilds/:id/users/:id/banners/:id.:id` | unknown | `GUILD_MEMBER_BANNER` | GIST |
| `/api/users/:id/banners/:id.:id` | unknown | `USER_BANNER` | GIST YG |
| `/api/users/:id/sessions/:id/activities/:id/1` | `GET` | `USER_ACTIVITY_JOIN` | GIST YG |
| `/api/users/:id/video-filter-assets/:id/:id.:id` | unknown | `VIDEO_FILTER_ASSET_STORAGE` | GIST YG |
| `/api/users/@me/activate-perk-demo/:id` | unknown | `USER_PERKS_DEMOS_ACTIVATE` | GIST YG |
| `/api/users/@me/activities/subscribe` | `POST` | `USER_ACTIVITY_SUBSCRIBE` | GIST |
| `/api/users/@me/affinities/channels` | `GET` | `CHANNEL_AFFINITIES` | GIST |
| `/api/users/@me/agreements` | `PATCH` | `USER_AGREEMENTS` | GIST |
| `/api/users/@me/applications/:id/entitlement-ticket` | `POST` | `ENTITLEMENT_TICKET` | GIST YG |
| `/api/users/@me/applications/:id/ticket` | `POST` | `APPLICATION_TICKET` | GIST YG |
| `/api/users/@me/applications/role-connections` | `GET` | `APPLICATION_USER_ROLE_CONNECTIONS` | GIST |
| `/api/users/@me/background-sync` | `POST` | `BACKGROUND_SYNC` | GIST |
| `/api/users/@me/billing/adyen/payment-methods` | `GET` | `BILLING_ADYEN_PAYMENT_METHODS` | GIST |
| `/api/users/@me/billing/apple/trial-offer-signature` | `POST` | `BILLING_GENERATE_APPLE_TRIAL_OFFER_SIGNATURE` | GIST |
| `/api/users/@me/billing/campaign-context` | `GET` | `CAMPAIGN_CONTEXT` | GIST |
| `/api/users/@me/billing/checkout-recovery` | `GET` | `CHECKOUT_RECOVERY` | GIST |
| `/api/users/@me/billing/churn-user-offer` | `GET`/`POST` | `CHURN_USER_OFFER` | GIST |
| `/api/users/@me/billing/invoice/breakdown` | `GET` | `BILLING_INVOICE_BREAKDOWN` | GIST |
| `/api/users/@me/billing/localized-pricing-promo` | `GET` | `BILLING_LOCALIZED_PROMO` | GIST |
| `/api/users/@me/billing/payments/:id` | `GET`/`POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/billing/stripe/payment-intents/:id` | unknown | `BILLING_STRIPE_PAYMENT_INTENTS_VIA_ID` | GIST YG |
| `/api/users/@me/billing/stripe/setup-intents` | `POST` | `BILLING_STRIPE_SETUP_INTENT_SECRET` | GIST |
| `/api/users/@me/billing/subscriptions/:id/invoices` | `GET` | `BILLING_SUBSCRIPTION_INVOICE` | GIST YG |
| `/api/users/@me/billing/subscriptions/:id/invoices/:id/pay` | `POST` | `BILLING_INVOICE_MANUAL_PAYMENT` | GIST YG |
| `/api/users/@me/billing/subscriptions/:id/reward-eligibility` | unknown | `Billing_SUBSCRIPTION_REWARD_ELIGIBILITY` | YG |
| `/api/users/@me/billing/subscriptions/:id/rewards` | unknown | `BILLING_SUBSCRIPTION_REWARDS` | GIST YG |
| `/api/users/@me/billing/user-trial-offer` | `GET` | `USER_TRIAL_OFFER` | GIST |
| `/api/users/@me/billing/user-trial-offer/:id/ack` | `POST` | `USER_TRIAL_OFFER_ACKNOWLEDGED` | GIST YG |
| `/api/users/@me/captcha/verify` | `POST` | `CAPTCHA` | GIST |
| `/api/users/@me/connections/:id/%3Aid/refresh` | `POST` | `CONNECTION_REFRESH` | GIST YG |
| `/api/users/@me/connections/contacts/@me/external-friend-list-entries` | `PUT` | `CONNECTION_SYNC_CONTACTS` | GIST |
| `/api/users/@me/gravity-attachments` | `GET`/`POST` | `GRAVITY_ATTACHMENTS` | GIST |
| `/api/users/@me/gravity-attachments-upload` | `POST` | `GRAVITY_ATTACHMENTS_UPLOAD` | GIST |
| `/api/users/@me/gravity-icymi-legacy` | unknown | `GRAVITY_ITEMS_DEHYDRATED_LEGACY` | GIST |
| `/api/users/@me/guilds/premium/subscriptions/cooldown` | `GET` | `APPLIED_GUILD_BOOST_COOLDOWN` | GIST |
| `/api/users/@me/library/:id` | unknown | `LIBRARY_APPLICATION_DELETE` | GIST YG |
| `/api/users/@me/library/:id/:id/installed` | `POST` | `LIBRARY_APPLICATION_INSTALLED` | GIST YG |
| `/api/users/@me/mfa/totp/enable/resend` | unknown | `MFA_TOTP_ENABLE_RESEND` | GIST |
| `/api/users/@me/mfa/totp/enable/verify` | unknown | `MFA_TOTP_ENABLE_VERIFY` | GIST |
| `/api/users/@me/notification-center/items/:id` | `DELETE`/`POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/notification-center/items/:id/ack` | `POST` | `NOTIF_CENTER_ITEMS_ACK` | GIST YG |
| `/api/users/@me/notification-center/items/bulk-ack` | `DELETE`/`POST` | `NOTIF_CENTER_ITEMS` | GIST |
| `/api/users/@me/notification-settings/muted-games/:id` | `POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/notification-settings/snapshots` | `GET`/`POST` | `NOTIFICATION_SNAPSHOTS` | GIST |
| `/api/users/@me/notification-settings/snapshots/:id` | `DELETE`/`POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/notification-settings/snapshots/:id/restore-guilds` | `POST` | `RESTORE_NOTIFICATION_SNAPSHOT` | GIST YG |
| `/api/users/@me/perks-demos` | unknown | `USER_PERKS_DEMOS` | GIST |
| `/api/users/@me/phone/reverify` | `POST` | `PHONE_REVERIFY` | GIST |
| `/api/users/@me/phone/verify` | `POST` | `PHONE_VERIFY_NO_PASSWORD` | GIST |
| `/api/users/@me/premium-group/invites/:id` | `POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/premium-usage` | `GET` | `PREMIUM_USAGE` | GIST |
| `/api/users/@me/settings/game-notifications` | unknown | `USER_GAMES_NOTIFICATIONS` | GIST |
| `/api/users/@me/settings/game-notifications/overrides` | unknown | `USER_GAMES_NOTIFICATIONS_OVERRIDES` | GIST |
| `/api/users/@me/survey/:id/seen` | `POST` | `USER_SURVEY_SEEN` | GIST YG |
| `/api/users/@me/tenure-reward/sync` | unknown | `TENURE_REWARD_SYNC` | GIST |
| `/api/users/@me/video-filters/assets/:id` | `DELETE`/`POST` | `USER_NON_CHANNEL_ACK` | GIST YG |
| `/api/users/@me/video-filters/assets/:id/last-used` | `POST` | `VIDEO_FILTER_ASSET_LAST_USED` | GIST YG |

### Only gist / yummygreengrape evidence (51)

| Route | Sources | Notes |
|---|---|---|
| `/api/channels/:id/clips-remote-trigger` | GIST YG | GIST `SEND_CLIPS_REMOTE_TRIGGER`<br>YG `CHANNEL` (added)<br>YG `SEND_CLIPS_REMOTE_TRIGGER` (added) |
| `/api/channels/:id/conversations` | GIST YG | GIST `CHANNEL_CONVERSATIONS`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_CONVERSATIONS` (added) |
| `/api/channels/:id/conversations/:id` | GIST YG | GIST `CHANNEL_CONVERSATION`<br>GIST `SUBMIT_MODERATOR_MESSAGE_REPORT`<br>YG `CHANNEL_CONVERSATION` (added)<br>YG `CHANNEL_CONVERSATION` (deleted)<br>YG `MESSAGE` (added)<br>YG `CHANNEL_CONVERSATION` (added)<br>YG `SUBMIT_MODERATOR_MESSAGE_REPORT` (added) |
| `/api/channels/:id/conversations/:id/messages` | GIST YG | GIST `CHANNEL_CONVERSATION_MESSAGES`<br>YG `ENDPOINT_CHANNELS_CONVERSATIONS_MESSAGES` (added)<br>YG `CHANNEL_CONVERSATION_MESSAGES` (added) |
| `/api/channels/:id/send-soundboard-echo` | GIST YG | GIST `SEND_SOUNDBOARD_ECHO`<br>YG `SEND_SOUNDBOARD_ECHO` (added)<br>YG `ENDPOINT_CHANNELS_SEND_SOUNDBOARD_ECHO` (added)<br>YG `CHANNEL` (added) |
| `/api/channels/:id/voice-hangout` | GIST YG | GIST `CHANNEL_VOICE_HANGOUT`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_VOICE_HANGOUT` (added) |
| `/api/channels/:id/voice-history` | GIST YG | GIST `CHANNEL_VOICE_HISTORY`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_VOICE_HISTORY` (added) |
| `/api/guilds/:id/bulk/kick` | YG | YG `ENDPOINT_GUILDS_BULK_KICK` (added)<br>YG `BULK_GUILD_KICK` (added) |
| `/api/guilds/:id/bulk/timeout` | YG | YG `ENDPOINT_GUILDS_BULK_TIMEOUT` (added)<br>YG `BULK_GUILD_TIMEOUT` (added) |
| `/api/guilds/:id/entitlements/:id` | GIST YG | GIST `GUILD_POWERUP_UPDATE`<br>YG `GUILD_POWERUP_UPDATE` (added) |
| `/api/guilds/:id/game-servers/:id/wake` | GIST YG | GIST `GAME_SERVER_WAKE`<br>YG `GAME_SERVER_WAKE` (added) |
| `/api/guilds/:id/intelligence/search` | GIST YG | GIST `SMART_SEARCH`<br>YG `INTELLIGENCE_LAYER_SEARCH` (deleted)<br>YG `SMART_SEARCH` (added)<br>YG `INTELLIGENCE_LAYER_SEARCH` (modified)<br>YG `ENDPOINT_GUILDS_INTELLIGENCE_SEARCH` (added) |
| `/api/guilds/:id/intelligence/search/suggestions` | GIST YG | GIST `SUGGESTED_SEARCHES`<br>YG `SUGGESTED_SEARCHES` (added)<br>YG `ENDPOINT_GUILDS_INTELLIGENCE_SEARCH_SUGGESTIONS` (added) |
| `/api/guilds/:id/messages/official` | GIST YG | GIST `GUILD_OFFICIAL_MESSAGES`<br>YG `GUILD_OFFICIAL_MESSAGES` (added)<br>YG `ENDPOINT_GUILDS_MESSAGES_OFFICIAL` (added) |
| `/api/guilds/:id/onboarding/allowed-applications` | GIST YG | GIST `GUILD_ONBOARDING_ALLOWED_APPLICATIONS`<br>YG `GUILD_ONBOARDING_ALLOWED_APPLICATIONS` (added) |
| `/api/guilds/:id/rooms/:id/objects` | GIST YG | GIST `GUILD_ROOM_OBJECT_CREATE`<br>YG `GUILD_ROOM_OBJECT_CREATE` (added)<br>YG `ENDPOINT_GUILDS_ROOMS_OBJECTS` (added) |
| `/api/guilds/:id/rooms/:id/objects/:id` | GIST YG | GIST `GUILD_ROOM_OBJECT_DELETE`<br>YG `GUILD_ROOM_OBJECT_DELETE` (added) |
| `/api/guilds/:id/rooms/:id/objects/:id/update` | GIST YG | GIST `GUILD_ROOM_OBJECT_UPDATE`<br>YG `GUILD_ROOM_OBJECT_UPDATE` (added)<br>YG `ENDPOINT_GUILDS_ROOMS_OBJECTS_UPDATE` (added) |
| `/api/guilds/:id/voice-hangout/recent-images` | GIST YG | GIST `GUILD_VOICE_HANGOUT_RECENT_IMAGES`<br>YG `GUILD_VOICE_HANGOUT_RECENT_IMAGES` (added) |
| `/api/users/@me/affinities/v2/channels` | GIST | GIST `CHANNEL_AFFINITIES_V2` |
| `/api/users/@me/age-signal` | GIST YG | GIST `AGE_SIGNAL`<br>YG `ENDPOINT_USERS_AGE_SIGNAL` (added)<br>YG `AGE_SIGNAL` (added) |
| `/api/users/@me/age-signal/attest-key` | GIST YG | GIST `AGE_SIGNAL_ATTEST_KEY`<br>YG `ENDPOINT_USERS_AGE_SIGNAL_ATTEST_KEY` (added)<br>YG `AGE_SIGNAL_ATTEST_KEY` (added) |
| `/api/users/@me/age-signal/challenge` | GIST YG | GIST `AGE_SIGNAL_CHALLENGE`<br>YG `ENDPOINT_USERS_AGE_SIGNAL_CHALLENGE` (added)<br>YG `AGE_SIGNAL_CHALLENGE` (added) |
| `/api/users/@me/age-verification/check` | GIST | GIST `AGE_VERIFICATION_REACTIVE_CHECK` |
| `/api/users/@me/app-store-consent/reinstate` | YG | YG `ENDPOINT_USERS_APP_STORE_CONSENT_REINSTATE` (added)<br>YG `APP_STORE_CONSENT_REINSTATE` (added) |
| `/api/users/@me/application-identities/:id/:id/config` | GIST YG | GIST `SELF_APPLICATION_IDENTITY_CONFIG`<br>YG `SELF_APPLICATION_IDENTITY_CONFIG` (added) |
| `/api/users/@me/badges/:id/acknowledge` | none | no evidence |
| `/api/users/@me/billing/history` | GIST YG | GIST `BILLING_HISTORY`<br>YG `ENDPOINT_USERS_BILLING_HISTORY` (added)<br>YG `BILLING_HISTORY` (added) |
| `/api/users/@me/billing/stripe/payment-elements/setup-intents` | GIST | GIST `BILLING_STRIPE_SETUP_INTENT_SECRET_FOR_PAYMENT_ELEMENTS` |
| `/api/users/@me/billing/subscriptions/:id/members` | GIST YG | GIST `BILLING_SUBSCRIPTION_MEMBERS`<br>YG `BILLING_SUBSCRIPTION_MEMBERS` (added) |
| `/api/users/@me/billing/subscriptions/:id/promotion-reward` | GIST YG | GIST `BILLING_SUBSCRIPTION_PROMOTION_REWARD`<br>YG `BILLING_SUBSCRIPTION_PROMOTION_REWARD` (added) |
| `/api/users/@me/billing/subscriptions/:id/reactivation-offers/:id/redeem` | GIST YG | GIST `REACTIVATION_OFFER_REDEEM`<br>YG `REACTIVATION_OFFER_REDEEM` (added) |
| `/api/users/@me/billing/user-offer/trigger` | GIST YG | GIST `USER_OFFER_TRIGGER`<br>YG `USER_OFFER_TRIGGER` (added)<br>YG `ENDPOINT_USERS_BILLING_USER_OFFER_TRIGGER` (added) |
| `/api/users/@me/billing/wallet/:id/information` | GIST YG | GIST `BILLING_WALLET_INFORMATION`<br>YG `BILLING_WALLET_INFORMATION` (added) |
| `/api/users/@me/channels/group-dm-shell` | GIST YG | GIST `USER_GROUP_DM_SHELL`<br>YG `USER_GROUP_DM_SHELL` (added)<br>YG `ENDPOINT_USERS_CHANNELS_GROUP_DM_SHELL` (added) |
| `/api/users/@me/contextual-referral-upsell-dismissals` | GIST YG | GIST `CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS`<br>YG `ENDPOINT_USERS_CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS` (added)<br>YG `CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS` (added) |
| `/api/users/@me/embedded-survey/action` | GIST YG | GIST `EMBEDDED_SURVEY`<br>GIST `EMBEDDED_SURVEY_ACTION`<br>YG `EMBEDDED_SURVEY` (added) |
| `/api/users/@me/game-servers/:id` | GIST YG | GIST `GAME_SERVER_ME`<br>YG `GAME_SERVER_ME` (added) |
| `/api/users/@me/gift-code-deliveries` | GIST YG | GIST `USER_GIFT_CODE_DELIVERIES`<br>YG `USER_GIFT_CODE_DELIVERIES` (added)<br>YG `ENDPOINT_USERS_GIFT_CODE_DELIVERIES` (added) |
| `/api/users/@me/gift-intent-dismissals` | GIST YG | GIST `GIFT_INTENT_DISMISSALS`<br>YG `GIFT_INTENT_DISMISSALS` (added)<br>YG `ENDPOINT_USERS_GIFT_INTENT_DISMISSALS` (added) |
| `/api/users/@me/gift-intents/dismiss` | GIST YG | GIST `GIFT_INTENTS_DISMISS`<br>YG `GIFT_INTENTS_DISMISS` (added)<br>YG `ENDPOINT_USERS_GIFT_INTENTS_DISMISS` (added) |
| `/api/users/@me/notification-settings/declarative` | GIST YG | GIST `ACCOUNT_NOTIFICATION_DECLARATIVE_SETTINGS`<br>YG `ENDPOINT_USERS_NOTIFICATION_SETTINGS_DECLARATIVE` (added)<br>YG `ACCOUNT_NOTIFICATION_DECLARATIVE_SETTINGS` (added) |
| `/api/users/@me/notification-settings/muted-games` | GIST | GIST `GAME_NOTIFICATION_SETTINGS` |
| `/api/users/@me/partner-perks/:id` | GIST YG | GIST `PARTNER_PERK`<br>YG `PARTNER_PERK` (added) |
| `/api/users/@me/partner-perks/:id/activation-status` | GIST YG | GIST `PARTNER_PERK_ACTIVATION_STATUS`<br>YG `PARTNER_PERK_ACTIVATION_STATUS` (added) |
| `/api/users/@me/premium-group/invites` | GIST | GIST `PREMIUM_GROUP_INVITES` |
| `/api/users/@me/premium-group/membership` | GIST | GIST `PREMIUM_GROUP_MEMBERSHIP` |
| `/api/users/@me/unclaimed-games` | GIST | GIST `UNCLAIMED_GAMES` |
| `/api/users/@me/valid-collectibles-gift-recipients-batch` | GIST | GIST `COLLECTIBLES_VALID_GIFT_RECIPIENTS_BATCH` |
| `/api/users/@me/widgets/clips/upload` | GIST YG | GIST `USER_PROFILE_WIDGET_CLIP_UPLOAD`<br>YG `USER_PROFILE_WIDGET_CLIP_UPLOAD` (added)<br>YG `ENDPOINT_USERS_WIDGETS_CLIPS_UPLOAD` (added) |
| `/api/users/@me/wishlists/:id` | GIST YG | GIST `USER_WISHLIST_PATCH`<br>YG `USER_WISHLIST_PATCH` (added) |

## users (129)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/users/:id/banners/:id.:id` | unknown | DM GIST YG | DM `USER_BANNER` (?)<br>GIST `USER_BANNER`<br>YG `USER_BANNER` (added) | P2 (9) |
| `/api/users/:id/sessions/:id/activities/:id/1` | `GET` | DM GIST YG | DM `USER_ACTIVITY_JOIN` (GET)<br>GIST `USER_ACTIVITY_JOIN`<br>YG `USER_ACTIVITY_JOIN` (added) | P2 (10) |
| `/api/users/:id/sessions/:id/activities/:id/metadata` | `GET` | GC DM GIST YG | GC `app\src\ui\user_activity_card.rs:219`: `/users/{user_id}/sessions/{session_id}/activities/{app}/metadata`<br>DM `USER_ACTIVITY_METADATA` (GET)<br>GIST `USER_ACTIVITY_METADATA`<br>YG `USER_ACTIVITY_METADATA` (added) | P1 (13) |
| `/api/users/:id/video-filter-assets/:id/:id.:id` | unknown | DM GIST YG | DM `VIDEO_FILTER_ASSET_STORAGE` (?)<br>GIST `VIDEO_FILTER_ASSET_STORAGE`<br>YG `VIDEO_FILTER_ASSET_STORAGE` (added) | P2 (9) |
| `/api/users/@me/achievements/:id/claim` | unknown | GC GIST YG | GC `app\src\ui\orb_wallet.rs:216`: `/users/@me/achievements/{id}/claim`; json! body, body, query params<br>GIST `ORB_USER_CHALLENGE_CLAIM`<br>YG `ORB_USER_CHALLENGE_CLAIM` (added)<br>YG `ENDPOINT_USERS_ACHIEVEMENTS_CLAIM` (added) | P2 (10) |
| `/api/users/@me/achievements/list?reward_type=orbs` | unknown | GC GIST YG | GC `app\src\ui\orb_wallet.rs:206`: `/users/@me/achievements/list?reward_type=orbs`<br>GIST `ORB_USER_CHALLENGES_LIST`<br>YG `ORB_USER_CHALLENGES_LIST` (added)<br>YG `ENDPOINT_USERS_ACHIEVEMENTS_LIST` (added) | P2 (10) |
| `/api/users/@me/achievements/unread-ack` | unknown | GC GIST YG | GC `app\src\ui\orb_wallet.rs:226`: `/users/@me/achievements/unread-ack`; json! body, body<br>GIST `ORB_USER_CHALLENGES_UNREAD_STATE_ACK`<br>YG `ORB_USER_CHALLENGES_UNREAD_STATE_ACK` (modified)<br>YG `ENDPOINT_USERS_ACHIEVEMENTS_UNREAD_ACK` (added) | P2 (10) |
| `/api/users/@me/achievements/unread-state` | unknown | GC GIST YG | GC `app\src\ui\shop.rs:2896`: `/users/@me/achievements/unread-state`; body<br>GIST `ORB_USER_CHALLENGES_UNREAD_STATE`<br>YG `ORB_USER_CHALLENGES_UNREAD_STATE` (added)<br>YG `ENDPOINT_USERS_ACHIEVEMENTS_UNREAD_STATE` (added) | P2 (10) |
| `/api/users/@me/activate-perk-demo/:id` | unknown | DM GIST YG | DM `USER_PERKS_DEMOS_ACTIVATE` (?)<br>GIST `USER_PERKS_DEMOS_ACTIVATE`<br>YG `USER_PERKS_DEMOS_ACTIVATE` (added) | P2 (9) |
| `/api/users/@me/activities/subscribe` | `POST` | DM GIST | DM `USER_ACTIVITY_SUBSCRIBE` (POST)<br>GIST `USER_ACTIVITY_SUBSCRIBE` | P2 (9) |
| `/api/users/@me/affinities/channels` | `GET` | DM GIST | DM `CHANNEL_AFFINITIES` (GET)<br>GIST `CHANNEL_AFFINITIES` | P2 (9) |
| `/api/users/@me/affinities/v2/channels` | unknown | GIST | GIST `CHANNEL_AFFINITIES_V2` | P3 (6) |
| `/api/users/@me/affinities/v2/users` | `GET` | GC DM GIST | GC `app\src\ui\plugin_hooks\implicit_relationships.rs:41`: `/users/@me/affinities/v2/users` [GET]<br>GC `app\src\ui\plugin_hooks\more_commands.rs:1157`: `/users/@me/affinities/v2/users` [GET]<br>GC `app\src\ui\active_now.rs:317`: `/users/@me/affinities/v2/users` [GET]<br>GC `app\src\ui\group_dm.rs:147`: `/users/@me/affinities/v2/users` [GET]<br>DM `USER_AFFINITIES_V2` (GET)<br>GIST `USER_AFFINITIES_V2` | P1 (12) |
| `/api/users/@me/age-signal` | unknown | GIST YG | GIST `AGE_SIGNAL`<br>YG `ENDPOINT_USERS_AGE_SIGNAL` (added)<br>YG `AGE_SIGNAL` (added) | P3 (7) |
| `/api/users/@me/age-signal/attest-key` | unknown | GIST YG | GIST `AGE_SIGNAL_ATTEST_KEY`<br>YG `ENDPOINT_USERS_AGE_SIGNAL_ATTEST_KEY` (added)<br>YG `AGE_SIGNAL_ATTEST_KEY` (added) | P3 (7) |
| `/api/users/@me/age-signal/challenge` | unknown | GIST YG | GIST `AGE_SIGNAL_CHALLENGE`<br>YG `ENDPOINT_USERS_AGE_SIGNAL_CHALLENGE` (added)<br>YG `AGE_SIGNAL_CHALLENGE` (added) | P3 (7) |
| `/api/users/@me/age-verification/check` | unknown | GIST | GIST `AGE_VERIFICATION_REACTIVE_CHECK` | P3 (6) |
| `/api/users/@me/age-verification/reset` | unknown | GC GIST | GC `app\src\ui\age_verification_modal.rs:213`: `/users/@me/age-verification/reset`; body<br>GC `app\src\ui\age_verification_modal.rs:1592`: `/users/@me/age-verification/reset`; body<br>GIST `AGE_VERIFICATION_RESET` | P2 (9) |
| `/api/users/@me/agreements` | `PATCH` | DM GIST | DM `USER_AGREEMENTS` (PATCH)<br>GIST `USER_AGREEMENTS` | P2 (9) |
| `/api/users/@me/app-store-consent/reinstate` | unknown | YG | YG `ENDPOINT_USERS_APP_STORE_CONSENT_REINSTATE` (added)<br>YG `APP_STORE_CONSENT_REINSTATE` (added) | P3 (6) |
| `/api/users/@me/application-identities/:id/:id/config` | unknown | GIST YG | GIST `SELF_APPLICATION_IDENTITY_CONFIG`<br>YG `SELF_APPLICATION_IDENTITY_CONFIG` (added) | P3 (7) |
| `/api/users/@me/applications/:id/entitlement-ticket` | `POST` | DM GIST YG | DM `ENTITLEMENT_TICKET` (POST)<br>GIST `ENTITLEMENT_TICKET`<br>YG `ENTITLEMENT_TICKET` (added) | P2 (10) |
| `/api/users/@me/applications/:id/ticket` | `POST` | DM GIST YG | DM `APPLICATION_TICKET` (POST)<br>GIST `APPLICATION_TICKET`<br>YG `APPLICATION_TICKET` (added) | P2 (10) |
| `/api/users/@me/applications/role-connections` | `GET` | DM GIST | DM `APPLICATION_USER_ROLE_CONNECTIONS` (GET)<br>GIST `APPLICATION_USER_ROLE_CONNECTIONS` | P2 (9) |
| `/api/users/@me/background-sync` | `POST` | DM GIST | DM `BACKGROUND_SYNC` (POST)<br>GIST `BACKGROUND_SYNC` | P2 (9) |
| `/api/users/@me/badges/:id/acknowledge` | unknown | none | no evidence | P3 (5) |
| `/api/users/@me/billing/adyen/payment-methods` | `GET` | DM GIST | DM `BILLING_ADYEN_PAYMENT_METHODS` (GET)<br>GIST `BILLING_ADYEN_PAYMENT_METHODS` | P2 (9) |
| `/api/users/@me/billing/apple/trial-offer-signature` | `POST` | DM GIST | DM `BILLING_GENERATE_APPLE_TRIAL_OFFER_SIGNATURE` (POST)<br>GIST `BILLING_GENERATE_APPLE_TRIAL_OFFER_SIGNATURE` | P2 (9) |
| `/api/users/@me/billing/campaign-context` | `GET` | DM GIST | DM `CAMPAIGN_CONTEXT` (GET)<br>GIST `CAMPAIGN_CONTEXT` | P2 (9) |
| `/api/users/@me/billing/checkout-recovery` | `GET` | DM GIST | DM `CHECKOUT_RECOVERY` (GET)<br>GIST `CHECKOUT_RECOVERY` | P2 (9) |
| `/api/users/@me/billing/churn-user-offer` | `GET`/`POST` | DM GIST | DM `CHURN_USER_OFFER` (GET/POST)<br>GIST `CHURN_USER_OFFER` | P2 (9) |
| `/api/users/@me/billing/eligible-application-subscription-guilds` | `GET` | GC DM GIST | GC `app\src\ui\app_storefront.rs:2028`: `/users/@me/billing/eligible-application-subscription-guilds?application_id={app_id}&sku_id={sku_id}`; body, query params<br>DM `ELIGIBLE_APPLICATION_SUBSCRIPTION_GUILDS` (GET)<br>GIST `ELIGIBLE_APPLICATION_SUBSCRIPTION_GUILDS` | P1 (12) |
| `/api/users/@me/billing/history` | unknown | GIST YG | GIST `BILLING_HISTORY`<br>YG `ENDPOINT_USERS_BILLING_HISTORY` (added)<br>YG `BILLING_HISTORY` (added) | P3 (7) |
| `/api/users/@me/billing/invoice` | `POST` | GC DM GIST | GC `app\src\ui\billing_address.rs:334`: `/users/@me/billing/invoice`; json! body, body<br>GC `app\src\ui\billing_address.rs:1519`: `/users/@me/billing/invoice`; json! body, body<br>DM `BILLING_INVOICE_PDF` (POST)<br>GIST `BILLING_INVOICE_PDF` | P1 (12) |
| `/api/users/@me/billing/invoice/breakdown` | `GET` | DM GIST | DM `BILLING_INVOICE_BREAKDOWN` (GET)<br>GIST `BILLING_INVOICE_BREAKDOWN` | P2 (9) |
| `/api/users/@me/billing/localized-pricing-promo` | `GET` | DM GIST | DM `BILLING_LOCALIZED_PROMO` (GET)<br>GIST `BILLING_LOCALIZED_PROMO` | P2 (9) |
| `/api/users/@me/billing/nitro-affinity` | `GET` | GC DM GIST | GC `app\src\ui\nitro.rs:805`: `/users/@me/billing/nitro-affinity`; body, query params<br>DM `BILLING_NITRO_AFFINITY` (GET)<br>GIST `BILLING_NITRO_AFFINITY` | P1 (12) |
| `/api/users/@me/billing/payment-source-creation-context` | unknown | GC GIST | GC `app\src\ui\settings\payment_sources.rs:1032`: `/users/@me/billing/payment-source-creation-context`; json! body, body<br>GC `app\src\ui\settings\payment_sources.rs:2220`: `/users/@me/billing/payment-source-creation-context`; json! body, body<br>GIST `BILLING_PAYMENT_SOURCE_CREATION_CONTEXT` | P2 (9) |
| `/api/users/@me/billing/payments/:id` | `GET`/`POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `BILLING_PAYMENT` (GET)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `BILLING_PAYMENT`<br>YG `ENDPOINT_USERS_BILLING_PAYMENTS` (modified)<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `BILLING_PAYMENT` (added) | P2 (10) |
| `/api/users/@me/billing/payments/:id/void` | `POST` | GC DM GIST YG | GC `app\src\ui\settings\payment_sources.rs:1112`: `/users/@me/billing/payments/{payment_id}/void`; body<br>DM `BILLING_PAYMENTS_VOID` (POST)<br>GIST `BILLING_PAYMENTS_VOID`<br>YG `BILLING_PAYMENTS_VOID` (added) | P1 (13) |
| `/api/users/@me/billing/paypal/billing-agreement-tokens` | `POST` | GC DM GIST | GC `app\src\ui\nitro_purchase.rs:4243`: `/users/@me/billing/paypal/billing-agreement-tokens`; json! body, body<br>DM `BILLING_PAYPAL_BILLING_AGREEMENT_TOKENS` (POST)<br>GIST `BILLING_PAYPAL_BILLING_AGREEMENT_TOKENS` | P1 (12) |
| `/api/users/@me/billing/stripe/payment-elements/setup-intents` | unknown | GIST | GIST `BILLING_STRIPE_SETUP_INTENT_SECRET_FOR_PAYMENT_ELEMENTS` | P3 (6) |
| `/api/users/@me/billing/stripe/payment-intents/:id` | unknown | DM GIST YG | DM `BILLING_STRIPE_PAYMENT_INTENTS_VIA_ID` (?)<br>GIST `BILLING_STRIPE_PAYMENT_INTENTS_VIA_ID`<br>YG `BILLING_STRIPE_PAYMENT_INTENTS_VIA_ID` (added) | P2 (9) |
| `/api/users/@me/billing/stripe/payment-intents/payments/:id` | `GET` | GC DM GIST YG | GC `app\src\ui\settings\payment_sources.rs:1122`: `/users/@me/billing/stripe/payment-intents/payments/{payment_id}`; body<br>DM `BILLING_STRIPE_PAYMENT_INTENTS` (GET)<br>GIST `BILLING_STRIPE_PAYMENT_INTENTS`<br>YG `BILLING_STRIPE_PAYMENT_INTENTS` (added) | P1 (13) |
| `/api/users/@me/billing/stripe/setup-intents` | `POST` | DM GIST | DM `BILLING_STRIPE_SETUP_INTENT_SECRET` (POST)<br>GIST `BILLING_STRIPE_SETUP_INTENT_SECRET` | P2 (9) |
| `/api/users/@me/billing/subscriptions/:id` | `DELETE`/`GET`/`PATCH`/`POST` | GC DM GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:1844`: `/users/@me/billing/subscriptions/{sub_id}`; json! body, body<br>GC `app\src\ui\settings\nitro_mgmt.rs:1957`: `/users/@me/billing/subscriptions/{sub_id}`; json! body, body<br>GC `app\src\ui\settings\nitro_mgmt.rs:2687`: `/users/@me/billing/subscriptions/{sub_id}`; json! body, body<br>GC `app\src\ui\boost_purchase.rs:240`: `/users/@me/billing/subscriptions/{subscription_id}`; json! body, body<br>GC `app\src\ui\nitro_resubscribe.rs:117`: `/users/@me/billing/subscriptions/{subscription_id}`; json! body, body<br>GC `app\src\ui\server_subscriptions.rs:52`: `/users/@me/billing/subscriptions/{subscription_id}`; json! body, body<br>GC `app\src\ui\subscription_pause.rs:557`: `/users/@me/billing/subscriptions/{sub_id}`; json! body, body<br>DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `BILLING_SUBSCRIPTIONS_PREVIEW` (DELETE/GET/PATCH/POST)<br>DM `BILLING_SUBSCRIPTION` (DELETE/GET/PATCH)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `BILLING_SUBSCRIPTIONS_PREVIEW`<br>GIST `BILLING_SUBSCRIPTION`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `BILLING_SUBSCRIPTION` (added) | P1 (13) |
| `/api/users/@me/billing/subscriptions/:id/eligible-users` | unknown | GC GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:337`: `/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}`; json! body, body, query params<br>GC `app\src\ui\settings\nitro_mgmt.rs:340`: `/users/@me/billing/subscriptions/{sub_id}/eligible-users?index={index}&query={}`; json! body, body, query params<br>GIST `BILLING_SUBSCRIPTION_ELIGIBLE_USERS`<br>YG `BILLING_SUBSCRIPTION_ELIGIBLE_USERS` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/invites` | unknown | GC GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:357`: `/users/@me/billing/subscriptions/{sub_id}/invites`; json! body, body, query params<br>GIST `BILLING_SUBSCRIPTION_INVITES`<br>YG `BILLING_SUBSCRIPTION_INVITES` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/invoices` | `GET` | DM GIST YG | DM `BILLING_SUBSCRIPTION_INVOICE` (GET)<br>GIST `BILLING_SUBSCRIPTION_INVOICE`<br>YG `BILLING_SUBSCRIPTION_INVOICE` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/invoices/:id/pay` | `POST` | DM GIST YG | DM `BILLING_INVOICE_MANUAL_PAYMENT` (POST)<br>GIST `BILLING_INVOICE_MANUAL_PAYMENT`<br>YG `BILLING_INVOICE_MANUAL_PAYMENT` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/members` | unknown | GIST YG | GIST `BILLING_SUBSCRIPTION_MEMBERS`<br>YG `BILLING_SUBSCRIPTION_MEMBERS` (added) | P3 (7) |
| `/api/users/@me/billing/subscriptions/:id/members/:id` | unknown | GC GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:384`: `/users/@me/billing/subscriptions/{sub_id}/members/{user_id}`; json! body, body<br>GIST `BILLING_SUBSCRIPTION_REMOVE_USER`<br>YG `BILLING_SUBSCRIPTION_REMOVE_USER` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/members/:id/invite` | unknown | GC GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:373`: `/users/@me/billing/subscriptions/{sub_id}/members/{invited_user_id}/invite`; json! body, body<br>GIST `BILLING_SUBSCRIPTION_INVITE`<br>YG `BILLING_SUBSCRIPTION_INVITE` (added) | P2 (10) |
| `/api/users/@me/billing/subscriptions/:id/preview` | `GET`/`PATCH` | GC DM GIST YG | GC `app\src\ui\settings\nitro_mgmt.rs:2462`: `/users/@me/billing/subscriptions/{sub_c}/preview`; json! body, body<br>GC `app\src\ui\boost_purchase.rs:181`: `/users/@me/billing/subscriptions/{id}/preview`; json! body, body<br>GC `app\src\ui\nitro_purchase.rs:743`: `/users/@me/billing/subscriptions/{subscription_id}/preview`; json! body, body<br>DM `BILLING_SUBSCRIPTION_PREVIEW` (GET/PATCH)<br>GIST `BILLING_SUBSCRIPTION_PREVIEW`<br>YG `BILLING_SUBSCRIPTION_PREVIEW` (added) | P1 (13) |
| `/api/users/@me/billing/subscriptions/:id/promotion-reward` | unknown | GIST YG | GIST `BILLING_SUBSCRIPTION_PROMOTION_REWARD`<br>YG `BILLING_SUBSCRIPTION_PROMOTION_REWARD` (added) | P3 (7) |
| `/api/users/@me/billing/subscriptions/:id/reactivation-offers/:id/redeem` | unknown | GIST YG | GIST `REACTIVATION_OFFER_REDEEM`<br>YG `REACTIVATION_OFFER_REDEEM` (added) | P3 (7) |
| `/api/users/@me/billing/subscriptions/:id/reward-eligibility` | unknown | DM YG | DM `Billing_SUBSCRIPTION_REWARD_ELIGIBILITY` (?)<br>YG `_SUBSCRIPTION_REWARD_ELIGIBILITY` (added) | P2 (8) |
| `/api/users/@me/billing/subscriptions/:id/rewards` | unknown | DM GIST YG | DM `BILLING_SUBSCRIPTION_REWARDS` (?)<br>GIST `BILLING_SUBSCRIPTION_REWARDS`<br>YG `BILLING_SUBSCRIPTION_REWARDS` (added) | P2 (9) |
| `/api/users/@me/billing/subscriptions/preview` | `DELETE`/`GET`/`PATCH`/`POST` | GC DM GIST YG | GC `app\src\ui\boost_purchase.rs:185`: `/users/@me/billing/subscriptions/preview`; json! body, body<br>GC `app\src\ui\nitro_purchase.rs:763`: `/users/@me/billing/subscriptions/preview`; json! body, body<br>GC `app\src\ui\nitro_purchase.rs:7569`: `/users/@me/billing/subscriptions/preview`; json! body, body<br>GC `crates\dc-http\src\lib.rs:3272`: `/users/@me/billing/subscriptions/preview`; json! body, body<br>DM `BILLING_SUBSCRIPTIONS_PREVIEW` (DELETE/GET/PATCH/POST)<br>DM `BILLING_SUBSCRIPTION` (DELETE/GET/PATCH)<br>GIST `BILLING_SUBSCRIPTIONS_PREVIEW`<br>GIST `BILLING_SUBSCRIPTION`<br>YG `BILLING_SUBSCRIPTION` (added) | P1 (13) |
| `/api/users/@me/billing/user-offer` | `GET`/`POST` | GC DM GIST | GC `app\src\ui\nitro.rs:45`: `/users/@me/billing/user-offer` [GET]; json! body, body, query params<br>GC `app\src\ui\nitro.rs:3224`: `/users/@me/billing/user-offer` [GET]; json! body, body, query params<br>DM `USER_OFFER` (POST)<br>GIST `USER_OFFER` | P1 (12) |
| `/api/users/@me/billing/user-offer/ack` | `POST` | GC DM GIST YG | GC `app\src\ui\nitro.rs:1079`: `/users/@me/billing/user-offer/ack`; json! body, body<br>DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `USER_OFFER_ACKNOWLEDGED` (POST)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `USER_OFFER_ACKNOWLEDGED`<br>YG `USER_NON_CHANNEL_ACK` (added) | P1 (13) |
| `/api/users/@me/billing/user-offer/redeem` | `POST` | GC DM GIST | GC `app\src\ui\settings\nitro_mgmt.rs:424`: `/users/@me/billing/user-offer/redeem`; json! body, body<br>DM `USER_OFFER_REDEEM` (POST)<br>GIST `USER_OFFER_REDEEM` | P1 (12) |
| `/api/users/@me/billing/user-offer/trigger` | unknown | GIST YG | GIST `USER_OFFER_TRIGGER`<br>YG `USER_OFFER_TRIGGER` (added)<br>YG `ENDPOINT_USERS_BILLING_USER_OFFER_TRIGGER` (added) | P3 (7) |
| `/api/users/@me/billing/user-trial-offer` | `GET` | DM GIST | DM `USER_TRIAL_OFFER` (GET)<br>GIST `USER_TRIAL_OFFER` | P2 (9) |
| `/api/users/@me/billing/user-trial-offer/:id/ack` | `POST` | DM GIST YG | DM `USER_TRIAL_OFFER_ACKNOWLEDGED` (POST)<br>GIST `USER_TRIAL_OFFER_ACKNOWLEDGED`<br>YG `USER_TRIAL_OFFER_ACKNOWLEDGED` (added) | P2 (10) |
| `/api/users/@me/billing/wallet/:id/information` | unknown | GIST YG | GIST `BILLING_WALLET_INFORMATION`<br>YG `BILLING_WALLET_INFORMATION` (added) | P3 (7) |
| `/api/users/@me/captcha/verify` | `POST` | DM GIST | DM `CAPTCHA` (POST)<br>GIST `CAPTCHA` | P2 (9) |
| `/api/users/@me/channels/group-dm-shell` | unknown | GIST YG | GIST `USER_GROUP_DM_SHELL`<br>YG `USER_GROUP_DM_SHELL` (added)<br>YG `ENDPOINT_USERS_CHANNELS_GROUP_DM_SHELL` (added) | P3 (7) |
| `/api/users/@me/connections/:id/%3Aid/refresh` | `POST` | DM GIST YG | DM `CONNECTION_REFRESH` (POST)<br>GIST `CONNECTION_REFRESH`<br>YG `CONNECTION_REFRESH` (added) | P2 (10) |
| `/api/users/@me/connections/contacts/@me/external-friend-list-entries` | `PUT` | DM GIST | DM `CONNECTION_SYNC_CONTACTS` (PUT)<br>GIST `CONNECTION_SYNC_CONTACTS` | P2 (9) |
| `/api/users/@me/contextual-referral-upsell-dismissals` | unknown | GIST YG | GIST `CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS`<br>YG `ENDPOINT_USERS_CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS` (added)<br>YG `CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS` (added) | P3 (7) |
| `/api/users/@me/embedded-survey/:id` | unknown | GC GIST YG | GC `app\src\ui\research_survey.rs:120`: `/users/@me/embedded-survey/{survey_id}`; json! body, body<br>GIST `EMBEDDED_SURVEY`<br>GIST `EMBEDDED_SURVEY_ACTION`<br>YG `EMBEDDED_SURVEY` (added) | P2 (10) |
| `/api/users/@me/embedded-survey/action` | unknown | GIST YG | GIST `EMBEDDED_SURVEY`<br>GIST `EMBEDDED_SURVEY_ACTION`<br>YG `EMBEDDED_SURVEY` (added) | P3 (7) |
| `/api/users/@me/embedded-surveys/:id/responses` | unknown | GC GIST YG | GC `app\src\ui\research_survey.rs:130`: `/users/@me/embedded-surveys/{survey_id}/responses`; json! body, body<br>GIST `EMBEDDED_SURVEY_RESPONSE`<br>YG `EMBEDDED_SURVEY_RESPONSE` (added) | P2 (10) |
| `/api/users/@me/entitlements/gift-codes/:id` | `DELETE`/`POST` | GC DM GIST YG | GC `app\src\ui\settings\gift_inventory_page.rs:512`: `/users/@me/entitlements/gift-codes/{code_revoke}`; body<br>DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `USER_GIFT_CODE_REVOKE` (DELETE)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `USER_GIFT_CODE_REVOKE`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `USER_GIFT_CODE_REVOKE` (added) | P1 (13) |
| `/api/users/@me/game-relationships/:id/:id` | `DELETE`/`POST`/`PUT` | GC DM GIST YG | GC `app\src\ui\friend_request_notice.rs:55`: `/users/@me/game-relationships/{user}/{application}`<br>DM `USER_GAME_RELATIONSHIP` (DELETE/PUT)<br>DM `USER_NON_CHANNEL_ACK` (POST)<br>GIST `USER_GAME_RELATIONSHIP`<br>GIST `USER_NON_CHANNEL_ACK`<br>YG `USER_GAME_RELATIONSHIP` (added)<br>YG `USER_NON_CHANNEL_ACK` (added) | P1 (13) |
| `/api/users/@me/game-server-regions` | unknown | GC GIST YG | GC `app\src\ui\shop\game_servers.rs:17`: `/users/@me/game-server-regions`; query params<br>GIST `GAME_SERVER_MY_REGIONS`<br>YG `GAME_SERVER_MY_REGIONS` (added)<br>YG `ENDPOINT_USERS_GAME_SERVER_REGIONS` (added) | P2 (10) |
| `/api/users/@me/game-servers` | unknown | GC GIST YG | GC `app\src\ui\shop\game_servers.rs:16`: `/users/@me/game-servers`; query params<br>GIST `GAME_SERVERS_ME`<br>YG `GAME_SERVERS_ME` (added)<br>YG `ENDPOINT_USERS_GAME_SERVERS` (added) | P2 (10) |
| `/api/users/@me/game-servers/:id` | unknown | GIST YG | GIST `GAME_SERVER_ME`<br>YG `GAME_SERVER_ME` (added) | P3 (7) |
| `/api/users/@me/game-servers/:id/wake` | unknown | GC GIST YG | GC `app\src\ui\shop\game_servers.rs:27`: `/users/@me/game-servers/{id}/wake`; query params<br>GIST `GAME_SERVER_ME_WAKE`<br>YG `GAME_SERVER_ME_WAKE` (added)<br>YG `ENDPOINT_USERS_GAME_SERVERS_WAKE` (added) | P2 (10) |
| `/api/users/@me/gift-code-deliveries` | unknown | GIST YG | GIST `USER_GIFT_CODE_DELIVERIES`<br>YG `USER_GIFT_CODE_DELIVERIES` (added)<br>YG `ENDPOINT_USERS_GIFT_CODE_DELIVERIES` (added) | P3 (7) |
| `/api/users/@me/gift-intent-dismissals` | unknown | GIST YG | GIST `GIFT_INTENT_DISMISSALS`<br>YG `GIFT_INTENT_DISMISSALS` (added)<br>YG `ENDPOINT_USERS_GIFT_INTENT_DISMISSALS` (added) | P3 (7) |
| `/api/users/@me/gift-intents/dismiss` | unknown | GIST YG | GIST `GIFT_INTENTS_DISMISS`<br>YG `GIFT_INTENTS_DISMISS` (added)<br>YG `ENDPOINT_USERS_GIFT_INTENTS_DISMISS` (added) | P3 (7) |
| `/api/users/@me/gravity-attachments` | `GET`/`POST` | DM GIST | DM `GRAVITY_ATTACHMENTS` (GET/POST)<br>GIST `GRAVITY_ATTACHMENTS` | P2 (9) |
| `/api/users/@me/gravity-attachments-upload` | `POST` | DM GIST | DM `GRAVITY_ATTACHMENTS_UPLOAD` (POST)<br>GIST `GRAVITY_ATTACHMENTS_UPLOAD` | P2 (9) |
| `/api/users/@me/gravity-icymi` | `GET` | GC DM GIST | GC `app\src\ui\icymi.rs:77`: `/users/@me/gravity-icymi?refresh=true`; json! body, body, query params<br>GC `app\src\ui\icymi.rs:79`: `/users/@me/gravity-icymi`; json! body, body, query params<br>DM `GRAVITY_ITEMS_DEHYDRATED` (GET)<br>GIST `GRAVITY_ITEMS_DEHYDRATED` | P1 (12) |
| `/api/users/@me/gravity-icymi-legacy` | unknown | DM GIST | DM `GRAVITY_ITEMS_DEHYDRATED_LEGACY` (?)<br>GIST `GRAVITY_ITEMS_DEHYDRATED_LEGACY` | P2 (8) |
| `/api/users/@me/guilds/:id/member/ack-dm-upsell-settings` | `POST` | GC DM GIST YG | GC `app\src\ui\chat_notices.rs:1743`: `/users/@me/guilds/{guild}/member/ack-dm-upsell-settings`; json! body, body<br>DM `DM_SETTINGS_UPSELL_ACK` (POST)<br>GIST `DM_SETTINGS_UPSELL_ACK`<br>YG `DM_SETTINGS_UPSELL_ACK` (added) | P1 (13) |
| `/api/users/@me/guilds/premium/subscription-slots/:id/cancel` | `GET`/`POST` | GC DM GIST YG | GC `app\src\ui\boost_cancel.rs:83`: `/users/@me/guilds/premium/subscription-slots/{slot_id}/cancel` [GET]; body<br>DM `USER_GUILD_BOOST_SLOT_CANCEL` (POST)<br>GIST `USER_GUILD_BOOST_SLOT_CANCEL`<br>YG `USER_GUILD_BOOST_SLOT_CANCEL` (added) | P1 (13) |
| `/api/users/@me/guilds/premium/subscription-slots/:id/uncancel` | `POST` | GC DM GIST YG | GC `app\src\ui\boost_uncancel.rs:51`: `/users/@me/guilds/premium/subscription-slots/{slot_id}/uncancel`; body<br>DM `USER_GUILD_BOOST_SLOT_UNCANCEL` (POST)<br>GIST `USER_GUILD_BOOST_SLOT_UNCANCEL`<br>YG `USER_GUILD_BOOST_SLOT_UNCANCEL` (added) | P1 (13) |
| `/api/users/@me/guilds/premium/subscriptions/cooldown` | `GET` | DM GIST | DM `APPLIED_GUILD_BOOST_COOLDOWN` (GET)<br>GIST `APPLIED_GUILD_BOOST_COOLDOWN` | P2 (9) |
| `/api/users/@me/library/:id` | unknown | DM GIST YG | DM `LIBRARY_APPLICATION_DELETE` (?)<br>GIST `LIBRARY_APPLICATION_DELETE`<br>YG `LIBRARY_APPLICATION_DELETE` (added) | P2 (9) |
| `/api/users/@me/library/:id/:id` | `DELETE`/`PATCH`/`POST` | GC DM GIST YG | GC `app\src\ui\library.rs:79`: `/users/@me/library/{app_id}/{branch_id}`; json! body, body<br>DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `LIBRARY_APPLICATION_BRANCH` (DELETE/PATCH)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `LIBRARY_APPLICATION_BRANCH`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `LIBRARY_APPLICATION_BRANCH` (added) | P1 (13) |
| `/api/users/@me/library/:id/:id/installed` | `POST` | DM GIST YG | DM `LIBRARY_APPLICATION_INSTALLED` (POST)<br>GIST `LIBRARY_APPLICATION_INSTALLED`<br>YG `LIBRARY_APPLICATION_INSTALLED` (added) | P2 (10) |
| `/api/users/@me/mfa/totp/enable/resend` | unknown | DM GIST | DM `MFA_TOTP_ENABLE_RESEND` (?)<br>GIST `MFA_TOTP_ENABLE_RESEND` | P2 (8) |
| `/api/users/@me/mfa/totp/enable/verify` | unknown | DM GIST | DM `MFA_TOTP_ENABLE_VERIFY` (?)<br>GIST `MFA_TOTP_ENABLE_VERIFY` | P2 (8) |
| `/api/users/@me/notification-center/items/:id` | `DELETE`/`POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `NOTIF_CENTER_ITEMS` (DELETE)<br>DM `NOTIF_CENTER_ITEMS_BULK_ACK` (DELETE/POST)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `NOTIF_CENTER_ITEMS_BULK_ACK`<br>YG `USER_NON_CHANNEL_ACK` (added) | P2 (10) |
| `/api/users/@me/notification-center/items/:id/ack` | `POST` | DM GIST YG | DM `NOTIF_CENTER_ITEMS_ACK` (POST)<br>GIST `NOTIF_CENTER_ITEMS_ACK`<br>YG `NOTIF_CENTER_ITEMS_ACK` (added) | P2 (10) |
| `/api/users/@me/notification-center/items/bulk-ack` | `DELETE`/`POST` | DM GIST | DM `NOTIF_CENTER_ITEMS` (DELETE)<br>DM `NOTIF_CENTER_ITEMS_BULK_ACK` (DELETE/POST)<br>GIST `NOTIF_CENTER_ITEMS_BULK_ACK` | P2 (9) |
| `/api/users/@me/notification-settings/declarative` | unknown | GIST YG | GIST `ACCOUNT_NOTIFICATION_DECLARATIVE_SETTINGS`<br>YG `ENDPOINT_USERS_NOTIFICATION_SETTINGS_DECLARATIVE` (added)<br>YG `ACCOUNT_NOTIFICATION_DECLARATIVE_SETTINGS` (added) | P3 (7) |
| `/api/users/@me/notification-settings/muted-games` | unknown | GIST | GIST `GAME_NOTIFICATION_SETTINGS` | P3 (6) |
| `/api/users/@me/notification-settings/muted-games/:id` | `POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `GAME_NOTIFICATION_SETTING_UPDATE`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `GAME_NOTIFICATION_SETTING_UPDATE` (added) | P2 (10) |
| `/api/users/@me/notification-settings/snapshots` | `GET`/`POST` | DM GIST | DM `NOTIFICATION_SNAPSHOTS` (GET/POST)<br>GIST `NOTIFICATION_SNAPSHOTS` | P2 (9) |
| `/api/users/@me/notification-settings/snapshots/:id` | `DELETE`/`POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `NOTIFICATION_SNAPSHOT` (DELETE)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `NOTIFICATION_SNAPSHOT`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `NOTIFICATION_SNAPSHOT` (added) | P2 (10) |
| `/api/users/@me/notification-settings/snapshots/:id/restore-guilds` | `POST` | DM GIST YG | DM `RESTORE_NOTIFICATION_SNAPSHOT` (POST)<br>GIST `RESTORE_NOTIFICATION_SNAPSHOT`<br>YG `RESTORE_NOTIFICATION_SNAPSHOT` (added) | P2 (10) |
| `/api/users/@me/partner-perks/:id` | unknown | GIST YG | GIST `PARTNER_PERK`<br>YG `PARTNER_PERK` (added) | P3 (7) |
| `/api/users/@me/partner-perks/:id/activation-status` | unknown | GIST YG | GIST `PARTNER_PERK_ACTIVATION_STATUS`<br>YG `PARTNER_PERK_ACTIVATION_STATUS` (added) | P3 (7) |
| `/api/users/@me/perks-demos` | unknown | DM GIST | DM `USER_PERKS_DEMOS` (?)<br>GIST `USER_PERKS_DEMOS` | P2 (8) |
| `/api/users/@me/phone/reverify` | `POST` | DM GIST | DM `PHONE_REVERIFY` (POST)<br>GIST `PHONE_REVERIFY` | P2 (9) |
| `/api/users/@me/phone/verify` | `POST` | DM GIST | DM `PHONE_VERIFY_NO_PASSWORD` (POST)<br>GIST `PHONE_VERIFY_NO_PASSWORD` | P2 (9) |
| `/api/users/@me/premium-group/invites` | unknown | GIST | GIST `PREMIUM_GROUP_INVITES` | P3 (6) |
| `/api/users/@me/premium-group/invites/:id` | `POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `PREMIUM_GROUP_INVITE`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `PREMIUM_GROUP_INVITE` (added) | P2 (10) |
| `/api/users/@me/premium-group/membership` | unknown | GIST | GIST `PREMIUM_GROUP_MEMBERSHIP` | P3 (6) |
| `/api/users/@me/premium-usage` | `GET` | DM GIST | DM `PREMIUM_USAGE` (GET)<br>GIST `PREMIUM_USAGE` | P2 (9) |
| `/api/users/@me/referrals/eligible-users` | `POST` | GC DM GIST YG | GC `app\src\ui\nitro_trials_picker.rs:195`: `/users/@me/referrals/eligible-users`; json! body, body<br>DM `GET_REFERRAL_ELIGIBLE_USERS` (POST)<br>DM `CREATE_REFERRAL` (POST)<br>GIST `GET_REFERRAL_ELIGIBLE_USERS`<br>GIST `CREATE_REFERRAL`<br>YG `CREATE_REFERRAL` (added) | P1 (13) |
| `/api/users/@me/settings/game-notifications` | unknown | DM GIST | DM `USER_GAMES_NOTIFICATIONS` (?)<br>GIST `USER_GAMES_NOTIFICATIONS` | P2 (8) |
| `/api/users/@me/settings/game-notifications/overrides` | unknown | DM GIST | DM `USER_GAMES_NOTIFICATIONS_OVERRIDES` (?)<br>GIST `USER_GAMES_NOTIFICATIONS_OVERRIDES` | P2 (8) |
| `/api/users/@me/survey/:id/seen` | `POST` | DM GIST YG | DM `USER_SURVEY_SEEN` (POST)<br>GIST `USER_SURVEY_SEEN`<br>YG `USER_SURVEY_SEEN` (added) | P2 (10) |
| `/api/users/@me/tenure-reward/sync` | unknown | DM GIST | DM `TENURE_REWARD_SYNC` (?)<br>GIST `TENURE_REWARD_SYNC` | P2 (8) |
| `/api/users/@me/unclaimed-games` | unknown | GIST | GIST `UNCLAIMED_GAMES` | P3 (6) |
| `/api/users/@me/valid-collectibles-gift-recipient` | `GET` | GC DM GIST | GC `app\src\ui\shop\data.rs:1879`: `/users/@me/valid-collectibles-gift-recipient?sku_id={sku_id}&recipient_id={recipient_id}`; query params<br>GC `app\src\ui\shop\data.rs:3030`: `/users/@me/valid-collectibles-gift-recipient?sku_id=123&recipient_id=456`; query params<br>DM `COLLECTIBLES_VALID_GIFT_RECIPIENT` (GET)<br>GIST `COLLECTIBLES_VALID_GIFT_RECIPIENT` | P1 (12) |
| `/api/users/@me/valid-collectibles-gift-recipients-batch` | unknown | GIST | GIST `COLLECTIBLES_VALID_GIFT_RECIPIENTS_BATCH` | P3 (6) |
| `/api/users/@me/video-filters/assets` | `GET`/`POST` | GC DM GIST | GC `app\src\ui\settings\voice_camera\background.rs:67`: `/users/@me/video-filters/assets`<br>GC `app\src\ui\settings\voice_camera\background.rs:2167`: `/users/@me/video-filters/assets`<br>DM `VIDEO_FILTER_ASSETS` (GET/POST)<br>GIST `VIDEO_FILTER_ASSETS` | P1 (12) |
| `/api/users/@me/video-filters/assets/:id` | `DELETE`/`POST` | DM GIST YG | DM `USER_NON_CHANNEL_ACK` (POST)<br>DM `VIDEO_FILTER_ASSET` (DELETE)<br>GIST `USER_NON_CHANNEL_ACK`<br>GIST `VIDEO_FILTER_ASSET`<br>YG `USER_NON_CHANNEL_ACK` (added)<br>YG `VIDEO_FILTER_ASSET` (added) | P2 (10) |
| `/api/users/@me/video-filters/assets/:id/last-used` | `POST` | DM GIST YG | DM `VIDEO_FILTER_ASSET_LAST_USED` (POST)<br>GIST `VIDEO_FILTER_ASSET_LAST_USED`<br>YG `VIDEO_FILTER_ASSET_LAST_USED` (added) | P2 (10) |
| `/api/users/@me/widgets/clips/upload` | unknown | GIST YG | GIST `USER_PROFILE_WIDGET_CLIP_UPLOAD`<br>YG `USER_PROFILE_WIDGET_CLIP_UPLOAD` (added)<br>YG `ENDPOINT_USERS_WIDGETS_CLIPS_UPLOAD` (added) | P3 (7) |
| `/api/users/@me/wishlist/items` | `DELETE`/`POST` | GC GIST | GC `app\src\ui\shop\data.rs:1160`: `/users/@me/wishlist/items` [POST/DELETE]; json! body, body<br>GIST `USER_WISHLIST_ITEMS` | P2 (10) |
| `/api/users/@me/wishlists/:id` | unknown | GIST YG | GIST `USER_WISHLIST_PATCH`<br>YG `USER_WISHLIST_PATCH` (added) | P3 (7) |
| `/api/users/@me/wishlists/:id/items/:id` | `DELETE`/`POST` | GC GIST YG | GC `app\src\ui\shop\data.rs:1169`: `/users/@me/wishlists/{wishlist}/items/{sku}` [POST/DELETE]; json! body, body<br>GIST `USER_WISHLIST_ITEM`<br>YG `USER_WISHLIST_ITEM` (added) | P1 (11) |

## guilds (47)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/guilds/:id/avatars/:id.:id` | unknown | DM GIST | DM `GUILD_RESOURCE_CHANNELS_ICON` (?)<br>DM `GUILD_NEW_MEMBER_ACTIONS_ICON` (?)<br>GIST `GUILD_RESOURCE_CHANNELS_ICON`<br>GIST `GUILD_NEW_MEMBER_ACTIONS_ICON` | P2 (8) |
| `/api/guilds/:id/banners/:id.:id` | unknown | DM GIST YG | DM `GUILD_BANNER` (?)<br>GIST `GUILD_BANNER`<br>YG `GUILD_BANNER` (added) | P2 (9) |
| `/api/guilds/:id/bulk/kick` | unknown | YG | YG `ENDPOINT_GUILDS_BULK_KICK` (added)<br>YG `BULK_GUILD_KICK` (added) | P3 (6) |
| `/api/guilds/:id/bulk/timeout` | unknown | YG | YG `ENDPOINT_GUILDS_BULK_TIMEOUT` (added)<br>YG `BULK_GUILD_TIMEOUT` (added) | P3 (6) |
| `/api/guilds/:id/creator-monetization/accept-new-terms` | unknown | DM GIST YG | DM `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS` (?)<br>GIST `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS`<br>YG `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS` (added) | P2 (9) |
| `/api/guilds/:id/creator-monetization/accept-new-terms-demonetized` | `POST` | DM GIST YG | DM `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS_DEMONETIZED` (POST)<br>GIST `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS_DEMONETIZED`<br>YG `CREATOR_MONETIZATION_ACCEPT_NEW_TERMS_DEMONETIZED` (added) | P2 (10) |
| `/api/guilds/:id/creator-monetization/accept-terms` | `POST` | GC DM GIST YG | GC `app\src\ui\server_monetization.rs:1579`: `/guilds/{gid}/creator-monetization/accept-terms`; body<br>DM `CREATOR_MONETIZATION_ACCEPT_TERMS_V2` (POST)<br>GIST `CREATOR_MONETIZATION_ACCEPT_TERMS_V2`<br>YG `CREATOR_MONETIZATION_ACCEPT_TERMS_V2` (added) | P1 (13) |
| `/api/guilds/:id/creator-monetization/enable-requests` | `POST` | GC DM GIST YG | GC `app\src\ui\server_monetization.rs:1665`: `/guilds/{gid}/creator-monetization/enable-requests`; body<br>DM `CREATOR_MONETIZATION_ENABLE_REQUESTS` (POST)<br>GIST `CREATOR_MONETIZATION_ENABLE_REQUESTS`<br>YG `CREATOR_MONETIZATION_ENABLE_REQUESTS` (added) | P1 (13) |
| `/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms` | `POST` | DM GIST YG | DM `CREATOR_MONETIZATION_ACCEPT_TERMS` (POST)<br>GIST `CREATOR_MONETIZATION_ACCEPT_TERMS`<br>YG `CREATOR_MONETIZATION_ACCEPT_TERMS` (added) | P2 (10) |
| `/api/guilds/:id/creator-monetization/marketing/onboarding` | `GET` | DM GIST YG | DM `CREATOR_MONETIZATION_MARKETING_ONBOARDING` (GET)<br>GIST `CREATOR_MONETIZATION_MARKETING_ONBOARDING`<br>YG `CREATOR_MONETIZATION_MARKETING_ONBOARDING` (added) | P2 (10) |
| `/api/guilds/:id/creator-monetization/ownership-transfer/onboarding` | `POST` | GC DM GIST YG | GC `app\src\ui\server_monetization.rs:930`: `/guilds/{guild_id}/creator-monetization/ownership-transfer/onboarding`; json! body, body, query params<br>DM `CREATOR_MONETIZATION_OWNERSHIP_TRANSFER_ONBOARD` (POST)<br>GIST `CREATOR_MONETIZATION_OWNERSHIP_TRANSFER_ONBOARD`<br>YG `CREATOR_MONETIZATION_OWNERSHIP_TRANSFER_ONBOARD` (added) | P1 (13) |
| `/api/guilds/:id/creator-monetization/remove-monetization` | `POST` | DM GIST YG | DM `CREATOR_MONETIZATION_REMOVE_MONETIZATION` (POST)<br>GIST `CREATOR_MONETIZATION_REMOVE_MONETIZATION`<br>YG `CREATOR_MONETIZATION_REMOVE_MONETIZATION` (added) | P2 (10) |
| `/api/guilds/:id/creator-monetization/requirements` | `GET` | DM GIST YG | DM `CREATOR_MONETIZATION_ELIGIBILITY` (GET)<br>GIST `CREATOR_MONETIZATION_ELIGIBILITY`<br>YG `CREATOR_MONETIZATION_ELIGIBILITY` (added) | P2 (10) |
| `/api/guilds/:id/creator-monetization/restrictions` | `GET` | DM GIST YG | DM `CREATOR_MONETIZATION_RESTRICTIONS` (GET)<br>GIST `CREATOR_MONETIZATION_RESTRICTIONS`<br>YG `CREATOR_MONETIZATION_RESTRICTIONS` (added) | P2 (10) |
| `/api/guilds/:id/directory-entries/broadcast` | `GET` | DM GIST YG | DM `DIRECTORY_ENTRIES_BROADCAST_INFO` (GET)<br>GIST `DIRECTORY_ENTRIES_BROADCAST_INFO`<br>YG `DIRECTORY_ENTRIES_BROADCAST_INFO` (added) | P2 (10) |
| `/api/guilds/:id/discovery-splashes/:id.jpg` | unknown | DM GIST | DM `GUILD_DISCOVERY_SPLASH` (?)<br>GIST `GUILD_DISCOVERY_SPLASH` | P2 (8) |
| `/api/guilds/:id/entitlements/:id` | unknown | GIST YG | GIST `GUILD_POWERUP_UPDATE`<br>YG `GUILD_POWERUP_UPDATE` (added) | P3 (7) |
| `/api/guilds/:id/game-servers/:id/wake` | unknown | GIST YG | GIST `GAME_SERVER_WAKE`<br>YG `GAME_SERVER_WAKE` (added) | P3 (7) |
| `/api/guilds/:id/home-headers/:id.jpg` | unknown | DM GIST | DM `GUILD_HOME_HEADER` (?)<br>GIST `GUILD_HOME_HEADER` | P2 (8) |
| `/api/guilds/:id/icons/:id.:id` | unknown | DM GIST | DM `GUILD_ICON` (?)<br>GIST `GUILD_ICON` | P2 (8) |
| `/api/guilds/:id/integrations/:id/sync` | `POST` | DM GIST YG | DM `GUILD_INTEGRATION_SYNC` (POST)<br>GIST `GUILD_INTEGRATION_SYNC`<br>YG `GUILD_INTEGRATION_SYNC` (added) | P2 (10) |
| `/api/guilds/:id/intelligence/search` | unknown | GIST YG | GIST `SMART_SEARCH`<br>YG `INTELLIGENCE_LAYER_SEARCH` (deleted)<br>YG `SMART_SEARCH` (added)<br>YG `INTELLIGENCE_LAYER_SEARCH` (modified)<br>YG `ENDPOINT_GUILDS_INTELLIGENCE_SEARCH` (added) | P3 (7) |
| `/api/guilds/:id/intelligence/search/suggestions` | unknown | GIST YG | GIST `SUGGESTED_SEARCHES`<br>YG `SUGGESTED_SEARCHES` (added)<br>YG `ENDPOINT_GUILDS_INTELLIGENCE_SEARCH_SUGGESTIONS` (added) | P3 (7) |
| `/api/guilds/:id/messages/official` | unknown | GIST YG | GIST `GUILD_OFFICIAL_MESSAGES`<br>YG `GUILD_OFFICIAL_MESSAGES` (added)<br>YG `ENDPOINT_GUILDS_MESSAGES_OFFICIAL` (added) | P3 (7) |
| `/api/guilds/:id/onboarding-prompts/:id` | `DELETE` | DM GIST YG | DM `GUILD_ONBOARDING_PROMPT` (DELETE)<br>GIST `GUILD_ONBOARDING_PROMPT`<br>YG `GUILD_ONBOARDING_PROMPT` (added) | P2 (10) |
| `/api/guilds/:id/onboarding/allowed-applications` | unknown | GIST YG | GIST `GUILD_ONBOARDING_ALLOWED_APPLICATIONS`<br>YG `GUILD_ONBOARDING_ALLOWED_APPLICATIONS` (added) | P3 (7) |
| `/api/guilds/:id/premium/subscriptions/:id` | `DELETE` | DM GIST YG | DM `APPLIED_GUILD_BOOST` (DELETE)<br>GIST `APPLIED_GUILD_BOOST`<br>YG `APPLIED_GUILD_BOOST` (added) | P2 (10) |
| `/api/guilds/:id/products/attachments` | `POST` | DM GIST YG | DM `GUILD_PRODUCT_CREATE_ATTACHMENT_UPLOAD` (POST)<br>GIST `GUILD_PRODUCT_CREATE_ATTACHMENT_UPLOAD`<br>YG `GUILD_PRODUCT_CREATE_ATTACHMENT_UPLOAD` (added) | P2 (10) |
| `/api/guilds/:id/products/listings/:id` | `DELETE`/`GET`/`PATCH` | DM | DM `GUILD_PRODUCT_LISTINGS` (DELETE/GET/PATCH) | P2 (8) |
| `/api/guilds/:id/products/listings/:id/attachments/:id/download` | `POST` | GC DM GIST YG | GC `app\src\ui\server_shop.rs:2289`: `/guilds/{gid}/products/listings/{pid}/attachments/{aid}/download`; body<br>DM `GUILD_PRODUCT_ATTACHMENT_DOWNLOAD` (POST)<br>GIST `GUILD_PRODUCT_ATTACHMENT_DOWNLOAD`<br>YG `GUILD_PRODUCT_ATTACHMENT_DOWNLOAD` (added) | P1 (13) |
| `/api/guilds/:id/role-subscriptions/group-listings/:id` | `DELETE`/`GET`/`PATCH` | DM | DM `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTINGS` (DELETE/GET/PATCH) | P2 (8) |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id` | `DELETE`/`PATCH` | DM | DM `GUILD_ROLE_SUBSCRIPTION_LISTINGS` (DELETE/PATCH) | P2 (8) |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive` | `POST` | DM GIST YG | DM `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTING_ARCHIVE` (POST)<br>GIST `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTING_ARCHIVE`<br>YG `GUILD_ROLE_SUBSCRIPTION_GROUP_LISTING_ARCHIVE` (added) | P2 (10) |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial` | `PATCH` | DM GIST YG | DM `GUILD_ROLE_SUBSCRIPTION_LISTING_TRIAL` (PATCH)<br>GIST `GUILD_ROLE_SUBSCRIPTION_LISTING_TRIAL`<br>YG `GUILD_ROLE_SUBSCRIPTION_LISTING_TRIAL` (added) | P2 (10) |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility` | `GET` | DM GIST YG | DM `GUILD_ROLE_SUBSCRIPTION_TRIAL_ELIGIBILITY` (GET)<br>GIST `GUILD_ROLE_SUBSCRIPTION_TRIAL_ELIGIBILITY`<br>YG `GUILD_ROLE_SUBSCRIPTION_TRIAL_ELIGIBILITY` (added) | P2 (10) |
| `/api/guilds/:id/role-subscriptions/templates` | `GET` | DM GIST YG | DM `GUILD_ROLE_SUBSCRIPTION_LISTING_TEMPLATES` (GET)<br>GIST `GUILD_ROLE_SUBSCRIPTION_LISTING_TEMPLATES`<br>YG `GUILD_ROLE_SUBSCRIPTION_LISTING_TEMPLATES` (added) | P2 (10) |
| `/api/guilds/:id/roles/:id/connections/assign` | `POST` | DM GIST YG | DM `GUILD_ROLE_CONNECTIONS_ASSIGN` (POST)<br>GIST `GUILD_ROLE_CONNECTIONS_ASSIGN`<br>YG `GUILD_ROLE_CONNECTIONS_ASSIGN` (added) | P2 (10) |
| `/api/guilds/:id/roles/:id/connections/eligibility` | `GET` | GC DM GIST YG | GC `app\src\ui\role_connection_verify.rs:285`: `/guilds/{guild_id}/roles/{role_id}/connections/eligibility` [GET]; body<br>DM `GUILD_ROLE_CONNECTIONS_ELIGIBILITY` (GET)<br>GIST `GUILD_ROLE_CONNECTIONS_ELIGIBILITY`<br>YG `GUILD_ROLE_CONNECTIONS_ELIGIBILITY` (added) | P1 (13) |
| `/api/guilds/:id/roles/:id/connections/unassign` | `POST` | GC DM GIST YG | GC `app\src\ui\role_connection_verify.rs:31`: `/guilds/{guild_id}/roles/{role_id}/connections/unassign`; json! body, body<br>DM `GUILD_ROLE_CONNECTIONS_UNASSIGN` (POST)<br>GIST `GUILD_ROLE_CONNECTIONS_UNASSIGN`<br>YG `GUILD_ROLE_CONNECTIONS_UNASSIGN` (added) | P1 (13) |
| `/api/guilds/:id/rooms/:id/objects` | unknown | GIST YG | GIST `GUILD_ROOM_OBJECT_CREATE`<br>YG `GUILD_ROOM_OBJECT_CREATE` (added)<br>YG `ENDPOINT_GUILDS_ROOMS_OBJECTS` (added) | P3 (7) |
| `/api/guilds/:id/rooms/:id/objects/:id` | unknown | GIST YG | GIST `GUILD_ROOM_OBJECT_DELETE`<br>YG `GUILD_ROOM_OBJECT_DELETE` (added) | P3 (7) |
| `/api/guilds/:id/rooms/:id/objects/:id/update` | unknown | GIST YG | GIST `GUILD_ROOM_OBJECT_UPDATE`<br>YG `GUILD_ROOM_OBJECT_UPDATE` (added)<br>YG `ENDPOINT_GUILDS_ROOMS_OBJECTS_UPDATE` (added) | P3 (7) |
| `/api/guilds/:id/skus/:id` | `DELETE`/`POST` | GC DM GIST YG | GC `app\src\ui\boost_page.rs:535`: `/guilds/{guild_id}/skus/{sku_id}`; json! body, body<br>DM `GUILD_POWERUP_TOGGLE` (DELETE/POST)<br>GIST `GUILD_POWERUP_TOGGLE`<br>YG `GUILD_POWERUP_TOGGLE` (added) | P1 (13) |
| `/api/guilds/:id/splashes/:id.jpg` | unknown | DM GIST | DM `GUILD_SPLASH` (?)<br>GIST `GUILD_SPLASH` | P2 (8) |
| `/api/guilds/:id/users/:id/avatars/:id.:id` | unknown | DM GIST YG | DM `GUILD_MEMBER_AVATAR` (?)<br>GIST `GUILD_MEMBER_AVATAR`<br>YG `GUILD_MEMBER_AVATAR` (added) | P2 (9) |
| `/api/guilds/:id/users/:id/banners/:id.:id` | unknown | DM GIST | DM `GUILD_MEMBER_BANNER` (?)<br>GIST `GUILD_MEMBER_BANNER` | P2 (8) |
| `/api/guilds/:id/voice-hangout/recent-images` | unknown | GIST YG | GIST `GUILD_VOICE_HANGOUT_RECENT_IMAGES`<br>YG `GUILD_VOICE_HANGOUT_RECENT_IMAGES` (added) | P3 (7) |

## channels (26)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/channels/:id/add-safety-warning` | `POST` | DM GIST YG | DM `ADD_SAFETY_WARNING` (POST)<br>GIST `ADD_SAFETY_WARNING`<br>YG `CHANNEL` (added)<br>YG `ADD_SAFETY_WARNING` (added) | P2 (10) |
| `/api/channels/:id/application-commands/search` | `GET` | DM GIST YG | DM `APPLICATION_COMMANDS_SEARCH` (GET)<br>GIST `APPLICATION_COMMANDS_SEARCH`<br>YG `MESSAGE` (added)<br>YG `APPLICATION_COMMANDS_SEARCH` (added) | P2 (10) |
| `/api/channels/:id/clips-remote-trigger` | unknown | GIST YG | GIST `SEND_CLIPS_REMOTE_TRIGGER`<br>YG `CHANNEL` (added)<br>YG `SEND_CLIPS_REMOTE_TRIGGER` (added) | P3 (7) |
| `/api/channels/:id/conversations` | unknown | GIST YG | GIST `CHANNEL_CONVERSATIONS`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_CONVERSATIONS` (added) | P3 (7) |
| `/api/channels/:id/conversations/:id` | unknown | GIST YG | GIST `CHANNEL_CONVERSATION`<br>GIST `SUBMIT_MODERATOR_MESSAGE_REPORT`<br>YG `CHANNEL_CONVERSATION` (added)<br>YG `CHANNEL_CONVERSATION` (deleted)<br>YG `MESSAGE` (added)<br>YG `CHANNEL_CONVERSATION` (added)<br>YG `SUBMIT_MODERATOR_MESSAGE_REPORT` (added) | P3 (7) |
| `/api/channels/:id/conversations/:id/messages` | unknown | GIST YG | GIST `CHANNEL_CONVERSATION_MESSAGES`<br>YG `ENDPOINT_CHANNELS_CONVERSATIONS_MESSAGES` (added)<br>YG `CHANNEL_CONVERSATION_MESSAGES` (added) | P3 (7) |
| `/api/channels/:id/convert` | unknown | DM GIST YG | DM `CHANNEL_CONVERT` (?)<br>GIST `CHANNEL_CONVERT`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_CONVERT` (added) | P2 (9) |
| `/api/channels/:id/custom-call-sounds` | `POST` | DM GIST YG | DM `CUSTOM_CALL_SOUNDS` (POST)<br>GIST `CUSTOM_CALL_SOUNDS`<br>YG `CHANNEL` (added)<br>YG `CUSTOM_CALL_SOUNDS` (added) | P2 (10) |
| `/api/channels/:id/directory-entries/counts` | `GET` | DM GIST YG | DM `DIRECTORY_CHANNEL_CATEGORY_COUNTS` (GET)<br>GIST `DIRECTORY_CHANNEL_CATEGORY_COUNTS`<br>YG `MESSAGE` (added)<br>YG `DIRECTORY_CHANNEL_CATEGORY_COUNTS` (added) | P2 (10) |
| `/api/channels/:id/directory-entries/list` | `GET` | DM GIST YG | DM `DIRECTORY_CHANNEL_LIST_BY_ID` (GET)<br>GIST `DIRECTORY_CHANNEL_LIST_BY_ID`<br>YG `MESSAGE` (added)<br>YG `DIRECTORY_CHANNEL_LIST_BY_ID` (added) | P2 (10) |
| `/api/channels/:id/directory-entries/search` | `GET` | DM GIST YG | DM `DIRECTORY_ENTRIES_SEARCH` (GET)<br>GIST `DIRECTORY_ENTRIES_SEARCH`<br>YG `MESSAGE` (added)<br>YG `DIRECTORY_ENTRIES_SEARCH` (added) | P2 (10) |
| `/api/channels/:id/directory-entry/:id` | `DELETE`/`GET`/`PATCH`/`POST` | DM GIST YG | DM `DIRECTORY_CHANNEL_ENTRY` (DELETE/GET/PATCH/POST)<br>GIST `SUBMIT_MODERATOR_MESSAGE_REPORT`<br>GIST `DIRECTORY_CHANNEL_ENTRY`<br>YG `MESSAGE` (added)<br>YG `SUBMIT_MODERATOR_MESSAGE_REPORT` (added)<br>YG `DIRECTORY_CHANNEL_ENTRY` (added) | P2 (10) |
| `/api/channels/:id/follower-message-stats` | `GET` | DM GIST YG | DM `CHANNEL_FOLLOWER_MESSAGE_STATS` (GET)<br>GIST `CHANNEL_FOLLOWER_MESSAGE_STATS`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_FOLLOWER_MESSAGE_STATS` (added) | P2 (10) |
| `/api/channels/:id/icons/:id.jpg` | unknown | DM GIST YG | DM `CHANNEL_ICON` (?)<br>GIST `CHANNEL_ICON`<br>YG `MESSAGE` (added) | P2 (9) |
| `/api/channels/:id/integrations/:id` | `DELETE` | DM GIST YG | DM `CHANNEL_INTEGRATION` (DELETE)<br>GIST `CHANNEL_INTEGRATION`<br>GIST `SUBMIT_MODERATOR_MESSAGE_REPORT`<br>YG `MESSAGE` (added)<br>YG `CHANNEL_INTEGRATION` (added)<br>YG `SUBMIT_MODERATOR_MESSAGE_REPORT` (added) | P2 (10) |
| `/api/channels/:id/linked-lobby` | `DELETE` | GC DM GIST YG | GC `app\src\ui\channel_link.rs:58`: `/channels/{channel_id}/linked-lobby`; body<br>DM `CHANNEL_LINKED_LOBBY` (DELETE)<br>GIST `CHANNEL_LINKED_LOBBY`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_LINKED_LOBBY` (added) | P1 (13) |
| `/api/channels/:id/media-post-preview` | `GET` | DM GIST YG | DM `MEDIA_POST_RESHARE_GET_PREVIEW` (GET)<br>GIST `MEDIA_POST_RESHARE_GET_PREVIEW`<br>YG `CHANNEL` (added)<br>YG `MEDIA_POST_RESHARE_GET_PREVIEW` (added) | P2 (10) |
| `/api/channels/:id/safety-warning/report-false-positive` | `POST` | GC DM GIST YG | GC `app\src\ui\safety_tools.rs:947`: `/channels/{channel_id}/safety-warning/report-false-positive`; body<br>DM `SAFETY_WARNING_FALSE_POSITIVE` (POST)<br>GIST `SAFETY_WARNING_FALSE_POSITIVE`<br>YG `MESSAGE` (added)<br>YG `SAFETY_WARNING_FALSE_POSITIVE` (added) | P1 (13) |
| `/api/channels/:id/safety-warnings` | `DELETE` | DM GIST YG | DM `DELETE_SAFETY_WARNINGS` (DELETE)<br>GIST `DELETE_SAFETY_WARNINGS`<br>YG `CHANNEL` (added)<br>YG `DELETE_SAFETY_WARNINGS` (added) | P2 (10) |
| `/api/channels/:id/safety-warnings/ack` | `POST` | DM GIST YG | DM `CHANNEL_SAFETY_WARNINGS_ACK` (POST)<br>GIST `CHANNEL_SAFETY_WARNINGS_ACK`<br>YG `MESSAGE` (added)<br>YG `CHANNEL_SAFETY_WARNINGS_ACK` (added) | P2 (10) |
| `/api/channels/:id/send-soundboard-echo` | unknown | GIST YG | GIST `SEND_SOUNDBOARD_ECHO`<br>YG `SEND_SOUNDBOARD_ECHO` (added)<br>YG `ENDPOINT_CHANNELS_SEND_SOUNDBOARD_ECHO` (added)<br>YG `CHANNEL` (added) | P3 (7) |
| `/api/channels/:id/store-listing` | `GET` | DM GIST YG | DM `CHANNEL_STORE_LISTING` (GET)<br>GIST `CHANNEL_STORE_LISTING`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_STORE_LISTING` (added) | P2 (10) |
| `/api/channels/:id/store-listing/entitlement-grant` | `POST` | DM GIST YG | DM `CHANNEL_ENTITLEMENT_GRANT` (POST)<br>GIST `CHANNEL_ENTITLEMENT_GRANT`<br>YG `MESSAGE` (added)<br>YG `CHANNEL_ENTITLEMENT_GRANT` (added) | P2 (10) |
| `/api/channels/:id/store-listings/:id` | `GET` | DM GIST YG | DM `CHANNEL_STORE_LISTING_SKU` (GET)<br>GIST `CHANNEL_STORE_LISTING_SKU`<br>GIST `SUBMIT_MODERATOR_MESSAGE_REPORT`<br>YG `MESSAGE` (added)<br>YG `CHANNEL_STORE_LISTING_SKU` (added)<br>YG `SUBMIT_MODERATOR_MESSAGE_REPORT` (added) | P2 (10) |
| `/api/channels/:id/voice-hangout` | unknown | GIST YG | GIST `CHANNEL_VOICE_HANGOUT`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_VOICE_HANGOUT` (added) | P3 (7) |
| `/api/channels/:id/voice-history` | unknown | GIST YG | GIST `CHANNEL_VOICE_HISTORY`<br>YG `CHANNEL` (added)<br>YG `CHANNEL_VOICE_HISTORY` (added) | P3 (7) |

## activities (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/activities` | `POST` | GC DM GIST | GC `crates\dc-state\src\coded_links.rs:1038`: `/activities/`; query params<br>DM `ACTIVITIES` (POST)<br>GIST `ACTIVITIES` | P3 (7) |
| `/api/activities/statistics/applications/:id` | `GET` | DM GIST YG | DM `APPLICATION_ACTIVITY_STATISTICS` (GET)<br>GIST `APPLICATION_ACTIVITY_STATISTICS`<br>YG `APPLICATION_ACTIVITY_STATISTICS` (added) | P3 (5) |
| `/api/activities/trace-grant` | unknown | YG | YG `ENDPOINT_ACTIVITIES_TRACE_GRANT` (added)<br>YG `ACTIVITY_TRACE_GRANT` (added)<br>YG `ACTIVITY_DETAILS` (added) | P4 (1) |

## ads (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/ads/creatives/:id/preview/delivery-state` | unknown | GIST | GIST `ADS_CREATIVES_PREVIEW_DELIVERY_STATE` | P4 (1) |
| `/api/ads/creatives/preview/delivery-state` | unknown | GIST | GIST `ADS_CREATIVES_PREVIEW_DELIVERY_STATE_LOOKBACK` | P4 (1) |
| `/api/ads/ios-attributions/sign-payload` | unknown | GIST | GIST `ADS_IOS_ATTRIBUTION_SIGN_PAYLOAD` | P4 (1) |

## age-verification (14)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/age-verification/google-wallet/request` | unknown | GIST | GIST `GOOGLE_WALLET_REQUEST` | P4 (1) |
| `/api/age-verification/google-wallet/suspended/request` | unknown | GIST YG | GIST `GOOGLE_WALLET_REQUEST_SUSPENDED_USER`<br>YG `GOOGLE_WALLET_REQUEST_SUSPENDED_USER` (added)<br>YG `ENDPOINT_AGE_VERIFICATION_GOOGLE_WALLET_SUSPENDED_REQUEST` (added) | P4 (2) |
| `/api/age-verification/google-wallet/suspended/verify` | unknown | GIST YG | GIST `GOOGLE_WALLET_VERIFY_SUSPENDED_USER`<br>YG `GOOGLE_WALLET_VERIFY_SUSPENDED_USER` (added)<br>YG `ENDPOINT_AGE_VERIFICATION_GOOGLE_WALLET_SUSPENDED_VERIFY` (added) | P4 (2) |
| `/api/age-verification/google-wallet/verify` | unknown | GIST | GIST `GOOGLE_WALLET_VERIFY` | P4 (1) |
| `/api/age-verification/incode/interview` | unknown | GC GIST YG | GC `app\src\ui\age_verification_modal.rs:65`: `/age-verification/incode/interview`; json! body, body<br>GC `app\src\ui\age_verification_modal.rs:1565`: `/age-verification/incode/interview`; json! body, body<br>GIST `REGISTER_INCODE_INTERVIEW`<br>YG `REGISTER_INCODE_INTERVIEW` (added)<br>YG `ENDPOINT_AGE_VERIFICATION_INCODE_INTERVIEW` (added) | P3 (5) |
| `/api/age-verification/incode/session` | unknown | GC GIST YG | GC `app\src\ui\age_verification_modal.rs:75`: `/age-verification/incode/session`; json! body, body<br>GC `app\src\ui\age_verification_modal.rs:1570`: `/age-verification/incode/session`; json! body, body<br>GIST `CREATE_INCODE_SESSION`<br>YG `ENDPOINT_AGE_VERIFICATION_INCODE_SESSION` (added)<br>YG `CREATE_INCODE_SESSION` (added) | P3 (5) |
| `/api/age-verification/manual-review` | unknown | GIST YG | GIST `AGE_VERIFICATION_MANUAL_REVIEW`<br>YG `ENDPOINT_AGE_VERIFICATION_MANUAL_REVIEW` (added)<br>YG `AGE_VERIFICATION_MANUAL_REVIEW` (added) | P4 (2) |
| `/api/age-verification/methods` | unknown | GC GIST | GC `app\src\ui\suspended_safety_hub.rs:194`: `/age-verification/methods`; json! body, body<br>GC `app\src\ui\suspended_safety_hub.rs:1463`: `/age-verification/methods`; json! body, body<br>GIST `AGE_VERIFICATION_METHODS` | P4 (4) |
| `/api/age-verification/methods/v2` | unknown | GIST YG | GIST `AGE_VERIFICATION_METHODS_V2`<br>YG `ENDPOINT_AGE_VERIFICATION_METHODS_V2` (added)<br>YG `AGE_VERIFICATION_METHODS_V2` (added) | P4 (2) |
| `/api/age-verification/suspended/manual-review` | unknown | GIST YG | GIST `AGE_VERIFICATION_SUSPENDED_MANUAL_REVIEW`<br>YG `ENDPOINT_AGE_VERIFICATION_SUSPENDED_MANUAL_REVIEW` (added)<br>YG `AGE_VERIFICATION_SUSPENDED_MANUAL_REVIEW` (added) | P4 (2) |
| `/api/age-verification/suspended/methods` | unknown | GC GIST | GC `app\src\ui\suspended_safety_hub.rs:187`: `/age-verification/suspended/methods`; json! body, body<br>GC `app\src\ui\suspended_safety_hub.rs:1467`: `/age-verification/suspended/methods`; json! body, body<br>GIST `SAFETY_HUB_GET_SUSPENDED_AGE_VERIFICATION_METHODS` | P4 (4) |
| `/api/age-verification/suspended/methods/v2` | unknown | GC GIST YG | GC `app\src\ui\suspended_safety_hub.rs:507`: `/age-verification/suspended/methods/v2`; json! body, body<br>GIST `AGE_VERIFICATION_SUSPENDED_METHODS_V2`<br>YG `ENDPOINT_AGE_VERIFICATION_SUSPENDED_METHODS_V2` (added)<br>YG `AGE_VERIFICATION_SUSPENDED_METHODS_V2` (added) | P3 (5) |
| `/api/age-verification/verify` | `POST` | GC DM GIST | GC `app\src\ui\age_verification_modal.rs:52`: `/age-verification/verify`; json! body, body<br>GC `app\src\ui\age_verification_modal.rs:162`: `/age-verification/verify`; json! body, body<br>GC `app\src\ui\age_verification_modal.rs:1521`: `/age-verification/verify`; json! body, body<br>GC `app\src\ui\age_verification_modal.rs:1560`: `/age-verification/verify`; json! body, body<br>GC `app\src\ui\suspended_safety_hub.rs:221`: `/age-verification/verify`; json! body, body<br>DM `VERIFY_AGE` (POST)<br>GIST `VERIFY_AGE` | P3 (7) |
| `/api/age-verification/verify/v2` | unknown | GIST YG | GIST `VERIFY_AGE_V2`<br>YG `VERIFY_AGE_V2` (added)<br>YG `ENDPOINT_AGE_VERIFICATION_VERIFY_V2` (added) | P4 (2) |

## ai (5)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/ai/fix-grammar` | unknown | GC GIST | GC `app\src\ui\composer_ai.rs:161`: `/ai/fix-grammar`; json! body, body<br>GIST `AI_FIX_GRAMMAR` | P4 (4) |
| `/api/ai/summarize-thread/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `AI_SUMMARIZE_THREAD` | P4 (3) |
| `/api/ai/text-transform` | unknown | GC GIST | GC `app\src\ui\composer_ai.rs:194`: `/ai/text-transform`; json! body, body<br>GIST `AI_TEXT_TRANSFORM` | P4 (4) |
| `/api/ai/title` | unknown | GIST | GIST `AI_TITLE` | P4 (1) |
| `/api/ai/translate` | unknown | GC GIST | GC `app\src\ui\composer_ai.rs:181`: `/ai/translate`; json! body, body<br>GIST `AI_TRANSLATE` | P4 (4) |

## apex (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/apex/experiments/metadata` | unknown | GIST | GIST `APEX_EXPERIMENTS_METADATA` | P4 (1) |

## application-directory (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/application-directory/applications/:id/embed` | `GET` | DM GIST | DM `APPLICATION_DIRECTORY_EMBED_APPLICATION` (GET)<br>GIST `APPLICATION_DIRECTORY_EMBED_APPLICATION` | P4 (4) |
| `/api/application-directory/collection-items/:id/:id.:id` | unknown | DM GIST | DM `APPLICATION_DIRECTORY_COLLECTION_ITEM_IMAGE` (?)<br>GIST `APPLICATION_DIRECTORY_COLLECTION_ITEM_IMAGE` | P4 (3) |

## applications (16)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/applications/:id/app-assets/:id.:id` | unknown | DM GIST YG | DM `APPLICATION_ASSET` (?)<br>GIST `APPLICATION_ASSET`<br>YG `APPLICATION_ASSET` (added) | P4 (4) |
| `/api/applications/:id/app-icons/:id.png` | unknown | DM GIST | DM `APPLICATION_ICON` (?)<br>GIST `APPLICATION_ICON` | P4 (3) |
| `/api/applications/:id/branches` | `GET`/`POST` | DM GIST YG | DM `OWNED_APPLICATION_BRANCHES` (GET/POST)<br>DM `APPLICATION_BRANCH_LIST` (GET/POST)<br>GIST `OWNED_APPLICATION_BRANCHES`<br>GIST `APPLICATION_BRANCH_LIST`<br>YG `OWNED_APPLICATION_BRANCHES` (added)<br>YG `APPLICATION_BRANCH_LIST` (added) | P3 (5) |
| `/api/applications/:id/branches/:id/builds/:id/size` | `POST` | DM GIST YG | DM `APPLICATION_BUILD_SIZE` (POST)<br>GIST `APPLICATION_BUILD_SIZE`<br>YG `APPLICATION_BUILD_SIZE` (added) | P3 (5) |
| `/api/applications/:id/branches/:id/builds/live` | `GET` | DM GIST YG | DM `APPLICATION_LIVE_BUILD` (GET)<br>GIST `APPLICATION_LIVE_BUILD`<br>YG `APPLICATION_LIVE_BUILD` (added) | P3 (5) |
| `/api/applications/:id/branches/:id/storage` | unknown | DM GIST YG | DM `APPLICATION_STORAGE` (?)<br>GIST `APPLICATION_STORAGE`<br>YG `APPLICATION_STORAGE` (added) | P4 (4) |
| `/api/applications/:id/managed-links/:id` | `DELETE`/`GET`/`PATCH` | DM GIST YG | DM `APPLICATION_MANAGED_ACTIVITY_LINK` (DELETE/GET/PATCH)<br>GIST `APPLICATION_MANAGED_ACTIVITY_LINK`<br>YG `APPLICATION_MANAGED_ACTIVITY_LINK` (added) | P3 (5) |
| `/api/applications/:id/payment-payout-groups` | `GET` | DM GIST YG | DM `PAYMENT_PAYOUT_GROUPS` (GET)<br>GIST `PAYMENT_PAYOUT_GROUPS`<br>YG `PAYMENT_PAYOUT_GROUPS` (added) | P3 (5) |
| `/api/applications/:id/quick-links/:id` | unknown | GIST YG | GIST `APPLICATION_QUICK_ACTIVITY_LINK`<br>YG `APPLICATION_QUICK_ACTIVITY_LINK` (added) | P4 (2) |
| `/api/applications/:id/store-layout` | `GET`/`POST` | GC DM GIST YG | GC `app\src\ui\app_storefront.rs:504`: `/applications/{app}/store-layout`; query params<br>DM `STORE_LAYOUT` (GET/POST)<br>GIST `STORE_LAYOUT`<br>YG `STORE_LAYOUT` (added) | P2 (8) |
| `/api/applications/:id/subscription-group-listings/:id` | `DELETE`/`GET` | DM GIST YG | DM `APPLICATION_SUBSCRIPTION_GROUP_LISTING` (DELETE/GET)<br>GIST `APPLICATION_SUBSCRIPTION_GROUP_LISTING`<br>YG `APPLICATION_SUBSCRIPTION_GROUP_LISTING` (added) | P3 (5) |
| `/api/applications/:id/transfer` | `POST` | DM GIST YG | DM `APPLICATION_OWNER_TRANSFER` (POST)<br>GIST `APPLICATION_OWNER_TRANSFER`<br>YG `APPLICATION_OWNER_TRANSFER` (added) | P3 (5) |
| `/api/applications/:id/trusted-links/check` | unknown | GIST YG | GIST `ACTIVITIES_TRUSTED_LINKS`<br>YG `ACTIVITIES_TRUSTED_LINKS` (added) | P4 (2) |
| `/api/applications/non-games/detectable` | unknown | GIST | GIST `NON_GAMES_DETECTABLE` | P4 (1) |
| `/api/applications/storefront/interactions/premium-button/:id` | `GET` | GC DM GIST YG | GC `app\src\ui\app_storefront.rs:457`: `/applications/storefront/interactions/premium-button/{sku}` [GET]; query params<br>DM `STOREFRONT_PREMIUM_BUTTON` (GET)<br>GIST `STOREFRONT_PREMIUM_BUTTON`<br>YG `STOREFRONT_PREMIUM_BUTTON` (added) | P2 (8) |
| `/api/applications/trending/global` | unknown | DM GIST | DM `APPLICATIONS_TRENDING` (?)<br>GIST `APPLICATIONS_TRENDING` | P4 (3) |

## applications-with-assets (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/applications-with-assets` | `GET` | DM GIST | DM `APPLICATIONS_WITH_ASSETS` (GET)<br>GIST `APPLICATIONS_WITH_ASSETS` | P4 (4) |

## auth (6)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/auth/authorize-ip` | `POST` | DM GIST | DM `AUTHORIZE_IP` (POST)<br>GIST `AUTHORIZE_IP` | P4 (4) |
| `/api/auth/login/generated-user/:id` | unknown | GIST YG | GIST `LOGIN_GENERATED_USER`<br>YG `LOGIN_GENERATED_USER` (added) | P4 (2) |
| `/api/auth/one-time-login` | unknown | GIST | GIST `ONE_TIME_LOGIN` | P4 (1) |
| `/api/auth/register/phone` | `POST` | DM GIST | DM `REGISTER_PHONE` (POST)<br>GIST `REGISTER_PHONE` | P4 (4) |
| `/api/auth/revert` | `POST` | DM GIST | DM `ACCOUNT_REVERT` (POST)<br>GIST `ACCOUNT_REVERT` | P4 (4) |
| `/api/auth/sessions/debug/notifications` | `POST` | DM GIST | DM `AUTH_SESSION_NOTIFICATIONS_DEBUG` (POST)<br>GIST `AUTH_SESSION_NOTIFICATIONS_DEBUG` | P4 (4) |

## avatar-decoration-presets (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/avatar-decoration-presets/:id.:id` | unknown | DM GIST | DM `AVATAR_DECORATION_PRESETS` (?)<br>GIST `AVATAR_DECORATION_PRESETS` | P4 (3) |

## avatars (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/avatars/:id/archived/:id/:id.:id` | unknown | DM GIST | DM `ARCHIVED_AVATAR` (?)<br>GIST `ARCHIVED_AVATAR` | P4 (3) |

## badge-icons (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/badge-icons/:id.png` | unknown | DM GIST | DM `BADGE_ICON` (?)<br>GIST `BADGE_ICON` | P4 (3) |

## billing (24)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/billing/apple/acom-subscriptions/migrate` | unknown | GIST | GIST `BILLING_ACOM_SUBSCRIPTION_MIGRATION` | P4 (1) |
| `/api/billing/apple/apply-receipt` | `POST` | DM GIST | DM `BILLING_APPLY_APPLE_RECEIPT` (POST)<br>GIST `BILLING_APPLY_APPLE_RECEIPT` | P4 (4) |
| `/api/billing/apple/jwt-token` | `POST` | DM GIST | DM `BILLING_CREATE_APPLE_IAP_JWT_TOKEN` (POST)<br>GIST `BILLING_CREATE_APPLE_IAP_JWT_TOKEN` | P4 (4) |
| `/api/billing/apple/subscriptions/:id` | unknown | DM GIST YG | DM `BILLING_APPLE_SUBSCRIPTION` (?)<br>GIST `BILLING_APPLE_SUBSCRIPTION`<br>YG `BILLING_APPLE_SUBSCRIPTION` (added) | P4 (4) |
| `/api/billing/gift-card/redeem` | unknown | GC GIST | GC `app\src\ui\nitro_purchase.rs:4575`: `/billing/gift-card/redeem`; json! body, body<br>GC `crates\dc-http\src\lib.rs:3282`: `/billing/gift-card/redeem`; json! body, body<br>GIST `BILLING_GIFT_CARD_REDEEM` | P4 (4) |
| `/api/billing/gift-card/view` | unknown | GIST | GIST `BILLING_GIFT_CARD_VIEW` | P4 (1) |
| `/api/billing/orders` | unknown | GC GIST | GC `app\src\ui\shop\checkout_review.rs:287`: `/billing/orders`; json! body, body<br>GC `app\src\ui\shop\checkout_review.rs:1818`: `/billing/orders`; json! body, body<br>GC `app\src\ui\shop\data.rs:1218`: `/billing/orders`; json! body, body<br>GC `app\src\ui\shop\data.rs:2451`: `/billing/orders`; json! body, body<br>GIST `ORDER_CREATE`<br>GIST `ORDER_LIST` | P4 (4) |
| `/api/billing/orders/:id` | unknown | GC DM GIST YG | GC `app\src\ui\shop\checkout_review.rs:165`: `/billing/orders/{order_id}`; json! body, body<br>GC `app\src\ui\shop\data.rs:1241`: `/billing/orders/{order}`; json! body, body<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `ORDER_GET`<br>GIST `ORDER_UPDATE`<br>YG `ORDER_GET` (added)<br>YG `ORDER_UPDATE` (added) | P3 (7) |
| `/api/billing/orders/:id/cancel-signing` | unknown | GIST YG | GIST `ORDER_CANCEL_SIGNING`<br>YG `ORDER_CANCEL_SIGNING` (added)<br>YG `ENDPOINT_BILLING_ORDERS_CANCEL_SIGNING` (added) | P4 (2) |
| `/api/billing/orders/:id/discard` | unknown | GIST YG | GIST `ORDER_DISCARD`<br>YG `ORDER_DISCARD` (added) | P4 (2) |
| `/api/billing/orders/:id/entitlements` | unknown | GC GIST YG | GC `app\src\ui\shop\checkout_review.rs:176`: `/billing/orders/{order_id}/entitlements`; json! body, body<br>GC `app\src\ui\shop\data.rs:1246`: `/billing/orders/{order}/entitlements`; json! body, body<br>GIST `ORDER_ENTITLEMENTS`<br>YG `ORDER_ENTITLEMENTS` (added)<br>YG `ENDPOINT_BILLING_ORDERS_ENTITLEMENTS` (added) | P3 (5) |
| `/api/billing/orders/:id/line-items/:id` | unknown | GIST YG | GIST `ORDER_PATCH_LINE_ITEM`<br>YG `ORDER_PATCH_LINE_ITEM` (added) | P4 (2) |
| `/api/billing/orders/:id/sign` | unknown | GC GIST YG | GC `app\src\ui\shop\checkout_review.rs:154`: `/billing/orders/{order_id}/sign`; json! body, body<br>GC `app\src\ui\shop\data.rs:1234`: `/billing/orders/{order}/sign`; json! body, body<br>GIST `ORDER_SIGN`<br>YG `ORDER_SIGN` (added) | P3 (5) |
| `/api/billing/past-due-payment/invoice` | unknown | GIST YG | GIST `BILLING_PAST_DUE_PAYMENT_INVOICE`<br>YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_INVOICE` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_INVOICE` (added) | P4 (2) |
| `/api/billing/past-due-payment/pay` | unknown | GIST YG | GIST `BILLING_PAST_DUE_PAYMENT_PAY`<br>YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_PAY` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_PAY` (added) | P4 (2) |
| `/api/billing/past-due-payment/payment-intent` | unknown | YG | YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_PAYMENT_INTENT` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_PAYMENT_INTENT` (added) | P4 (1) |
| `/api/billing/past-due-payment/payment-source` | unknown | GIST YG | GIST `BILLING_PAST_DUE_PAYMENT_PAYMENT_SOURCE`<br>YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_PAYMENT_SOURCE` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_PAYMENT_SOURCE` (added) | P4 (2) |
| `/api/billing/past-due-payment/setup-intent` | unknown | GIST YG | GIST `BILLING_PAST_DUE_PAYMENT_SETUP_INTENT`<br>YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_SETUP_INTENT` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_SETUP_INTENT` (added) | P4 (2) |
| `/api/billing/past-due-payment/validate-billing-address` | unknown | GIST YG | GIST `BILLING_PAST_DUE_PAYMENT_VALIDATE_BILLING_ADDRESS`<br>YG `ENDPOINT_BILLING_PAST_DUE_PAYMENT_VALIDATE_BILLING_ADDRESS` (added)<br>YG `BILLING_PAST_DUE_PAYMENT_VALIDATE_BILLING_ADDRESS` (added) | P4 (2) |
| `/api/billing/popup-bridge/:id` | `POST` | DM GIST YG | DM `BILLING_POPUP_BRIDGE` (POST)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `BILLING_POPUP_BRIDGE`<br>YG `BILLING_POPUP_BRIDGE` (added) | P3 (5) |
| `/api/billing/popup-bridge/:id/callback` | `POST` | DM GIST YG | DM `BILLING_POPUP_BRIDGE_CALLBACK` (POST)<br>GIST `BILLING_POPUP_BRIDGE_CALLBACK`<br>YG `BILLING_POPUP_BRIDGE_CALLBACK` (added) | P3 (5) |
| `/api/billing/popup-bridge/:id/callback/:id/:id` | `GET` | DM YG | DM `BILLING_POPUP_BRIDGE_CALLBACK_REDIRECT_PREFIX` (GET)<br>YG `BILLING_POPUP_BRIDGE_CALLBACK_REDIRECT_PREFIX` (added) | P4 (4) |
| `/api/billing/store-country` | unknown | GIST | GIST `BILLING_STORE_COUNTRY` | P4 (1) |
| `/api/billing/verify-purchase-request` | `POST` | DM GIST | DM `AUTHORIZE_PAYMENT` (POST)<br>GIST `AUTHORIZE_PAYMENT` | P4 (4) |

## branches (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/branches` | `POST` | DM GIST | DM `APPLICATION_BRANCHES` (POST)<br>GIST `APPLICATION_BRANCHES` | P4 (4) |

## captcha (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/captcha/decider` | `POST` | DM GIST | DM `CAPTCHA_TEST` (POST)<br>GIST `CAPTCHA_TEST` | P4 (4) |

## checkpoint (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/checkpoint` | unknown | GC GIST | GC `app\src\ui\checkpoint.rs:823`: `/checkpoint`; body<br>GC `app\src\ui\checkpoint.rs:4363`: `/checkpoint`; body<br>GIST `CHECKPOINT` | P4 (4) |
| `/api/checkpoint/complete` | unknown | GC GIST | GC `app\src\ui\checkpoint.rs:833`: `/checkpoint/complete`; json! body, body<br>GC `app\src\ui\checkpoint.rs:4368`: `/checkpoint/complete`; json! body, body<br>GIST `CHECKPOINT_COMPLETE` | P4 (4) |
| `/api/checkpoint/reset` | unknown | GC GIST | GC `app\src\ui\checkpoint.rs:844`: `/checkpoint/reset`; json! body, body<br>GC `app\src\ui\checkpoint.rs:4372`: `/checkpoint/reset`; json! body, body<br>GIST `CHECKPOINT_RESET` | P4 (4) |

## clips (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/clips/autoclips/game-capabilities/:id` | unknown | GIST | GIST `CLIPS_AUTOCLIPS_GAME_CAPABILITIES` | P4 (1) |
| `/api/clips/module-assets` | unknown | GIST | GIST `CLIPS_MODULE_ASSETS` | P4 (1) |

## conference-mode (6)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/conference-mode/:id/channels` | unknown | GIST | GIST `CONFERENCE_MODE_VOICE_CHANNELS`<br>GIST `CONFERENCE_MODE_VOICE_CHANNEL` | P4 (1) |
| `/api/conference-mode/channels/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `CONFERENCE_MODE_VOICE_CHANNELS`<br>GIST `CONFERENCE_MODE_VOICE_CHANNEL` | P4 (3) |
| `/api/conference-mode/channels/:id/users` | unknown | GIST | GIST `CONFERENCE_MODE_VOICE_CHANNEL_USERS` | P4 (1) |
| `/api/conference-mode/conference` | unknown | GIST | GIST `CONFERENCE_MODE_CONFERENCES` | P4 (1) |
| `/api/conference-mode/events` | unknown | GIST | GIST `CONFERENCE_MODE_EVENTS` | P4 (1) |
| `/api/conference-mode/guilds` | unknown | GIST | GIST `CONFERENCE_MODE_GUILDS` | P4 (1) |

## conjure (11)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/conjure/applications/:id/channels` | unknown | GIST | GIST `CONJURE_APPLICATION_CHANNELS` | P4 (1) |
| `/api/conjure/project-limit` | unknown | GC GIST | GC `app\src\ui\conjure_workspace.rs:213`: `/conjure/project-limit`; body<br>GC `app\src\ui\conjure_workspace.rs:2571`: `/conjure/project-limit`; body<br>GIST `CONJURE_PROJECT_LIMIT` | P4 (4) |
| `/api/conjure/projects` | unknown | GC GIST | GC `app\src\ui\conjure_workspace.rs:331`: `/conjure/projects`; json! body, body<br>GC `app\src\ui\conjure_workspace.rs:2550`: `/conjure/projects`; json! body, body<br>GIST `CONJURE_PROJECTS` | P4 (4) |
| `/api/conjure/projects/:id` | unknown | GC DM GIST | GC `app\src\ui\conjure_menu.rs:123`: `/conjure/projects/{project_id}`; json! body, body<br>GC `app\src\ui\conjure_workspace.rs:224`: `/conjure/projects/{project_id}`; json! body, body<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `CONJURE_PROJECT` | P3 (6) |
| `/api/conjure/projects/:id/preview-dm` | unknown | GC GIST | GC `app\src\ui\conjure_workspace.rs:378`: `/conjure/projects/{project_id}/preview-dm`; body<br>GIST `CONJURE_PROJECT_PREVIEW_DM` | P4 (4) |
| `/api/conjure/projects/:id/publish` | unknown | GIST | GIST `CONJURE_PROJECT_PUBLISH` | P4 (1) |
| `/api/conjure/projects/:id/publish-preview` | unknown | GIST | GIST `CONJURE_PROJECT_PUBLISH_PREVIEW` | P4 (1) |
| `/api/conjure/projects/:id/remix-ticket` | unknown | GIST | GIST `CONJURE_PROJECT_REMIX_TICKET` | P4 (1) |
| `/api/conjure/projects/:id/unpublish` | unknown | GC GIST | GC `app\src\ui\conjure_menu.rs:133`: `/conjure/projects/{project_id}/unpublish`; json! body, body<br>GIST `CONJURE_PROJECT_UNPUBLISH` | P4 (4) |
| `/api/conjure/projects/:id/ws-ticket` | unknown | GC GIST | GC `app\src\ui\conjure_menu.rs:1533`: `/conjure/projects/{project_id}/ws-ticket`; json! body, body<br>GC `app\src\ui\conjure_workspace.rs:348`: `/conjure/projects/{project_id}/ws-ticket`; json! body, body<br>GIST `CONJURE_PROJECT_WS_TICKET` | P4 (4) |
| `/api/conjure/users/@me/projects` | unknown | none | no evidence | P4 (0) |

## conjuring (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/conjuring/projects/:id/ack/:id` | unknown | GIST | GIST `CONJURE_PROJECT_ACK` | P4 (1) |

## connections (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/connections/:id/link-dispatch-auth-callback` | `POST` | DM GIST YG | DM `CONNECTIONS_LINK_DISPATCH_AUTH_CALLBACK` (POST)<br>GIST `CONNECTIONS_LINK_DISPATCH_AUTH_CALLBACK`<br>YG `CONNECTIONS_LINK_DISPATCH_AUTH_CALLBACK` (added) | P3 (5) |

## consoles (6)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/consoles/:id/devices` | `DELETE`/`GET` | DM GIST | DM `CONNECT_REQUEST` (DELETE)<br>DM `CONSOLES_DEVICES` (GET)<br>GIST `CONNECT_REQUEST`<br>GIST `CONSOLES_DEVICES` | P4 (4) |
| `/api/consoles/:id/devices/:id/commands` | `POST` | DM GIST | DM `CONSOLES_DEVICES_COMMANDS` (POST)<br>GIST `CONSOLES_DEVICES_COMMANDS` | P4 (4) |
| `/api/consoles/:id/devices/:id/commands/:id` | `DELETE` | DM GIST | DM `CONSOLES_DEVICES_COMMAND` (DELETE)<br>GIST `CONSOLES_DEVICES_COMMAND` | P4 (4) |
| `/api/consoles/connect-request` | `POST` | DM GIST | DM `CONNECT_REQUEST_CREATE` (POST)<br>GIST `CONNECT_REQUEST_CREATE` | P4 (4) |
| `/api/consoles/connect-request/:id` | `DELETE`/`GET` | DM GIST | DM `CONNECT_REQUEST` (DELETE)<br>DM `CONSOLES_DEVICES` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `CONNECT_REQUEST`<br>GIST `CONSOLES_DEVICES` | P4 (4) |
| `/api/consoles/xbox-handoff` | `GET` | DM GIST | DM `XBOX_HANDOFF` (GET)<br>GIST `XBOX_HANDOFF` | P4 (4) |

## content-inventory (4)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/content-inventory/users/@me?refresh_token=:id` | `GET` | DM GIST | DM `MY_CONTENT_INVENTORY` (GET)<br>GIST `MY_CONTENT_INVENTORY` | P4 (4) |
| `/api/content-inventory/users/@me/applications/:id` | `PATCH` | DM GIST | DM `MY_CONTENT_INVENTORY_APPLICATION` (PATCH)<br>GIST `MY_CONTENT_INVENTORY_APPLICATION` | P4 (4) |
| `/api/content-inventory/users/@me/outbox/entries/id/:id/history` | `DELETE` | DM GIST | DM `DELETE_MY_CONTENT_INVENTORY_OUTBOX_ENTRY_HISTORY` (DELETE)<br>GIST `DELETE_MY_CONTENT_INVENTORY_OUTBOX_ENTRY_HISTORY` | P4 (4) |
| `/api/content-inventory/users/@me/spotify` | `POST` | DM GIST | DM `MY_SPOTIFY_CONTENT_INVENTORY` (POST)<br>GIST `MY_SPOTIFY_CONTENT_INVENTORY` | P4 (4) |

## debug (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/debug/applied-boosts/ends-at` | unknown | GIST | GIST `APPLIED_BOOST_MODIFY_END_DATE` | P4 (1) |
| `/api/debug/temporal/infra-proof-of-concept` | unknown | GIST YG | GIST `DEBUG_TEMPORAL_INFRA_PROOF_OF_CONCEPT`<br>YG `ENDPOINT_DEBUG_TEMPORAL_INFRA_PROOF_OF_CONCEPT` (added)<br>YG `DEBUG_TEMPORAL_INFRA_PROOF_OF_CONCEPT` (added) | P4 (2) |

## debug-logs (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/debug-logs/:id/:id` | `POST` | DM GIST | DM `DEBUG_LOG` (POST)<br>DM `DEBUG_LOGS` (POST)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `DEBUG_LOG`<br>GIST `DEBUG_LOGS` | P4 (4) |
| `/api/debug-logs/multi/:id` | `POST` | DM GIST | DM `DEBUG_LOG` (POST)<br>DM `DEBUG_LOGS` (POST)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `DEBUG_LOG`<br>GIST `DEBUG_LOGS` | P4 (4) |

## discoverable-guilds (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/discoverable-guilds/mobile-game-communities` | unknown | GIST | GIST `MOBILE_GAME_COMMUNITIES` | P4 (1) |

## emoji-packs (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/emoji-packs` | unknown | GC GIST | GC `app\src\ui\picker\nitro_packs.rs:23`: `/emoji-packs`<br>GIST `EMOJI_PACKS` | P4 (4) |

## emojis (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/emojis/:id.:id` | unknown | DM GIST | DM `EMOJI` (?)<br>GIST `EMOJI` | P4 (3) |

## entitlements (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/entitlements/gift-codes/:id` | `GET` | DM GIST YG | DM `GIFT_CODE_RESOLVE` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `GIFT_CODE_RESOLVE`<br>YG `GIFT_CODE_RESOLVE` (added) | P3 (5) |
| `/api/entitlements/gift-codes/:id/redeem` | `POST` | DM GIST YG | DM `GIFT_CODE_REDEEM` (POST)<br>GIST `GIFT_CODE_REDEEM`<br>YG `GIFT_CODE_REDEEM` (added) | P3 (5) |
| `/api/entitlements/partner-promotions/:id` | `POST` | DM GIST YG | DM `PARTNER_PROMOTIONS` (POST)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `PARTNER_PROMOTIONS`<br>YG `PARTNER_PROMOTIONS` (added) | P3 (5) |

## family-center (11)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/family-center/:id/activity` | `GET` | DM GIST | DM `FAMILY_CENTER_TEEN_ACTIVITY` (GET)<br>DM `FAMILY_CENTER_FETCH_TEEN_USER` (?)<br>GIST `FAMILY_CENTER_TEEN_ACTIVITY`<br>GIST `FAMILY_CENTER_FETCH_TEEN_USER` | P4 (4) |
| `/api/family-center/:id/consents` | unknown | DM GIST | DM `FAMILY_CENTER_FETCH_TEEN_USER` (?)<br>GIST `FAMILY_CENTER_FETCH_TEEN_USER`<br>GIST `FAMILY_CENTER_TEEN_CONSENTS` | P4 (3) |
| `/api/family-center/:id/restricted-schedule/rule` | unknown | GC GIST | GC `app\src\ui\family_center.rs:253`: `/family-center/{teen_id}/restricted-schedule/rule`; json! body, body<br>GIST `FAMILY_CENTER_RESTRICTED_SCHEDULE_RULE` | P4 (4) |
| `/api/family-center/:id/restricted-schedule/rules/:id` | unknown | GC GIST | GC `app\src\ui\family_center.rs:276`: `/family-center/{teen_id}/restricted-schedule/rules/{rule_id}`; json! body, body<br>GC `app\src\ui\family_center.rs:292`: `/family-center/{teen_id}/restricted-schedule/rules/{rule_id}`; json! body, body<br>GIST `FAMILY_CENTER_RESTRICTED_SCHEDULE_RULES` | P4 (4) |
| `/api/family-center/:id/settings-and-consents` | unknown | DM GIST | DM `FAMILY_CENTER_FETCH_TEEN_USER` (?)<br>GIST `FAMILY_CENTER_FETCH_TEEN_USER`<br>GIST `FAMILY_CENTER_TEEN_SETTINGS_AND_CONSENTS` | P4 (3) |
| `/api/family-center/:id/settings-proto` | unknown | GC DM GIST | GC `app\src\ui\family_center.rs:497`: `/family-center/{teen_id}/settings-proto`; json! body, body, query params<br>DM `FAMILY_CENTER_FETCH_TEEN_USER` (?)<br>GIST `FAMILY_CENTER_FETCH_TEEN_USER`<br>GIST `FAMILY_CENTER_TEEN_SETTINGS` | P3 (6) |
| `/api/family-center/@me/link-code` | `GET` | GC DM GIST | GC `app\src\ui\family_center.rs:21`: `/family-center/@me/link-code`<br>DM `FAMILY_CENTER_LINK_CODE` (GET)<br>GIST `FAMILY_CENTER_LINK_CODE` | P3 (7) |
| `/api/family-center/connection-prerequisites` | unknown | GC GIST YG | GC `app\src\ui\family_center.rs:509`: `/family-center/connection-prerequisites?teen_id={teen_id}&link_code={link_code}`; json! body, body, query params<br>GC `app\src\ui\family_center.rs:3675`: `/family-center/connection-prerequisites?teen_id=1&link_code=ABC`; json! body, body, query params<br>GIST `FAMILY_CENTER_CONNECTION_PREREQUISITES`<br>YG `FAMILY_CENTER_CONNECTION_PREREQUISITES` (added)<br>YG `ENDPOINT_FAMILY_CENTER_CONNECTION_PREREQUISITES` (added) | P3 (5) |
| `/api/family-center/more-activity/:id/:id/:id/:id` | `GET` | DM GIST | DM `FAMILY_CENTER_TEEN_ACTIVITY_MORE` (GET)<br>GIST `FAMILY_CENTER_TEEN_ACTIVITY_MORE` | P4 (4) |
| `/api/family-center/share-iar-with-parents` | unknown | GIST | GIST `FAMILY_CENTER_SHARE_IAR_WITH_PARENTS` | P4 (1) |
| `/api/family-center/teen-user/:id` | `GET` | DM GIST | DM `FAMILY_CENTER_TEEN_ACTIVITY` (GET)<br>DM `FAMILY_CENTER_FETCH_TEEN_USER` (?)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `FAMILY_CENTER_TEEN_ACTIVITY`<br>GIST `FAMILY_CENTER_FETCH_TEEN_USER`<br>GIST `FAMILY_CENTER_TEEN_SETTINGS_AND_CONSENTS`<br>GIST `FAMILY_CENTER_TEEN_SETTINGS`<br>GIST `FAMILY_CENTER_TEEN_CONSENTS` | P4 (4) |

## friend-finder (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/friend-finder/find-friends` | `POST` | DM GIST | DM `FRIEND_FINDER` (POST)<br>GIST `FRIEND_FINDER` | P4 (4) |

## friend-suggestions (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/friend-suggestions` | `GET` | DM GIST | DM `FRIEND_SUGGESTIONS` (GET)<br>GIST `FRIEND_SUGGESTIONS` | P4 (4) |
| `/api/friend-suggestions/:id` | `DELETE`/`POST` | DM GIST YG | DM `FRIEND_SUGGESTION` (DELETE)<br>DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `FRIEND_SUGGESTION`<br>GIST `FORCE_SEND_PROMPT`<br>YG `FRIEND_SUGGESTION` (added) | P3 (5) |

## game-invite (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/game-invite/@me` | unknown | DM GIST | DM `GAME_INVITES` (?)<br>GIST `GAME_INVITES` | P4 (3) |
| `/api/game-invite/@me/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>DM `GAME_INVITE` (?)<br>GIST `GAME_INVITE` | P4 (3) |

## game-organization-invites (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/game-organization-invites/:id` | `POST` | DM GIST | DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `FORCE_SEND_PROMPT`<br>GIST `GAME_ORGANIZATION_INVITE` | P4 (4) |
| `/api/game-organization-invites/:id/characters` | unknown | GIST | GIST `GAME_ORGANIZATION_INVITE_CHARACTERS` | P4 (1) |
| `/api/game-organization-invites/:id/join` | unknown | GIST | GIST `GAME_ORGANIZATION_INVITE_JOIN` | P4 (1) |

## game-organizations (5)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/game-organizations` | unknown | none | no evidence | P4 (0) |
| `/api/game-organizations/:id/:id/invites` | unknown | GIST | GIST `GAME_ORGANIZATION_INVITES` | P4 (1) |
| `/api/game-organizations/%3Aid` | `POST` | DM GIST | DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `FORCE_SEND_PROMPT` | P4 (4) |
| `/api/game-organizations/invitable/@me` | unknown | GIST | GIST `GAME_ORGANIZATIONS_INVITABLE` | P4 (1) |
| `/api/game-organizations/linkable/@me/:id` | unknown | GIST | GIST `GAME_ORGANIZATION_INVITES` | P4 (1) |

## games (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/games/announcements/latest` | unknown | YG | YG `GAME_ANNOUNCEMENTS_LATEST` (added)<br>YG `ENDPOINT_GAMES_ANNOUNCEMENTS_LATEST` (added) | P4 (1) |
| `/api/games/search` | unknown | none | no evidence | P4 (0) |
| `/api/games/trending` | unknown | none | no evidence | P4 (0) |

## generated-pools (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/generated-pools/:id` | `POST` | DM GIST | DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `GENERATED_POOLS_FOR_CURRENT_USER`<br>GIST `GENERATED_POOL_BY_ID`<br>GIST `FORCE_SEND_PROMPT` | P4 (4) |
| `/api/generated-pools/@me` | unknown | GIST | GIST `GENERATED_POOLS_FOR_CURRENT_USER`<br>GIST `GENERATED_POOL_BY_ID` | P4 (1) |

## giphy (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/giphy` | unknown | GIST | GIST `GIPHY_ASSET_PATH` | P4 (1) |

## google-play (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/google-play/downgrade-subscription` | `POST` | DM GIST | DM `DOWNGRADE_SUBSCRIPTION` (POST)<br>GIST `DOWNGRADE_SUBSCRIPTION` | P4 (4) |
| `/api/google-play/validate-purchase` | `POST` | DM GIST | DM `GOOGLE_PLAY_VALIDATE_PURCHASE` (POST)<br>GIST `GOOGLE_PLAY_VALIDATE_PURCHASE` | P4 (4) |
| `/api/google-play/verify-purchase-token` | `POST` | DM GIST | DM `VERIFY_PURCHASE` (POST)<br>GIST `VERIFY_PURCHASE` | P4 (4) |

## gravity-content (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/gravity-content` | `POST` | GC DM GIST | GC `app\src\ui\icymi.rs:104`: `/gravity-content`; json! body, body<br>GC `app\src\ui\icymi.rs:636`: `/gravity-content`; json! body, body<br>DM `GRAVITY_ITEMS_HYDRATE` (POST)<br>GIST `GRAVITY_ITEMS_HYDRATE` | P3 (7) |

## gravity-custom-channel-scores (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/gravity-custom-channel-scores` | `GET` | DM GIST | DM `GRAVITY_CUSTOM_SCORES` (GET)<br>GIST `GRAVITY_CUSTOM_SCORES` | P4 (4) |

## gravity-custom-guild-score (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/gravity-custom-guild-score` | `PUT` | DM GIST | DM `GRAVITY_CUSTOM_GUILD_SCORES` (PUT)<br>GIST `GRAVITY_CUSTOM_GUILD_SCORES` | P4 (4) |

## gravity-recommended-guilds (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/gravity-recommended-guilds` | `GET` | DM GIST | DM `GRAVITY_RECOMMENDED_GUILDS` (GET)<br>GIST `GRAVITY_RECOMMENDED_GUILDS` | P4 (4) |

## gravity-topic-guilds (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/gravity-topic-guilds` | `POST` | DM GIST | DM `GRAVITY_TOPIC_GUILDS` (POST)<br>GIST `GRAVITY_TOPIC_GUILDS` | P4 (4) |

## guild-events (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/guild-events` | unknown | DM GIST | DM `GUILD_EVENTS` (?)<br>GIST `GUILD_EVENTS` | P4 (3) |
| `/api/guild-events/:id/images/:id.:id` | unknown | DM GIST | DM `GUILD_EVENT_IMAGE` (?)<br>GIST `GUILD_EVENT_IMAGE` | P4 (3) |

## guild-space (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/guild-space/:id/banner/:id.:id` | unknown | GIST | GIST `GUILD_SPACE_BANNER` | P4 (1) |
| `/api/guild-space/:id/image-text-widget/:id/:id.:id` | unknown | GIST | GIST `GUILD_SPACE_IMAGE_TEXT_WIDGET_IMAGE` | P4 (1) |

## holidays (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/holidays/redeem-prize` | unknown | GIST | GIST `HOLIDAY_REDEEM_PRIZE` | P4 (1) |

## index (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/index/servers/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `GUILD_WEB_PAGE` | P4 (3) |

## initiate-prompts (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/initiate-prompts` | `POST` | DM GIST | DM `INITIATE_CHANNEL_PROMPTS` (POST)<br>GIST `INITIATE_CHANNEL_PROMPTS` | P4 (4) |

## integrations (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/integrations` | unknown | DM GIST | DM `INTEGRATIONS` (?)<br>GIST `INTEGRATIONS` | P4 (3) |
| `/api/integrations/:id/join` | `POST` | GC DM GIST YG | GC `app\src\ui\settings\connection_card.rs:146`: `/integrations/{integration}/join`; body<br>DM `INTEGRATION_JOIN` (POST)<br>GIST `INTEGRATION_JOIN`<br>YG `INTEGRATION_JOIN` (added) | P2 (8) |

## invites (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/invites/:id/friend-members` | unknown | GIST YG | GIST `INVITE_FRIEND_MEMBERS`<br>YG `INVITE_FRIEND_MEMBERS` (added) | P4 (2) |

## klipy (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/klipy` | unknown | GIST | GIST `KLIPY_ASSET_PATH` | P4 (1) |

## layouts (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/layouts/:id/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `LAYOUT_SYSTEM` | P4 (3) |

## messages-log (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/messages-log/guild-channels/get` | `POST` | DM GIST | DM `MESSAGE_LOG_GUILD_CHANNELS` (POST)<br>GIST `MESSAGE_LOG_GUILD_CHANNELS` | P4 (4) |
| `/api/messages-log/private-channels/get` | `POST` | DM GIST | DM `MESSAGE_LOG_PRIVATE_CHANNELS` (POST)<br>GIST `MESSAGE_LOG_PRIVATE_CHANNELS` | P4 (4) |

## mod-report (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/mod-report/:id/close` | unknown | GIST | GIST `MODERATOR_REPORT_CLOSE` | P4 (1) |
| `/api/mod-report/:id/reopen` | unknown | GIST | GIST `REPORT_TO_MOD_REOPEN` | P4 (1) |

## networking (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/networking/token` | `POST` | DM GIST | DM `NETWORKING_TOKEN` (POST)<br>GIST `NETWORKING_TOKEN` | P4 (4) |

## oauth2 (7)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/oauth2/account-linking-achievement` | unknown | GIST | GIST `OAUTH2_ACCOUNT_LINKING_ACHIEVEMENT` | P4 (1) |
| `/api/oauth2/allowlist/accept` | `POST` | DM GIST | DM `OAUTH2_WHITELIST_ACCEPT` (POST)<br>GIST `OAUTH2_WHITELIST_ACCEPT` | P4 (4) |
| `/api/oauth2/authorize/webhook-channels` | `GET` | DM GIST | DM `OAUTH2_AUTHORIZE_WEBHOOK_CHANNELS` (GET)<br>GIST `OAUTH2_AUTHORIZE_WEBHOOK_CHANNELS` | P4 (4) |
| `/api/oauth2/device/finish` | `POST` | DM GIST | DM `OAUTH2_DEVICE_FINISH` (POST)<br>GIST `OAUTH2_DEVICE_FINISH` | P4 (4) |
| `/api/oauth2/device/verify` | `POST` | DM GIST | DM `OAUTH2_DEVICE_VERIFY` (POST)<br>GIST `OAUTH2_DEVICE_VERIFY` | P4 (4) |
| `/api/oauth2/samsung/authorize` | `GET` | DM GIST | DM `OAUTH2_AUTHORIZE_SAMSUNG` (GET)<br>GIST `OAUTH2_AUTHORIZE_SAMSUNG` | P4 (4) |
| `/api/oauth2/samsung/authorize/callback` | `GET` | DM GIST | DM `OAUTH2_AUTHORIZE_SAMSUNG_CALLBACK` (GET)<br>GIST `OAUTH2_AUTHORIZE_SAMSUNG_CALLBACK` | P4 (4) |

## orbs-arcade (4)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/orbs-arcade/games/:id/enrollment` | unknown | GIST | GIST `ORBS_ARCADE_GAME_ENROLLMENT` | P4 (1) |
| `/api/orbs-arcade/games/:id/reset` | unknown | GIST | GIST `ORBS_ARCADE_RESET_GAME` | P4 (1) |
| `/api/orbs-arcade/games/:id/rewards/claim` | unknown | GIST | GIST `ORBS_ARCADE_CLAIM_REWARDS` | P4 (1) |
| `/api/orbs-arcade/games/@me` | unknown | GIST | GIST `ORBS_ARCADE_GAMES` | P4 (1) |

## outbound-promotions (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/outbound-promotions/:id/claim` | unknown | DM GIST | DM `CLAIM_OUTBOUND_PROMOTION_CODE` (?)<br>GIST `CLAIM_OUTBOUND_PROMOTION_CODE` | P4 (3) |

## partner-sdk (9)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/partner-sdk/applications/:id/application-storefront` | unknown | GC GIST | GC `app\src\ui\shop\game_shop.rs:316`: `/partner-sdk/applications/{app}/application-storefront`; query params<br>GIST `SOCIAL_LAYER_STOREFRONT_BY_APPLICATION_ID` | P4 (4) |
| `/api/partner-sdk/applications/:id/storefront/:id/preview` | unknown | GIST YG | GIST `SOCIAL_LAYER_STOREFRONT_BY_ID`<br>GIST `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_BY_APPLICATION_ID`<br>YG `SOCIAL_LAYER_STOREFRONT_BY_ID` (modified)<br>YG `ENDPOINT_PARTNER_SDK_APPLICATIONS_STOREFRONT_PREVIEW` (added) | P4 (2) |
| `/api/partner-sdk/applications/:id/storefront/skus/:id` | unknown | GIST YG | GIST `SOCIAL_LAYER_STOREFRONT_BY_ID`<br>GIST `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_BY_APPLICATION_ID`<br>YG `SOCIAL_LAYER_STOREFRONT_BY_ID` (modified)<br>YG `ENDPOINT_PARTNER_SDK_APPLICATIONS_STOREFRONT_PREVIEW` (added) | P4 (2) |
| `/api/partner-sdk/applications/:id/storefront/skus/:id/eligibility` | unknown | GIST YG | GIST `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_ELIGIBILITY`<br>YG `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_ELIGIBILITY` (modified)<br>YG `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_ELIGIBILITY_FOR_APPLICATION_ID` (deleted)<br>YG `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_ELIGIBILITY_FOR_APPLICATION_ID` (added)<br>YG `ENDPOINT_PARTNER_SDK_APPLICATIONS_STOREFRONT_SKUS_ELIGIBILITY` (added) | P4 (2) |
| `/api/partner-sdk/applications/:id/storefronts/preview` | unknown | GIST YG | GIST `SOCIAL_LAYER_STOREFRONTS_ALL`<br>YG `SOCIAL_LAYER_STOREFRONTS_ALL` (modified)<br>YG `ENDPOINT_PARTNER_SDK_APPLICATIONS_STOREFRONTS_PREVIEW` (added) | P4 (2) |
| `/api/partner-sdk/guilds/:id/application-storefront` | unknown | GIST | GIST `SOCIAL_LAYER_APPLICATION_STOREFRONT` | P4 (1) |
| `/api/partner-sdk/guilds/:id/application-storefront/announcement` | unknown | GIST | GIST `SOCIAL_LAYER_STOREFRONT_ANNOUNCEMENT` | P4 (1) |
| `/api/partner-sdk/guilds/:id/application-storefront/skus/:id` | unknown | GIST | GIST `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU` | P4 (1) |
| `/api/partner-sdk/storefront-launch-announcement` | unknown | GIST YG | GIST `SOCIAL_LAYER_STOREFRONT_LAUNCH_ANNOUNCEMENT`<br>YG `SOCIAL_LAYER_STOREFRONT_LAUNCH_ANNOUNCEMENT` (added)<br>YG `ENDPOINT_PARTNER_SDK_STOREFRONT_LAUNCH_ANNOUNCEMENT` (added) | P4 (2) |

## partners (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/partners/apply` | unknown | DM GIST | DM `PARTNERS_APPLY` (?)<br>GIST `PARTNERS_APPLY` | P4 (3) |
| `/api/partners/connections` | unknown | DM GIST | DM `PARTNERS_CONNECTIONS` (?)<br>GIST `PARTNERS_CONNECTIONS` | P4 (3) |

## phone-verifications (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/phone-verifications/validate-support-ticket` | `POST` | DM GIST | DM `VERIFY_PHONE_FOR_TICKET` (POST)<br>GIST `VERIFY_PHONE_FOR_TICKET` | P4 (4) |

## platform-application (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/platform-application` | unknown | GIST | GIST `PLATFORM_APPLICATION` | P4 (1) |

## private (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/private/bug-reports` | `GET`/`POST` | DM GIST | DM `BUG_REPORTS` (GET/POST)<br>GIST `BUG_REPORTS` | P4 (4) |
| `/api/private/clip-feedback` | unknown | GIST | GIST `CLIP_FEEDBACK` | P4 (1) |

## quests (18)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/quests/:id/claim-reward` | `POST` | GC DM GIST YG | GC `app\src\ui\quest_reward_modal.rs:32`: `/quests/{quest_id}/claim-reward`; json! body, body<br>GC `crates\dc-state\src\quests.rs:2023`: `/quests/{quest_id}/claim-reward`; json! body, body<br>DM `QUESTS_CLAIM_REWARD` (POST)<br>GIST `QUESTS_CLAIM_REWARD`<br>YG `QUESTS_CLAIM_REWARD` (added) | P2 (8) |
| `/api/quests/:id/console/start` | `POST` | GC DM GIST YG | GC `app\src\ui\quest_connection_helper.rs:36`: `/quests/{quest_id}/console/start`; json! body, body<br>GC `crates\dc-state\src\quests.rs:2134`: `/quests/{quest_id}/console/start?preview=true`; json! body, body<br>GC `crates\dc-state\src\quests.rs:2136`: `/quests/{quest_id}/console/start`; json! body, body<br>DM `QUEST_ON_CONSOLE_START` (POST)<br>GIST `QUEST_ON_CONSOLE_START`<br>YG `QUEST_ON_CONSOLE_START` (added) | P2 (8) |
| `/api/quests/:id/console/stop` | `DELETE`/`POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2149`: `/quests/{quest_id}/console/stop` [POST/DELETE]; json! body, body, query params<br>DM `QUEST_ON_CONSOLE_STOP` (POST)<br>GIST `QUEST_ON_CONSOLE_STOP`<br>YG `QUEST_ON_CONSOLE_STOP` (added) | P2 (8) |
| `/api/quests/:id/dismissible-content/:id/dismiss` | `POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2123`: `/quests/{quest_id}/dismissible-content/{quest_content}/dismiss` [POST]; json! body, body, query params<br>DM `QUESTS_DISMISS_CONTENT` (POST)<br>GIST `QUESTS_DISMISS_CONTENT`<br>YG `QUESTS_DISMISS_CONTENT` (added) | P2 (8) |
| `/api/quests/:id/enroll` | `POST` | GC DM GIST YG | GC `app\src\ui\quest_activity_header.rs:45`: `/quests/{quest_id}/enroll`; json! body, body<br>GC `crates\dc-state\src\quests.rs:1999`: `/quests/{quest_id}/enroll`; json! body, body<br>DM `QUESTS_ENROLL` (POST)<br>GIST `QUESTS_ENROLL`<br>YG `QUESTS_ENROLL` (added) | P2 (8) |
| `/api/quests/:id/heartbeat` | `POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2042`: `/quests/{quest_id}/heartbeat` [POST]; json! body, body<br>GC `crates\dc-state\src\quests.rs:2071`: `/quests/{quest_id}/heartbeat` [POST]; json! body, body<br>GC `crates\dc-state\src\quests.rs:2097`: `/quests/{quest_id}/heartbeat` [POST]; json! body, body<br>DM `QUESTS_HEARTBEAT` (POST)<br>GIST `QUESTS_HEARTBEAT`<br>YG `QUESTS_HEARTBEAT` (added) | P2 (8) |
| `/api/quests/:id/preview` | unknown | GIST YG | GIST `QUEST_PREVIEW`<br>YG `QUEST_PREVIEW` (added) | P4 (2) |
| `/api/quests/:id/preview/complete` | `DELETE`/`POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2176`: `/quests/{quest_id}/preview/complete` [DELETE/POST]; json! body, body, query params<br>DM `QUESTS_PREVIEW_COMPLETE` (POST)<br>GIST `QUESTS_PREVIEW_COMPLETE`<br>YG `QUESTS_PREVIEW_COMPLETE` (added) | P2 (8) |
| `/api/quests/:id/preview/dismissibility` | `DELETE`/`POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2158`: `/quests/{quest_id}/preview/dismissibility` [POST/DELETE]; json! body, body<br>DM `QUESTS_PREVIEW_DISMISSIBILITY` (DELETE)<br>GIST `QUESTS_PREVIEW_DISMISSIBILITY`<br>YG `QUESTS_PREVIEW_DISMISSIBILITY` (added) | P2 (8) |
| `/api/quests/:id/preview/status` | `DELETE`/`POST` | GC DM GIST YG | GC `crates\dc-state\src\quests.rs:2167`: `/quests/{quest_id}/preview/status` [DELETE/POST]; json! body, body, query params<br>DM `QUESTS_PREVIEW_STATUS` (DELETE)<br>GIST `QUESTS_PREVIEW_STATUS`<br>YG `QUESTS_PREVIEW_STATUS` (added) | P2 (8) |
| `/api/quests/:id/reward-code` | `GET` | GC DM GIST YG | GC `app\src\ui\quest_reward_modal.rs:42`: `/quests/{quest_id}/reward-code`; json! body, body<br>DM `QUESTS_REWARD_CODE` (GET)<br>GIST `QUESTS_REWARD_CODE`<br>YG `QUESTS_REWARD_CODE` (added) | P2 (8) |
| `/api/quests/:id/video-progress` | `POST` | GC DM GIST YG | GC `app\src\ui\quests.rs:4319`: `/quests/{quest_id}/video-progress`; json! body, body<br>GC `crates\dc-state\src\quests.rs:2106`: `/quests/{quest_id}/video-progress`; json! body, body<br>DM `QUESTS_VIDEO_PROGRESS` (POST)<br>GIST `QUESTS_VIDEO_PROGRESS`<br>YG `QUESTS_VIDEO_PROGRESS` (added) | P2 (8) |
| `/api/quests/appstore-metadata` | `GET` | DM GIST YG | DM `QUEST` (GET)<br>GIST `QUEST`<br>GIST `QUESTS_APP_STORE_METADATA`<br>YG `QUESTS_APP_STORE_METADATA` (added)<br>YG `ENDPOINT_QUESTS_APPSTORE_METADATA` (added)<br>YG `QUESTS` (added)<br>YG `QUEST` (added) | P3 (5) |
| `/api/quests/creatives/:id/claim-reward` | `GET` | GC GIST YG | GC `app\src\ui\quests.rs:1018`: `/quests/creatives/{bounty_id}/claim-reward` [GET]; json! body, body<br>GC `app\src\ui\quests.rs:4220`: `/quests/creatives/{bounty_id}/claim-reward` [GET]; json! body, body<br>GIST `QUESTS_CREATIVES_CLAIM_REWARD`<br>YG `QUESTS_CREATIVES_CLAIM_REWARD` (added) | P3 (6) |
| `/api/quests/creatives/:id/dismiss` | unknown | GC GIST YG | GC `app\src\ui\quest_bar.rs:1473`: `/quests/creatives/{bounty_id}/dismiss`; json! body, body<br>GIST `QUESTS_CREATIVES_DISMISS`<br>YG `QUESTS_CREATIVES_DISMISS` (added)<br>YG `ENDPOINT_QUESTS_CREATIVES_DISMISS` (added) | P3 (5) |
| `/api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id` | `GET` | DM GIST YG | DM `QUEST` (GET)<br>GIST `QUEST`<br>GIST `QUEST_EARNED_DECISION`<br>YG `QUESTS` (added)<br>YG `QUEST` (added) | P3 (5) |
| `/api/quests/preview` | `GET` | DM GIST YG | DM `QUEST` (GET)<br>GIST `QUEST`<br>GIST `QUESTS_CREATIVE_PREVIEW`<br>YG `ENDPOINT_QUESTS_PREVIEW` (modified)<br>YG `QUESTS_CREATIVE_PREVIEW` (added)<br>YG `QUESTS` (added)<br>YG `QUEST` (added) | P3 (5) |
| `/api/quests/reset-recent-quest-completions` | `GET` | DM GIST YG | DM `QUEST` (GET)<br>GIST `QUEST`<br>GIST `QUESTS_RESET_RECENT_QUEST_COMPLETIONS`<br>YG `QUESTS` (added)<br>YG `QUEST` (added) | P3 (5) |

## referrals (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/referrals/:id` | `GET`/`POST` | DM GIST | DM `REFERRAL_OFFER_ID_RESOLVE` (GET)<br>DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `REFERRAL_OFFER_ID_RESOLVE`<br>GIST `FORCE_SEND_PROMPT` | P4 (4) |

## report (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/report/options` | `GET` | DM GIST | DM `REPORT_OPTIONS` (GET)<br>GIST `REPORT_OPTIONS` | P4 (4) |

## reporting (7)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/reporting/review` | `POST` | DM GIST YG | DM `SUBMIT_REPORT_MENU` (POST)<br>DM `SUBMIT_REPORT_SECOND_LOOK` (POST)<br>GIST `SUBMIT_REPORT_MENU`<br>GIST `SUBMIT_REPORT_SECOND_LOOK`<br>YG `SUBMIT_REPORT_MENU` (added) | P3 (5) |
| `/api/reporting/unauthenticated/:id` | `GET`/`POST` | DM GIST YG | DM `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (POST)<br>DM `DSA_EXPERIMENT_UNAUTHENTICATED` (GET/POST)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `SUBMIT_UNAUTHENTICATED_REPORT_MENU`<br>GIST `DSA_EXPERIMENT_UNAUTHENTICATED`<br>GIST `DSA_CAPABILITIES`<br>YG `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (added) | P3 (5) |
| `/api/reporting/unauthenticated/:id/code` | `GET`/`POST` | DM GIST YG | DM `GET_UNAUTHENTICATED_REPORT_MENU` (GET)<br>DM `SEND_UNAUTHENTICATED_REPORT_PINCODE` (POST)<br>GIST `GET_UNAUTHENTICATED_REPORT_MENU`<br>GIST `SEND_UNAUTHENTICATED_REPORT_PINCODE`<br>YG `GET_UNAUTHENTICATED_REPORT_MENU` (added)<br>YG `SEND_UNAUTHENTICATED_REPORT_PINCODE` (added) | P3 (5) |
| `/api/reporting/unauthenticated/:id/verify` | `GET`/`POST` | DM GIST YG | DM `GET_UNAUTHENTICATED_REPORT_MENU` (GET)<br>DM `VERIFY_UNAUTHENTICATED_REPORT` (POST)<br>GIST `GET_UNAUTHENTICATED_REPORT_MENU`<br>GIST `VERIFY_UNAUTHENTICATED_REPORT`<br>YG `GET_UNAUTHENTICATED_REPORT_MENU` (added)<br>YG `VERIFY_UNAUTHENTICATED_REPORT` (added) | P3 (5) |
| `/api/reporting/unauthenticated/capabilities` | `POST` | DM GIST YG | DM `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (POST)<br>GIST `SUBMIT_UNAUTHENTICATED_REPORT_MENU`<br>GIST `DSA_CAPABILITIES`<br>YG `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (added) | P3 (5) |
| `/api/reporting/unauthenticated/experiment` | `GET`/`POST` | DM GIST YG | DM `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (POST)<br>DM `DSA_EXPERIMENT_UNAUTHENTICATED` (GET/POST)<br>GIST `SUBMIT_UNAUTHENTICATED_REPORT_MENU`<br>GIST `DSA_EXPERIMENT_UNAUTHENTICATED`<br>YG `SUBMIT_UNAUTHENTICATED_REPORT_MENU` (added) | P3 (5) |
| `/api/reporting/unauthenticated/menu/:id` | `GET`/`POST` | DM GIST YG | DM `GET_UNAUTHENTICATED_REPORT_MENU` (GET)<br>DM `SEND_UNAUTHENTICATED_REPORT_PINCODE` (POST)<br>DM `VERIFY_UNAUTHENTICATED_REPORT` (POST)<br>GIST `GET_UNAUTHENTICATED_REPORT_MENU`<br>GIST `SEND_UNAUTHENTICATED_REPORT_PINCODE`<br>GIST `VERIFY_UNAUTHENTICATED_REPORT`<br>YG `GET_UNAUTHENTICATED_REPORT_MENU` (added)<br>YG `SEND_UNAUTHENTICATED_REPORT_PINCODE` (added)<br>YG `VERIFY_UNAUTHENTICATED_REPORT` (added) | P3 (5) |

## reports (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/reports` | `POST` | DM GIST | DM `REPORT_V2` (POST)<br>GIST `REPORT_V2` | P4 (4) |
| `/api/reports/channels/:id/messages/:id` | `POST` | DM GIST | DM `STAGE_REPORT` (POST)<br>GIST `STAGE_REPORT` | P4 (4) |

## roblox-applications-supplemental-data (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/roblox-applications-supplemental-data` | unknown | GIST | GIST `ROBLOX_APPLICATIONS_SUPPLEMENTAL_DATA` | P4 (1) |

## roles (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/roles/:id/icons/:id.png` | unknown | DM GIST | DM `ROLE_ICON` (?)<br>GIST `ROLE_ICON` | P4 (3) |

## safety-flows (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/safety-flows/resend/email/reverification/pincode` | unknown | GIST | GIST `SAFETY_FLOWS_RESEND_VERIFICATION_CODE` | P4 (1) |
| `/api/safety-flows/task` | unknown | GIST | GIST `SAFETY_FLOWS_TASK` | P4 (1) |

## safety-hub (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/safety-hub/suspended/check-verification` | `POST` | DM GIST | DM `SAFETY_HUB_CHECK_SUSPENDED_AGE_VERIFICATION` (POST)<br>GIST `SAFETY_HUB_CHECK_SUSPENDED_AGE_VERIFICATION` | P4 (4) |
| `/api/safety-hub/suspended/request-review/:id` | `PUT` | GC DM GIST | GC `app\src\ui\violation_appeal.rs:284`: `/safety-hub/suspended/request-review/{classification_id}`; json! body, body<br>DM `SAFETY_HUB_REQUEST_SUSPENDED_USER_REVIEW` (PUT)<br>GIST `SAFETY_HUB_REQUEST_SUSPENDED_USER_REVIEW` | P3 (7) |
| `/api/safety-hub/suspended/request-verification` | `POST` | GC DM GIST | GC `app\src\ui\suspended_safety_hub.rs:210`: `/safety-hub/suspended/request-verification`; json! body, body<br>GC `app\src\ui\suspended_safety_hub.rs:1471`: `/safety-hub/suspended/request-verification`; json! body, body<br>DM `SAFETY_HUB_REQUEST_SUSPENDED_AGE_VERIFICATION` (POST)<br>GIST `SAFETY_HUB_REQUEST_SUSPENDED_AGE_VERIFICATION` | P3 (7) |

## soundboard-sounds (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/soundboard-sounds/:id` | `POST` | DM GIST YG | DM `SOUNDBOARD_SOUND` (?)<br>DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `SOUNDBOARD_SOUND`<br>GIST `FORCE_SEND_PROMPT`<br>YG `SOUNDBOARD_SOUNDS_CATALOG` (added)<br>YG `ENDPOINT_SOUNDBOARD_SOUNDS_CATALOG` (added) | P3 (5) |
| `/api/soundboard-sounds/catalog` | unknown | DM GIST YG | DM `SOUNDBOARD_SOUND` (?)<br>GIST `SOUNDBOARD_SOUND`<br>YG `SOUNDBOARD_SOUNDS_CATALOG` (added)<br>YG `ENDPOINT_SOUNDBOARD_SOUNDS_CATALOG` (added) | P4 (4) |

## sso (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/sso` | `GET` | DM GIST | DM `SSO` (GET)<br>GIST `SSO` | P4 (4) |

## sso-token (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/sso-token` | `GET` | DM GIST | DM `SSO_TOKEN` (GET)<br>GIST `SSO_TOKEN` | P4 (4) |

## sticker-packs (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/sticker-packs/directory-v2/:id` | `GET` | DM GIST | DM `STORE_DIRECTORY_LAYOUT_STICKER_PACKS` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_DIRECTORY_LAYOUT_STICKER_PACKS` | P4 (4) |

## store (12)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/store/applications/:id/assets/:id.:id` | `DELETE` | DM GIST YG | DM `STORE_ASSET` (DELETE)<br>GIST `STORE_ASSET`<br>YG `STORE_ASSET` (added) | P3 (5) |
| `/api/store/directory-layouts/:id` | `GET` | DM GIST YG | DM `STORE_DIRECTORY_LAYOUT` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_DIRECTORY_LAYOUT`<br>YG `STORE_DIRECTORY_LAYOUT` (added) | P3 (5) |
| `/api/store/directory/:id` | `GET` | DM GIST YG | DM `STORE_DIRECTORY` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_DIRECTORY`<br>YG `STORE_DIRECTORY` (added) | P3 (5) |
| `/api/store/email/resend-payment-verification` | `POST` | GC DM GIST | GC `app\src\ui\shop\checkout.rs:494`: `/store/email/resend-payment-verification`; body<br>GC `app\src\ui\nitro_purchase.rs:6364`: `/store/email/resend-payment-verification`; body<br>DM `STORE_EMAIL_RESEND_PAYMENT_VERIFICATION` (POST)<br>GIST `STORE_EMAIL_RESEND_PAYMENT_VERIFICATION` | P3 (7) |
| `/api/store/eulas/:id` | `GET` | DM GIST YG | DM `STORE_EULA` (GET)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_EULA`<br>YG `STORE_EULA` (added) | P3 (5) |
| `/api/store/listings/:id` | `DELETE`/`GET`/`PATCH` | DM GIST YG | DM `STORE_LISTING` (DELETE/GET/PATCH)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_LISTING`<br>YG `STORE_LISTING` (added) | P3 (5) |
| `/api/store/price-tiers` | `GET` | DM GIST | DM `PRICE_TIERS` (GET)<br>GIST `PRICE_TIERS` | P4 (4) |
| `/api/store/published-listings/skus/:id/guild/join` | unknown | DM GIST YG | DM `STORE_PUBLISHED_LISTINGS_SKU_JOIN_GUILD` (?)<br>GIST `STORE_PUBLISHED_LISTINGS_SKU_JOIN_GUILD`<br>YG `STORE_PUBLISHED_LISTINGS_SKU_JOIN_GUILD` (added) | P4 (4) |
| `/api/store/skus/:id` | `GET`/`PATCH` | DM GIST YG | DM `STORE_SKU` (GET/PATCH)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `STORE_SKU`<br>YG `STORE_SKU` (added) | P3 (5) |
| `/api/store/skus/:id/listings` | `GET` | DM GIST YG | DM `STORE_LISTINGS_SKU` (GET)<br>GIST `STORE_LISTINGS_SKU`<br>YG `STORE_LISTINGS_SKU` (added) | P3 (5) |
| `/api/store/skus/:id/public` | unknown | GIST YG | GIST `STORE_SKU_PUBLIC`<br>YG `STORE_SKU_PUBLIC` (added)<br>YG `ENDPOINT_STORE_SKUS_PUBLIC` (added) | P4 (2) |
| `/api/store/skus/:id/purchase` | `GET`/`POST` | GC DM GIST YG | GC `app\src\ui\shop\checkout.rs:447`: `/store/skus/{sku}/purchase`; json! body, body<br>GC `app\src\ui\shop\checkout_review.rs:202`: `/store/skus/{sku_id}/purchase`; json! body, body<br>GC `app\src\ui\shop\data.rs:1889`: `/store/skus/{sku_id}/purchase?gift={gift}`; json! body, body<br>GC `app\src\ui\nitro_purchase.rs:782`: `/store/skus/{sku}/purchase?gift=true&sku_subscription_plan_id={plan_id}&currency={currency}&apply_wallet_balance=false`; json! body, body<br>GC `app\src\ui\nitro_purchase.rs:6809`: `/store/skus/{sku}/purchase`; json! body, body<br>DM `STORE_SKU_PURCHASE` (GET/POST)<br>GIST `STORE_SKU_PURCHASE`<br>YG `STORE_SKU_PURCHASE` (added) | P2 (8) |

## storefront (4)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/storefront/pricing` | unknown | GIST | GIST `STOREFRONT_PRICES` | P4 (1) |
| `/api/storefront/products` | unknown | GIST | GIST `STOREFRONT_PRODUCTS_WITH_SKUS` | P4 (1) |
| `/api/storefront/products/sku/:id` | unknown | GIST | GIST `STOREFRONT_PRODUCT_BY_SKU_ID` | P4 (1) |
| `/api/storefront/promotions/:id/claim` | unknown | GIST YG | GIST `STOREFRONT_PROMOTION_CLAIM`<br>YG `STOREFRONT_PROMOTION_CLAIM` (added)<br>YG `ENDPOINT_STOREFRONT_PROMOTIONS_CLAIM` (added) | P4 (2) |

## streams (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/streams/:id/stream` | `PATCH` | DM GIST | DM `STREAM` (PATCH)<br>GIST `STREAM` | P4 (4) |

## subscription-plans (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/subscription-plans/:id/guild-role-subscription-group-listing` | `GET` | DM GIST | DM `SUBSCRIPTION_PLAN_GUILD_ROLE_GROUP_LISTING` (GET)<br>GIST `SUBSCRIPTION_PLAN_GUILD_ROLE_GROUP_LISTING` | P4 (4) |
| `/api/subscription-plans/:id/subscription-group-listing` | `GET` | DM GIST | DM `SUBSCRIPTION_PLAN_GROUP_LISTING` (GET)<br>GIST `SUBSCRIPTION_PLAN_GROUP_LISTING` | P4 (4) |

## surveys (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/surveys/:id/session` | unknown | none | no evidence | P4 (0) |
| `/api/surveys/:id/session/submit` | unknown | none | no evidence | P4 (0) |

## templates (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/templates/:id/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `LAYOUT_SYSTEM_TEMPLATE` | P4 (3) |
| `/api/templates/:id/icons/:id.:id` | unknown | DM GIST | DM `GUILD_TEMPLATE_ICON` (?)<br>GIST `GUILD_TEMPLATE_ICON` | P4 (3) |

## tenor (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/tenor` | unknown | DM GIST | DM `TENOR_ASSET_PATH` (?)<br>GIST `TENOR_ASSET_PATH` | P4 (3) |

## threads (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/threads/bulk` | unknown | GIST | GIST `THREADS_BULK` | P4 (1) |

## tutorial (3)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/tutorial/indicators` | unknown | DM GIST | DM `TUTORIAL_INDICATORS` (?)<br>GIST `TUTORIAL_INDICATORS` | P4 (3) |
| `/api/tutorial/indicators/:id` | `POST`/`PUT` | GC DM GIST YG | GC `app\src\ui\tutorial_tips.rs:544`: `/tutorial/indicators/{id}`<br>DM `TUTORIAL_INDICATORS_SUPPRESS` (POST/PUT)<br>DM `TUTORIAL_INDICATOR` (PUT)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `TUTORIAL_INDICATORS_SUPPRESS`<br>GIST `TUTORIAL_INDICATOR`<br>YG `TUTORIAL_INDICATOR` (added) | P2 (8) |
| `/api/tutorial/indicators/suppress` | `POST`/`PUT` | GC DM GIST YG | GC `app\src\ui\tutorial_tips.rs:551`: `/tutorial/indicators/suppress`<br>GC `app\src\ui\tutorial_tips.rs:1619`: `/tutorial/indicators/suppress`<br>DM `TUTORIAL_INDICATORS_SUPPRESS` (POST/PUT)<br>DM `TUTORIAL_INDICATOR` (PUT)<br>GIST `TUTORIAL_INDICATORS_SUPPRESS`<br>GIST `TUTORIAL_INDICATOR`<br>YG `TUTORIAL_INDICATOR` (added) | P2 (8) |

## unfurler (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/unfurler/embed-urls` | `POST` | GC DM GIST | GC `app\src\ui\plugin_hooks\show_message_embeds.rs:105`: `/unfurler/embed-urls`; json! body, body<br>DM `UNFURL_EMBED_URLS` (POST)<br>GIST `UNFURL_EMBED_URLS` | P3 (7) |

## user-offer-ids (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/user-offer-ids` | unknown | DM GIST | DM `USER_OFFER_IDS` (?)<br>GIST `USER_OFFER_IDS` | P4 (3) |

## user-offers (4)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/user-offers` | unknown | DM GIST | DM `USER_OFFERS` (?)<br>GIST `USER_OFFERS` | P4 (3) |
| `/api/user-offers/:id/:id` | unknown | DM GIST | DM `UPDATE_USER_OFFER` (?)<br>DM `UPDATE_GAMING_STATS` (?)<br>GIST `UPDATE_USER_OFFER` | P4 (3) |
| `/api/user-offers/create/:id/:id` | unknown | DM GIST | DM `CREATE_USER_OFFER` (?)<br>GIST `CREATE_USER_OFFER` | P4 (3) |
| `/api/user-offers/reverse-trial` | unknown | GIST | GIST `CREATE_REVERSE_TRIAL` | P4 (1) |

## voice (2)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/voice/:id/match-public-key` | `POST` | GC DM GIST YG | GC `app\src\ui\e2ee_verify.rs:92`: `/voice/{user_id}/match-public-key`; json! body, body<br>DM `VOICE_MATCH_PUBLIC_KEY` (POST)<br>GIST `VOICE_MATCH_PUBLIC_KEY`<br>YG `VOICE_MATCH_PUBLIC_KEY` (added) | P2 (8) |
| `/api/voice/public-keys` | `PUT` | DM GIST | DM `VOICE_PUBLIC_KEYS` (PUT)<br>GIST `VOICE_PUBLIC_KEYS` | P4 (4) |

## voice-hangouts (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/voice-hangouts/:id/:id` | unknown | DM GIST | DM `UPDATE_GAMING_STATS` (?)<br>GIST `VOICE_HANGOUT_BANNER` | P4 (3) |

## webapp (non-HTTP) (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id` | unknown | none | no evidence | P4 (0) |

## wishlist (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/wishlist/gift-recommendations` | unknown | GC GIST | GC `app\src\ui\profile_editor\wishlist.rs:23`: `/wishlist/gift-recommendations?application_ids=1096190356233670716&user_ids={user}&max_recommendations=15&localize=true`; body, query params<br>GC `app\src\ui\shop\gift_cta.rs:523`: `/wishlist/gift-recommendations?application_ids[]={application_id}&max_recommendations={max_recommendations}&localize=true`; body, query params<br>GC `app\src\ui\shop\gift_cta.rs:745`: `/wishlist/gift-recommendations?`; body, query params<br>GC `app\src\ui\nitro_purchase.rs:1418`: `/wishlist/gift-recommendations?application_ids=1096190356233670716&user_ids={uid}&max_recommendations=5&localize=true`; body, query params<br>GC `app\src\ui\nitro_purchase.rs:3007`: `/wishlist/gift-recommendations?application_ids=1096190356233670716&user_ids={uid}&max_recommendations=5&localize=true`; body, query params<br>GIST `USER_WISHLIST_RECOMMENDATIONS` | P4 (4) |

## wishlists (1)

| Route | Method | Sources | Shape notes | Priority |
|---|---|---|---|---|
| `/api/wishlists/:id` | `POST` | GC DM GIST | GC `app\src\ui\shop\data.rs:1687`: `/wishlists/{id}?source=user_profile`; query params<br>DM `FORCE_SEND_PROMPT` (POST)<br>DM `SEND_GAMING_STATS` (?)<br>GIST `USER_WISHLIST`<br>GIST `FORCE_SEND_PROMPT` | P3 (7) |

## Routes with no evidence

- `/api/users/@me/badges/:id/acknowledge`
- `/api/conjure/users/@me/projects`
- `/api/game-organizations`
- `/api/games/search`
- `/api/games/trending`
- `/api/surveys/:id/session`
- `/api/surveys/:id/session/submit`
- `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id`

## Data quirks

- `webapp:///billing/premium/subscribe/login-handoff?...` is an app deep link, not an HTTP route; it is kept for completeness and marked non-HTTP.
- `%3A` is an encoded `:` in the source list: `/api/game-organizations/%3Aid` means `/api/game-organizations/:id`; likewise `/api/users/@me/connections/:id/%3Aid/refresh`.
- Several entries carry query strings (`?reward_type=orbs`, `?quest_ids=...`, `?refresh_token=...`); they are matched on the path and the query is preserved in the route key.
- The official preview spec uses `{param}` placeholders; segment matching handles them, but none of the 489 routes are present in it.
- Datamining `allowed_methods` often lists many verbs for one constant (route reuse); the table shows all non-OPTIONS/HEAD verbs rather than guessing the intended one.

## Additional sources

Merged from the split mining fixtures (missing-routes-datamining.json, missing-routes-constants.json, rustcord-missing-routes.json and serein-missing-routes.json) into Test/Spacebar.Server/fixtures/missing-routes-evidence.json. The per-area tables above are the original consolidated compilation and are left intact; the counts in this section supersede the summary and source table at the top of this document (in particular the original-Datamining row, which was 0 from commit notes alone). Existing consolidated entries are preserved verbatim (they remain the prefix of each route array); new entries are appended after them.

Deduplication is by source + path + line + url, plus constant/name where a source carries one. The consolidated xHyroM routes.json, yummygreengrape and gist entries carry no line field (and gist entries carry no path), so those entries were matched on source + path + url + constant/name, with the line taken from the matching fixture entry for keying; when both sides carry a line, the lines must also match. Entries appended by this merge all carry explicit path and line fields.

### Source revisions and coverage after the merge

| Source label in fixture | Revision | Fixture evidence | Routes covered in merged fixture | Entries appended |
|---|---|---|---:|---:|
| xHyroM/discord-datamining routes.json | xHyroM/discord-datamining data/client/routes.json at c2faf65701aeaf71dc179f8ab0bcb256618a7741 (2026-12-10, Applications have been updated); consolidated entries already present at 4e44d7f4bb9a74c0cfec2ab3d7fcab4b5b4b8a8d (2026-12-04) | 276 entries, 274 routes (datamining fixture) | 298 | 0 (276 skipped as duplicates) |
| xHyroM/discord-datamining routes.js | xHyroM/discord-datamining data/client/channels/canary/web/scripts/routes.js at c2faf65701aeaf71dc179f8ab0bcb256618a7741 (2026-12-10) | 117 entries, 117 routes | 117 | 117 |
| yummygreengrape apis.json | yummygreengrape/discord-datamining data/web/apis.json at 004c089e4e33b76bf80d5e50db7c85d10724bad3 (2026-12-10) | 291 entries, 222 routes (datamining fixture) | 237 | 0 (291 skipped as duplicates) |
| Discord-Datamining current.js (original Datamining) | Discord-Datamining/Discord-Datamining at fa0afd51c7c059d36d0efb3459e219a17557110c (2026-12-10, build 692151), file current.js line 23 | 478 entries, 478 routes (constants fixture) | 478 | 478 |
| hackermondev gist (constants fixture) | hackermondev gist 5c928ca12b4f4e6320100b11f798c23b at c0a2cb3648510d2c0f6caf268a1bed0fbb202c0c (updated 2026-10-30), file api endpoints.md | 460 entries, 463 constant/fragment pairs after splitting 3 comma-joined pairs | 471 (470 before the merge, plus 1 below) | 1 (462 skipped as duplicates) |
| rustcord | VRonGitHub/RustCord at 52c59b7f9c3e8fc22393641dd124f5f67534c46b (mined 2026-12-10, shallow clone) | 9 evidence entries, 7 routes | 7 | 9 |
| serein | ViceVerse-cz/Serein at 41b857bd197cb3079d63a5b47f620d285cde8907 (shallow clone) | 11 matches, 17 evidence sites | 11 | 17 |
| gravecord (unchanged) | LoreanXavier/gravecord main, call-site excerpts in docs/parity/gravecord-missing-routes.md | 174 entries, 108 routes | 108 | 0 |

Merged summary (fixture summary object): 489 missing routes; 2041 evidence entries (1419 before, +622 appended, 1029 candidate entries skipped as duplicates); routes with 0 / 1 / 2+ entries are 0 / 4 / 485, and routes with 0 / 1 / 2+ distinct source labels are also 0 / 4 / 485. The 4 single-source routes after the merge are:

- /api/guilds/:id/products/listings/:id (xHyroM/discord-datamining routes.json)
- /api/guilds/:id/role-subscriptions/group-listings/:id (xHyroM/discord-datamining routes.json)
- /api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id (xHyroM/discord-datamining routes.json)
- webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id (xHyroM/discord-datamining routes.js)

newEvidence and newEvidenceBeyondGravecord are 381: routes that have evidence in the merged fixture but no Gravecord evidence (489 minus the 108 Gravecord-covered routes; this matches the datamining fixture count of new evidence beyond Gravecord). Separately, 481 routes gained at least one appended entry in this merge, and 8 routes gained their first evidence (next section). The official openapi_preview source still covers 0 of the 489 routes.

### Datamining: xHyroM and yummygreengrape

The datamining fixture cross-references all 489 routes against xHyroM routes.json at c2faf65701aeaf71dc179f8ab0bcb256618a7741, the xHyroM canary routes.js bundle at the same commit, and yummygreengrape apis.json at 004c089e4e33b76bf80d5e50db7c85d10724bad3. It holds 684 evidence entries in total (276 routes.json, 291 apis.json and 117 routes.js) and matches every route by at least one of those sources or the Gravecord baseline (381 routes beyond Gravecord, 0 unmatched).

All 276 routes.json entries and all 291 apis.json entries were already represented in the consolidated fixture under the same source, path, url and constant/name (routes.json at the earlier 4e44d7f4bb9a74c0cfec2ab3d7fcab4b5b4b8a8d revision), so they were deduplicated rather than appended; their line numbers remain in missing-routes-datamining.json. The 117 canary routes.js entries are from a file that was not in the consolidated fixture and were all appended. With routes.js included, xHyroM evidence (routes.json or routes.js) covers 397 routes in the merged fixture; 99 of the 117 routes.js routes had no xHyroM routes.json entry before. Only 3 routes.js routes are not also covered by original Datamining: /api/game-organizations/%3Aid, /api/users/@me/connections/:id/%3Aid/refresh and the webapp login-handoff deep link.

Routes gaining xHyroM routes.js evidence (117):

- /api/ads/creatives/:id/preview/delivery-state
- /api/ads/creatives/preview/delivery-state
- /api/ads/ios-attributions/sign-payload
- /api/age-verification/google-wallet/request
- /api/age-verification/google-wallet/verify
- /api/age-verification/methods
- /api/age-verification/suspended/methods
- /api/ai/fix-grammar
- /api/ai/summarize-thread/:id
- /api/ai/text-transform
- /api/ai/title
- /api/ai/translate
- /api/apex/experiments/metadata
- /api/applications/non-games/detectable
- /api/auth/one-time-login
- /api/billing/apple/acom-subscriptions/migrate
- /api/billing/gift-card/redeem
- /api/billing/gift-card/view
- /api/billing/orders
- /api/billing/store-country
- /api/checkpoint
- /api/checkpoint/complete
- /api/checkpoint/reset
- /api/clips/autoclips/game-capabilities/:id
- /api/clips/module-assets
- /api/conference-mode/:id/channels
- /api/conference-mode/channels/:id
- /api/conference-mode/channels/:id/users
- /api/conference-mode/conference
- /api/conference-mode/events
- /api/conference-mode/guilds
- /api/conjure/applications/:id/channels
- /api/conjure/project-limit
- /api/conjure/projects
- /api/conjure/projects/:id
- /api/conjure/projects/:id/preview-dm
- /api/conjure/projects/:id/publish
- /api/conjure/projects/:id/publish-preview
- /api/conjure/projects/:id/remix-ticket
- /api/conjure/projects/:id/unpublish
- /api/conjure/projects/:id/ws-ticket
- /api/conjure/users/@me/projects
- /api/conjuring/projects/:id/ack/:id
- /api/debug/applied-boosts/ends-at
- /api/discoverable-guilds/mobile-game-communities
- /api/emoji-packs
- /api/family-center/:id/consents
- /api/family-center/:id/restricted-schedule/rule
- /api/family-center/:id/restricted-schedule/rules/:id
- /api/family-center/:id/settings-and-consents
- /api/family-center/:id/settings-proto
- /api/family-center/share-iar-with-parents
- /api/game-organization-invites/:id
- /api/game-organization-invites/:id/characters
- /api/game-organization-invites/:id/join
- /api/game-organizations
- /api/game-organizations/%3Aid
- /api/game-organizations/:id/:id/invites
- /api/game-organizations/invitable/@me
- /api/game-organizations/linkable/@me/:id
- /api/games/search
- /api/games/trending
- /api/generated-pools/:id
- /api/generated-pools/@me
- /api/giphy
- /api/guild-space/:id/banner/:id.:id
- /api/guild-space/:id/image-text-widget/:id/:id.:id
- /api/holidays/redeem-prize
- /api/index/servers/:id
- /api/klipy
- /api/layouts/:id/:id
- /api/mod-report/:id/close
- /api/mod-report/:id/reopen
- /api/oauth2/account-linking-achievement
- /api/orbs-arcade/games/:id/enrollment
- /api/orbs-arcade/games/:id/reset
- /api/orbs-arcade/games/:id/rewards/claim
- /api/orbs-arcade/games/@me
- /api/partner-sdk/applications/:id/application-storefront
- /api/partner-sdk/applications/:id/storefront/skus/:id
- /api/partner-sdk/guilds/:id/application-storefront
- /api/partner-sdk/guilds/:id/application-storefront/announcement
- /api/partner-sdk/guilds/:id/application-storefront/skus/:id
- /api/platform-application
- /api/private/clip-feedback
- /api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id
- /api/quests/reset-recent-quest-completions
- /api/reporting/unauthenticated/capabilities
- /api/roblox-applications-supplemental-data
- /api/safety-flows/resend/email/reverification/pincode
- /api/safety-flows/task
- /api/storefront/pricing
- /api/storefront/products
- /api/storefront/products/sku/:id
- /api/surveys/:id/session
- /api/surveys/:id/session/submit
- /api/templates/:id/:id
- /api/threads/bulk
- /api/user-offers/reverse-trial
- /api/users/@me/affinities/v2/channels
- /api/users/@me/age-verification/check
- /api/users/@me/age-verification/reset
- /api/users/@me/badges/:id/acknowledge
- /api/users/@me/billing/payment-source-creation-context
- /api/users/@me/billing/stripe/payment-elements/setup-intents
- /api/users/@me/connections/:id/%3Aid/refresh
- /api/users/@me/embedded-survey/action
- /api/users/@me/notification-settings/muted-games
- /api/users/@me/premium-group/invites
- /api/users/@me/premium-group/membership
- /api/users/@me/unclaimed-games
- /api/users/@me/valid-collectibles-gift-recipients-batch
- /api/users/@me/wishlist/items
- /api/voice-hangouts/:id/:id
- /api/wishlist/gift-recommendations
- /api/wishlists/:id
- webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id

### Original Datamining and the gist constants fixture

The constants fixture mined Discord-Datamining/Discord-Datamining current.js at fa0afd51c7c059d36d0efb3459e219a17557110c (2026-12-10, build 692151): 478 routes have a current.js fragment (all at current.js:23, constant unknown, method unknown in that source). Those 478 entries were appended under the Discord-Datamining current.js source label, which is the ORIG coverage in the merged summary. The 11 routes with no original-Datamining entry are:

- /api/billing/popup-bridge/:id/callback/:id/:id
- /api/content-inventory/users/@me?refresh_token=:id
- /api/game-organizations/%3Aid
- /api/guilds/:id/products/listings/:id
- /api/guilds/:id/role-subscriptions/group-listings/:id
- /api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id
- /api/users/:id/sessions/:id/activities/:id/metadata
- /api/users/@me/achievements/list?reward_type=orbs
- /api/users/@me/connections/:id/%3Aid/refresh
- /api/users/@me/notification-center/items/:id
- webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id

The gist half of the constants fixture (hackermondev gist at c0a2cb3648510d2c0f6caf268a1bed0fbb202c0c) was already represented in the consolidated fixture: 462 of its 463 constant/fragment pairs (3 entries in the fixture use comma-joined pairs for two constants sharing a path, which split back onto the separate consolidated gist entries) duplicate existing gist entries. The one new gist entry is /api/users/@me/billing/subscriptions/:id/reward-eligibility (api endpoints.md:447, constant Billing_SUBSCRIPTION_REWARD_ELIGIBILITY), taking gist coverage from 470 to 471 routes.

### RustCord

RustCord (VRonGitHub/RustCord at 52c59b7f9c3e8fc22393641dd124f5f67534c46b) matched 7 of the 489 routes with 9 evidence entries; all 9 were appended. Three routes are new evidence beyond Gravecord: /api/users/@me/connections/:id/%3Aid/refresh (shape match: RustCord interpolates two parameters where the missing-route list has a literal encoded parameter), /api/entitlements/gift-codes/:id and /api/entitlements/gift-codes/:id/redeem. The other 4 routes corroborate Gravecord.

| Route | RustCord site | Method | Gravecord |
|---|---|---|---|
| /api/users/@me/affinities/v2/users | apps/rustcord/src/ui/invite.rs:110 | GET | yes (corroboration) |
| /api/users/@me/connections/:id/%3Aid/refresh | apps/rustcord/src/ui/connections.rs:412 | POST | no (new) |
| /api/guilds/:id/skus/:id | apps/rustcord/src/ui/boosts.rs:1583 | POST (enable) / DELETE (disable, line 1592) | yes (corroboration) |
| /api/guilds/:id/skus/:id | apps/rustcord/src/ui/boosts.rs:1592 | DELETE | yes (corroboration) |
| /api/quests/:id/enroll | crates/discord/src/http.rs:1044 | POST | yes (corroboration) |
| /api/quests/:id/video-progress | apps/rustcord/src/ui/store.rs:275 | POST | yes (corroboration) |
| /api/quests/:id/video-progress | apps/rustcord/src/ui/store.rs:290 | POST | yes (corroboration) |
| /api/entitlements/gift-codes/:id | apps/rustcord/src/ui/settings.rs:2169 | GET | no (new) |
| /api/entitlements/gift-codes/:id/redeem | apps/rustcord/src/ui/settings.rs:2218 | POST | no (new) |

### Serein

Serein (ViceVerse-cz/Serein at 41b857bd197cb3079d63a5b47f620d285cde8907) has no exact REST route match in the 489: its 2 exact normalized matches are CDN asset URL builders (guild member avatars and banners, 4 code sites, fetched as image bytes, not REST calls), and its other 9 matches are curated parent-prefix relations (a Serein parent route exists, the missing subroute does not), covering 13 further code sites. All 17 evidence sites were appended as serein entries (11 routes). Of the parent-prefix routes, 6 are new evidence beyond Gravecord and 3 are Gravecord-corroborated; with the 2 exact CDN routes, 8 of the 11 Serein routes have no Gravecord coverage.

| Route | Kind | Gravecord covered | Serein sites |
|---|---|---|---|
| /api/guilds/:id/users/:id/avatars/:id.:id | exact-normalized | no | apps\desktop\src\avatars.rs:806; crates\ui\src\profiles.rs:4216 |
| /api/guilds/:id/users/:id/banners/:id.:id | exact-normalized | no | apps\desktop\src\avatars.rs:794; crates\model\src\profile.rs:607 |
| /api/users/@me/channels/group-dm-shell | parent-prefix | no | crates\discord-api\src\user_actions.rs:23; crates\discord-api\src\user_actions.rs:66; crates\discord-api\src\restrictions.rs:25 |
| /api/users/@me/badges/:id/acknowledge | parent-prefix | no | crates\discord-api\src\badges.rs:55 |
| /api/users/@me/guilds/:id/member/ack-dm-upsell-settings | parent-prefix | yes | crates\discord-api\src\server_actions.rs:185 |
| /api/guilds/:id/integrations/:id/sync | parent-prefix | no | crates\discord-api\src\server_integrations.rs:202 |
| /api/guilds/:id/onboarding/allowed-applications | parent-prefix | no | crates\discord-api\src\onboarding.rs:42 |
| /api/guilds/:id/roles/:id/connections/assign | parent-prefix | no | crates\discord-api\src\server_roles.rs:93; crates\discord-api\src\server_roles.rs:121 |
| /api/guilds/:id/roles/:id/connections/eligibility | parent-prefix | yes | crates\discord-api\src\server_roles.rs:93; crates\discord-api\src\server_roles.rs:121 |
| /api/guilds/:id/roles/:id/connections/unassign | parent-prefix | yes | crates\discord-api\src\server_roles.rs:121 |
| /api/auth/login/generated-user/:id | parent-prefix | no | crates\discord-api\src\login.rs:378 |

### Routes gaining first evidence

Eight routes had no evidence in the consolidated fixture before this merge. All eight now have evidence: seven gained both an xHyroM routes.js entry and an original-Datamining entry, /api/users/@me/badges/:id/acknowledge also gained a Serein parent-prefix entry (crates\discord-api\src\badges.rs:55, the badge catalog; the acknowledge subroute itself is not implemented in Serein), and the webapp login-handoff deep link gained only its routes.js entry (it is an app deep link, not an HTTP route).

| Route | Sources gained |
|---|---|
| /api/conjure/users/@me/projects | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/game-organizations | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/games/search | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/games/trending | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/surveys/:id/session | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/surveys/:id/session/submit | xHyroM/discord-datamining routes.js, Discord-Datamining current.js |
| /api/users/@me/badges/:id/acknowledge | xHyroM/discord-datamining routes.js, Discord-Datamining current.js, serein |
| webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id | xHyroM/discord-datamining routes.js |

In total 481 routes gained at least one appended entry from the datamining, constants, RustCord or Serein fixtures. The 8 routes that gained nothing (their consolidated evidence was already complete under the dedupe above, and no new-source entry applies) are:

- /api/billing/popup-bridge/:id/callback/:id/:id
- /api/content-inventory/users/@me?refresh_token=:id
- /api/guilds/:id/products/listings/:id
- /api/guilds/:id/role-subscriptions/group-listings/:id
- /api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id
- /api/users/:id/sessions/:id/activities/:id/metadata
- /api/users/@me/achievements/list?reward_type=orbs
- /api/users/@me/notification-center/items/:id

Full per-route evidence, including file and line for every appended entry, is in Test/Spacebar.Server/fixtures/missing-routes-evidence.json; the split fixtures (missing-routes-datamining.json, missing-routes-constants.json, rustcord-missing-routes.json, serein-missing-routes.json) are retained unchanged.

