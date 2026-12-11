# Missing routes mined from discord-datamining

Research cross-reference for the 489 routes in `missing-segwise.json` (Segwise client extraction) against two public Discord client datamining repos. No server code was changed.

## Identity

| Source | Commit | Commit date / note | Files used | Route inventory size |
|---|---|---|---|---|
| [xHyroM/discord-datamining](https://github.com/xHyroM/discord-datamining) | `c2faf65701aeaf71dc179f8ab0bcb256618a7741` | 2026-12-10 15:54 UTC — “📱 Applications have been updated” | `data/client/routes.json`; `data/client/channels/canary/web/scripts/routes.js` | 705 entries in `routes.json`; canary `routes.js` is a 27.4 MB scraped bundle |
| [yummygreengrape/discord-datamining](https://github.com/yummygreengrape/discord-datamining) | `004c089e4e33b76bf80d5e50db7c85d10724bad3` | 2026-12-11 03:46 +0900 — “Update Canary Data: 7bd6021dc9704fadb748b4533ab65a0b43e414e0” | `data/web/apis.json` (also `meta.json`, `latest_changes.json`, `experiments.json`) | 680 endpoint records, 520 unique normalized paths |

`experiments.json` in both repos was checked: it contains experiment `data`/`rollout` objects only, with no route/url/endpoint fields, so it contributes no route facts here. `data/web/strings.en.json` was not needed because the route bundles carried the exact strings.

## Method and normalization

- Missing routes are written with the `/api` prefix; both sources list routes relative to the API base, so `/api` is stripped before comparison.
- Every `:param` / `:id` / `{...}` path segment is normalized to a wildcard, `%3A` is decoded to `:`, query strings are dropped, and matching is case-insensitive. `/api/ads/creatives/:id/preview/delivery-state` and `/api/ads/creatives/preview/delivery-state` therefore stay distinct, as they should.
- `routes.json` parameter names are literally `:param` (the client bundle minifies them); `apis.json` also uses `:param`. The scraped `routes.js` bundle preserves the original template expressions (minified to `e`, `t`, `n`, ...).
- Methods are only recorded where the source states them (`allowed_methods` in `routes.json`). `apis.json` and `routes.js` carry no HTTP method, and no request body hints were found in any of these files, so those fields are marked **unknown**.

## Match table: xHyroM `data/client/routes.json`

All rows: repo xHyroM/discord-datamining, commit `c2faf65701aeaf71dc179f8ab0bcb256618a7741`, file `data/client/routes.json`. Line numbers are 1-based.

| Missing route | file:line | Exact route string | Method(s) | Parameters |
|---|---|---|---|---|
| `/api/activities` | `data/client/routes.json:131` | `/activities` | OPTIONS, POST | none |
| `/api/activities/statistics/applications/:id` | `data/client/routes.json:123` | `/activities/statistics/applications/:param` | GET, HEAD, OPTIONS | :param |
| `/api/age-verification/verify` | `data/client/routes.json:1659` | `/age-verification/verify` | OPTIONS, POST | none |
| `/api/application-directory/applications/:id/embed` | `data/client/routes.json:4245` | `/application-directory/applications/:param/embed` | GET, HEAD, OPTIONS | :param |
| `/api/application-directory/collection-items/:id/:id.:id` | `data/client/routes.json:4285` | `/application-directory/collection-items/:param/:param.:param` | unknown | :param, :param, :param |
| `/api/applications-with-assets` | `data/client/routes.json:3784` | `/applications-with-assets` | GET, HEAD, OPTIONS | none |
| `/api/applications/:id/app-assets/:id.:id` | `data/client/routes.json:2992` | `/applications/:param/app-assets/:param.:param` | unknown | :param, :param, :param |
| `/api/applications/:id/app-icons/:id.png` | `data/client/routes.json:1999` | `/applications/:param/app-icons/:param.png` | unknown | :param, :param |
| `/api/applications/:id/branches` | `data/client/routes.json:2027` | `/applications/:param/branches` | GET, HEAD, OPTIONS, POST | :param |
| `/api/applications/:id/branches/:id/builds/:id/size` | `data/client/routes.json:2758` | `/applications/:param/branches/:param/builds/:param/size` | OPTIONS, POST | :param, :param, :param |
| `/api/applications/:id/branches/:id/builds/live` | `data/client/routes.json:2750` | `/applications/:param/branches/:param/builds/live` | GET, HEAD, OPTIONS | :param, :param |
| `/api/applications/:id/branches/:id/storage` | `data/client/routes.json:3004` | `/applications/:param/branches/:param/storage` | unknown | :param, :param |
| `/api/applications/:id/managed-links/:id` | `data/client/routes.json:2929` | `/applications/:param/managed-links/:param` | DELETE, GET, HEAD, OPTIONS, PATCH | :param, :param |
| `/api/applications/:id/payment-payout-groups` | `data/client/routes.json:4041` | `/applications/:param/payment-payout-groups` | GET, HEAD, OPTIONS | :param |
| `/api/applications/:id/store-layout` | `data/client/routes.json:5011` | `/applications/:param/store-layout` | GET, HEAD, OPTIONS, POST | :param |
| `/api/applications/:id/subscription-group-listings/:id` | `data/client/routes.json:4427` | `/applications/:param/subscription-group-listings/:param` | DELETE, GET, HEAD, OPTIONS | :param, :param |
| `/api/applications/:id/transfer` | `data/client/routes.json:3792` | `/applications/:param/transfer` | OPTIONS, POST | :param |
| `/api/applications/storefront/interactions/premium-button/:id` | `data/client/routes.json:2810` | `/applications/storefront/interactions/premium-button/:param` | GET, HEAD, OPTIONS | :param |
| `/api/applications/trending/global` | `data/client/routes.json:2790` | `/applications/trending/global` | unknown | none |
| `/api/auth/authorize-ip` | `data/client/routes.json:1863` | `/auth/authorize-ip` | OPTIONS, POST | none |
| `/api/auth/register/phone` | `data/client/routes.json:1737` | `/auth/register/phone` | OPTIONS, POST | none |
| `/api/auth/revert` | `data/client/routes.json:5058` | `/auth/revert` | OPTIONS, POST | none |
| `/api/auth/sessions/debug/notifications` | `data/client/routes.json:4399` | `/auth/sessions/debug/notifications` | OPTIONS, POST | none |
| `/api/avatar-decoration-presets/:id.:id` | `data/client/routes.json:857` | `/avatar-decoration-presets/:param.:param` | unknown | :param, :param |
| `/api/avatars/:id/archived/:id/:id.:id` | `data/client/routes.json:849` | `/avatars/:param/archived/:param/:param.:param` | unknown | :param, :param, :param, :param |
| `/api/badge-icons/:id.png` | `data/client/routes.json:4648` | `/badge-icons/:param.png` | unknown | :param |
| `/api/billing/apple/apply-receipt` | `data/client/routes.json:2588` | `/billing/apple/apply-receipt` | OPTIONS, POST | none |
| `/api/billing/apple/jwt-token` | `data/client/routes.json:2606` | `/billing/apple/jwt-token` | OPTIONS, POST | none |
| `/api/billing/apple/subscriptions/:id` | `data/client/routes.json:2595` | `/billing/apple/subscriptions/:param` | unknown | :param |
| `/api/billing/popup-bridge/:id` | `data/client/routes.json:2534` | `/billing/popup-bridge/:param` | OPTIONS, POST | :param |
| `/api/billing/popup-bridge/:id/callback` | `data/client/routes.json:2541` | `/billing/popup-bridge/:param/callback` | OPTIONS, POST | :param |
| `/api/billing/popup-bridge/:id/callback/:id/:id` | `data/client/routes.json:2548` | `/billing/popup-bridge/:param/callback/:param/:param` | GET, HEAD, OPTIONS | :param, :param, :param |
| `/api/billing/verify-purchase-request` | `data/client/routes.json:1870` | `/billing/verify-purchase-request` | OPTIONS, POST | none |
| `/api/branches` | `data/client/routes.json:2765` | `/branches` | OPTIONS, POST | none |
| `/api/captcha/decider` | `data/client/routes.json:1648` | `/captcha/decider` | OPTIONS, POST | none |
| `/api/channels/:id/add-safety-warning` | `data/client/routes.json:4949` | `/channels/:param/add-safety-warning` | OPTIONS, POST | :param |
| `/api/channels/:id/application-commands/search` | `data/client/routes.json:4205` | `/channels/:param/application-commands/search` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/convert` | `data/client/routes.json:1134` | `/channels/:param/convert` | unknown | :param |
| `/api/channels/:id/custom-call-sounds` | `data/client/routes.json:4413` | `/channels/:param/custom-call-sounds` | OPTIONS, POST | :param |
| `/api/channels/:id/directory-entries/counts` | `data/client/routes.json:3734` | `/channels/:param/directory-entries/counts` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/directory-entries/list` | `data/client/routes.json:3742` | `/channels/:param/directory-entries/list` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/directory-entries/search` | `data/client/routes.json:3726` | `/channels/:param/directory-entries/search` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/directory-entry/:id` | `data/client/routes.json:3715` | `/channels/:param/directory-entry/:param` | DELETE, GET, HEAD, OPTIONS, PATCH, POST | :param, :param |
| `/api/channels/:id/follower-message-stats` | `data/client/routes.json:1186` | `/channels/:param/follower-message-stats` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/icons/:id.jpg` | `data/client/routes.json:1130` | `/channels/:param/icons/:param.jpg` | unknown | :param, :param |
| `/api/channels/:id/integrations/:id` | `data/client/routes.json:1198` | `/channels/:param/integrations/:param` | DELETE, OPTIONS | :param, :param |
| `/api/channels/:id/linked-lobby` | `data/client/routes.json:3422` | `/channels/:param/linked-lobby` | DELETE, OPTIONS | :param |
| `/api/channels/:id/media-post-preview` | `data/client/routes.json:4017` | `/channels/:param/media-post-preview` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/safety-warning/report-false-positive` | `data/client/routes.json:4963` | `/channels/:param/safety-warning/report-false-positive` | OPTIONS, POST | :param |
| `/api/channels/:id/safety-warnings` | `data/client/routes.json:4956` | `/channels/:param/safety-warnings` | DELETE, OPTIONS | :param |
| `/api/channels/:id/safety-warnings/ack` | `data/client/routes.json:1205` | `/channels/:param/safety-warnings/ack` | OPTIONS, POST | :param |
| `/api/channels/:id/store-listing` | `data/client/routes.json:1148` | `/channels/:param/store-listing` | GET, HEAD, OPTIONS | :param |
| `/api/channels/:id/store-listing/entitlement-grant` | `data/client/routes.json:1164` | `/channels/:param/store-listing/entitlement-grant` | OPTIONS, POST | :param |
| `/api/channels/:id/store-listings/:id` | `data/client/routes.json:1156` | `/channels/:param/store-listings/:param` | GET, HEAD, OPTIONS | :param, :param |
| `/api/connections/:id/link-dispatch-auth-callback` | `data/client/routes.json:1593` | `/connections/:param/link-dispatch-auth-callback` | OPTIONS, POST | :param |
| `/api/consoles/:id/devices` | `data/client/routes.json:4475` | `/consoles/:param/devices` | GET, HEAD, OPTIONS | :param |
| `/api/consoles/:id/devices/:id/commands` | `data/client/routes.json:4483` | `/consoles/:param/devices/:param/commands` | OPTIONS, POST | :param, :param |
| `/api/consoles/:id/devices/:id/commands/:id` | `data/client/routes.json:4490` | `/consoles/:param/devices/:param/commands/:param` | DELETE, OPTIONS | :param, :param, :param |
| `/api/consoles/connect-request` | `data/client/routes.json:4461` | `/consoles/connect-request` | OPTIONS, POST | none |
| `/api/consoles/connect-request/:id` | `data/client/routes.json:4468` | `/consoles/connect-request/:param` | DELETE, OPTIONS | :param |
| `/api/consoles/xbox-handoff` | `data/client/routes.json:1600` | `/consoles/xbox-handoff` | GET, HEAD, OPTIONS | none |
| `/api/content-inventory/users/@me/applications/:id` | `data/client/routes.json:5000` | `/content-inventory/users/@me/applications/:param` | OPTIONS, PATCH | :param |
| `/api/content-inventory/users/@me/outbox/entries/id/:id/history` | `data/client/routes.json:4986` | `/content-inventory/users/@me/outbox/entries/id/:param/history` | DELETE, OPTIONS | :param |
| `/api/content-inventory/users/@me/spotify` | `data/client/routes.json:4993` | `/content-inventory/users/@me/spotify` | OPTIONS, POST | none |
| `/api/content-inventory/users/@me?refresh_token=:id` | `data/client/routes.json:4970` | `/content-inventory/users/@me?refresh_token=:param` | GET, HEAD, OPTIONS | :param |
| `/api/debug-logs/:id/:id` | `data/client/routes.json:1906` | `/debug-logs/:param/:param` | OPTIONS, POST | :param, :param |
| `/api/debug-logs/multi/:id` | `data/client/routes.json:1913` | `/debug-logs/multi/:param` | OPTIONS, POST | :param |
| `/api/emojis/:id.:id` | `data/client/routes.json:556` | `/emojis/:param.:param` | unknown | :param, :param |
| `/api/entitlements/gift-codes/:id` | `data/client/routes.json:3064` | `/entitlements/gift-codes/:param` | GET, HEAD, OPTIONS | :param |
| `/api/entitlements/gift-codes/:id/redeem` | `data/client/routes.json:3072` | `/entitlements/gift-codes/:param/redeem` | OPTIONS, POST | :param |
| `/api/entitlements/partner-promotions/:id` | `data/client/routes.json:3079` | `/entitlements/partner-promotions/:param` | OPTIONS, POST | :param |
| `/api/family-center/:id/activity` | `data/client/routes.json:4576` | `/family-center/:param/activity` | GET, HEAD, OPTIONS | :param |
| `/api/family-center/@me/link-code` | `data/client/routes.json:4611` | `/family-center/@me/link-code` | GET, HEAD, OPTIONS | none |
| `/api/family-center/more-activity/:id/:id/:id/:id` | `data/client/routes.json:4592` | `/family-center/more-activity/:param/:param/:param/:param` | GET, HEAD, OPTIONS | :param, :param, :param, :param |
| `/api/family-center/teen-user/:id` | `data/client/routes.json:4619` | `/family-center/teen-user/:param` | unknown | :param |
| `/api/friend-finder/find-friends` | `data/client/routes.json:1234` | `/friend-finder/find-friends` | OPTIONS, POST | none |
| `/api/friend-suggestions` | `data/client/routes.json:1241` | `/friend-suggestions` | GET, HEAD, OPTIONS | none |
| `/api/friend-suggestions/:id` | `data/client/routes.json:1249` | `/friend-suggestions/:param` | DELETE, OPTIONS | :param |
| `/api/game-invite/@me` | `data/client/routes.json:4945` | `/game-invite/@me` | unknown | none |
| `/api/game-invite/@me/:id` | `data/client/routes.json:4941` | `/game-invite/@me/:param` | unknown | :param |
| `/api/google-play/downgrade-subscription` | `data/client/routes.json:2678` | `/google-play/downgrade-subscription` | OPTIONS, POST | none |
| `/api/google-play/validate-purchase` | `data/client/routes.json:2685` | `/google-play/validate-purchase` | OPTIONS, POST | none |
| `/api/google-play/verify-purchase-token` | `data/client/routes.json:2671` | `/google-play/verify-purchase-token` | OPTIONS, POST | none |
| `/api/gravity-content` | `data/client/routes.json:1328` | `/gravity-content` | OPTIONS, POST | none |
| `/api/gravity-custom-channel-scores` | `data/client/routes.json:1342` | `/gravity-custom-channel-scores` | GET, HEAD, OPTIONS | none |
| `/api/gravity-custom-guild-score` | `data/client/routes.json:1335` | `/gravity-custom-guild-score` | OPTIONS, PUT | none |
| `/api/gravity-recommended-guilds` | `data/client/routes.json:1316` | `/gravity-recommended-guilds` | GET, HEAD, OPTIONS | none |
| `/api/gravity-topic-guilds` | `data/client/routes.json:1361` | `/gravity-topic-guilds` | OPTIONS, POST | none |
| `/api/guild-events` | `data/client/routes.json:3549` | `/guild-events` | unknown | none |
| `/api/guild-events/:id/images/:id.:id` | `data/client/routes.json:3563` | `/guild-events/:param/images/:param.:param` | unknown | :param, :param, :param |
| `/api/guilds/:id/avatars/:id.:id` | `data/client/routes.json:619` | `/guilds/:param/avatars/:param.:param` | unknown | :param, :param, :param |
| `/api/guilds/:id/banners/:id.:id` | `data/client/routes.json:592` | `/guilds/:param/banners/:param.:param` | unknown | :param, :param, :param |
| `/api/guilds/:id/creator-monetization/accept-new-terms` | `data/client/routes.json:3983` | `/guilds/:param/creator-monetization/accept-new-terms` | unknown | :param |
| `/api/guilds/:id/creator-monetization/accept-new-terms-demonetized` | `data/client/routes.json:3987` | `/guilds/:param/creator-monetization/accept-new-terms-demonetized` | OPTIONS, POST | :param |
| `/api/guilds/:id/creator-monetization/accept-terms` | `data/client/routes.json:3941` | `/guilds/:param/creator-monetization/accept-terms` | OPTIONS, POST | :param |
| `/api/guilds/:id/creator-monetization/enable-requests` | `data/client/routes.json:3919` | `/guilds/:param/creator-monetization/enable-requests` | OPTIONS, POST | :param |
| `/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms` | `data/client/routes.json:3934` | `/guilds/:param/creator-monetization/enable-requests/:param/accept-terms` | OPTIONS, POST | :param, :param |
| `/api/guilds/:id/creator-monetization/marketing/onboarding` | `data/client/routes.json:3964` | `/guilds/:param/creator-monetization/marketing/onboarding` | GET, HEAD, OPTIONS | :param |
| `/api/guilds/:id/creator-monetization/ownership-transfer/onboarding` | `data/client/routes.json:3976` | `/guilds/:param/creator-monetization/ownership-transfer/onboarding` | OPTIONS, POST | :param |
| `/api/guilds/:id/creator-monetization/remove-monetization` | `data/client/routes.json:3994` | `/guilds/:param/creator-monetization/remove-monetization` | OPTIONS, POST | :param |
| `/api/guilds/:id/creator-monetization/requirements` | `data/client/routes.json:3926` | `/guilds/:param/creator-monetization/requirements` | GET, HEAD, OPTIONS | :param |
| `/api/guilds/:id/creator-monetization/restrictions` | `data/client/routes.json:3948` | `/guilds/:param/creator-monetization/restrictions` | GET, HEAD, OPTIONS | :param |
| `/api/guilds/:id/directory-entries/broadcast` | `data/client/routes.json:3750` | `/guilds/:param/directory-entries/broadcast` | GET, HEAD, OPTIONS | :param |
| `/api/guilds/:id/discovery-splashes/:id.jpg` | `data/client/routes.json:588` | `/guilds/:param/discovery-splashes/:param.jpg` | unknown | :param, :param |
| `/api/guilds/:id/home-headers/:id.jpg` | `data/client/routes.json:643` | `/guilds/:param/home-headers/:param.jpg` | unknown | :param, :param |
| `/api/guilds/:id/icons/:id.:id` | `data/client/routes.json:465` | `/guilds/:param/icons/:param.:param` | unknown | :param, :param, :param |
| `/api/guilds/:id/integrations/:id/sync` | `data/client/routes.json:276` | `/guilds/:param/integrations/:param/sync` | OPTIONS, POST | :param, :param |
| `/api/guilds/:id/onboarding-prompts/:id` | `data/client/routes.json:404` | `/guilds/:param/onboarding-prompts/:param` | DELETE, OPTIONS | :param, :param |
| `/api/guilds/:id/premium/subscriptions/:id` | `data/client/routes.json:2342` | `/guilds/:param/premium/subscriptions/:param` | DELETE, OPTIONS | :param, :param |
| `/api/guilds/:id/products/attachments` | `data/client/routes.json:3851` | `/guilds/:param/products/attachments` | OPTIONS, POST | :param |
| `/api/guilds/:id/products/listings/:id` | `data/client/routes.json:4056` | `/guilds/:param/products/listings/:param` | DELETE, GET, HEAD, OPTIONS, PATCH | :param, :param |
| `/api/guilds/:id/products/listings/:id/attachments/:id/download` | `data/client/routes.json:4066` | `/guilds/:param/products/listings/:param/attachments/:param/download` | OPTIONS, POST | :param, :param, :param |
| `/api/guilds/:id/role-subscriptions/group-listings/:id` | `data/client/routes.json:3871` | `/guilds/:param/role-subscriptions/group-listings/:param` | DELETE, GET, HEAD, OPTIONS, PATCH | :param, :param |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id` | `data/client/routes.json:3881` | `/guilds/:param/role-subscriptions/group-listings/:param/subscription-listings/:param` | DELETE, OPTIONS, PATCH | :param, :param, :param |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive` | `data/client/routes.json:3889` | `/guilds/:param/role-subscriptions/group-listings/:param/subscription-listings/:param/archive` | OPTIONS, POST | :param, :param, :param |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial` | `data/client/routes.json:3904` | `/guilds/:param/role-subscriptions/subscription-listings/:param/trial` | OPTIONS, PATCH | :param, :param |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility` | `data/client/routes.json:3956` | `/guilds/:param/role-subscriptions/subscription-listings/:param/trial/:param/eligibility` | GET, HEAD, OPTIONS | :param, :param, :param |
| `/api/guilds/:id/role-subscriptions/templates` | `data/client/routes.json:3911` | `/guilds/:param/role-subscriptions/templates` | GET, HEAD, OPTIONS | :param |
| `/api/guilds/:id/roles/:id/connections/assign` | `data/client/routes.json:381` | `/guilds/:param/roles/:param/connections/assign` | OPTIONS, POST | :param, :param |
| `/api/guilds/:id/roles/:id/connections/eligibility` | `data/client/routes.json:373` | `/guilds/:param/roles/:param/connections/eligibility` | GET, HEAD, OPTIONS | :param, :param |
| `/api/guilds/:id/roles/:id/connections/unassign` | `data/client/routes.json:388` | `/guilds/:param/roles/:param/connections/unassign` | OPTIONS, POST | :param, :param |
| `/api/guilds/:id/skus/:id` | `data/client/routes.json:2395` | `/guilds/:param/skus/:param` | DELETE, OPTIONS, POST | :param, :param |
| `/api/guilds/:id/splashes/:id.jpg` | `data/client/routes.json:584` | `/guilds/:param/splashes/:param.jpg` | unknown | :param, :param |
| `/api/guilds/:id/users/:id/avatars/:id.:id` | `data/client/routes.json:226` | `/guilds/:param/users/:param/avatars/:param.:param` | unknown | :param, :param, :param, :param |
| `/api/guilds/:id/users/:id/banners/:id.:id` | `data/client/routes.json:940` | `/guilds/:param/users/:param/banners/:param.:param` | unknown | :param, :param, :param, :param |
| `/api/initiate-prompts` | `data/client/routes.json:4733` | `/initiate-prompts` | OPTIONS, POST | none |
| `/api/integrations` | `data/client/routes.json:1942` | `/integrations` | unknown | none |
| `/api/integrations/:id/join` | `data/client/routes.json:1946` | `/integrations/:param/join` | OPTIONS, POST | :param |
| `/api/messages-log/guild-channels/get` | `data/client/routes.json:1011` | `/messages-log/guild-channels/get` | OPTIONS, POST | none |
| `/api/messages-log/private-channels/get` | `data/client/routes.json:1004` | `/messages-log/private-channels/get` | OPTIONS, POST | none |
| `/api/networking/token` | `data/client/routes.json:138` | `/networking/token` | OPTIONS, POST | none |
| `/api/oauth2/allowlist/accept` | `data/client/routes.json:2094` | `/oauth2/allowlist/accept` | OPTIONS, POST | none |
| `/api/oauth2/authorize/webhook-channels` | `data/client/routes.json:2061` | `/oauth2/authorize/webhook-channels` | GET, HEAD, OPTIONS | none |
| `/api/oauth2/device/finish` | `data/client/routes.json:2108` | `/oauth2/device/finish` | OPTIONS, POST | none |
| `/api/oauth2/device/verify` | `data/client/routes.json:2101` | `/oauth2/device/verify` | OPTIONS, POST | none |
| `/api/oauth2/samsung/authorize` | `data/client/routes.json:2045` | `/oauth2/samsung/authorize` | GET, HEAD, OPTIONS | none |
| `/api/oauth2/samsung/authorize/callback` | `data/client/routes.json:2053` | `/oauth2/samsung/authorize/callback` | GET, HEAD, OPTIONS | none |
| `/api/outbound-promotions/:id/claim` | `data/client/routes.json:3840` | `/outbound-promotions/:param/claim` | unknown | :param |
| `/api/partners/apply` | `data/client/routes.json:3276` | `/partners/apply` | unknown | none |
| `/api/partners/connections` | `data/client/routes.json:3272` | `/partners/connections` | unknown | none |
| `/api/phone-verifications/validate-support-ticket` | `data/client/routes.json:1499` | `/phone-verifications/validate-support-ticket` | OPTIONS, POST | none |
| `/api/private/bug-reports` | `data/client/routes.json:4032` | `/private/bug-reports` | GET, HEAD, OPTIONS, POST | none |
| `/api/quests/:id/claim-reward` | `data/client/routes.json:4890` | `/quests/:param/claim-reward` | OPTIONS, POST | :param |
| `/api/quests/:id/console/start` | `data/client/routes.json:4854` | `/quests/:param/console/start` | OPTIONS, POST | :param |
| `/api/quests/:id/console/stop` | `data/client/routes.json:4861` | `/quests/:param/console/stop` | OPTIONS, POST | :param |
| `/api/quests/:id/dismissible-content/:id/dismiss` | `data/client/routes.json:4897` | `/quests/:param/dismissible-content/:param/dismiss` | OPTIONS, POST | :param, :param |
| `/api/quests/:id/enroll` | `data/client/routes.json:4847` | `/quests/:param/enroll` | OPTIONS, POST | :param |
| `/api/quests/:id/heartbeat` | `data/client/routes.json:4868` | `/quests/:param/heartbeat` | OPTIONS, POST | :param |
| `/api/quests/:id/preview/complete` | `data/client/routes.json:4918` | `/quests/:param/preview/complete` | OPTIONS, POST | :param |
| `/api/quests/:id/preview/dismissibility` | `data/client/routes.json:4911` | `/quests/:param/preview/dismissibility` | DELETE, OPTIONS | :param |
| `/api/quests/:id/preview/status` | `data/client/routes.json:4904` | `/quests/:param/preview/status` | DELETE, OPTIONS | :param |
| `/api/quests/:id/reward-code` | `data/client/routes.json:4882` | `/quests/:param/reward-code` | GET, HEAD, OPTIONS | :param |
| `/api/quests/:id/video-progress` | `data/client/routes.json:4875` | `/quests/:param/video-progress` | OPTIONS, POST | :param |
| `/api/referrals/:id` | `data/client/routes.json:4623` | `/referrals/:param` | GET, HEAD, OPTIONS | :param |
| `/api/report/options` | `data/client/routes.json:1934` | `/report/options` | GET, HEAD, OPTIONS | none |
| `/api/reporting/review` | `data/client/routes.json:3500` | `/reporting/review` | OPTIONS, POST | none |
| `/api/reporting/unauthenticated/:id` | `data/client/routes.json:3470` | `/reporting/unauthenticated/:param` | OPTIONS, POST | :param |
| `/api/reporting/unauthenticated/:id/code` | `data/client/routes.json:3477` | `/reporting/unauthenticated/:param/code` | OPTIONS, POST | :param |
| `/api/reporting/unauthenticated/:id/verify` | `data/client/routes.json:3484` | `/reporting/unauthenticated/:param/verify` | OPTIONS, POST | :param |
| `/api/reporting/unauthenticated/experiment` | `data/client/routes.json:3491` | `/reporting/unauthenticated/experiment` | GET, HEAD, OPTIONS, POST | none |
| `/api/reporting/unauthenticated/menu/:id` | `data/client/routes.json:3455` | `/reporting/unauthenticated/menu/:param` | GET, HEAD, OPTIONS | :param |
| `/api/reports` | `data/client/routes.json:1920` | `/reports` | OPTIONS, POST | none |
| `/api/reports/channels/:id/messages/:id` | `data/client/routes.json:1927` | `/reports/channels/:param/messages/:param` | OPTIONS, POST | :param, :param |
| `/api/roles/:id/icons/:id.png` | `data/client/routes.json:419` | `/roles/:param/icons/:param.png` | unknown | :param, :param |
| `/api/safety-hub/suspended/check-verification` | `data/client/routes.json:4726` | `/safety-hub/suspended/check-verification` | OPTIONS, POST | none |
| `/api/safety-hub/suspended/request-review/:id` | `data/client/routes.json:4705` | `/safety-hub/suspended/request-review/:param` | OPTIONS, PUT | :param |
| `/api/safety-hub/suspended/request-verification` | `data/client/routes.json:4719` | `/safety-hub/suspended/request-verification` | OPTIONS, POST | none |
| `/api/soundboard-sounds/:id` | `data/client/routes.json:4178` | `/soundboard-sounds/:param` | unknown | :param |
| `/api/sso` | `data/client/routes.json:1840` | `/sso` | GET, HEAD, OPTIONS | none |
| `/api/sso-token` | `data/client/routes.json:1848` | `/sso-token` | GET, HEAD, OPTIONS | none |
| `/api/sticker-packs/directory-v2/:id` | `data/client/routes.json:3288` | `/sticker-packs/directory-v2/:param` | GET, HEAD, OPTIONS | :param |
| `/api/store/applications/:id/assets/:id.:id` | `data/client/routes.json:2985` | `/store/applications/:param/assets/:param.:param` | DELETE, OPTIONS | :param, :param, :param |
| `/api/store/directory-layouts/:id` | `data/client/routes.json:2818` | `/store/directory-layouts/:param` | GET, HEAD, OPTIONS | :param |
| `/api/store/directory/:id` | `data/client/routes.json:2826` | `/store/directory/:param` | GET, HEAD, OPTIONS | :param |
| `/api/store/email/resend-payment-verification` | `data/client/routes.json:2834` | `/store/email/resend-payment-verification` | OPTIONS, POST | none |
| `/api/store/eulas/:id` | `data/client/routes.json:2939` | `/store/eulas/:param` | GET, HEAD, OPTIONS | :param |
| `/api/store/listings/:id` | `data/client/routes.json:2903` | `/store/listings/:param` | DELETE, GET, HEAD, OPTIONS, PATCH | :param |
| `/api/store/price-tiers` | `data/client/routes.json:3758` | `/store/price-tiers` | GET, HEAD, OPTIONS | none |
| `/api/store/published-listings/skus/:id/guild/join` | `data/client/routes.json:2873` | `/store/published-listings/skus/:param/guild/join` | unknown | :param |
| `/api/store/skus/:id` | `data/client/routes.json:2885` | `/store/skus/:param` | GET, HEAD, OPTIONS, PATCH | :param |
| `/api/store/skus/:id/listings` | `data/client/routes.json:2913` | `/store/skus/:param/listings` | GET, HEAD, OPTIONS | :param |
| `/api/store/skus/:id/purchase` | `data/client/routes.json:2894` | `/store/skus/:param/purchase` | GET, HEAD, OPTIONS, POST | :param |
| `/api/streams/:id/stream` | `data/client/routes.json:3221` | `/streams/:param/stream` | OPTIONS, PATCH | :param |
| `/api/subscription-plans/:id/guild-role-subscription-group-listing` | `data/client/routes.json:4009` | `/subscription-plans/:param/guild-role-subscription-group-listing` | GET, HEAD, OPTIONS | :param |
| `/api/subscription-plans/:id/subscription-group-listing` | `data/client/routes.json:4001` | `/subscription-plans/:param/subscription-group-listing` | GET, HEAD, OPTIONS | :param |
| `/api/templates/:id/icons/:id.:id` | `data/client/routes.json:469` | `/templates/:param/icons/:param.:param` | unknown | :param, :param, :param |
| `/api/tenor` | `data/client/routes.json:4112` | `/tenor` | unknown | none |
| `/api/tutorial/indicators` | `data/client/routes.json:1256` | `/tutorial/indicators` | unknown | none |
| `/api/tutorial/indicators/:id` | `data/client/routes.json:1268` | `/tutorial/indicators/:param` | OPTIONS, PUT | :param |
| `/api/tutorial/indicators/suppress` | `data/client/routes.json:1260` | `/tutorial/indicators/suppress` | OPTIONS, POST, PUT | none |
| `/api/unfurler/embed-urls` | `data/client/routes.json:4025` | `/unfurler/embed-urls` | OPTIONS, POST | none |
| `/api/user-offer-ids` | `data/client/routes.json:4671` | `/user-offer-ids` | unknown | none |
| `/api/user-offers` | `data/client/routes.json:4667` | `/user-offers` | unknown | none |
| `/api/user-offers/:id/:id` | `data/client/routes.json:4663` | `/user-offers/:param/:param` | unknown | :param, :param |
| `/api/user-offers/create/:id/:id` | `data/client/routes.json:4659` | `/user-offers/create/:param/:param` | unknown | :param, :param |
| `/api/users/:id/banners/:id.:id` | `data/client/routes.json:853` | `/users/:param/banners/:param.:param` | unknown | :param, :param, :param |
| `/api/users/:id/sessions/:id/activities/:id/1` | `data/client/routes.json:92` | `/users/:param/sessions/:param/activities/:param/1` | GET, HEAD, OPTIONS | :param, :param, :param |
| `/api/users/:id/sessions/:id/activities/:id/metadata` | `data/client/routes.json:84` | `/users/:param/sessions/:param/activities/:param/metadata` | GET, HEAD, OPTIONS | :param, :param, :param |
| `/api/users/:id/video-filter-assets/:id/:id.:id` | `data/client/routes.json:4155` | `/users/:param/video-filter-assets/:param/:param.:param` | unknown | :param, :param, :param, :param |
| `/api/users/@me/activate-perk-demo/:id` | `data/client/routes.json:3160` | `/users/@me/activate-perk-demo/:param` | unknown | :param |
| `/api/users/@me/activities/subscribe` | `data/client/routes.json:116` | `/users/@me/activities/subscribe` | OPTIONS, POST | none |
| `/api/users/@me/affinities/channels` | `data/client/routes.json:3260` | `/users/@me/affinities/channels` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/affinities/v2/users` | `data/client/routes.json:3244` | `/users/@me/affinities/v2/users` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/agreements` | `data/client/routes.json:2692` | `/users/@me/agreements` | OPTIONS, PATCH | none |
| `/api/users/@me/applications/:id/entitlement-ticket` | `data/client/routes.json:2963` | `/users/@me/applications/:param/entitlement-ticket` | OPTIONS, POST | :param |
| `/api/users/@me/applications/:id/ticket` | `data/client/routes.json:2970` | `/users/@me/applications/:param/ticket` | OPTIONS, POST | :param |
| `/api/users/@me/applications/role-connections` | `data/client/routes.json:4505` | `/users/@me/applications/role-connections` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/background-sync` | `data/client/routes.json:1018` | `/users/@me/background-sync` | OPTIONS, POST | none |
| `/api/users/@me/billing/adyen/payment-methods` | `data/client/routes.json:2427` | `/users/@me/billing/adyen/payment-methods` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/apple/trial-offer-signature` | `data/client/routes.json:2599` | `/users/@me/billing/apple/trial-offer-signature` | OPTIONS, POST | none |
| `/api/users/@me/billing/campaign-context` | `data/client/routes.json:5028` | `/users/@me/billing/campaign-context` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/checkout-recovery` | `data/client/routes.json:5020` | `/users/@me/billing/checkout-recovery` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/churn-user-offer` | `data/client/routes.json:3140` | `/users/@me/billing/churn-user-offer` | GET, HEAD, OPTIONS, POST | none |
| `/api/users/@me/billing/eligible-application-subscription-guilds` | `data/client/routes.json:4497` | `/users/@me/billing/eligible-application-subscription-guilds` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/invoice` | `data/client/routes.json:2492` | `/users/@me/billing/invoice` | OPTIONS, POST | none |
| `/api/users/@me/billing/invoice/breakdown` | `data/client/routes.json:2499` | `/users/@me/billing/invoice/breakdown` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/localized-pricing-promo` | `data/client/routes.json:2663` | `/users/@me/billing/localized-pricing-promo` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/nitro-affinity` | `data/client/routes.json:2569` | `/users/@me/billing/nitro-affinity` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/payments/:id` | `data/client/routes.json:2473` | `/users/@me/billing/payments/:param` | GET, HEAD, OPTIONS | :param |
| `/api/users/@me/billing/payments/:id/void` | `data/client/routes.json:2481` | `/users/@me/billing/payments/:param/void` | OPTIONS, POST | :param |
| `/api/users/@me/billing/paypal/billing-agreement-tokens` | `data/client/routes.json:2527` | `/users/@me/billing/paypal/billing-agreement-tokens` | OPTIONS, POST | none |
| `/api/users/@me/billing/stripe/payment-intents/:id` | `data/client/routes.json:2515` | `/users/@me/billing/stripe/payment-intents/:param` | unknown | :param |
| `/api/users/@me/billing/stripe/payment-intents/payments/:id` | `data/client/routes.json:2507` | `/users/@me/billing/stripe/payment-intents/payments/:param` | GET, HEAD, OPTIONS | :param |
| `/api/users/@me/billing/stripe/setup-intents` | `data/client/routes.json:2420` | `/users/@me/billing/stripe/setup-intents` | OPTIONS, POST | none |
| `/api/users/@me/billing/subscriptions/:id` | `data/client/routes.json:2613` | `/users/@me/billing/subscriptions/:param` | DELETE, GET, HEAD, OPTIONS, PATCH | :param |
| `/api/users/@me/billing/subscriptions/:id/invoices` | `data/client/routes.json:2632` | `/users/@me/billing/subscriptions/:param/invoices` | GET, HEAD, OPTIONS | :param |
| `/api/users/@me/billing/subscriptions/:id/invoices/:id/pay` | `data/client/routes.json:2640` | `/users/@me/billing/subscriptions/:param/invoices/:param/pay` | OPTIONS, POST | :param, :param |
| `/api/users/@me/billing/subscriptions/:id/preview` | `data/client/routes.json:2623` | `/users/@me/billing/subscriptions/:param/preview` | GET, HEAD, OPTIONS, PATCH | :param |
| `/api/users/@me/billing/subscriptions/:id/reward-eligibility` | `data/client/routes.json:2651` | `/users/@me/billing/subscriptions/:param/reward-eligibility` | unknown | :param |
| `/api/users/@me/billing/subscriptions/:id/rewards` | `data/client/routes.json:2647` | `/users/@me/billing/subscriptions/:param/rewards` | unknown | :param |
| `/api/users/@me/billing/subscriptions/preview` | `data/client/routes.json:2577` | `/users/@me/billing/subscriptions/preview` | DELETE, GET, HEAD, OPTIONS, PATCH, POST | none |
| `/api/users/@me/billing/user-offer` | `data/client/routes.json:3126` | `/users/@me/billing/user-offer` | OPTIONS, POST | none |
| `/api/users/@me/billing/user-offer/ack` | `data/client/routes.json:3133` | `/users/@me/billing/user-offer/ack` | OPTIONS, POST | none |
| `/api/users/@me/billing/user-offer/redeem` | `data/client/routes.json:3149` | `/users/@me/billing/user-offer/redeem` | OPTIONS, POST | none |
| `/api/users/@me/billing/user-trial-offer` | `data/client/routes.json:3111` | `/users/@me/billing/user-trial-offer` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/billing/user-trial-offer/:id/ack` | `data/client/routes.json:3119` | `/users/@me/billing/user-trial-offer/:param/ack` | OPTIONS, POST | :param |
| `/api/users/@me/captcha/verify` | `data/client/routes.json:1641` | `/users/@me/captcha/verify` | OPTIONS, POST | none |
| `/api/users/@me/connections/contacts/@me/external-friend-list-entries` | `data/client/routes.json:1578` | `/users/@me/connections/contacts/@me/external-friend-list-entries` | OPTIONS, PUT | none |
| `/api/users/@me/entitlements/gift-codes/:id` | `data/client/routes.json:3095` | `/users/@me/entitlements/gift-codes/:param` | DELETE, OPTIONS | :param |
| `/api/users/@me/game-relationships/:id/:id` | `data/client/routes.json:38` | `/users/@me/game-relationships/:param/:param` | DELETE, OPTIONS, PUT | :param, :param |
| `/api/users/@me/gravity-attachments` | `data/client/routes.json:1288` | `/users/@me/gravity-attachments` | GET, HEAD, OPTIONS, POST | none |
| `/api/users/@me/gravity-attachments-upload` | `data/client/routes.json:1297` | `/users/@me/gravity-attachments-upload` | OPTIONS, POST | none |
| `/api/users/@me/gravity-icymi` | `data/client/routes.json:1304` | `/users/@me/gravity-icymi` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/gravity-icymi-legacy` | `data/client/routes.json:1312` | `/users/@me/gravity-icymi-legacy` | unknown | none |
| `/api/users/@me/guilds/:id/member/ack-dm-upsell-settings` | `data/client/routes.json:186` | `/users/@me/guilds/:param/member/ack-dm-upsell-settings` | OPTIONS, POST | :param |
| `/api/users/@me/guilds/premium/subscription-slots/:id/cancel` | `data/client/routes.json:2373` | `/users/@me/guilds/premium/subscription-slots/:param/cancel` | OPTIONS, POST | :param |
| `/api/users/@me/guilds/premium/subscription-slots/:id/uncancel` | `data/client/routes.json:2380` | `/users/@me/guilds/premium/subscription-slots/:param/uncancel` | OPTIONS, POST | :param |
| `/api/users/@me/guilds/premium/subscriptions/cooldown` | `data/client/routes.json:2349` | `/users/@me/guilds/premium/subscriptions/cooldown` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/library/:id` | `data/client/routes.json:2729` | `/users/@me/library/:param` | unknown | :param |
| `/api/users/@me/library/:id/:id` | `data/client/routes.json:2721` | `/users/@me/library/:param/:param` | DELETE, OPTIONS, PATCH | :param, :param |
| `/api/users/@me/library/:id/:id/installed` | `data/client/routes.json:2803` | `/users/@me/library/:param/:param/installed` | OPTIONS, POST | :param, :param |
| `/api/users/@me/mfa/totp/enable/resend` | `data/client/routes.json:2126` | `/users/@me/mfa/totp/enable/resend` | unknown | none |
| `/api/users/@me/mfa/totp/enable/verify` | `data/client/routes.json:2122` | `/users/@me/mfa/totp/enable/verify` | unknown | none |
| `/api/users/@me/notification-center/items/:id` | `data/client/routes.json:4331` | `/users/@me/notification-center/items/:param` | DELETE, OPTIONS | :param |
| `/api/users/@me/notification-center/items/:id/ack` | `data/client/routes.json:4338` | `/users/@me/notification-center/items/:param/ack` | OPTIONS, POST | :param |
| `/api/users/@me/notification-center/items/bulk-ack` | `data/client/routes.json:4345` | `/users/@me/notification-center/items/bulk-ack` | DELETE, OPTIONS, POST | none |
| `/api/users/@me/notification-settings/snapshots` | `data/client/routes.json:4353` | `/users/@me/notification-settings/snapshots` | GET, HEAD, OPTIONS, POST | none |
| `/api/users/@me/notification-settings/snapshots/:id` | `data/client/routes.json:4362` | `/users/@me/notification-settings/snapshots/:param` | DELETE, OPTIONS | :param |
| `/api/users/@me/notification-settings/snapshots/:id/restore-guilds` | `data/client/routes.json:4369` | `/users/@me/notification-settings/snapshots/:param/restore-guilds` | OPTIONS, POST | :param |
| `/api/users/@me/perks-demos` | `data/client/routes.json:3156` | `/users/@me/perks-demos` | unknown | none |
| `/api/users/@me/phone/reverify` | `data/client/routes.json:1475` | `/users/@me/phone/reverify` | OPTIONS, POST | none |
| `/api/users/@me/phone/verify` | `data/client/routes.json:1468` | `/users/@me/phone/verify` | OPTIONS, POST | none |
| `/api/users/@me/premium-usage` | `data/client/routes.json:4315` | `/users/@me/premium-usage` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/referrals/eligible-users` | `data/client/routes.json:4562` | `/users/@me/referrals/eligible-users` | OPTIONS, POST | none |
| `/api/users/@me/settings/game-notifications` | `data/client/routes.json:145` | `/users/@me/settings/game-notifications` | unknown | none |
| `/api/users/@me/settings/game-notifications/overrides` | `data/client/routes.json:149` | `/users/@me/settings/game-notifications/overrides` | unknown | none |
| `/api/users/@me/survey/:id/seen` | `data/client/routes.json:3542` | `/users/@me/survey/:param/seen` | OPTIONS, POST | :param |
| `/api/users/@me/tenure-reward/sync` | `data/client/routes.json:5007` | `/users/@me/tenure-reward/sync` | unknown | none |
| `/api/users/@me/valid-collectibles-gift-recipient` | `data/client/routes.json:896` | `/users/@me/valid-collectibles-gift-recipient` | GET, HEAD, OPTIONS | none |
| `/api/users/@me/video-filters/assets` | `data/client/routes.json:4132` | `/users/@me/video-filters/assets` | GET, HEAD, OPTIONS, POST | none |
| `/api/users/@me/video-filters/assets/:id` | `data/client/routes.json:4141` | `/users/@me/video-filters/assets/:param` | DELETE, OPTIONS | :param |
| `/api/users/@me/video-filters/assets/:id/last-used` | `data/client/routes.json:4148` | `/users/@me/video-filters/assets/:param/last-used` | OPTIONS, POST | :param |
| `/api/voice/:id/match-public-key` | `data/client/routes.json:5051` | `/voice/:param/match-public-key` | OPTIONS, POST | :param |
| `/api/voice/public-keys` | `data/client/routes.json:5044` | `/voice/public-keys` | OPTIONS, PUT | none |

Rows: 274.

## Match table: yummygreengrape `data/web/apis.json`

All rows: repo yummygreengrape/discord-datamining, commit `004c089e4e33b76bf80d5e50db7c85d10724bad3`, file `data/web/apis.json` (minified single-line JSON, so every row is line 1). `status`/`timestamp` are the changelog record for that path.

| Missing route | file:line | Exact route string | Method | Parameters | Record |
|---|---|---|---|---|---|
| `/api/activities/statistics/applications/:id` | `data/web/apis.json:1` | `/activities/statistics/applications/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/activities/trace-grant` | `data/web/apis.json:1` | `/activities/trace-grant` | unknown | none | added @ 2026-11-30T18:06:27.296303+00:00 |
| `/api/age-verification/google-wallet/suspended/request` | `data/web/apis.json:1` | `/age-verification/google-wallet/suspended/request` | unknown | none | added @ 2026-09-02T19:01:53.434203+00:00 |
| `/api/age-verification/google-wallet/suspended/verify` | `data/web/apis.json:1` | `/age-verification/google-wallet/suspended/verify` | unknown | none | added @ 2026-09-02T19:01:53.434203+00:00 |
| `/api/age-verification/incode/interview` | `data/web/apis.json:1` | `/age-verification/incode/interview` | unknown | none | added @ 2026-06-25T19:50:33.259691+00:00 |
| `/api/age-verification/incode/session` | `data/web/apis.json:1` | `/age-verification/incode/session` | unknown | none | added @ 2026-07-08T16:31:47.256877+00:00 |
| `/api/age-verification/manual-review` | `data/web/apis.json:1` | `/age-verification/manual-review` | unknown | none | added @ 2026-08-28T10:16:13.016287+00:00 |
| `/api/age-verification/methods/v2` | `data/web/apis.json:1` | `/age-verification/methods/v2` | unknown | none | added @ 2026-07-23T04:13:59.438062+00:00 |
| `/api/age-verification/suspended/manual-review` | `data/web/apis.json:1` | `/age-verification/suspended/manual-review` | unknown | none | added @ 2026-09-07T07:51:13.768849+00:00 |
| `/api/age-verification/suspended/methods/v2` | `data/web/apis.json:1` | `/age-verification/suspended/methods/v2` | unknown | none | added @ 2026-09-01T02:24:22.951609+00:00 |
| `/api/age-verification/verify/v2` | `data/web/apis.json:1` | `/age-verification/verify/v2` | unknown | none | added @ 2026-07-30T23:07:40.201178+00:00 |
| `/api/applications/:id/app-assets/:id.:id` | `data/web/apis.json:1` | `/applications/:param/app-assets/:param.:param` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/branches` | `data/web/apis.json:1` | `/applications/:param/branches` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/branches/:id/builds/:id/size` | `data/web/apis.json:1` | `/applications/:param/branches/:param/builds/:param/size` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/branches/:id/builds/live` | `data/web/apis.json:1` | `/applications/:param/branches/:param/builds/live` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/branches/:id/storage` | `data/web/apis.json:1` | `/applications/:param/branches/:param/storage` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/managed-links/:id` | `data/web/apis.json:1` | `/applications/:param/managed-links/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/payment-payout-groups` | `data/web/apis.json:1` | `/applications/:param/payment-payout-groups` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/quick-links/:id` | `data/web/apis.json:1` | `/applications/:param/quick-links/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/store-layout` | `data/web/apis.json:1` | `/applications/:param/store-layout` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/subscription-group-listings/:id` | `data/web/apis.json:1` | `/applications/:param/subscription-group-listings/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/transfer` | `data/web/apis.json:1` | `/applications/:param/transfer` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/:id/trusted-links/check` | `data/web/apis.json:1` | `/applications/:param/trusted-links/check` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/applications/storefront/interactions/premium-button/:id` | `data/web/apis.json:1` | `/applications/storefront/interactions/premium-button/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/auth/login/generated-user/:id` | `data/web/apis.json:1` | `/auth/login/generated-user/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/apple/subscriptions/:id` | `data/web/apis.json:1` | `/billing/apple/subscriptions/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/orders/:id` | `data/web/apis.json:1` | `/billing/orders/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/orders/:id/cancel-signing` | `data/web/apis.json:1` | `/billing/orders/:param/cancel-signing` | unknown | :param | added @ 2026-07-23T21:43:19.156110+00:00 |
| `/api/billing/orders/:id/discard` | `data/web/apis.json:1` | `/billing/orders/:param/discard` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/orders/:id/entitlements` | `data/web/apis.json:1` | `/billing/orders/:param/entitlements` | unknown | :param | added @ 2026-06-08T21:13:44.775504+00:00 |
| `/api/billing/orders/:id/line-items/:id` | `data/web/apis.json:1` | `/billing/orders/:param/line-items/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/orders/:id/sign` | `data/web/apis.json:1` | `/billing/orders/:param/sign` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/past-due-payment/invoice` | `data/web/apis.json:1` | `/billing/past-due-payment/invoice` | unknown | none | added @ 2026-09-22T15:53:06.621853+00:00 |
| `/api/billing/past-due-payment/pay` | `data/web/apis.json:1` | `/billing/past-due-payment/pay` | unknown | none | added @ 2026-09-22T15:53:06.621853+00:00 |
| `/api/billing/past-due-payment/payment-intent` | `data/web/apis.json:1` | `/billing/past-due-payment/payment-intent` | unknown | none | added @ 2026-11-13T18:46:12.188922+00:00 |
| `/api/billing/past-due-payment/payment-source` | `data/web/apis.json:1` | `/billing/past-due-payment/payment-source` | unknown | none | added @ 2026-09-22T15:53:06.621853+00:00 |
| `/api/billing/past-due-payment/setup-intent` | `data/web/apis.json:1` | `/billing/past-due-payment/setup-intent` | unknown | none | added @ 2026-09-22T15:53:06.621853+00:00 |
| `/api/billing/past-due-payment/validate-billing-address` | `data/web/apis.json:1` | `/billing/past-due-payment/validate-billing-address` | unknown | none | added @ 2026-09-22T15:53:06.621853+00:00 |
| `/api/billing/popup-bridge/:id` | `data/web/apis.json:1` | `/billing/popup-bridge/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/popup-bridge/:id/callback` | `data/web/apis.json:1` | `/billing/popup-bridge/:param/callback` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/billing/popup-bridge/:id/callback/:id/:id` | `data/web/apis.json:1` | `/billing/popup-bridge/:param/callback/:param/:param` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/add-safety-warning` | `data/web/apis.json:1` | `/channels/:param/add-safety-warning` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/application-commands/search` | `data/web/apis.json:1` | `/channels/:param/application-commands/search` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/clips-remote-trigger` | `data/web/apis.json:1` | `/channels/:param/clips-remote-trigger` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/conversations` | `data/web/apis.json:1` | `/channels/:param/conversations` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/conversations/:id` | `data/web/apis.json:1` | `/channels/:param/conversations/:param` | unknown | :param, :param | added/deleted @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/conversations/:id/messages` | `data/web/apis.json:1` | `/channels/:param/conversations/:param/messages` | unknown | :param, :param | added @ 2026-06-02T18:59:33.472745+00:00 |
| `/api/channels/:id/convert` | `data/web/apis.json:1` | `/channels/:param/convert` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/custom-call-sounds` | `data/web/apis.json:1` | `/channels/:param/custom-call-sounds` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/directory-entries/counts` | `data/web/apis.json:1` | `/channels/:param/directory-entries/counts` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/directory-entries/list` | `data/web/apis.json:1` | `/channels/:param/directory-entries/list` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/directory-entries/search` | `data/web/apis.json:1` | `/channels/:param/directory-entries/search` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/directory-entry/:id` | `data/web/apis.json:1` | `/channels/:param/directory-entry/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/follower-message-stats` | `data/web/apis.json:1` | `/channels/:param/follower-message-stats` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/integrations/:id` | `data/web/apis.json:1` | `/channels/:param/integrations/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/linked-lobby` | `data/web/apis.json:1` | `/channels/:param/linked-lobby` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/media-post-preview` | `data/web/apis.json:1` | `/channels/:param/media-post-preview` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/safety-warning/report-false-positive` | `data/web/apis.json:1` | `/channels/:param/safety-warning/report-false-positive` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/safety-warnings` | `data/web/apis.json:1` | `/channels/:param/safety-warnings` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/safety-warnings/ack` | `data/web/apis.json:1` | `/channels/:param/safety-warnings/ack` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/send-soundboard-echo` | `data/web/apis.json:1` | `/channels/:param/send-soundboard-echo` | unknown | :param | added @ 2026-09-29T16:52:01.593558+00:00 |
| `/api/channels/:id/store-listing` | `data/web/apis.json:1` | `/channels/:param/store-listing` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/store-listing/entitlement-grant` | `data/web/apis.json:1` | `/channels/:param/store-listing/entitlement-grant` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/store-listings/:id` | `data/web/apis.json:1` | `/channels/:param/store-listings/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/voice-hangout` | `data/web/apis.json:1` | `/channels/:param/voice-hangout` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/channels/:id/voice-history` | `data/web/apis.json:1` | `/channels/:param/voice-history` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/connections/:id/link-dispatch-auth-callback` | `data/web/apis.json:1` | `/connections/:param/link-dispatch-auth-callback` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/debug/temporal/infra-proof-of-concept` | `data/web/apis.json:1` | `/debug/temporal/infra-proof-of-concept` | unknown | none | added @ 2026-08-27T20:20:33.597296+00:00 |
| `/api/entitlements/gift-codes/:id` | `data/web/apis.json:1` | `/entitlements/gift-codes/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/entitlements/gift-codes/:id/redeem` | `data/web/apis.json:1` | `/entitlements/gift-codes/:param/redeem` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/entitlements/partner-promotions/:id` | `data/web/apis.json:1` | `/entitlements/partner-promotions/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/family-center/connection-prerequisites` | `data/web/apis.json:1` | `/family-center/connection-prerequisites` | unknown | none | added @ 2026-06-15T09:31:22.233359+00:00 |
| `/api/friend-suggestions/:id` | `data/web/apis.json:1` | `/friend-suggestions/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/games/announcements/latest` | `data/web/apis.json:1` | `/games/announcements/latest` | unknown | none | added @ 2026-11-17T17:42:28.359815+00:00 |
| `/api/guilds/:id/banners/:id.:id` | `data/web/apis.json:1` | `/guilds/:param/banners/:param.:param` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/bulk/kick` | `data/web/apis.json:1` | `/guilds/:param/bulk/kick` | unknown | :param | added @ 2026-11-17T19:21:32.089487+00:00 |
| `/api/guilds/:id/bulk/timeout` | `data/web/apis.json:1` | `/guilds/:param/bulk/timeout` | unknown | :param | added @ 2026-11-17T19:21:32.089487+00:00 |
| `/api/guilds/:id/creator-monetization/accept-new-terms` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/accept-new-terms` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/accept-new-terms-demonetized` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/accept-new-terms-demonetized` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/accept-terms` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/accept-terms` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/enable-requests` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/enable-requests` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/enable-requests/:param/accept-terms` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/marketing/onboarding` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/marketing/onboarding` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/ownership-transfer/onboarding` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/ownership-transfer/onboarding` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/remove-monetization` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/remove-monetization` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/requirements` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/requirements` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/creator-monetization/restrictions` | `data/web/apis.json:1` | `/guilds/:param/creator-monetization/restrictions` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/directory-entries/broadcast` | `data/web/apis.json:1` | `/guilds/:param/directory-entries/broadcast` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/entitlements/:id` | `data/web/apis.json:1` | `/guilds/:param/entitlements/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/game-servers/:id/wake` | `data/web/apis.json:1` | `/guilds/:param/game-servers/:param/wake` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/integrations/:id/sync` | `data/web/apis.json:1` | `/guilds/:param/integrations/:param/sync` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/intelligence/search` | `data/web/apis.json:1` | `/guilds/:param/intelligence/search` | unknown | :param | deleted/added/modified @ 2026-09-15T22:36:00.341068+00:00 |
| `/api/guilds/:id/intelligence/search/suggestions` | `data/web/apis.json:1` | `/guilds/:param/intelligence/search/suggestions` | unknown | :param | added @ 2026-09-29T00:44:07.974840+00:00 |
| `/api/guilds/:id/messages/official` | `data/web/apis.json:1` | `/guilds/:param/messages/official` | unknown | :param | added @ 2026-05-27T00:20:38.778087+00:00 |
| `/api/guilds/:id/onboarding-prompts/:id` | `data/web/apis.json:1` | `/guilds/:param/onboarding-prompts/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/onboarding/allowed-applications` | `data/web/apis.json:1` | `/guilds/:param/onboarding/allowed-applications` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/premium/subscriptions/:id` | `data/web/apis.json:1` | `/guilds/:param/premium/subscriptions/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/products/attachments` | `data/web/apis.json:1` | `/guilds/:param/products/attachments` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/products/listings/:id/attachments/:id/download` | `data/web/apis.json:1` | `/guilds/:param/products/listings/:param/attachments/:param/download` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive` | `data/web/apis.json:1` | `/guilds/:param/role-subscriptions/group-listings/:param/subscription-listings/:param/archive` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial` | `data/web/apis.json:1` | `/guilds/:param/role-subscriptions/subscription-listings/:param/trial` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility` | `data/web/apis.json:1` | `/guilds/:param/role-subscriptions/subscription-listings/:param/trial/:param/eligibility` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/role-subscriptions/templates` | `data/web/apis.json:1` | `/guilds/:param/role-subscriptions/templates` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/roles/:id/connections/assign` | `data/web/apis.json:1` | `/guilds/:param/roles/:param/connections/assign` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/roles/:id/connections/eligibility` | `data/web/apis.json:1` | `/guilds/:param/roles/:param/connections/eligibility` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/roles/:id/connections/unassign` | `data/web/apis.json:1` | `/guilds/:param/roles/:param/connections/unassign` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/rooms/:id/objects` | `data/web/apis.json:1` | `/guilds/:param/rooms/:param/objects` | unknown | :param, :param | added @ 2026-07-07T21:35:05.700819+00:00 |
| `/api/guilds/:id/rooms/:id/objects/:id` | `data/web/apis.json:1` | `/guilds/:param/rooms/:param/objects/:param` | unknown | :param, :param, :param | added @ 2026-07-07T21:35:05.700819+00:00 |
| `/api/guilds/:id/rooms/:id/objects/:id/update` | `data/web/apis.json:1` | `/guilds/:param/rooms/:param/objects/:param/update` | unknown | :param, :param, :param | added @ 2026-07-07T21:35:05.700819+00:00 |
| `/api/guilds/:id/skus/:id` | `data/web/apis.json:1` | `/guilds/:param/skus/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/users/:id/avatars/:id.:id` | `data/web/apis.json:1` | `/guilds/:param/users/:param/avatars/:param.:param` | unknown | :param, :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/guilds/:id/voice-hangout/recent-images` | `data/web/apis.json:1` | `/guilds/:param/voice-hangout/recent-images` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/integrations/:id/join` | `data/web/apis.json:1` | `/integrations/:param/join` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/invites/:id/friend-members` | `data/web/apis.json:1` | `/invites/:param/friend-members` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/partner-sdk/applications/:id/storefront/:id/preview` | `data/web/apis.json:1` | `/partner-sdk/applications/:param/storefront/:param/preview` | unknown | :param, :param | modified/added @ 2026-07-13T21:51:50.964296+00:00 |
| `/api/partner-sdk/applications/:id/storefront/skus/:id/eligibility` | `data/web/apis.json:1` | `/partner-sdk/applications/:param/storefront/skus/:param/eligibility` | unknown | :param, :param | modified/deleted/added @ 2026-06-04T18:02:17.310562+00:00 |
| `/api/partner-sdk/applications/:id/storefronts/preview` | `data/web/apis.json:1` | `/partner-sdk/applications/:param/storefronts/preview` | unknown | :param | modified/added @ 2026-07-13T21:51:50.964296+00:00 |
| `/api/partner-sdk/storefront-launch-announcement` | `data/web/apis.json:1` | `/partner-sdk/storefront-launch-announcement` | unknown | none | added @ 2026-07-22T19:26:32.813953+00:00 |
| `/api/quests/:id/claim-reward` | `data/web/apis.json:1` | `/quests/:param/claim-reward` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/console/start` | `data/web/apis.json:1` | `/quests/:param/console/start` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/console/stop` | `data/web/apis.json:1` | `/quests/:param/console/stop` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/dismissible-content/:id/dismiss` | `data/web/apis.json:1` | `/quests/:param/dismissible-content/:param/dismiss` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/enroll` | `data/web/apis.json:1` | `/quests/:param/enroll` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/heartbeat` | `data/web/apis.json:1` | `/quests/:param/heartbeat` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/preview` | `data/web/apis.json:1` | `/quests/:param/preview` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/preview/complete` | `data/web/apis.json:1` | `/quests/:param/preview/complete` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/preview/dismissibility` | `data/web/apis.json:1` | `/quests/:param/preview/dismissibility` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/preview/status` | `data/web/apis.json:1` | `/quests/:param/preview/status` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/reward-code` | `data/web/apis.json:1` | `/quests/:param/reward-code` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/:id/video-progress` | `data/web/apis.json:1` | `/quests/:param/video-progress` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/appstore-metadata` | `data/web/apis.json:1` | `/quests/appstore-metadata` | unknown | none | added @ 2026-07-31T18:22:02.922011+00:00 |
| `/api/quests/creatives/:id/claim-reward` | `data/web/apis.json:1` | `/quests/creatives/:param/claim-reward` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/quests/creatives/:id/dismiss` | `data/web/apis.json:1` | `/quests/creatives/:param/dismiss` | unknown | :param | added @ 2026-09-02T15:29:17.435887+00:00 |
| `/api/quests/preview` | `data/web/apis.json:1` | `/quests/preview` | unknown | none | modified/added @ 2026-05-07T23:55:06.108013+00:00 |
| `/api/reporting/unauthenticated/:id` | `data/web/apis.json:1` | `/reporting/unauthenticated/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/reporting/unauthenticated/:id/code` | `data/web/apis.json:1` | `/reporting/unauthenticated/:param/code` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/reporting/unauthenticated/:id/verify` | `data/web/apis.json:1` | `/reporting/unauthenticated/:param/verify` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/reporting/unauthenticated/menu/:id` | `data/web/apis.json:1` | `/reporting/unauthenticated/menu/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/soundboard-sounds/catalog` | `data/web/apis.json:1` | `/soundboard-sounds/catalog` | unknown | none | added @ 2026-11-23T20:44:25.723946+00:00 |
| `/api/store/applications/:id/assets/:id.:id` | `data/web/apis.json:1` | `/store/applications/:param/assets/:param.:param` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/directory-layouts/:id` | `data/web/apis.json:1` | `/store/directory-layouts/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/directory/:id` | `data/web/apis.json:1` | `/store/directory/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/eulas/:id` | `data/web/apis.json:1` | `/store/eulas/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/listings/:id` | `data/web/apis.json:1` | `/store/listings/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/published-listings/skus/:id/guild/join` | `data/web/apis.json:1` | `/store/published-listings/skus/:param/guild/join` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/skus/:id` | `data/web/apis.json:1` | `/store/skus/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/skus/:id/listings` | `data/web/apis.json:1` | `/store/skus/:param/listings` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/store/skus/:id/public` | `data/web/apis.json:1` | `/store/skus/:param/public` | unknown | :param | added @ 2026-10-26T21:57:59.966275+00:00 |
| `/api/store/skus/:id/purchase` | `data/web/apis.json:1` | `/store/skus/:param/purchase` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/storefront/promotions/:id/claim` | `data/web/apis.json:1` | `/storefront/promotions/:param/claim` | unknown | :param | added @ 2026-09-23T18:58:44.333936+00:00 |
| `/api/tutorial/indicators/:id` | `data/web/apis.json:1` | `/tutorial/indicators/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/:id/banners/:id.:id` | `data/web/apis.json:1` | `/users/:param/banners/:param.:param` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/:id/sessions/:id/activities/:id/1` | `data/web/apis.json:1` | `/users/:param/sessions/:param/activities/:param/1` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/:id/sessions/:id/activities/:id/metadata` | `data/web/apis.json:1` | `/users/:param/sessions/:param/activities/:param/metadata` | unknown | :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/:id/video-filter-assets/:id/:id.:id` | `data/web/apis.json:1` | `/users/:param/video-filter-assets/:param/:param.:param` | unknown | :param, :param, :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/achievements/:id/claim` | `data/web/apis.json:1` | `/users/@me/achievements/:param/claim` | unknown | :param | added @ 2026-08-27T17:48:53.126460+00:00 |
| `/api/users/@me/achievements/list?reward_type=orbs` | `data/web/apis.json:1` | `/users/@me/achievements/list?reward_type=orbs` | unknown | none | added @ 2026-08-27T17:48:53.126460+00:00 |
| `/api/users/@me/achievements/unread-ack` | `data/web/apis.json:1` | `/users/@me/achievements/unread-ack` | unknown | none | modified/added @ 2026-09-02T23:09:13.237619+00:00 |
| `/api/users/@me/achievements/unread-state` | `data/web/apis.json:1` | `/users/@me/achievements/unread-state` | unknown | none | added @ 2026-08-31T21:48:19.640975+00:00 |
| `/api/users/@me/activate-perk-demo/:id` | `data/web/apis.json:1` | `/users/@me/activate-perk-demo/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/age-signal` | `data/web/apis.json:1` | `/users/@me/age-signal` | unknown | none | added @ 2026-07-31T08:35:11.208759+00:00 |
| `/api/users/@me/age-signal/attest-key` | `data/web/apis.json:1` | `/users/@me/age-signal/attest-key` | unknown | none | added @ 2026-09-22T00:04:08.056164+00:00 |
| `/api/users/@me/age-signal/challenge` | `data/web/apis.json:1` | `/users/@me/age-signal/challenge` | unknown | none | added @ 2026-07-31T08:35:11.208759+00:00 |
| `/api/users/@me/app-store-consent/reinstate` | `data/web/apis.json:1` | `/users/@me/app-store-consent/reinstate` | unknown | none | added @ 2026-10-30T20:02:17.081885+00:00 |
| `/api/users/@me/application-identities/:id/:id/config` | `data/web/apis.json:1` | `/users/@me/application-identities/:param/:param/config` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/applications/:id/entitlement-ticket` | `data/web/apis.json:1` | `/users/@me/applications/:param/entitlement-ticket` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/applications/:id/ticket` | `data/web/apis.json:1` | `/users/@me/applications/:param/ticket` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/history` | `data/web/apis.json:1` | `/users/@me/billing/history` | unknown | none | added @ 2026-10-05T20:57:09.535420+00:00 |
| `/api/users/@me/billing/payments/:id` | `data/web/apis.json:1` | `/users/@me/billing/payments/:param` | unknown | :param | modified/added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/payments/:id/void` | `data/web/apis.json:1` | `/users/@me/billing/payments/:param/void` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/stripe/payment-intents/:id` | `data/web/apis.json:1` | `/users/@me/billing/stripe/payment-intents/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/stripe/payment-intents/payments/:id` | `data/web/apis.json:1` | `/users/@me/billing/stripe/payment-intents/payments/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/eligible-users` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/eligible-users` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/invites` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/invites` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/invoices` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/invoices` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/invoices/:id/pay` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/invoices/:param/pay` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/members` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/members` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/members/:id` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/members/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/members/:id/invite` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/members/:param/invite` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/preview` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/preview` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/promotion-reward` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/promotion-reward` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/reactivation-offers/:id/redeem` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/reactivation-offers/:param/redeem` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/reward-eligibility` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/reward-eligibility` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/subscriptions/:id/rewards` | `data/web/apis.json:1` | `/users/@me/billing/subscriptions/:param/rewards` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/user-offer/trigger` | `data/web/apis.json:1` | `/users/@me/billing/user-offer/trigger` | unknown | none | added @ 2026-08-25T22:03:45.302602+00:00 |
| `/api/users/@me/billing/user-trial-offer/:id/ack` | `data/web/apis.json:1` | `/users/@me/billing/user-trial-offer/:param/ack` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/billing/wallet/:id/information` | `data/web/apis.json:1` | `/users/@me/billing/wallet/:param/information` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/channels/group-dm-shell` | `data/web/apis.json:1` | `/users/@me/channels/group-dm-shell` | unknown | none | added @ 2026-05-22T19:34:52.144304+00:00 |
| `/api/users/@me/contextual-referral-upsell-dismissals` | `data/web/apis.json:1` | `/users/@me/contextual-referral-upsell-dismissals` | unknown | none | added @ 2026-10-15T23:48:55.197657+00:00 |
| `/api/users/@me/embedded-survey/:id` | `data/web/apis.json:1` | `/users/@me/embedded-survey/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/embedded-surveys/:id/responses` | `data/web/apis.json:1` | `/users/@me/embedded-surveys/:param/responses` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/entitlements/gift-codes/:id` | `data/web/apis.json:1` | `/users/@me/entitlements/gift-codes/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/game-relationships/:id/:id` | `data/web/apis.json:1` | `/users/@me/game-relationships/:param/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/game-server-regions` | `data/web/apis.json:1` | `/users/@me/game-server-regions` | unknown | none | added @ 2026-07-27T19:54:40.551259+00:00 |
| `/api/users/@me/game-servers` | `data/web/apis.json:1` | `/users/@me/game-servers` | unknown | none | added @ 2026-07-27T19:54:40.551259+00:00 |
| `/api/users/@me/game-servers/:id` | `data/web/apis.json:1` | `/users/@me/game-servers/:param` | unknown | :param | added @ 2026-07-27T19:54:40.551259+00:00 |
| `/api/users/@me/game-servers/:id/wake` | `data/web/apis.json:1` | `/users/@me/game-servers/:param/wake` | unknown | :param | added @ 2026-08-10T20:39:39.358822+00:00 |
| `/api/users/@me/gift-code-deliveries` | `data/web/apis.json:1` | `/users/@me/gift-code-deliveries` | unknown | none | added @ 2026-09-04T19:28:55.729245+00:00 |
| `/api/users/@me/gift-intent-dismissals` | `data/web/apis.json:1` | `/users/@me/gift-intent-dismissals` | unknown | none | added @ 2026-06-18T19:13:19.694841+00:00 |
| `/api/users/@me/gift-intents/dismiss` | `data/web/apis.json:1` | `/users/@me/gift-intents/dismiss` | unknown | none | added @ 2026-06-25T19:50:33.259691+00:00 |
| `/api/users/@me/guilds/:id/member/ack-dm-upsell-settings` | `data/web/apis.json:1` | `/users/@me/guilds/:param/member/ack-dm-upsell-settings` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/guilds/premium/subscription-slots/:id/cancel` | `data/web/apis.json:1` | `/users/@me/guilds/premium/subscription-slots/:param/cancel` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/guilds/premium/subscription-slots/:id/uncancel` | `data/web/apis.json:1` | `/users/@me/guilds/premium/subscription-slots/:param/uncancel` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/library/:id` | `data/web/apis.json:1` | `/users/@me/library/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/library/:id/:id` | `data/web/apis.json:1` | `/users/@me/library/:param/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/library/:id/:id/installed` | `data/web/apis.json:1` | `/users/@me/library/:param/:param/installed` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/notification-center/items/:id/ack` | `data/web/apis.json:1` | `/users/@me/notification-center/items/:param/ack` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/notification-settings/declarative` | `data/web/apis.json:1` | `/users/@me/notification-settings/declarative` | unknown | none | added @ 2026-10-16T21:33:03.411959+00:00 |
| `/api/users/@me/notification-settings/muted-games/:id` | `data/web/apis.json:1` | `/users/@me/notification-settings/muted-games/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/notification-settings/snapshots/:id` | `data/web/apis.json:1` | `/users/@me/notification-settings/snapshots/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/notification-settings/snapshots/:id/restore-guilds` | `data/web/apis.json:1` | `/users/@me/notification-settings/snapshots/:param/restore-guilds` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/partner-perks/:id` | `data/web/apis.json:1` | `/users/@me/partner-perks/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/partner-perks/:id/activation-status` | `data/web/apis.json:1` | `/users/@me/partner-perks/:param/activation-status` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/premium-group/invites/:id` | `data/web/apis.json:1` | `/users/@me/premium-group/invites/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/survey/:id/seen` | `data/web/apis.json:1` | `/users/@me/survey/:param/seen` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/video-filters/assets/:id` | `data/web/apis.json:1` | `/users/@me/video-filters/assets/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/video-filters/assets/:id/last-used` | `data/web/apis.json:1` | `/users/@me/video-filters/assets/:param/last-used` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/widgets/clips/upload` | `data/web/apis.json:1` | `/users/@me/widgets/clips/upload` | unknown | none | added @ 2026-08-01T05:56:25.814270+00:00 |
| `/api/users/@me/wishlists/:id` | `data/web/apis.json:1` | `/users/@me/wishlists/:param` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/users/@me/wishlists/:id/items/:id` | `data/web/apis.json:1` | `/users/@me/wishlists/:param/items/:param` | unknown | :param, :param | added @ 2026-04-29T14:56:51.618230+00:00 |
| `/api/voice/:id/match-public-key` | `data/web/apis.json:1` | `/voice/:param/match-public-key` | unknown | :param | added @ 2026-04-29T14:56:51.618230+00:00 |

Rows: 222.

## Supplementary match table: xHyroM canary `routes.js`

These are the missing routes that are absent from both inventories above. Rows: repo xHyroM/discord-datamining, commit `c2faf65701aeaf71dc179f8ab0bcb256618a7741`, file `data/client/channels/canary/web/scripts/routes.js`. The constant name and template are the client's own route definition; the template expressions are minified parameter names.

| Missing route | file:line | Constant | Exact route string | Method | Parameters |
|---|---|---|---|---|---|
| `/api/ads/creatives/:id/preview/delivery-state` | `data/client/channels/canary/web/scripts/routes.js:121568` | `ADS_CREATIVES_PREVIEW_DELIVERY_STATE` | `/ads/creatives/${e}/preview/delivery-state` | unknown | ${e} |
| `/api/ads/creatives/preview/delivery-state` | `data/client/channels/canary/web/scripts/routes.js:121570` | `ADS_CREATIVES_PREVIEW_DELIVERY_STATE_LOOKBACK` | `/ads/creatives/preview/delivery-state` | unknown | none |
| `/api/ads/ios-attributions/sign-payload` | `data/client/channels/canary/web/scripts/routes.js:121493` | `ADS_IOS_ATTRIBUTION_SIGN_PAYLOAD` | `/ads/ios-attributions/sign-payload` | unknown | none |
| `/api/age-verification/google-wallet/request` | `data/client/channels/canary/web/scripts/routes.js:120695` | `GOOGLE_WALLET_REQUEST` | `/age-verification/google-wallet/request` | unknown | none |
| `/api/age-verification/google-wallet/verify` | `data/client/channels/canary/web/scripts/routes.js:120696` | `GOOGLE_WALLET_VERIFY` | `/age-verification/google-wallet/verify` | unknown | none |
| `/api/age-verification/methods` | `data/client/channels/canary/web/scripts/routes.js:120691` | `AGE_VERIFICATION_METHODS` | `/age-verification/methods` | unknown | none |
| `/api/age-verification/suspended/methods` | `data/client/channels/canary/web/scripts/routes.js:121443` | `SAFETY_HUB_GET_SUSPENDED_AGE_VERIFICATION_METHODS` | `/age-verification/suspended/methods` | unknown | none |
| `/api/ai/fix-grammar` | `data/client/channels/canary/web/scripts/routes.js:120580` | `AI_FIX_GRAMMAR` | `/ai/fix-grammar` | unknown | none |
| `/api/ai/summarize-thread/:id` | `data/client/channels/canary/web/scripts/routes.js:120582` | `AI_SUMMARIZE_THREAD` | `/ai/summarize-thread/${e}` | unknown | ${e} |
| `/api/ai/text-transform` | `data/client/channels/canary/web/scripts/routes.js:120581` | `AI_TEXT_TRANSFORM` | `/ai/text-transform` | unknown | none |
| `/api/ai/title` | `data/client/channels/canary/web/scripts/routes.js:120578` | `AI_TITLE` | `/ai/title` | unknown | none |
| `/api/ai/translate` | `data/client/channels/canary/web/scripts/routes.js:120579` | `AI_TRANSLATE` | `/ai/translate` | unknown | none |
| `/api/apex/experiments/metadata` | `data/client/channels/canary/web/scripts/routes.js:121547` | `APEX_EXPERIMENTS_METADATA` | `/apex/experiments/metadata` | unknown | none |
| `/api/applications/non-games/detectable` | `data/client/channels/canary/web/scripts/routes.js:120762` | `NON_GAMES_DETECTABLE` | `/applications/non-games/detectable` | unknown | none |
| `/api/auth/one-time-login` | `data/client/channels/canary/web/scripts/routes.js:120716` | `ONE_TIME_LOGIN` | `/auth/one-time-login` | unknown | none |
| `/api/billing/apple/acom-subscriptions/migrate` | `data/client/channels/canary/web/scripts/routes.js:120891` | `BILLING_ACOM_SUBSCRIPTION_MIGRATION` | `/billing/apple/acom-subscriptions/migrate` | unknown | none |
| `/api/billing/gift-card/redeem` | `data/client/channels/canary/web/scripts/routes.js:120923` | `BILLING_GIFT_CARD_REDEEM` | `/billing/gift-card/redeem` | unknown | none |
| `/api/billing/gift-card/view` | `data/client/channels/canary/web/scripts/routes.js:120922` | `BILLING_GIFT_CARD_VIEW` | `/billing/gift-card/view` | unknown | none |
| `/api/billing/orders` | `data/client/channels/canary/web/scripts/routes.js:121019` | `ORDER_CREATE` | `/billing/orders` | unknown | none |
| `/api/billing/store-country` | `data/client/channels/canary/web/scripts/routes.js:120924` | `BILLING_STORE_COUNTRY` | `/billing/store-country` | unknown | none |
| `/api/checkpoint` | `data/client/channels/canary/web/scripts/routes.js:121462` | `CHECKPOINT` | `/checkpoint` | unknown | none |
| `/api/checkpoint/complete` | `data/client/channels/canary/web/scripts/routes.js:121463` | `CHECKPOINT_COMPLETE` | `/checkpoint/complete` | unknown | none |
| `/api/checkpoint/reset` | `data/client/channels/canary/web/scripts/routes.js:121464` | `CHECKPOINT_RESET` | `/checkpoint/reset` | unknown | none |
| `/api/clips/autoclips/game-capabilities/:id` | `data/client/channels/canary/web/scripts/routes.js:121278` | `CLIPS_AUTOCLIPS_GAME_CAPABILITIES` | `/clips/autoclips/game-capabilities/${e}` | unknown | ${e} |
| `/api/clips/module-assets` | `data/client/channels/canary/web/scripts/routes.js:121276` | `CLIPS_MODULE_ASSETS` | `/clips/module-assets` | unknown | none |
| `/api/conference-mode/:id/channels` | `data/client/channels/canary/web/scripts/routes.js:121551` | `CONFERENCE_MODE_VOICE_CHANNELS` | `/conference-mode/${e}/channels` | unknown | ${e} |
| `/api/conference-mode/channels/:id` | `data/client/channels/canary/web/scripts/routes.js:121553` | `CONFERENCE_MODE_VOICE_CHANNEL` | `/conference-mode/channels/${e}` | unknown | ${e} |
| `/api/conference-mode/channels/:id/users` | `data/client/channels/canary/web/scripts/routes.js:121555` | `CONFERENCE_MODE_VOICE_CHANNEL_USERS` | `/conference-mode/channels/${e}/users` | unknown | ${e} |
| `/api/conference-mode/conference` | `data/client/channels/canary/web/scripts/routes.js:121557` | `CONFERENCE_MODE_CONFERENCES` | `/conference-mode/conference` | unknown | none |
| `/api/conference-mode/events` | `data/client/channels/canary/web/scripts/routes.js:121556` | `CONFERENCE_MODE_EVENTS` | `/conference-mode/events` | unknown | none |
| `/api/conference-mode/guilds` | `data/client/channels/canary/web/scripts/routes.js:121549` | `CONFERENCE_MODE_GUILDS` | `/conference-mode/guilds` | unknown | none |
| `/api/conjure/applications/:id/channels` | `data/client/channels/canary/web/scripts/routes.js:121613` | `CONJURE_APPLICATION_CHANNELS` | `/conjure/applications/${e}/channels` | unknown | ${e} |
| `/api/conjure/project-limit` | `data/client/channels/canary/web/scripts/routes.js:121602` | `CONJURE_PROJECT_LIMIT` | `/conjure/project-limit` | unknown | none |
| `/api/conjure/projects` | `data/client/channels/canary/web/scripts/routes.js:121597` | `CONJURE_PROJECTS` | `/conjure/projects` | unknown | none |
| `/api/conjure/projects/:id` | `data/client/channels/canary/web/scripts/routes.js:121599` | `CONJURE_PROJECT` | `/conjure/projects/${e}` | unknown | ${e} |
| `/api/conjure/projects/:id/preview-dm` | `data/client/channels/canary/web/scripts/routes.js:121611` | `CONJURE_PROJECT_PREVIEW_DM` | `/conjure/projects/${e}/preview-dm` | unknown | ${e} |
| `/api/conjure/projects/:id/publish` | `data/client/channels/canary/web/scripts/routes.js:121607` | `CONJURE_PROJECT_PUBLISH` | `/conjure/projects/${e}/publish` | unknown | ${e} |
| `/api/conjure/projects/:id/publish-preview` | `data/client/channels/canary/web/scripts/routes.js:121609` | `CONJURE_PROJECT_PUBLISH_PREVIEW` | `/conjure/projects/${e}/publish-preview` | unknown | ${e} |
| `/api/conjure/projects/:id/remix-ticket` | `data/client/channels/canary/web/scripts/routes.js:121606` | `CONJURE_PROJECT_REMIX_TICKET` | `/conjure/projects/${e}/remix-ticket` | unknown | ${e} |
| `/api/conjure/projects/:id/unpublish` | `data/client/channels/canary/web/scripts/routes.js:121601` | `CONJURE_PROJECT_UNPUBLISH` | `/conjure/projects/${e}/unpublish` | unknown | ${e} |
| `/api/conjure/projects/:id/ws-ticket` | `data/client/channels/canary/web/scripts/routes.js:121604` | `CONJURE_PROJECT_WS_TICKET` | `/conjure/projects/${e}/ws-ticket` | unknown | ${e} |
| `/api/conjure/users/@me/projects` | `data/client/channels/canary/web/scripts/routes.js:121598` | `CONJURE_USER_PROJECTS` | `/conjure/users/@me/projects` | unknown | none |
| `/api/conjuring/projects/:id/ack/:id` | `data/client/channels/canary/web/scripts/routes.js:120352` | `CONJURE_PROJECT_ACK` | `/conjuring/projects/${e}/ack/${t}` | unknown | ${e}, ${t} |
| `/api/debug/applied-boosts/ends-at` | `data/client/channels/canary/web/scripts/routes.js:121541` | `APPLIED_BOOST_MODIFY_END_DATE` | `/debug/applied-boosts/ends-at` | unknown | none |
| `/api/discoverable-guilds/mobile-game-communities` | `data/client/channels/canary/web/scripts/routes.js:121084` | `MOBILE_GAME_COMMUNITIES` | `/discoverable-guilds/mobile-game-communities` | unknown | none |
| `/api/emoji-packs` | `data/client/channels/canary/web/scripts/routes.js:120440` | `EMOJI_PACKS` | `/emoji-packs` | unknown | none |
| `/api/family-center/:id/consents` | `data/client/channels/canary/web/scripts/routes.js:121412` | `FAMILY_CENTER_TEEN_CONSENTS` | `/family-center/${e}/consents` | unknown | ${e} |
| `/api/family-center/:id/restricted-schedule/rule` | `data/client/channels/canary/web/scripts/routes.js:121416` | `FAMILY_CENTER_RESTRICTED_SCHEDULE_RULE` | `/family-center/${e}/restricted-schedule/rule` | unknown | ${e} |
| `/api/family-center/:id/restricted-schedule/rules/:id` | `data/client/channels/canary/web/scripts/routes.js:121418` | `FAMILY_CENTER_RESTRICTED_SCHEDULE_RULES` | `/family-center/${e}/restricted-schedule/rules/${t}` | unknown | ${e}, ${t} |
| `/api/family-center/:id/settings-and-consents` | `data/client/channels/canary/web/scripts/routes.js:121409` | `FAMILY_CENTER_TEEN_SETTINGS_AND_CONSENTS` | `/family-center/${e}/settings-and-consents` | unknown | ${e} |
| `/api/family-center/:id/settings-proto` | `data/client/channels/canary/web/scripts/routes.js:121411` | `FAMILY_CENTER_TEEN_SETTINGS` | `/family-center/${e}/settings-proto` | unknown | ${e} |
| `/api/family-center/share-iar-with-parents` | `data/client/channels/canary/web/scripts/routes.js:121414` | `FAMILY_CENTER_SHARE_IAR_WITH_PARENTS` | `/family-center/share-iar-with-parents` | unknown | none |
| `/api/game-organization-invites/:id` | `data/client/channels/canary/web/scripts/routes.js:121582` | `GAME_ORGANIZATION_INVITE` | `/game-organization-invites/${e}` | unknown | ${e} |
| `/api/game-organization-invites/:id/characters` | `data/client/channels/canary/web/scripts/routes.js:121586` | `GAME_ORGANIZATION_INVITE_CHARACTERS` | `/game-organization-invites/${e}/characters` | unknown | ${e} |
| `/api/game-organization-invites/:id/join` | `data/client/channels/canary/web/scripts/routes.js:121584` | `GAME_ORGANIZATION_INVITE_JOIN` | `/game-organization-invites/${e}/join` | unknown | ${e} |
| `/api/game-organizations` | `data/client/channels/canary/web/scripts/routes.js:121575` | `GAME_ORGANIZATIONS` | `/game-organizations` | unknown | none |
| `/api/game-organizations/%3Aid` | `data/client/channels/canary/web/scripts/routes.js:121577` | `GAME_ORGANIZATION_LINK` | `/game-organizations/${encodeURIComponent(e)}` | unknown | ${encodeURIComponent(e)} |
| `/api/game-organizations/:id/:id/invites` | `data/client/channels/canary/web/scripts/routes.js:121581` | `GAME_ORGANIZATION_INVITES` | `/game-organizations/${e}/${t}/invites` | unknown | ${e}, ${t} |
| `/api/game-organizations/invitable/@me` | `data/client/channels/canary/web/scripts/routes.js:121587` | `GAME_ORGANIZATIONS_INVITABLE` | `/game-organizations/invitable/@me` | unknown | none |
| `/api/game-organizations/linkable/@me/:id` | `data/client/channels/canary/web/scripts/routes.js:121579` | `LINKABLE_GAME_ORGANIZATIONS` | `/game-organizations/linkable/@me/${e}` | unknown | ${e} |
| `/api/games/search` | `data/client/channels/canary/web/scripts/routes.js:120766` | `GAMES_SEARCH` | `/games/search` | unknown | none |
| `/api/games/trending` | `data/client/channels/canary/web/scripts/routes.js:120765` | `GAMES_TRENDING` | `/games/trending` | unknown | none |
| `/api/generated-pools/:id` | `data/client/channels/canary/web/scripts/routes.js:120713` | `GENERATED_POOL_BY_ID` | `/generated-pools/${e}` | unknown | ${e} |
| `/api/generated-pools/@me` | `data/client/channels/canary/web/scripts/routes.js:120712` | `GENERATED_POOLS_FOR_CURRENT_USER` | `/generated-pools/@me` | unknown | none |
| `/api/giphy` | `data/client/channels/canary/web/scripts/routes.js:121291` | `GIPHY_ASSET_PATH` | `/giphy` | unknown | none |
| `/api/guild-space/:id/banner/:id.:id` | `data/client/channels/canary/web/scripts/routes.js:121617` | `GUILD_SPACE_BANNER` | `/guild-space/${e}/banner/${t}.${n}` | unknown | ${e}, ${t}, ${n} |
| `/api/guild-space/:id/image-text-widget/:id/:id.:id` | `data/client/channels/canary/web/scripts/routes.js:121615` | `GUILD_SPACE_IMAGE_TEXT_WIDGET_IMAGE` | `/guild-space/${e}/image-text-widget/${t}/${n}.${i}` | unknown | ${e}, ${t}, ${n}, ${i} |
| `/api/holidays/redeem-prize` | `data/client/channels/canary/web/scripts/routes.js:121540` | `HOLIDAY_REDEEM_PRIZE` | `/holidays/redeem-prize` | unknown | none |
| `/api/index/servers/:id` | `data/client/channels/canary/web/scripts/routes.js:121087` | `GUILD_WEB_PAGE` | `/index/servers/${e}` | unknown | ${e} |
| `/api/klipy` | `data/client/channels/canary/web/scripts/routes.js:121292` | `KLIPY_ASSET_PATH` | `/klipy` | unknown | none |
| `/api/layouts/:id/:id` | `data/client/channels/canary/web/scripts/routes.js:120532` | `LAYOUT_SYSTEM` | `/layouts/${e}/${t}` | unknown | ${e}, ${t} |
| `/api/mod-report/:id/close` | `data/client/channels/canary/web/scripts/routes.js:121152` | `MODERATOR_REPORT_CLOSE` | `/mod-report/${e}/close` | unknown | ${e} |
| `/api/mod-report/:id/reopen` | `data/client/channels/canary/web/scripts/routes.js:121153` | `REPORT_TO_MOD_REOPEN` | `/mod-report/${e}/reopen` | unknown | ${e} |
| `/api/oauth2/account-linking-achievement` | `data/client/channels/canary/web/scripts/routes.js:120786` | `OAUTH2_ACCOUNT_LINKING_ACHIEVEMENT` | `/oauth2/account-linking-achievement` | unknown | none |
| `/api/orbs-arcade/games/:id/enrollment` | `data/client/channels/canary/web/scripts/routes.js:121471` | `ORBS_ARCADE_GAME_ENROLLMENT` | `/orbs-arcade/games/${e}/enrollment` | unknown | ${e} |
| `/api/orbs-arcade/games/:id/reset` | `data/client/channels/canary/web/scripts/routes.js:121469` | `ORBS_ARCADE_RESET_GAME` | `/orbs-arcade/games/${e}/reset` | unknown | ${e} |
| `/api/orbs-arcade/games/:id/rewards/claim` | `data/client/channels/canary/web/scripts/routes.js:121468` | `ORBS_ARCADE_CLAIM_REWARDS` | `/orbs-arcade/games/${e}/rewards/claim` | unknown | ${e} |
| `/api/orbs-arcade/games/@me` | `data/client/channels/canary/web/scripts/routes.js:121466` | `ORBS_ARCADE_GAMES` | `/orbs-arcade/games/@me` | unknown | none |
| `/api/partner-sdk/applications/:id/application-storefront` | `data/client/channels/canary/web/scripts/routes.js:121002` | `SOCIAL_LAYER_STOREFRONT_BY_APPLICATION_ID` | `/partner-sdk/applications/${e}/application-storefront` | unknown | ${e} |
| `/api/partner-sdk/applications/:id/storefront/skus/:id` | `data/client/channels/canary/web/scripts/routes.js:121008` | `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_BY_APPLICATION_ID` | `/partner-sdk/applications/${e}/storefront/skus/${t}` | unknown | ${e}, ${t} |
| `/api/partner-sdk/guilds/:id/application-storefront` | `data/client/channels/canary/web/scripts/routes.js:121000` | `SOCIAL_LAYER_APPLICATION_STOREFRONT` | `/partner-sdk/guilds/${e}/application-storefront` | unknown | ${e} |
| `/api/partner-sdk/guilds/:id/application-storefront/announcement` | `data/client/channels/canary/web/scripts/routes.js:121014` | `SOCIAL_LAYER_STOREFRONT_ANNOUNCEMENT` | `/partner-sdk/guilds/${e}/application-storefront/announcement` | unknown | ${e} |
| `/api/partner-sdk/guilds/:id/application-storefront/skus/:id` | `data/client/channels/canary/web/scripts/routes.js:121010` | `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU` | `/partner-sdk/guilds/${e}/application-storefront/skus/${t}` | unknown | ${e}, ${t} |
| `/api/platform-application` | `data/client/channels/canary/web/scripts/routes.js:120347` | `PLATFORM_APPLICATION` | `/platform-application` | unknown | none |
| `/api/private/clip-feedback` | `data/client/channels/canary/web/scripts/routes.js:121275` | `CLIP_FEEDBACK` | `/private/clip-feedback` | unknown | none |
| `/api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id` | `data/client/channels/canary/web/scripts/routes.js:121496` | `QUEST_EARNED_DECISION` | `/quests/earned-decision?quest_ids=${e}&content=${t}${null != n ? ` | unknown | ${e}, ${t} |
| `/api/quests/reset-recent-quest-completions` | `data/client/channels/canary/web/scripts/routes.js:121491` | `QUESTS_RESET_RECENT_QUEST_COMPLETIONS` | `/quests/reset-recent-quest-completions` | unknown | none |
| `/api/reporting/unauthenticated/capabilities` | `data/client/channels/canary/web/scripts/routes.js:121156` | `DSA_CAPABILITIES` | `/reporting/unauthenticated/capabilities` | unknown | none |
| `/api/roblox-applications-supplemental-data` | `data/client/channels/canary/web/scripts/routes.js:120349` | `ROBLOX_APPLICATIONS_SUPPLEMENTAL_DATA` | `/roblox-applications-supplemental-data` | unknown | none |
| `/api/safety-flows/resend/email/reverification/pincode` | `data/client/channels/canary/web/scripts/routes.js:121546` | `SAFETY_FLOWS_RESEND_VERIFICATION_CODE` | `/safety-flows/resend/email/reverification/pincode` | unknown | none |
| `/api/safety-flows/task` | `data/client/channels/canary/web/scripts/routes.js:121544` | `SAFETY_FLOWS_TASK` | `/safety-flows/task` | unknown | none |
| `/api/storefront/pricing` | `data/client/channels/canary/web/scripts/routes.js:120978` | `STOREFRONT_PRICES` | `/storefront/pricing` | unknown | none |
| `/api/storefront/products` | `data/client/channels/canary/web/scripts/routes.js:120971` | `STOREFRONT_PRODUCTS_WITH_SKUS` | `/storefront/products` | unknown | none |
| `/api/storefront/products/sku/:id` | `data/client/channels/canary/web/scripts/routes.js:120974` | `STOREFRONT_PRODUCT_BY_SKU_ID` | `/storefront/products/sku/${e}` | unknown | ${e} |
| `/api/surveys/:id/session` | `data/client/channels/canary/web/scripts/routes.js:121167` | `SURVEY_SESSION` | `/surveys/${e}/session` | unknown | ${e} |
| `/api/surveys/:id/session/submit` | `data/client/channels/canary/web/scripts/routes.js:121168` | `SURVEY_SESSION_SUBMIT` | `/surveys/${e}/session/submit` | unknown | ${e} |
| `/api/templates/:id/:id` | `data/client/channels/canary/web/scripts/routes.js:120533` | `LAYOUT_SYSTEM_TEMPLATE` | `/templates/${e}/${t}` | unknown | ${e}, ${t} |
| `/api/threads/bulk` | `data/client/channels/canary/web/scripts/routes.js:120492` | `THREADS_BULK` | `/threads/bulk` | unknown | none |
| `/api/user-offers/reverse-trial` | `data/client/channels/canary/web/scripts/routes.js:121422` | `CREATE_REVERSE_TRIAL` | `/user-offers/reverse-trial` | unknown | none |
| `/api/users/@me/affinities/v2/channels` | `data/client/channels/canary/web/scripts/routes.js:121099` | `CHANNEL_AFFINITIES_V2` | `/users/@me/affinities/v2/channels` | unknown | none |
| `/api/users/@me/age-verification/check` | `data/client/channels/canary/web/scripts/routes.js:120707` | `AGE_VERIFICATION_REACTIVE_CHECK` | `/users/@me/age-verification/check` | unknown | none |
| `/api/users/@me/age-verification/reset` | `data/client/channels/canary/web/scripts/routes.js:120708` | `AGE_VERIFICATION_RESET` | `/users/@me/age-verification/reset` | unknown | none |
| `/api/users/@me/badges/:id/acknowledge` | `data/client/channels/canary/web/scripts/routes.js:120306` | `USER_BADGE_ACK` | `/users/@me/badges/${e}/acknowledge` | unknown | ${e} |
| `/api/users/@me/billing/payment-source-creation-context` | `data/client/channels/canary/web/scripts/routes.js:120918` | `BILLING_PAYMENT_SOURCE_CREATION_CONTEXT` | `/users/@me/billing/payment-source-creation-context` | unknown | none |
| `/api/users/@me/billing/stripe/payment-elements/setup-intents` | `data/client/channels/canary/web/scripts/routes.js:120851` | `BILLING_STRIPE_SETUP_INTENT_SECRET_FOR_PAYMENT_ELEMENTS` | `/users/@me/billing/stripe/payment-elements/setup-intents` | unknown | none |
| `/api/users/@me/connections/:id/%3Aid/refresh` | `data/client/channels/canary/web/scripts/routes.js:120670` | `CONNECTION_REFRESH` | `/users/@me/connections/${e}/${escape(t)}/refresh` | unknown | ${e}, ${escape(t)} |
| `/api/users/@me/embedded-survey/action` | `data/client/channels/canary/web/scripts/routes.js:121165` | `EMBEDDED_SURVEY_ACTION` | `/users/@me/embedded-survey/action` | unknown | none |
| `/api/users/@me/notification-settings/muted-games` | `data/client/channels/canary/web/scripts/routes.js:120364` | `GAME_NOTIFICATION_SETTINGS` | `/users/@me/notification-settings/muted-games` | unknown | none |
| `/api/users/@me/premium-group/invites` | `data/client/channels/canary/web/scripts/routes.js:120937` | `PREMIUM_GROUP_INVITES` | `/users/@me/premium-group/invites` | unknown | none |
| `/api/users/@me/premium-group/membership` | `data/client/channels/canary/web/scripts/routes.js:120936` | `PREMIUM_GROUP_MEMBERSHIP` | `/users/@me/premium-group/membership` | unknown | none |
| `/api/users/@me/unclaimed-games` | `data/client/channels/canary/web/scripts/routes.js:120661` | `UNCLAIMED_GAMES` | `/users/@me/unclaimed-games` | unknown | none |
| `/api/users/@me/valid-collectibles-gift-recipients-batch` | `data/client/channels/canary/web/scripts/routes.js:120543` | `COLLECTIBLES_VALID_GIFT_RECIPIENTS_BATCH` | `/users/@me/valid-collectibles-gift-recipients-batch` | unknown | none |
| `/api/users/@me/wishlist/items` | `data/client/channels/canary/web/scripts/routes.js:120322` | `USER_WISHLIST_ITEMS` | `/users/@me/wishlist/items` | unknown | none |
| `/api/voice-hangouts/:id/:id` | `data/client/channels/canary/web/scripts/routes.js:120572` | `VOICE_HANGOUT_BANNER` | `/voice-hangouts/${e}/${t}` | unknown | ${e}, ${t} |
| `/api/wishlist/gift-recommendations` | `data/client/channels/canary/web/scripts/routes.js:120327` | `USER_WISHLIST_RECOMMENDATIONS` | `/wishlist/gift-recommendations` | unknown | none |
| `/api/wishlists/:id` | `data/client/channels/canary/web/scripts/routes.js:120320` | `USER_WISHLIST` | `/wishlists/${e}` | unknown | ${e} |
| `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id` | `data/client/channels/canary/web/scripts/routes.js:120872` | `BILLING_STANDALONE_CHECKOUT_LOGIN_HANDOFF` | `${window.GLOBAL_ENV.WEBAPP_ENDPOINT}/billing/premium/subscribe/login-handoff?handoff_key=${e}&handoff_token=${t}&destination=${n}` | unknown | ${window.GLOBAL_ENV.WEBAPP_ENDPOINT}, ${e}, ${t}, ${n} |

Rows: 117.

## New evidence beyond Gravecord

The Gravecord match file (`gravecord-missing-matches.json`, 174 rows covering 108 of the 489 routes). The datamining sources add evidence for **381 routes that Gravecord does not cover**.

| Datamining evidence | Routes |
|---|---|
| routes.json | 128 |
| routes.js | 91 |
| routes.json+apis.json | 87 |
| apis.json | 75 |

### Strongest new findings
Routes discovered only in the canary `routes.js` bundle (no Gravecord match, no entry in either inventory), with exact template and constant:

| Missing route | file:line | Constant | Exact route string |
|---|---|---|---|
| `/api/ads/creatives/:id/preview/delivery-state` | `routes.js:121568` | `ADS_CREATIVES_PREVIEW_DELIVERY_STATE` | `/ads/creatives/${e}/preview/delivery-state` |
| `/api/ads/creatives/preview/delivery-state` | `routes.js:121570` | `ADS_CREATIVES_PREVIEW_DELIVERY_STATE_LOOKBACK` | `/ads/creatives/preview/delivery-state` |
| `/api/ads/ios-attributions/sign-payload` | `routes.js:121493` | `ADS_IOS_ATTRIBUTION_SIGN_PAYLOAD` | `/ads/ios-attributions/sign-payload` |
| `/api/age-verification/google-wallet/request` | `routes.js:120695` | `GOOGLE_WALLET_REQUEST` | `/age-verification/google-wallet/request` |
| `/api/age-verification/google-wallet/verify` | `routes.js:120696` | `GOOGLE_WALLET_VERIFY` | `/age-verification/google-wallet/verify` |
| `/api/ai/summarize-thread/:id` | `routes.js:120582` | `AI_SUMMARIZE_THREAD` | `/ai/summarize-thread/${e}` |
| `/api/ai/title` | `routes.js:120578` | `AI_TITLE` | `/ai/title` |
| `/api/apex/experiments/metadata` | `routes.js:121547` | `APEX_EXPERIMENTS_METADATA` | `/apex/experiments/metadata` |
| `/api/applications/non-games/detectable` | `routes.js:120762` | `NON_GAMES_DETECTABLE` | `/applications/non-games/detectable` |
| `/api/auth/one-time-login` | `routes.js:120716` | `ONE_TIME_LOGIN` | `/auth/one-time-login` |
| `/api/billing/apple/acom-subscriptions/migrate` | `routes.js:120891` | `BILLING_ACOM_SUBSCRIPTION_MIGRATION` | `/billing/apple/acom-subscriptions/migrate` |
| `/api/billing/gift-card/view` | `routes.js:120922` | `BILLING_GIFT_CARD_VIEW` | `/billing/gift-card/view` |
| `/api/billing/store-country` | `routes.js:120924` | `BILLING_STORE_COUNTRY` | `/billing/store-country` |
| `/api/clips/autoclips/game-capabilities/:id` | `routes.js:121278` | `CLIPS_AUTOCLIPS_GAME_CAPABILITIES` | `/clips/autoclips/game-capabilities/${e}` |
| `/api/clips/module-assets` | `routes.js:121276` | `CLIPS_MODULE_ASSETS` | `/clips/module-assets` |
| `/api/conference-mode/:id/channels` | `routes.js:121551` | `CONFERENCE_MODE_VOICE_CHANNELS` | `/conference-mode/${e}/channels` |
| `/api/conference-mode/channels/:id` | `routes.js:121553` | `CONFERENCE_MODE_VOICE_CHANNEL` | `/conference-mode/channels/${e}` |
| `/api/conference-mode/channels/:id/users` | `routes.js:121555` | `CONFERENCE_MODE_VOICE_CHANNEL_USERS` | `/conference-mode/channels/${e}/users` |
| `/api/conference-mode/conference` | `routes.js:121557` | `CONFERENCE_MODE_CONFERENCES` | `/conference-mode/conference` |
| `/api/conference-mode/events` | `routes.js:121556` | `CONFERENCE_MODE_EVENTS` | `/conference-mode/events` |
| `/api/conference-mode/guilds` | `routes.js:121549` | `CONFERENCE_MODE_GUILDS` | `/conference-mode/guilds` |
| `/api/conjure/applications/:id/channels` | `routes.js:121613` | `CONJURE_APPLICATION_CHANNELS` | `/conjure/applications/${e}/channels` |
| `/api/conjure/projects/:id/publish` | `routes.js:121607` | `CONJURE_PROJECT_PUBLISH` | `/conjure/projects/${e}/publish` |
| `/api/conjure/projects/:id/publish-preview` | `routes.js:121609` | `CONJURE_PROJECT_PUBLISH_PREVIEW` | `/conjure/projects/${e}/publish-preview` |
| `/api/conjure/projects/:id/remix-ticket` | `routes.js:121606` | `CONJURE_PROJECT_REMIX_TICKET` | `/conjure/projects/${e}/remix-ticket` |
| `/api/conjure/users/@me/projects` | `routes.js:121598` | `CONJURE_USER_PROJECTS` | `/conjure/users/@me/projects` |
| `/api/conjuring/projects/:id/ack/:id` | `routes.js:120352` | `CONJURE_PROJECT_ACK` | `/conjuring/projects/${e}/ack/${t}` |
| `/api/debug/applied-boosts/ends-at` | `routes.js:121541` | `APPLIED_BOOST_MODIFY_END_DATE` | `/debug/applied-boosts/ends-at` |
| `/api/discoverable-guilds/mobile-game-communities` | `routes.js:121084` | `MOBILE_GAME_COMMUNITIES` | `/discoverable-guilds/mobile-game-communities` |
| `/api/family-center/:id/consents` | `routes.js:121412` | `FAMILY_CENTER_TEEN_CONSENTS` | `/family-center/${e}/consents` |
| `/api/family-center/:id/settings-and-consents` | `routes.js:121409` | `FAMILY_CENTER_TEEN_SETTINGS_AND_CONSENTS` | `/family-center/${e}/settings-and-consents` |
| `/api/family-center/share-iar-with-parents` | `routes.js:121414` | `FAMILY_CENTER_SHARE_IAR_WITH_PARENTS` | `/family-center/share-iar-with-parents` |
| `/api/game-organization-invites/:id` | `routes.js:121582` | `GAME_ORGANIZATION_INVITE` | `/game-organization-invites/${e}` |
| `/api/game-organization-invites/:id/characters` | `routes.js:121586` | `GAME_ORGANIZATION_INVITE_CHARACTERS` | `/game-organization-invites/${e}/characters` |
| `/api/game-organization-invites/:id/join` | `routes.js:121584` | `GAME_ORGANIZATION_INVITE_JOIN` | `/game-organization-invites/${e}/join` |
| `/api/game-organizations` | `routes.js:121575` | `GAME_ORGANIZATIONS` | `/game-organizations` |
| `/api/game-organizations/%3Aid` | `routes.js:121577` | `GAME_ORGANIZATION_LINK` | `/game-organizations/${encodeURIComponent(e)}` |
| `/api/game-organizations/:id/:id/invites` | `routes.js:121581` | `GAME_ORGANIZATION_INVITES` | `/game-organizations/${e}/${t}/invites` |
| `/api/game-organizations/invitable/@me` | `routes.js:121587` | `GAME_ORGANIZATIONS_INVITABLE` | `/game-organizations/invitable/@me` |
| `/api/game-organizations/linkable/@me/:id` | `routes.js:121579` | `LINKABLE_GAME_ORGANIZATIONS` | `/game-organizations/linkable/@me/${e}` |
| `/api/games/search` | `routes.js:120766` | `GAMES_SEARCH` | `/games/search` |
| `/api/games/trending` | `routes.js:120765` | `GAMES_TRENDING` | `/games/trending` |
| `/api/generated-pools/:id` | `routes.js:120713` | `GENERATED_POOL_BY_ID` | `/generated-pools/${e}` |
| `/api/generated-pools/@me` | `routes.js:120712` | `GENERATED_POOLS_FOR_CURRENT_USER` | `/generated-pools/@me` |
| `/api/giphy` | `routes.js:121291` | `GIPHY_ASSET_PATH` | `/giphy` |
| `/api/guild-space/:id/banner/:id.:id` | `routes.js:121617` | `GUILD_SPACE_BANNER` | `/guild-space/${e}/banner/${t}.${n}` |
| `/api/guild-space/:id/image-text-widget/:id/:id.:id` | `routes.js:121615` | `GUILD_SPACE_IMAGE_TEXT_WIDGET_IMAGE` | `/guild-space/${e}/image-text-widget/${t}/${n}.${i}` |
| `/api/holidays/redeem-prize` | `routes.js:121540` | `HOLIDAY_REDEEM_PRIZE` | `/holidays/redeem-prize` |
| `/api/index/servers/:id` | `routes.js:121087` | `GUILD_WEB_PAGE` | `/index/servers/${e}` |
| `/api/klipy` | `routes.js:121292` | `KLIPY_ASSET_PATH` | `/klipy` |
| `/api/layouts/:id/:id` | `routes.js:120532` | `LAYOUT_SYSTEM` | `/layouts/${e}/${t}` |
| `/api/mod-report/:id/close` | `routes.js:121152` | `MODERATOR_REPORT_CLOSE` | `/mod-report/${e}/close` |
| `/api/mod-report/:id/reopen` | `routes.js:121153` | `REPORT_TO_MOD_REOPEN` | `/mod-report/${e}/reopen` |
| `/api/oauth2/account-linking-achievement` | `routes.js:120786` | `OAUTH2_ACCOUNT_LINKING_ACHIEVEMENT` | `/oauth2/account-linking-achievement` |
| `/api/orbs-arcade/games/:id/enrollment` | `routes.js:121471` | `ORBS_ARCADE_GAME_ENROLLMENT` | `/orbs-arcade/games/${e}/enrollment` |
| `/api/orbs-arcade/games/:id/reset` | `routes.js:121469` | `ORBS_ARCADE_RESET_GAME` | `/orbs-arcade/games/${e}/reset` |
| `/api/orbs-arcade/games/:id/rewards/claim` | `routes.js:121468` | `ORBS_ARCADE_CLAIM_REWARDS` | `/orbs-arcade/games/${e}/rewards/claim` |
| `/api/orbs-arcade/games/@me` | `routes.js:121466` | `ORBS_ARCADE_GAMES` | `/orbs-arcade/games/@me` |
| `/api/partner-sdk/applications/:id/storefront/skus/:id` | `routes.js:121008` | `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_BY_APPLICATION_ID` | `/partner-sdk/applications/${e}/storefront/skus/${t}` |
| `/api/partner-sdk/guilds/:id/application-storefront` | `routes.js:121000` | `SOCIAL_LAYER_APPLICATION_STOREFRONT` | `/partner-sdk/guilds/${e}/application-storefront` |
| `/api/partner-sdk/guilds/:id/application-storefront/announcement` | `routes.js:121014` | `SOCIAL_LAYER_STOREFRONT_ANNOUNCEMENT` | `/partner-sdk/guilds/${e}/application-storefront/announcement` |
| `/api/partner-sdk/guilds/:id/application-storefront/skus/:id` | `routes.js:121010` | `SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU` | `/partner-sdk/guilds/${e}/application-storefront/skus/${t}` |
| `/api/platform-application` | `routes.js:120347` | `PLATFORM_APPLICATION` | `/platform-application` |
| `/api/private/clip-feedback` | `routes.js:121275` | `CLIP_FEEDBACK` | `/private/clip-feedback` |
| `/api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id` | `routes.js:121496` | `QUEST_EARNED_DECISION` | `/quests/earned-decision?quest_ids=${e}&content=${t}${null != n ? ` |
| `/api/quests/reset-recent-quest-completions` | `routes.js:121491` | `QUESTS_RESET_RECENT_QUEST_COMPLETIONS` | `/quests/reset-recent-quest-completions` |
| `/api/reporting/unauthenticated/capabilities` | `routes.js:121156` | `DSA_CAPABILITIES` | `/reporting/unauthenticated/capabilities` |
| `/api/roblox-applications-supplemental-data` | `routes.js:120349` | `ROBLOX_APPLICATIONS_SUPPLEMENTAL_DATA` | `/roblox-applications-supplemental-data` |
| `/api/safety-flows/resend/email/reverification/pincode` | `routes.js:121546` | `SAFETY_FLOWS_RESEND_VERIFICATION_CODE` | `/safety-flows/resend/email/reverification/pincode` |
| `/api/safety-flows/task` | `routes.js:121544` | `SAFETY_FLOWS_TASK` | `/safety-flows/task` |
| `/api/storefront/pricing` | `routes.js:120978` | `STOREFRONT_PRICES` | `/storefront/pricing` |
| `/api/storefront/products` | `routes.js:120971` | `STOREFRONT_PRODUCTS_WITH_SKUS` | `/storefront/products` |
| `/api/storefront/products/sku/:id` | `routes.js:120974` | `STOREFRONT_PRODUCT_BY_SKU_ID` | `/storefront/products/sku/${e}` |
| `/api/surveys/:id/session` | `routes.js:121167` | `SURVEY_SESSION` | `/surveys/${e}/session` |
| `/api/surveys/:id/session/submit` | `routes.js:121168` | `SURVEY_SESSION_SUBMIT` | `/surveys/${e}/session/submit` |
| `/api/templates/:id/:id` | `routes.js:120533` | `LAYOUT_SYSTEM_TEMPLATE` | `/templates/${e}/${t}` |
| `/api/threads/bulk` | `routes.js:120492` | `THREADS_BULK` | `/threads/bulk` |
| `/api/user-offers/reverse-trial` | `routes.js:121422` | `CREATE_REVERSE_TRIAL` | `/user-offers/reverse-trial` |
| `/api/users/@me/affinities/v2/channels` | `routes.js:121099` | `CHANNEL_AFFINITIES_V2` | `/users/@me/affinities/v2/channels` |
| `/api/users/@me/age-verification/check` | `routes.js:120707` | `AGE_VERIFICATION_REACTIVE_CHECK` | `/users/@me/age-verification/check` |
| `/api/users/@me/badges/:id/acknowledge` | `routes.js:120306` | `USER_BADGE_ACK` | `/users/@me/badges/${e}/acknowledge` |
| `/api/users/@me/billing/stripe/payment-elements/setup-intents` | `routes.js:120851` | `BILLING_STRIPE_SETUP_INTENT_SECRET_FOR_PAYMENT_ELEMENTS` | `/users/@me/billing/stripe/payment-elements/setup-intents` |
| `/api/users/@me/connections/:id/%3Aid/refresh` | `routes.js:120670` | `CONNECTION_REFRESH` | `/users/@me/connections/${e}/${escape(t)}/refresh` |
| `/api/users/@me/embedded-survey/action` | `routes.js:121165` | `EMBEDDED_SURVEY_ACTION` | `/users/@me/embedded-survey/action` |
| `/api/users/@me/notification-settings/muted-games` | `routes.js:120364` | `GAME_NOTIFICATION_SETTINGS` | `/users/@me/notification-settings/muted-games` |
| `/api/users/@me/premium-group/invites` | `routes.js:120937` | `PREMIUM_GROUP_INVITES` | `/users/@me/premium-group/invites` |
| `/api/users/@me/premium-group/membership` | `routes.js:120936` | `PREMIUM_GROUP_MEMBERSHIP` | `/users/@me/premium-group/membership` |
| `/api/users/@me/unclaimed-games` | `routes.js:120661` | `UNCLAIMED_GAMES` | `/users/@me/unclaimed-games` |
| `/api/users/@me/valid-collectibles-gift-recipients-batch` | `routes.js:120543` | `COLLECTIBLES_VALID_GIFT_RECIPIENTS_BATCH` | `/users/@me/valid-collectibles-gift-recipients-batch` |
| `/api/voice-hangouts/:id/:id` | `routes.js:120572` | `VOICE_HANGOUT_BANNER` | `/voice-hangouts/${e}/${t}` |
| `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id` | `routes.js:120872` | `BILLING_STANDALONE_CHECKOUT_LOGIN_HANDOFF` | `${window.GLOBAL_ENV.WEBAPP_ENDPOINT}/billing/premium/subscribe/login-handoff?handoff_key=${e}&handoff_token=${t}&destination=${n}` |

Routes only in the canary bundle: 91. Full evidence for every route is in `Test/Spacebar.Server/fixtures/missing-routes-datamining.json`.

## Remaining unmatched

None: every one of the 489 routes is matched by at least one of xHyroM `routes.json`, yummy `apis.json`, the canary `routes.js` bundle, or the existing Gravecord match file.

## Counts

| Metric | Value |
|---|---|
| Missing routes in scope | 489 |
| Matched by xHyroM routes.json | 274 |
| Matched by yummy apis.json | 222 |
| Matched only by canary routes.js | 117 |
| Already covered by Gravecord matches | 108 |
| New evidence beyond Gravecord | 381 |
| Unmatched by every source | 0 |
