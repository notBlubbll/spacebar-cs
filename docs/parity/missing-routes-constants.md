# Missing routes cross-reference: Discord-Datamining + hackermondev endpoint table

## Identity

- **Discord-Datamining/Discord-Datamining** (canonical repo), file `current.js`, commit `fa0afd51c7c059d36d0efb3459e219a17557110c` (2026-12-10T18:47:29Z), build **692151** (from its commit note). Raw: `https://raw.githubusercontent.com/Discord-Datamining/Discord-Datamining/fa0afd51c7c059d36d0efb3459e219a17557110c/current.js`. The repo is ~21 GB; a full clone is not practical, so the current snapshot was fetched directly by commit SHA.
- **hackermondev gist** `c0a2cb3648510d2c0f6caf268a1bed0fbb202c0c`, file `api endpoints.md` (last updated 2026-10-30T04:33:27Z), raw blob `67022400dc5df02337873a32851cb798006cd496`. URL: `https://gist.github.com/hackermondev/c0a2cb3648510d2c0f6caf268a1bed0fbb202c0c`.
- Target list: `missing-segwise.json` (489 routes).
- Prior coverage baseline: `gravecord-missing-matches.json` (174 entries, 108 distinct routes).
- Normalization: `{param}` / `:param` / `[arg]` / `${expr}` / `%3Aparam` all collapse to `:p`; leading `/api` added to gist and Datamining fragments; query strings stripped for matching (kept in the route text). Methods are not present in either source and are recorded as `unknown`.

## Summary

| Metric | Count |
|---|---|
| Missing routes | 489 |
| Gist entries parsed (constant -> path) | 908 |
| Datamining route fragments extracted from current.js | 1532 |
| Matched exactly (gist or Datamining) | 481 |
| &nbsp;&nbsp;of which matched by gist | 460 |
| &nbsp;&nbsp;of which matched by Datamining | 478 |
| New evidence (matched here, not in gravecord baseline) | 374 |
| Remaining unmatched | 8 |

## Match table

| Missing route | Source | Commit/Gist | file:line | Constant | Method | Notes |
|---|---|---|---|---|---|---|
| `/api/activities` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:47; current.js:23 | ACTIVITIES | unknown |  |
| `/api/activities/statistics/applications/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:46; current.js:23 | APPLICATION_ACTIVITY_STATISTICS | unknown |  |
| `/api/activities/trace-grant` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/ads/creatives/:id/preview/delivery-state` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:892; current.js:23 | ADS_CREATIVES_PREVIEW_DELIVERY_STATE | unknown |  |
| `/api/ads/creatives/preview/delivery-state` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:893; current.js:23 | ADS_CREATIVES_PREVIEW_DELIVERY_STATE_LOOKBACK | unknown |  |
| `/api/ads/ios-attributions/sign-payload` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:840; current.js:23 | ADS_IOS_ATTRIBUTION_SIGN_PAYLOAD | unknown |  |
| `/api/age-verification/google-wallet/request` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:289; current.js:23 | GOOGLE_WALLET_REQUEST | unknown |  |
| `/api/age-verification/google-wallet/suspended/request` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:291; current.js:23 | GOOGLE_WALLET_REQUEST_SUSPENDED_USER | unknown |  |
| `/api/age-verification/google-wallet/suspended/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:292; current.js:23 | GOOGLE_WALLET_VERIFY_SUSPENDED_USER | unknown |  |
| `/api/age-verification/google-wallet/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:290; current.js:23 | GOOGLE_WALLET_VERIFY | unknown |  |
| `/api/age-verification/incode/interview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:284; current.js:23 | REGISTER_INCODE_INTERVIEW | unknown |  |
| `/api/age-verification/incode/session` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:285; current.js:23 | CREATE_INCODE_SESSION | unknown |  |
| `/api/age-verification/manual-review` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:282; current.js:23 | AGE_VERIFICATION_MANUAL_REVIEW | unknown |  |
| `/api/age-verification/methods` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:286; current.js:23 | AGE_VERIFICATION_METHODS | unknown |  |
| `/api/age-verification/methods/v2` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:287; current.js:23 | AGE_VERIFICATION_METHODS_V2 | unknown |  |
| `/api/age-verification/suspended/manual-review` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:283; current.js:23 | AGE_VERIFICATION_SUSPENDED_MANUAL_REVIEW | unknown |  |
| `/api/age-verification/suspended/methods` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:805; current.js:23 | SAFETY_HUB_GET_SUSPENDED_AGE_VERIFICATION_METHODS | unknown |  |
| `/api/age-verification/suspended/methods/v2` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:288; current.js:23 | AGE_VERIFICATION_SUSPENDED_METHODS_V2 | unknown |  |
| `/api/age-verification/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:280; current.js:23 | VERIFY_AGE | unknown |  |
| `/api/age-verification/verify/v2` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:281; current.js:23 | VERIFY_AGE_V2 | unknown |  |
| `/api/ai/fix-grammar` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:191; current.js:23 | AI_FIX_GRAMMAR | unknown |  |
| `/api/ai/summarize-thread/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:193; current.js:23 | AI_SUMMARIZE_THREAD | unknown |  |
| `/api/ai/text-transform` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:192; current.js:23 | AI_TEXT_TRANSFORM | unknown |  |
| `/api/ai/title` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:189; current.js:23 | AI_TITLE | unknown |  |
| `/api/ai/translate` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:190; current.js:23 | AI_TRANSLATE | unknown |  |
| `/api/apex/experiments/metadata` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:878; current.js:23 | APEX_EXPERIMENTS_METADATA | unknown |  |
| `/api/application-directory/applications/:id/embed` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:732; current.js:23 | APPLICATION_DIRECTORY_EMBED_APPLICATION | unknown |  |
| `/api/application-directory/collection-items/:id/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:737; current.js:23 | APPLICATION_DIRECTORY_COLLECTION_ITEM_IMAGE | unknown |  |
| `/api/applications-with-assets` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:662; current.js:23 | APPLICATIONS_WITH_ASSETS | unknown |  |
| `/api/applications/:id/app-assets/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:543; current.js:23 | APPLICATION_ASSET | unknown |  |
| `/api/applications/:id/app-icons/:id.png` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:351; current.js:23 | APPLICATION_ICON | unknown |  |
| `/api/applications/:id/branches` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:355; current.js:23 | OWNED_APPLICATION_BRANCHES,APPLICATION_BRANCH_LIST | unknown |  |
| `/api/applications/:id/branches/:id/builds/:id/size` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:481; current.js:23 | APPLICATION_BUILD_SIZE | unknown |  |
| `/api/applications/:id/branches/:id/builds/live` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:480; current.js:23 | APPLICATION_LIVE_BUILD | unknown |  |
| `/api/applications/:id/branches/:id/storage` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:544; current.js:23 | APPLICATION_STORAGE | unknown |  |
| `/api/applications/:id/managed-links/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:533; current.js:23 | APPLICATION_MANAGED_ACTIVITY_LINK | unknown |  |
| `/api/applications/:id/payment-payout-groups` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:698; current.js:23 | PAYMENT_PAYOUT_GROUPS | unknown |  |
| `/api/applications/:id/quick-links/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:534; current.js:23 | APPLICATION_QUICK_ACTIVITY_LINK | unknown |  |
| `/api/applications/:id/store-layout` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:855; current.js:23 | STORE_LAYOUT | unknown |  |
| `/api/applications/:id/subscription-group-listings/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:756; current.js:23 | APPLICATION_SUBSCRIPTION_GROUP_LISTING | unknown |  |
| `/api/applications/:id/transfer` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:663; current.js:23 | APPLICATION_OWNER_TRANSFER | unknown |  |
| `/api/applications/:id/trusted-links/check` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:605; current.js:23 | ACTIVITIES_TRUSTED_LINKS | unknown |  |
| `/api/applications/non-games/detectable` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:348; current.js:23 | NON_GAMES_DETECTABLE | unknown |  |
| `/api/applications/storefront/interactions/premium-button/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:488; current.js:23 | STOREFRONT_PREMIUM_BUTTON | unknown |  |
| `/api/applications/trending/global` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:485; current.js:23 | APPLICATIONS_TRENDING | unknown |  |
| `/api/auth/authorize-ip` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:330; current.js:23 | AUTHORIZE_IP | unknown |  |
| `/api/auth/login/generated-user/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:300; current.js:23 | LOGIN_GENERATED_USER | unknown |  |
| `/api/auth/one-time-login` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:305; current.js:23 | ONE_TIME_LOGIN | unknown |  |
| `/api/auth/register/phone` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:312; current.js:23 | REGISTER_PHONE | unknown |  |
| `/api/auth/revert` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:861; current.js:23 | ACCOUNT_REVERT | unknown |  |
| `/api/auth/sessions/debug/notifications` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:752; current.js:23 | AUTH_SESSION_NOTIFICATIONS_DEBUG | unknown |  |
| `/api/avatar-decoration-presets/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/avatars/:id/archived/:id/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/badge-icons/:id.png` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:789; current.js:23 | BADGE_ICON | unknown |  |
| `/api/billing/apple/acom-subscriptions/migrate` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:440; current.js:23 | BILLING_ACOM_SUBSCRIPTION_MIGRATION | unknown |  |
| `/api/billing/apple/apply-receipt` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:436; current.js:23 | BILLING_APPLY_APPLE_RECEIPT | unknown |  |
| `/api/billing/apple/jwt-token` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:439; current.js:23 | BILLING_CREATE_APPLE_IAP_JWT_TOKEN | unknown |  |
| `/api/billing/apple/subscriptions/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:437; current.js:23 | BILLING_APPLE_SUBSCRIPTION | unknown |  |
| `/api/billing/gift-card/redeem` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:458; current.js:23 | BILLING_GIFT_CARD_REDEEM | unknown |  |
| `/api/billing/gift-card/view` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:457; current.js:23 | BILLING_GIFT_CARD_VIEW | unknown |  |
| `/api/billing/orders` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:523; current.js:23 | ORDER_CREATE,ORDER_LIST | unknown |  |
| `/api/billing/orders/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:522; current.js:23 | ORDER_GET,ORDER_UPDATE | unknown |  |
| `/api/billing/orders/:id/cancel-signing` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:528; current.js:23 | ORDER_CANCEL_SIGNING | unknown |  |
| `/api/billing/orders/:id/discard` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:529; current.js:23 | ORDER_DISCARD | unknown |  |
| `/api/billing/orders/:id/entitlements` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:530; current.js:23 | ORDER_ENTITLEMENTS | unknown |  |
| `/api/billing/orders/:id/line-items/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:525; current.js:23 | ORDER_PATCH_LINE_ITEM | unknown |  |
| `/api/billing/orders/:id/sign` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:527; current.js:23 | ORDER_SIGN | unknown |  |
| `/api/billing/past-due-payment/invoice` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:460; current.js:23 | BILLING_PAST_DUE_PAYMENT_INVOICE | unknown |  |
| `/api/billing/past-due-payment/pay` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:461; current.js:23 | BILLING_PAST_DUE_PAYMENT_PAY | unknown |  |
| `/api/billing/past-due-payment/payment-intent` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/billing/past-due-payment/payment-source` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:464; current.js:23 | BILLING_PAST_DUE_PAYMENT_PAYMENT_SOURCE | unknown |  |
| `/api/billing/past-due-payment/setup-intent` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:462; current.js:23 | BILLING_PAST_DUE_PAYMENT_SETUP_INTENT | unknown |  |
| `/api/billing/past-due-payment/validate-billing-address` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:463; current.js:23 | BILLING_PAST_DUE_PAYMENT_VALIDATE_BILLING_ADDRESS | unknown |  |
| `/api/billing/popup-bridge/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:429; current.js:23 | BILLING_POPUP_BRIDGE | unknown |  |
| `/api/billing/popup-bridge/:id/callback` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:430; current.js:23 | BILLING_POPUP_BRIDGE_CALLBACK | unknown |  |
| `/api/billing/popup-bridge/:id/callback/:id/:id` | - | - | - | unknown | unknown | near: gist BILLING_POPUP_BRIDGE_CALLBACK_REDIRECT_PREFIX '/billing/popup-bridge/[arg]/callback/[arg]/' (L431) and DD '/billing/popup-bridge/${e}/callback' have fewer segments |
| `/api/billing/store-country` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:459; current.js:23 | BILLING_STORE_COUNTRY | unknown |  |
| `/api/billing/verify-purchase-request` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:331; current.js:23 | AUTHORIZE_PAYMENT | unknown |  |
| `/api/branches` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:482; current.js:23 | APPLICATION_BRANCHES | unknown |  |
| `/api/captcha/decider` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:279; current.js:23 | CAPTCHA_TEST | unknown |  |
| `/api/channels/:id/add-safety-warning` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:846; current.js:23 | ADD_SAFETY_WARNING | unknown |  |
| `/api/channels/:id/application-commands/search` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:725; current.js:23 | APPLICATION_COMMANDS_SEARCH | unknown |  |
| `/api/channels/:id/clips-remote-trigger` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:724; current.js:23 | SEND_CLIPS_REMOTE_TRIGGER | unknown |  |
| `/api/channels/:id/conversations` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:174; current.js:23 | CHANNEL_CONVERSATIONS | unknown |  |
| `/api/channels/:id/conversations/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:175; current.js:23 | CHANNEL_CONVERSATION | unknown |  |
| `/api/channels/:id/conversations/:id/messages` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:176; current.js:23 | CHANNEL_CONVERSATION_MESSAGES | unknown |  |
| `/api/channels/:id/convert` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:209; current.js:23 | CHANNEL_CONVERT | unknown |  |
| `/api/channels/:id/custom-call-sounds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:754; current.js:23 | CUSTOM_CALL_SOUNDS | unknown |  |
| `/api/channels/:id/directory-entries/counts` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:656; current.js:23 | DIRECTORY_CHANNEL_CATEGORY_COUNTS | unknown |  |
| `/api/channels/:id/directory-entries/list` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:657; current.js:23 | DIRECTORY_CHANNEL_LIST_BY_ID | unknown |  |
| `/api/channels/:id/directory-entries/search` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:655; current.js:23 | DIRECTORY_ENTRIES_SEARCH | unknown |  |
| `/api/channels/:id/directory-entry/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:654; current.js:23 | DIRECTORY_CHANNEL_ENTRY | unknown |  |
| `/api/channels/:id/follower-message-stats` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:216; current.js:23 | CHANNEL_FOLLOWER_MESSAGE_STATS | unknown |  |
| `/api/channels/:id/icons/:id.jpg` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:208; current.js:23 | CHANNEL_ICON | unknown |  |
| `/api/channels/:id/integrations/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:217; current.js:23 | CHANNEL_INTEGRATION | unknown |  |
| `/api/channels/:id/linked-lobby` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:610; current.js:23 | CHANNEL_LINKED_LOBBY | unknown |  |
| `/api/channels/:id/media-post-preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:692; current.js:23 | MEDIA_POST_RESHARE_GET_PREVIEW | unknown |  |
| `/api/channels/:id/safety-warning/report-false-positive` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:848; current.js:23 | SAFETY_WARNING_FALSE_POSITIVE | unknown |  |
| `/api/channels/:id/safety-warnings` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:847; current.js:23 | DELETE_SAFETY_WARNINGS | unknown |  |
| `/api/channels/:id/safety-warnings/ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:218; current.js:23 | CHANNEL_SAFETY_WARNINGS_ACK | unknown |  |
| `/api/channels/:id/send-soundboard-echo` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:723; current.js:23 | SEND_SOUNDBOARD_ECHO | unknown |  |
| `/api/channels/:id/store-listing` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:211; current.js:23 | CHANNEL_STORE_LISTING | unknown |  |
| `/api/channels/:id/store-listing/entitlement-grant` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:213; current.js:23 | CHANNEL_ENTITLEMENT_GRANT | unknown |  |
| `/api/channels/:id/store-listings/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:212; current.js:23 | CHANNEL_STORE_LISTING_SKU | unknown |  |
| `/api/channels/:id/voice-hangout` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:184; current.js:23 | CHANNEL_VOICE_HANGOUT | unknown |  |
| `/api/channels/:id/voice-history` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:220; current.js:23 | CHANNEL_VOICE_HISTORY | unknown |  |
| `/api/checkpoint` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:816; current.js:23 | CHECKPOINT | unknown |  |
| `/api/checkpoint/complete` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:817; current.js:23 | CHECKPOINT_COMPLETE | unknown |  |
| `/api/checkpoint/reset` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:818; current.js:23 | CHECKPOINT_RESET | unknown |  |
| `/api/clips/autoclips/game-capabilities/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:697; current.js:23 | CLIPS_AUTOCLIPS_GAME_CAPABILITIES | unknown |  |
| `/api/clips/module-assets` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:696; current.js:23 | CLIPS_MODULE_ASSETS | unknown |  |
| `/api/conference-mode/:id/channels` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:881; current.js:23 | CONFERENCE_MODE_VOICE_CHANNELS | unknown |  |
| `/api/conference-mode/channels/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:882; current.js:23 | CONFERENCE_MODE_VOICE_CHANNEL | unknown |  |
| `/api/conference-mode/channels/:id/users` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:883; current.js:23 | CONFERENCE_MODE_VOICE_CHANNEL_USERS | unknown |  |
| `/api/conference-mode/conference` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:885; current.js:23 | CONFERENCE_MODE_CONFERENCES | unknown |  |
| `/api/conference-mode/events` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:884; current.js:23 | CONFERENCE_MODE_EVENTS | unknown |  |
| `/api/conference-mode/guilds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:880; current.js:23 | CONFERENCE_MODE_GUILDS | unknown |  |
| `/api/conjure/applications/:id/channels` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:916; current.js:23 | CONJURE_APPLICATION_CHANNELS | unknown |  |
| `/api/conjure/project-limit` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:910; current.js:23 | CONJURE_PROJECT_LIMIT | unknown |  |
| `/api/conjure/projects` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:907; current.js:23 | CONJURE_PROJECTS | unknown |  |
| `/api/conjure/projects/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:908; current.js:23 | CONJURE_PROJECT | unknown |  |
| `/api/conjure/projects/:id/preview-dm` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:915; current.js:23 | CONJURE_PROJECT_PREVIEW_DM | unknown |  |
| `/api/conjure/projects/:id/publish` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:913; current.js:23 | CONJURE_PROJECT_PUBLISH | unknown |  |
| `/api/conjure/projects/:id/publish-preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:914; current.js:23 | CONJURE_PROJECT_PUBLISH_PREVIEW | unknown |  |
| `/api/conjure/projects/:id/remix-ticket` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:912; current.js:23 | CONJURE_PROJECT_REMIX_TICKET | unknown |  |
| `/api/conjure/projects/:id/unpublish` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:909; current.js:23 | CONJURE_PROJECT_UNPUBLISH | unknown |  |
| `/api/conjure/projects/:id/ws-ticket` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:911; current.js:23 | CONJURE_PROJECT_WS_TICKET | unknown |  |
| `/api/conjure/users/@me/projects` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/conjuring/projects/:id/ack/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:55; current.js:23 | CONJURE_PROJECT_ACK | unknown |  |
| `/api/connections/:id/link-dispatch-auth-callback` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:272; current.js:23 | CONNECTIONS_LINK_DISPATCH_AUTH_CALLBACK | unknown |  |
| `/api/consoles/:id/devices` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:762; current.js:23 | CONSOLES_DEVICES | unknown |  |
| `/api/consoles/:id/devices/:id/commands` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:763; current.js:23 | CONSOLES_DEVICES_COMMANDS | unknown |  |
| `/api/consoles/:id/devices/:id/commands/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:764; current.js:23 | CONSOLES_DEVICES_COMMAND | unknown |  |
| `/api/consoles/connect-request` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:760; current.js:23 | CONNECT_REQUEST_CREATE | unknown |  |
| `/api/consoles/connect-request/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:761; current.js:23 | CONNECT_REQUEST | unknown |  |
| `/api/consoles/xbox-handoff` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:273; current.js:23 | XBOX_HANDOFF | unknown |  |
| `/api/content-inventory/users/@me/applications/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:853; current.js:23 | MY_CONTENT_INVENTORY_APPLICATION | unknown |  |
| `/api/content-inventory/users/@me/outbox/entries/id/:id/history` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:851; current.js:23 | DELETE_MY_CONTENT_INVENTORY_OUTBOX_ENTRY_HISTORY | unknown |  |
| `/api/content-inventory/users/@me/spotify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:852; current.js:23 | MY_SPOTIFY_CONTENT_INVENTORY | unknown |  |
| `/api/content-inventory/users/@me?refresh_token=:id` | gist | gist@c0a2cb3 | api endpoints.md:849 | MY_CONTENT_INVENTORY | unknown |  |
| `/api/debug-logs/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:336; current.js:23 | DEBUG_LOG | unknown |  |
| `/api/debug-logs/multi/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:337; current.js:23 | DEBUG_LOGS | unknown |  |
| `/api/debug/applied-boosts/ends-at` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:874; current.js:23 | APPLIED_BOOST_MODIFY_END_DATE | unknown |  |
| `/api/debug/temporal/infra-proof-of-concept` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:531; current.js:23 | DEBUG_TEMPORAL_INFRA_PROOF_OF_CONCEPT | unknown |  |
| `/api/discoverable-guilds/mobile-game-communities` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:573; current.js:23 | MOBILE_GAME_COMMUNITIES | unknown |  |
| `/api/emoji-packs` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:112; current.js:23 | EMOJI_PACKS | unknown |  |
| `/api/emojis/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:109; current.js:23 | EMOJI | unknown |  |
| `/api/entitlements/gift-codes/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:552; current.js:23 | GIFT_CODE_RESOLVE | unknown |  |
| `/api/entitlements/gift-codes/:id/redeem` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:553; current.js:23 | GIFT_CODE_REDEEM | unknown |  |
| `/api/entitlements/partner-promotions/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:554; current.js:23 | PARTNER_PROMOTIONS | unknown |  |
| `/api/family-center/:id/activity` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:775; current.js:23 | FAMILY_CENTER_TEEN_ACTIVITY | unknown |  |
| `/api/family-center/:id/consents` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:784; current.js:23 | FAMILY_CENTER_TEEN_CONSENTS | unknown |  |
| `/api/family-center/:id/restricted-schedule/rule` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:786; current.js:23 | FAMILY_CENTER_RESTRICTED_SCHEDULE_RULE | unknown |  |
| `/api/family-center/:id/restricted-schedule/rules/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:787; current.js:23 | FAMILY_CENTER_RESTRICTED_SCHEDULE_RULES | unknown |  |
| `/api/family-center/:id/settings-and-consents` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:782; current.js:23 | FAMILY_CENTER_TEEN_SETTINGS_AND_CONSENTS | unknown |  |
| `/api/family-center/:id/settings-proto` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:783; current.js:23 | FAMILY_CENTER_TEEN_SETTINGS | unknown |  |
| `/api/family-center/@me/link-code` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:779; current.js:23 | FAMILY_CENTER_LINK_CODE | unknown |  |
| `/api/family-center/connection-prerequisites` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:780; current.js:23 | FAMILY_CENTER_CONNECTION_PREREQUISITES | unknown |  |
| `/api/family-center/more-activity/:id/:id/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:777; current.js:23 | FAMILY_CENTER_TEEN_ACTIVITY_MORE | unknown |  |
| `/api/family-center/share-iar-with-parents` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:785; current.js:23 | FAMILY_CENTER_SHARE_IAR_WITH_PARENTS | unknown |  |
| `/api/family-center/teen-user/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:781; current.js:23 | FAMILY_CENTER_FETCH_TEEN_USER | unknown |  |
| `/api/friend-finder/find-friends` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:223; current.js:23 | FRIEND_FINDER | unknown |  |
| `/api/friend-suggestions` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:224; current.js:23 | FRIEND_SUGGESTIONS | unknown |  |
| `/api/friend-suggestions/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:225; current.js:23 | FRIEND_SUGGESTION | unknown |  |
| `/api/game-invite/@me` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:845; current.js:23 | GAME_INVITES | unknown |  |
| `/api/game-invite/@me/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:844; current.js:23 | GAME_INVITE | unknown |  |
| `/api/game-organization-invites/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:897; current.js:23 | GAME_ORGANIZATION_INVITE | unknown |  |
| `/api/game-organization-invites/:id/characters` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:899; current.js:23 | GAME_ORGANIZATION_INVITE_CHARACTERS | unknown |  |
| `/api/game-organization-invites/:id/join` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:898; current.js:23 | GAME_ORGANIZATION_INVITE_JOIN | unknown |  |
| `/api/game-organizations` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/game-organizations/%3Aid` | - | - | - | unknown | unknown | near: DD has '/game-organizations' and '/game-organizations/${e}/${t}/invites'; '%3Aid' is a url-encoded ':id' segment, exact form not found |
| `/api/game-organizations/:id/:id/invites` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:896; current.js:23 | GAME_ORGANIZATION_INVITES | unknown |  |
| `/api/game-organizations/invitable/@me` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:900; current.js:23 | GAME_ORGANIZATIONS_INVITABLE | unknown |  |
| `/api/game-organizations/linkable/@me/:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/games/announcements/latest` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/games/search` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/games/trending` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/generated-pools/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:302; current.js:23 | GENERATED_POOL_BY_ID | unknown |  |
| `/api/generated-pools/@me` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:301; current.js:23 | GENERATED_POOLS_FOR_CURRENT_USER | unknown |  |
| `/api/giphy` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:707; current.js:23 | GIPHY_ASSET_PATH | unknown |  |
| `/api/google-play/downgrade-subscription` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:470; current.js:23 | DOWNGRADE_SUBSCRIPTION | unknown |  |
| `/api/google-play/validate-purchase` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:471; current.js:23 | GOOGLE_PLAY_VALIDATE_PURCHASE | unknown |  |
| `/api/google-play/verify-purchase-token` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:469; current.js:23 | VERIFY_PURCHASE | unknown |  |
| `/api/gravity-content` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:236; current.js:23 | GRAVITY_ITEMS_HYDRATE | unknown |  |
| `/api/gravity-custom-channel-scores` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:238; current.js:23 | GRAVITY_CUSTOM_SCORES | unknown |  |
| `/api/gravity-custom-guild-score` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:237; current.js:23 | GRAVITY_CUSTOM_GUILD_SCORES | unknown |  |
| `/api/gravity-recommended-guilds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:235; current.js:23 | GRAVITY_RECOMMENDED_GUILDS | unknown |  |
| `/api/gravity-topic-guilds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:240; current.js:23 | GRAVITY_TOPIC_GUILDS | unknown |  |
| `/api/guild-events` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:633; current.js:23 | GUILD_EVENTS | unknown |  |
| `/api/guild-events/:id/images/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:635; current.js:23 | GUILD_EVENT_IMAGE | unknown |  |
| `/api/guild-space/:id/banner/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:918; current.js:23 | GUILD_SPACE_BANNER | unknown |  |
| `/api/guild-space/:id/image-text-widget/:id/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:917; current.js:23 | GUILD_SPACE_IMAGE_TEXT_WIDGET_IMAGE | unknown |  |
| `/api/guilds/:id/avatars/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/guilds/:id/banners/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:116; current.js:23 | GUILD_BANNER | unknown |  |
| `/api/guilds/:id/bulk/kick` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/guilds/:id/bulk/timeout` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/guilds/:id/creator-monetization/accept-new-terms` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:687; current.js:23 | CREATOR_MONETIZATION_ACCEPT_NEW_TERMS | unknown |  |
| `/api/guilds/:id/creator-monetization/accept-new-terms-demonetized` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:688; current.js:23 | CREATOR_MONETIZATION_ACCEPT_NEW_TERMS_DEMONETIZED | unknown |  |
| `/api/guilds/:id/creator-monetization/accept-terms` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:682; current.js:23 | CREATOR_MONETIZATION_ACCEPT_TERMS_V2 | unknown |  |
| `/api/guilds/:id/creator-monetization/enable-requests` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:679; current.js:23 | CREATOR_MONETIZATION_ENABLE_REQUESTS | unknown |  |
| `/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:681; current.js:23 | CREATOR_MONETIZATION_ACCEPT_TERMS | unknown |  |
| `/api/guilds/:id/creator-monetization/marketing/onboarding` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:685; current.js:23 | CREATOR_MONETIZATION_MARKETING_ONBOARDING | unknown |  |
| `/api/guilds/:id/creator-monetization/ownership-transfer/onboarding` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:686; current.js:23 | CREATOR_MONETIZATION_OWNERSHIP_TRANSFER_ONBOARD | unknown |  |
| `/api/guilds/:id/creator-monetization/remove-monetization` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:689; current.js:23 | CREATOR_MONETIZATION_REMOVE_MONETIZATION | unknown |  |
| `/api/guilds/:id/creator-monetization/requirements` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:680; current.js:23 | CREATOR_MONETIZATION_ELIGIBILITY | unknown |  |
| `/api/guilds/:id/creator-monetization/restrictions` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:683; current.js:23 | CREATOR_MONETIZATION_RESTRICTIONS | unknown |  |
| `/api/guilds/:id/directory-entries/broadcast` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:658; current.js:23 | DIRECTORY_ENTRIES_BROADCAST_INFO | unknown |  |
| `/api/guilds/:id/discovery-splashes/:id.jpg` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:115; current.js:23 | GUILD_DISCOVERY_SPLASH | unknown |  |
| `/api/guilds/:id/entitlements/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:403; current.js:23 | GUILD_POWERUP_UPDATE | unknown |  |
| `/api/guilds/:id/game-servers/:id/wake` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:410; current.js:23 | GAME_SERVER_WAKE | unknown |  |
| `/api/guilds/:id/home-headers/:id.jpg` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:125; current.js:23 | GUILD_HOME_HEADER | unknown |  |
| `/api/guilds/:id/icons/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/guilds/:id/integrations/:id/sync` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:70; current.js:23 | GUILD_INTEGRATION_SYNC | unknown |  |
| `/api/guilds/:id/intelligence/search` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:172; current.js:23 | SMART_SEARCH | unknown |  |
| `/api/guilds/:id/intelligence/search/suggestions` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:173; current.js:23 | SUGGESTED_SEARCHES | unknown |  |
| `/api/guilds/:id/messages/official` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:100; current.js:23 | GUILD_OFFICIAL_MESSAGES | unknown |  |
| `/api/guilds/:id/onboarding-prompts/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:86; current.js:23 | GUILD_ONBOARDING_PROMPT | unknown |  |
| `/api/guilds/:id/onboarding/allowed-applications` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:85; current.js:23 | GUILD_ONBOARDING_ALLOWED_APPLICATIONS | unknown |  |
| `/api/guilds/:id/premium/subscriptions/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:395; current.js:23 | APPLIED_GUILD_BOOST | unknown |  |
| `/api/guilds/:id/products/attachments` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:671; current.js:23 | GUILD_PRODUCT_CREATE_ATTACHMENT_UPLOAD | unknown |  |
| `/api/guilds/:id/products/listings/:id` | - | - | - | unknown | unknown | near: gist GUILD_PRODUCT_LISTINGS '/guilds/[arg]/products/listings' (L700); DD has '/guilds/${e}/products/listings/${t}/attachments/${n}/download' |
| `/api/guilds/:id/products/listings/:id/attachments/:id/download` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:701; current.js:23 | GUILD_PRODUCT_ATTACHMENT_DOWNLOAD | unknown |  |
| `/api/guilds/:id/role-subscriptions/group-listings/:id` | - | - | - | unknown | unknown | near: gist GUILD_ROLE_SUBSCRIPTION_LISTINGS (L674) ends at '/subscription-listings'; DD has '.../group-listings/${t}/subscription-listings/${n}/archive' |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id` | - | - | - | unknown | unknown | near: gist GUILD_ROLE_SUBSCRIPTION_LISTINGS '/guilds/[arg]/role-subscriptions/group-listings/[arg]/subscription-listings' (L674) lacks the trailing arg |
| `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:675; current.js:23 | GUILD_ROLE_SUBSCRIPTION_GROUP_LISTING_ARCHIVE | unknown |  |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:677; current.js:23 | GUILD_ROLE_SUBSCRIPTION_LISTING_TRIAL | unknown |  |
| `/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:684; current.js:23 | GUILD_ROLE_SUBSCRIPTION_TRIAL_ELIGIBILITY | unknown |  |
| `/api/guilds/:id/role-subscriptions/templates` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:678; current.js:23 | GUILD_ROLE_SUBSCRIPTION_LISTING_TEMPLATES | unknown |  |
| `/api/guilds/:id/roles/:id/connections/assign` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:82; current.js:23 | GUILD_ROLE_CONNECTIONS_ASSIGN | unknown |  |
| `/api/guilds/:id/roles/:id/connections/eligibility` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:81; current.js:23 | GUILD_ROLE_CONNECTIONS_ELIGIBILITY | unknown |  |
| `/api/guilds/:id/roles/:id/connections/unassign` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:83; current.js:23 | GUILD_ROLE_CONNECTIONS_UNASSIGN | unknown |  |
| `/api/guilds/:id/rooms/:id/objects` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:904; current.js:23 | GUILD_ROOM_OBJECT_CREATE | unknown |  |
| `/api/guilds/:id/rooms/:id/objects/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:906; current.js:23 | GUILD_ROOM_OBJECT_DELETE | unknown |  |
| `/api/guilds/:id/rooms/:id/objects/:id/update` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:905; current.js:23 | GUILD_ROOM_OBJECT_UPDATE | unknown |  |
| `/api/guilds/:id/skus/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:402; current.js:23 | GUILD_POWERUP_TOGGLE | unknown |  |
| `/api/guilds/:id/splashes/:id.jpg` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:114; current.js:23 | GUILD_SPLASH | unknown |  |
| `/api/guilds/:id/users/:id/avatars/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:62; current.js:23 | GUILD_MEMBER_AVATAR | unknown |  |
| `/api/guilds/:id/users/:id/banners/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/guilds/:id/voice-hangout/recent-images` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:186; current.js:23 | GUILD_VOICE_HANGOUT_RECENT_IMAGES | unknown |  |
| `/api/holidays/redeem-prize` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:873; current.js:23 | HOLIDAY_REDEEM_PRIZE | unknown |  |
| `/api/index/servers/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:576; current.js:23 | GUILD_WEB_PAGE | unknown |  |
| `/api/initiate-prompts` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:806; current.js:23 | INITIATE_CHANNEL_PROMPTS | unknown |  |
| `/api/integrations` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:341; current.js:23 | INTEGRATIONS | unknown |  |
| `/api/integrations/:id/join` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:342; current.js:23 | INTEGRATION_JOIN | unknown |  |
| `/api/invites/:id/friend-members` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:320; current.js:23 | INVITE_FRIEND_MEMBERS | unknown |  |
| `/api/klipy` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:708; current.js:23 | KLIPY_ASSET_PATH | unknown |  |
| `/api/layouts/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:159; current.js:23 | LAYOUT_SYSTEM | unknown |  |
| `/api/messages-log/guild-channels/get` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:195; current.js:23 | MESSAGE_LOG_GUILD_CHANNELS | unknown |  |
| `/api/messages-log/private-channels/get` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:194; current.js:23 | MESSAGE_LOG_PRIVATE_CHANNELS | unknown |  |
| `/api/mod-report/:id/close` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:620; current.js:23 | MODERATOR_REPORT_CLOSE | unknown |  |
| `/api/mod-report/:id/reopen` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:621; current.js:23 | REPORT_TO_MOD_REOPEN | unknown |  |
| `/api/networking/token` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:48; current.js:23 | NETWORKING_TOKEN | unknown |  |
| `/api/oauth2/account-linking-achievement` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:366; current.js:23 | OAUTH2_ACCOUNT_LINKING_ACHIEVEMENT | unknown |  |
| `/api/oauth2/allowlist/accept` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:363; current.js:23 | OAUTH2_WHITELIST_ACCEPT | unknown |  |
| `/api/oauth2/authorize/webhook-channels` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:359; current.js:23 | OAUTH2_AUTHORIZE_WEBHOOK_CHANNELS | unknown |  |
| `/api/oauth2/device/finish` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:365; current.js:23 | OAUTH2_DEVICE_FINISH | unknown |  |
| `/api/oauth2/device/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:364; current.js:23 | OAUTH2_DEVICE_VERIFY | unknown |  |
| `/api/oauth2/samsung/authorize` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:357; current.js:23 | OAUTH2_AUTHORIZE_SAMSUNG | unknown |  |
| `/api/oauth2/samsung/authorize/callback` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:358; current.js:23 | OAUTH2_AUTHORIZE_SAMSUNG_CALLBACK | unknown |  |
| `/api/orbs-arcade/games/:id/enrollment` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:823; current.js:23 | ORBS_ARCADE_GAME_ENROLLMENT | unknown |  |
| `/api/orbs-arcade/games/:id/reset` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:822; current.js:23 | ORBS_ARCADE_RESET_GAME | unknown |  |
| `/api/orbs-arcade/games/:id/rewards/claim` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:821; current.js:23 | ORBS_ARCADE_CLAIM_REWARDS | unknown |  |
| `/api/orbs-arcade/games/@me` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:820; current.js:23 | ORBS_ARCADE_GAMES | unknown |  |
| `/api/outbound-promotions/:id/claim` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:669; current.js:23 | CLAIM_OUTBOUND_PROMOTION_CODE | unknown |  |
| `/api/partner-sdk/applications/:id/application-storefront` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:513; current.js:23 | SOCIAL_LAYER_STOREFRONT_BY_APPLICATION_ID | unknown |  |
| `/api/partner-sdk/applications/:id/storefront/:id/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:515; current.js:23 | SOCIAL_LAYER_STOREFRONT_BY_ID | unknown |  |
| `/api/partner-sdk/applications/:id/storefront/skus/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:516; current.js:23 | SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_BY_APPLICATION_ID | unknown |  |
| `/api/partner-sdk/applications/:id/storefront/skus/:id/eligibility` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:518; current.js:23 | SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU_ELIGIBILITY | unknown |  |
| `/api/partner-sdk/applications/:id/storefronts/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:514; current.js:23 | SOCIAL_LAYER_STOREFRONTS_ALL | unknown |  |
| `/api/partner-sdk/guilds/:id/application-storefront` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:512; current.js:23 | SOCIAL_LAYER_APPLICATION_STOREFRONT | unknown |  |
| `/api/partner-sdk/guilds/:id/application-storefront/announcement` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:519; current.js:23 | SOCIAL_LAYER_STOREFRONT_ANNOUNCEMENT | unknown |  |
| `/api/partner-sdk/guilds/:id/application-storefront/skus/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:517; current.js:23 | SOCIAL_LAYER_APPLICATION_STOREFRONT_SKU | unknown |  |
| `/api/partner-sdk/storefront-launch-announcement` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:521; current.js:23 | SOCIAL_LAYER_STOREFRONT_LAUNCH_ANNOUNCEMENT | unknown |  |
| `/api/partners/apply` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:589; current.js:23 | PARTNERS_APPLY | unknown |  |
| `/api/partners/connections` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:588; current.js:23 | PARTNERS_CONNECTIONS | unknown |  |
| `/api/phone-verifications/validate-support-ticket` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:258; current.js:23 | VERIFY_PHONE_FOR_TICKET | unknown |  |
| `/api/platform-application` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:51; current.js:23 | PLATFORM_APPLICATION | unknown |  |
| `/api/private/bug-reports` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:694; current.js:23 | BUG_REPORTS | unknown |  |
| `/api/private/clip-feedback` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:695; current.js:23 | CLIP_FEEDBACK | unknown |  |
| `/api/quests/:id/claim-reward` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:833; current.js:23 | QUESTS_CLAIM_REWARD | unknown |  |
| `/api/quests/:id/console/start` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:828; current.js:23 | QUEST_ON_CONSOLE_START | unknown |  |
| `/api/quests/:id/console/stop` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:829; current.js:23 | QUEST_ON_CONSOLE_STOP | unknown |  |
| `/api/quests/:id/dismissible-content/:id/dismiss` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:834; current.js:23 | QUESTS_DISMISS_CONTENT | unknown |  |
| `/api/quests/:id/enroll` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:827; current.js:23 | QUESTS_ENROLL | unknown |  |
| `/api/quests/:id/heartbeat` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:830; current.js:23 | QUESTS_HEARTBEAT | unknown |  |
| `/api/quests/:id/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:826; current.js:23 | QUEST_PREVIEW | unknown |  |
| `/api/quests/:id/preview/complete` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:838; current.js:23 | QUESTS_PREVIEW_COMPLETE | unknown |  |
| `/api/quests/:id/preview/dismissibility` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:837; current.js:23 | QUESTS_PREVIEW_DISMISSIBILITY | unknown |  |
| `/api/quests/:id/preview/status` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:836; current.js:23 | QUESTS_PREVIEW_STATUS | unknown |  |
| `/api/quests/:id/reward-code` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:832; current.js:23 | QUESTS_REWARD_CODE | unknown |  |
| `/api/quests/:id/video-progress` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:831; current.js:23 | QUESTS_VIDEO_PROGRESS | unknown |  |
| `/api/quests/appstore-metadata` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:894; current.js:23 | QUESTS_APP_STORE_METADATA | unknown |  |
| `/api/quests/creatives/:id/claim-reward` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:890; current.js:23 | QUESTS_CREATIVES_CLAIM_REWARD | unknown |  |
| `/api/quests/creatives/:id/dismiss` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:891; current.js:23 | QUESTS_CREATIVES_DISMISS | unknown |  |
| `/api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:842; current.js:23 | QUEST_EARNED_DECISION | unknown |  |
| `/api/quests/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:889; current.js:23 | QUESTS_CREATIVE_PREVIEW | unknown |  |
| `/api/quests/reset-recent-quest-completions` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:839; current.js:23 | QUESTS_RESET_RECENT_QUEST_COMPLETIONS | unknown |  |
| `/api/referrals/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:788; current.js:23 | REFERRAL_OFFER_ID_RESOLVE | unknown |  |
| `/api/report/options` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:340; current.js:23 | REPORT_OPTIONS | unknown |  |
| `/api/reporting/review` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:624; current.js:23 | SUBMIT_REPORT_SECOND_LOOK | unknown |  |
| `/api/reporting/unauthenticated/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:616; current.js:23 | SUBMIT_UNAUTHENTICATED_REPORT_MENU | unknown |  |
| `/api/reporting/unauthenticated/:id/code` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:617; current.js:23 | SEND_UNAUTHENTICATED_REPORT_PINCODE | unknown |  |
| `/api/reporting/unauthenticated/:id/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:618; current.js:23 | VERIFY_UNAUTHENTICATED_REPORT | unknown |  |
| `/api/reporting/unauthenticated/capabilities` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:623; current.js:23 | DSA_CAPABILITIES | unknown |  |
| `/api/reporting/unauthenticated/experiment` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:622; current.js:23 | DSA_EXPERIMENT_UNAUTHENTICATED | unknown |  |
| `/api/reporting/unauthenticated/menu/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:614; current.js:23 | GET_UNAUTHENTICATED_REPORT_MENU | unknown |  |
| `/api/reports` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:338; current.js:23 | REPORT_V2 | unknown |  |
| `/api/reports/channels/:id/messages/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:339; current.js:23 | STAGE_REPORT | unknown |  |
| `/api/roblox-applications-supplemental-data` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:52; current.js:23 | ROBLOX_APPLICATIONS_SUPPLEMENTAL_DATA | unknown |  |
| `/api/roles/:id/icons/:id.png` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:88; current.js:23 | ROLE_ICON | unknown |  |
| `/api/safety-flows/resend/email/reverification/pincode` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:877; current.js:23 | SAFETY_FLOWS_RESEND_VERIFICATION_CODE | unknown |  |
| `/api/safety-flows/task` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:876; current.js:23 | SAFETY_FLOWS_TASK | unknown |  |
| `/api/safety-hub/suspended/check-verification` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:803; current.js:23 | SAFETY_HUB_CHECK_SUSPENDED_AGE_VERIFICATION | unknown |  |
| `/api/safety-hub/suspended/request-review/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:799; current.js:23 | SAFETY_HUB_REQUEST_SUSPENDED_USER_REVIEW | unknown |  |
| `/api/safety-hub/suspended/request-verification` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:801; current.js:23 | SAFETY_HUB_REQUEST_SUSPENDED_AGE_VERIFICATION | unknown |  |
| `/api/soundboard-sounds/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:719; current.js:23 | SOUNDBOARD_SOUND | unknown |  |
| `/api/soundboard-sounds/catalog` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/sso` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:327; current.js:23 | SSO | unknown |  |
| `/api/sso-token` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:328; current.js:23 | SSO_TOKEN | unknown |  |
| `/api/sticker-packs/directory-v2/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:591; current.js:23 | STORE_DIRECTORY_LAYOUT_STICKER_PACKS | unknown |  |
| `/api/store/applications/:id/assets/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:542; current.js:23 | STORE_ASSET | unknown |  |
| `/api/store/directory-layouts/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:498; current.js:23 | STORE_DIRECTORY_LAYOUT | unknown |  |
| `/api/store/directory/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:499; current.js:23 | STORE_DIRECTORY | unknown |  |
| `/api/store/email/resend-payment-verification` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:500; current.js:23 | STORE_EMAIL_RESEND_PAYMENT_VERIFICATION | unknown |  |
| `/api/store/eulas/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:535; current.js:23 | STORE_EULA | unknown |  |
| `/api/store/listings/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:510; current.js:23 | STORE_LISTING | unknown |  |
| `/api/store/price-tiers` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:659; current.js:23 | PRICE_TIERS | unknown |  |
| `/api/store/published-listings/skus/:id/guild/join` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:505; current.js:23 | STORE_PUBLISHED_LISTINGS_SKU_JOIN_GUILD | unknown |  |
| `/api/store/skus/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:507; current.js:23 | STORE_SKU | unknown |  |
| `/api/store/skus/:id/listings` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:511; current.js:23 | STORE_LISTINGS_SKU | unknown |  |
| `/api/store/skus/:id/public` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:508; current.js:23 | STORE_SKU_PUBLIC | unknown |  |
| `/api/store/skus/:id/purchase` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:509; current.js:23 | STORE_SKU_PURCHASE | unknown |  |
| `/api/storefront/pricing` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:497; current.js:23 | STOREFRONT_PRICES | unknown |  |
| `/api/storefront/products` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:492; current.js:23 | STOREFRONT_PRODUCTS_WITH_SKUS | unknown |  |
| `/api/storefront/products/sku/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:494; current.js:23 | STOREFRONT_PRODUCT_BY_SKU_ID | unknown |  |
| `/api/storefront/promotions/:id/claim` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:496; current.js:23 | STOREFRONT_PROMOTION_CLAIM | unknown |  |
| `/api/streams/:id/stream` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:581; current.js:23 | STREAM | unknown |  |
| `/api/subscription-plans/:id/guild-role-subscription-group-listing` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:691; current.js:23 | SUBSCRIPTION_PLAN_GUILD_ROLE_GROUP_LISTING | unknown |  |
| `/api/subscription-plans/:id/subscription-group-listing` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:690; current.js:23 | SUBSCRIPTION_PLAN_GROUP_LISTING | unknown |  |
| `/api/surveys/:id/session` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/surveys/:id/session/submit` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/templates/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:160; current.js:23 | LAYOUT_SYSTEM_TEMPLATE | unknown |  |
| `/api/templates/:id/icons/:id.:id` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/tenor` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:706; current.js:23 | TENOR_ASSET_PATH | unknown |  |
| `/api/threads/bulk` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:146; current.js:23 | THREADS_BULK | unknown |  |
| `/api/tutorial/indicators` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:226; current.js:23 | TUTORIAL_INDICATORS | unknown |  |
| `/api/tutorial/indicators/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:228; current.js:23 | TUTORIAL_INDICATOR | unknown |  |
| `/api/tutorial/indicators/suppress` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:227; current.js:23 | TUTORIAL_INDICATORS_SUPPRESS | unknown |  |
| `/api/unfurler/embed-urls` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:693; current.js:23 | UNFURL_EMBED_URLS | unknown |  |
| `/api/user-offer-ids` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:795; current.js:23 | USER_OFFER_IDS | unknown |  |
| `/api/user-offers` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:794; current.js:23 | USER_OFFERS | unknown |  |
| `/api/user-offers/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:793; current.js:23 | UPDATE_USER_OFFER | unknown |  |
| `/api/user-offers/create/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:792; current.js:23 | CREATE_USER_OFFER | unknown |  |
| `/api/user-offers/reverse-trial` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:791; current.js:23 | CREATE_REVERSE_TRIAL | unknown |  |
| `/api/users/:id/banners/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:157; current.js:23 | USER_BANNER | unknown |  |
| `/api/users/:id/sessions/:id/activities/:id/1` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:43; current.js:23 | USER_ACTIVITY_JOIN | unknown |  |
| `/api/users/:id/sessions/:id/activities/:id/metadata` | - | - | - | unknown | unknown | near: DD '/users/${e}/sessions/${t}/activities/${n}/1' (suffix differs: metadata vs 1) |
| `/api/users/:id/video-filter-assets/:id/:id.:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:715; current.js:23 | VIDEO_FILTER_ASSET_STORAGE | unknown |  |
| `/api/users/@me/achievements/:id/claim` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:866; current.js:23 | ORB_USER_CHALLENGE_CLAIM | unknown |  |
| `/api/users/@me/achievements/list?reward_type=orbs` | gist | gist@c0a2cb3 | api endpoints.md:865 | ORB_USER_CHALLENGES_LIST | unknown |  |
| `/api/users/@me/achievements/unread-ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:868; current.js:23 | ORB_USER_CHALLENGES_UNREAD_STATE_ACK | unknown |  |
| `/api/users/@me/achievements/unread-state` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:867; current.js:23 | ORB_USER_CHALLENGES_UNREAD_STATE | unknown |  |
| `/api/users/@me/activate-perk-demo/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:569; current.js:23 | USER_PERKS_DEMOS_ACTIVATE | unknown |  |
| `/api/users/@me/activities/subscribe` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:45; current.js:23 | USER_ACTIVITY_SUBSCRIBE | unknown |  |
| `/api/users/@me/affinities/channels` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:586; current.js:23 | CHANNEL_AFFINITIES | unknown |  |
| `/api/users/@me/affinities/v2/channels` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:587; current.js:23 | CHANNEL_AFFINITIES_V2 | unknown |  |
| `/api/users/@me/affinities/v2/users` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:584; current.js:23 | USER_AFFINITIES_V2 | unknown |  |
| `/api/users/@me/age-signal` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:293; current.js:23 | AGE_SIGNAL | unknown |  |
| `/api/users/@me/age-signal/attest-key` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:295; current.js:23 | AGE_SIGNAL_ATTEST_KEY | unknown |  |
| `/api/users/@me/age-signal/challenge` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:294; current.js:23 | AGE_SIGNAL_CHALLENGE | unknown |  |
| `/api/users/@me/age-verification/check` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:296; current.js:23 | AGE_VERIFICATION_REACTIVE_CHECK | unknown |  |
| `/api/users/@me/age-verification/reset` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:297; current.js:23 | AGE_VERIFICATION_RESET | unknown |  |
| `/api/users/@me/agreements` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:472; current.js:23 | USER_AGREEMENTS | unknown |  |
| `/api/users/@me/app-store-consent/reinstate` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/users/@me/application-identities/:id/:id/config` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:39; current.js:23 | SELF_APPLICATION_IDENTITY_CONFIG | unknown |  |
| `/api/users/@me/applications/:id/entitlement-ticket` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:539; current.js:23 | ENTITLEMENT_TICKET | unknown |  |
| `/api/users/@me/applications/:id/ticket` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:540; current.js:23 | APPLICATION_TICKET | unknown |  |
| `/api/users/@me/applications/role-connections` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:766; current.js:23 | APPLICATION_USER_ROLE_CONNECTIONS | unknown |  |
| `/api/users/@me/background-sync` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:196; current.js:23 | BACKGROUND_SYNC | unknown |  |
| `/api/users/@me/badges/:id/acknowledge` | DD | DD@fa0afd5 | current.js:23 | unknown | unknown |  |
| `/api/users/@me/billing/adyen/payment-methods` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:415; current.js:23 | BILLING_ADYEN_PAYMENT_METHODS | unknown |  |
| `/api/users/@me/billing/apple/trial-offer-signature` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:438; current.js:23 | BILLING_GENERATE_APPLE_TRIAL_OFFER_SIGNATURE | unknown |  |
| `/api/users/@me/billing/campaign-context` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:857; current.js:23 | CAMPAIGN_CONTEXT | unknown |  |
| `/api/users/@me/billing/checkout-recovery` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:856; current.js:23 | CHECKOUT_RECOVERY | unknown |  |
| `/api/users/@me/billing/churn-user-offer` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:564; current.js:23 | CHURN_USER_OFFER | unknown |  |
| `/api/users/@me/billing/eligible-application-subscription-guilds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:765; current.js:23 | ELIGIBLE_APPLICATION_SUBSCRIPTION_GUILDS | unknown |  |
| `/api/users/@me/billing/history` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:420; current.js:23 | BILLING_HISTORY | unknown |  |
| `/api/users/@me/billing/invoice` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:423; current.js:23 | BILLING_INVOICE_PDF | unknown |  |
| `/api/users/@me/billing/invoice/breakdown` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:424; current.js:23 | BILLING_INVOICE_BREAKDOWN | unknown |  |
| `/api/users/@me/billing/localized-pricing-promo` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:456; current.js:23 | BILLING_LOCALIZED_PROMO | unknown |  |
| `/api/users/@me/billing/nitro-affinity` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:434; current.js:23 | BILLING_NITRO_AFFINITY | unknown |  |
| `/api/users/@me/billing/payment-source-creation-context` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:454; current.js:23 | BILLING_PAYMENT_SOURCE_CREATION_CONTEXT | unknown |  |
| `/api/users/@me/billing/payments/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:421; current.js:23 | BILLING_PAYMENT | unknown |  |
| `/api/users/@me/billing/payments/:id/void` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:422; current.js:23 | BILLING_PAYMENTS_VOID | unknown |  |
| `/api/users/@me/billing/paypal/billing-agreement-tokens` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:428; current.js:23 | BILLING_PAYPAL_BILLING_AGREEMENT_TOKENS | unknown |  |
| `/api/users/@me/billing/stripe/payment-elements/setup-intents` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:414; current.js:23 | BILLING_STRIPE_SETUP_INTENT_SECRET_FOR_PAYMENT_ELEMENTS | unknown |  |
| `/api/users/@me/billing/stripe/payment-intents/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:426; current.js:23 | BILLING_STRIPE_PAYMENT_INTENTS_VIA_ID | unknown |  |
| `/api/users/@me/billing/stripe/payment-intents/payments/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:425; current.js:23 | BILLING_STRIPE_PAYMENT_INTENTS | unknown |  |
| `/api/users/@me/billing/stripe/setup-intents` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:413; current.js:23 | BILLING_STRIPE_SETUP_INTENT_SECRET | unknown |  |
| `/api/users/@me/billing/subscriptions/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:441; current.js:23 | BILLING_SUBSCRIPTION | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/eligible-users` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:448; current.js:23 | BILLING_SUBSCRIPTION_ELIGIBLE_USERS | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/invites` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:449; current.js:23 | BILLING_SUBSCRIPTION_INVITES | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/invoices` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:443; current.js:23 | BILLING_SUBSCRIPTION_INVOICE | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/invoices/:id/pay` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:444; current.js:23 | BILLING_INVOICE_MANUAL_PAYMENT | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/members` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:452; current.js:23 | BILLING_SUBSCRIPTION_MEMBERS | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/members/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:451; current.js:23 | BILLING_SUBSCRIPTION_REMOVE_USER | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/members/:id/invite` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:450; current.js:23 | BILLING_SUBSCRIPTION_INVITE | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:442; current.js:23 | BILLING_SUBSCRIPTION_PREVIEW | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/promotion-reward` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:446; current.js:23 | BILLING_SUBSCRIPTION_PROMOTION_REWARD | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/reactivation-offers/:id/redeem` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:566; current.js:23 | REACTIVATION_OFFER_REDEEM | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/reward-eligibility` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:447; current.js:23 | Billing_SUBSCRIPTION_REWARD_ELIGIBILITY | unknown |  |
| `/api/users/@me/billing/subscriptions/:id/rewards` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:445; current.js:23 | BILLING_SUBSCRIPTION_REWARDS | unknown |  |
| `/api/users/@me/billing/subscriptions/preview` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:435; current.js:23 | BILLING_SUBSCRIPTIONS_PREVIEW | unknown |  |
| `/api/users/@me/billing/user-offer` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:562; current.js:23 | USER_OFFER | unknown |  |
| `/api/users/@me/billing/user-offer/ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:563; current.js:23 | USER_OFFER_ACKNOWLEDGED | unknown |  |
| `/api/users/@me/billing/user-offer/redeem` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:565; current.js:23 | USER_OFFER_REDEEM | unknown |  |
| `/api/users/@me/billing/user-offer/trigger` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:567; current.js:23 | USER_OFFER_TRIGGER | unknown |  |
| `/api/users/@me/billing/user-trial-offer` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:560; current.js:23 | USER_TRIAL_OFFER | unknown |  |
| `/api/users/@me/billing/user-trial-offer/:id/ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:561; current.js:23 | USER_TRIAL_OFFER_ACKNOWLEDGED | unknown |  |
| `/api/users/@me/billing/wallet/:id/information` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:419; current.js:23 | BILLING_WALLET_INFORMATION | unknown |  |
| `/api/users/@me/captcha/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:278; current.js:23 | CAPTCHA | unknown |  |
| `/api/users/@me/channels/group-dm-shell` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:31; current.js:23 | USER_GROUP_DM_SHELL | unknown |  |
| `/api/users/@me/connections/:id/%3Aid/refresh` | gist | gist@c0a2cb3 | api endpoints.md:269 | CONNECTION_REFRESH | unknown |  |
| `/api/users/@me/connections/contacts/@me/external-friend-list-entries` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:270; current.js:23 | CONNECTION_SYNC_CONTACTS | unknown |  |
| `/api/users/@me/contextual-referral-upsell-dismissals` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:774; current.js:23 | CONTEXTUAL_REFERRAL_UPSELL_DISMISSALS | unknown |  |
| `/api/users/@me/embedded-survey/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:629; current.js:23 | EMBEDDED_SURVEY | unknown |  |
| `/api/users/@me/embedded-survey/action` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:631; current.js:23 | EMBEDDED_SURVEY_ACTION | unknown |  |
| `/api/users/@me/embedded-surveys/:id/responses` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:630; current.js:23 | EMBEDDED_SURVEY_RESPONSE | unknown |  |
| `/api/users/@me/entitlements/gift-codes/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:557; current.js:23 | USER_GIFT_CODE_REVOKE | unknown |  |
| `/api/users/@me/game-relationships/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:15; current.js:23 | USER_GAME_RELATIONSHIP | unknown |  |
| `/api/users/@me/game-server-regions` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:406; current.js:23 | GAME_SERVER_MY_REGIONS | unknown |  |
| `/api/users/@me/game-servers` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:407; current.js:23 | GAME_SERVERS_ME | unknown |  |
| `/api/users/@me/game-servers/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:408; current.js:23 | GAME_SERVER_ME | unknown |  |
| `/api/users/@me/game-servers/:id/wake` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:409; current.js:23 | GAME_SERVER_ME_WAKE | unknown |  |
| `/api/users/@me/gift-code-deliveries` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:556; current.js:23 | USER_GIFT_CODE_DELIVERIES | unknown |  |
| `/api/users/@me/gift-intent-dismissals` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:38; current.js:23 | GIFT_INTENT_DISMISSALS | unknown |  |
| `/api/users/@me/gift-intents/dismiss` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:559; current.js:23 | GIFT_INTENTS_DISMISS | unknown |  |
| `/api/users/@me/gravity-attachments` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:231; current.js:23 | GRAVITY_ATTACHMENTS | unknown |  |
| `/api/users/@me/gravity-attachments-upload` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:232; current.js:23 | GRAVITY_ATTACHMENTS_UPLOAD | unknown |  |
| `/api/users/@me/gravity-icymi` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:233; current.js:23 | GRAVITY_ITEMS_DEHYDRATED | unknown |  |
| `/api/users/@me/gravity-icymi-legacy` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:234; current.js:23 | GRAVITY_ITEMS_DEHYDRATED_LEGACY | unknown |  |
| `/api/users/@me/guilds/:id/member/ack-dm-upsell-settings` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:57; current.js:23 | DM_SETTINGS_UPSELL_ACK | unknown |  |
| `/api/users/@me/guilds/premium/subscription-slots/:id/cancel` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:399; current.js:23 | USER_GUILD_BOOST_SLOT_CANCEL | unknown |  |
| `/api/users/@me/guilds/premium/subscription-slots/:id/uncancel` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:400; current.js:23 | USER_GUILD_BOOST_SLOT_UNCANCEL | unknown |  |
| `/api/users/@me/guilds/premium/subscriptions/cooldown` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:396; current.js:23 | APPLIED_GUILD_BOOST_COOLDOWN | unknown |  |
| `/api/users/@me/library/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:477; current.js:23 | LIBRARY_APPLICATION_DELETE | unknown |  |
| `/api/users/@me/library/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:476; current.js:23 | LIBRARY_APPLICATION_BRANCH | unknown |  |
| `/api/users/@me/library/:id/:id/installed` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:487; current.js:23 | LIBRARY_APPLICATION_INSTALLED | unknown |  |
| `/api/users/@me/mfa/totp/enable/resend` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:369; current.js:23 | MFA_TOTP_ENABLE_RESEND | unknown |  |
| `/api/users/@me/mfa/totp/enable/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:368; current.js:23 | MFA_TOTP_ENABLE_VERIFY | unknown |  |
| `/api/users/@me/notification-center/items/:id` | - | - | - | unknown | unknown | near: gist NOTIF_CENTER_ITEMS_ACK '/users/@me/notification-center/items/[arg]/ack' (L744) and DD same; missing route lacks '/ack' |
| `/api/users/@me/notification-center/items/:id/ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:744; current.js:23 | NOTIF_CENTER_ITEMS_ACK | unknown |  |
| `/api/users/@me/notification-center/items/bulk-ack` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:745; current.js:23 | NOTIF_CENTER_ITEMS_BULK_ACK | unknown |  |
| `/api/users/@me/notification-settings/declarative` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:711; current.js:23 | ACCOUNT_NOTIFICATION_DECLARATIVE_SETTINGS | unknown |  |
| `/api/users/@me/notification-settings/muted-games` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:64; current.js:23 | GAME_NOTIFICATION_SETTINGS | unknown |  |
| `/api/users/@me/notification-settings/muted-games/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:65; current.js:23 | GAME_NOTIFICATION_SETTING_UPDATE | unknown |  |
| `/api/users/@me/notification-settings/snapshots` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:746; current.js:23 | NOTIFICATION_SNAPSHOTS | unknown |  |
| `/api/users/@me/notification-settings/snapshots/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:747; current.js:23 | NOTIFICATION_SNAPSHOT | unknown |  |
| `/api/users/@me/notification-settings/snapshots/:id/restore-guilds` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:748; current.js:23 | RESTORE_NOTIFICATION_SNAPSHOT | unknown |  |
| `/api/users/@me/partner-perks/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:570; current.js:23 | PARTNER_PERK | unknown |  |
| `/api/users/@me/partner-perks/:id/activation-status` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:571; current.js:23 | PARTNER_PERK_ACTIVATION_STATUS | unknown |  |
| `/api/users/@me/perks-demos` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:568; current.js:23 | USER_PERKS_DEMOS | unknown |  |
| `/api/users/@me/phone/reverify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:255; current.js:23 | PHONE_REVERIFY | unknown |  |
| `/api/users/@me/phone/verify` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:254; current.js:23 | PHONE_VERIFY_NO_PASSWORD | unknown |  |
| `/api/users/@me/premium-group/invites` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:466; current.js:23 | PREMIUM_GROUP_INVITES | unknown |  |
| `/api/users/@me/premium-group/invites/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:467; current.js:23 | PREMIUM_GROUP_INVITE | unknown |  |
| `/api/users/@me/premium-group/membership` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:465; current.js:23 | PREMIUM_GROUP_MEMBERSHIP | unknown |  |
| `/api/users/@me/premium-usage` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:741; current.js:23 | PREMIUM_USAGE | unknown |  |
| `/api/users/@me/referrals/eligible-users` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:772; current.js:23 | GET_REFERRAL_ELIGIBLE_USERS | unknown |  |
| `/api/users/@me/settings/game-notifications` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:49; current.js:23 | USER_GAMES_NOTIFICATIONS | unknown |  |
| `/api/users/@me/settings/game-notifications/overrides` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:50; current.js:23 | USER_GAMES_NOTIFICATIONS_OVERRIDES | unknown |  |
| `/api/users/@me/survey/:id/seen` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:632; current.js:23 | USER_SURVEY_SEEN | unknown |  |
| `/api/users/@me/tenure-reward/sync` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:854; current.js:23 | TENURE_REWARD_SYNC | unknown |  |
| `/api/users/@me/unclaimed-games` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:262; current.js:23 | UNCLAIMED_GAMES | unknown |  |
| `/api/users/@me/valid-collectibles-gift-recipient` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:167; current.js:23 | COLLECTIBLES_VALID_GIFT_RECIPIENT | unknown |  |
| `/api/users/@me/valid-collectibles-gift-recipients-batch` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:168; current.js:23 | COLLECTIBLES_VALID_GIFT_RECIPIENTS_BATCH | unknown |  |
| `/api/users/@me/video-filters/assets` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:712; current.js:23 | VIDEO_FILTER_ASSETS | unknown |  |
| `/api/users/@me/video-filters/assets/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:713; current.js:23 | VIDEO_FILTER_ASSET | unknown |  |
| `/api/users/@me/video-filters/assets/:id/last-used` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:714; current.js:23 | VIDEO_FILTER_ASSET_LAST_USED | unknown |  |
| `/api/users/@me/widgets/clips/upload` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:23; current.js:23 | USER_PROFILE_WIDGET_CLIP_UPLOAD | unknown |  |
| `/api/users/@me/wishlist/items` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:34; current.js:23 | USER_WISHLIST_ITEMS | unknown |  |
| `/api/users/@me/wishlists/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:33; current.js:23 | USER_WISHLIST_PATCH | unknown |  |
| `/api/users/@me/wishlists/:id/items/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:35; current.js:23 | USER_WISHLIST_ITEM | unknown |  |
| `/api/voice-hangouts/:id/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:185; current.js:23 | VOICE_HANGOUT_BANNER | unknown |  |
| `/api/voice/:id/match-public-key` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:860; current.js:23 | VOICE_MATCH_PUBLIC_KEY | unknown |  |
| `/api/voice/public-keys` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:859; current.js:23 | VOICE_PUBLIC_KEYS | unknown |  |
| `/api/wishlist/gift-recommendations` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:37; current.js:23 | USER_WISHLIST_RECOMMENDATIONS | unknown |  |
| `/api/wishlists/:id` | gist+DD | gist@c0a2cb3 / DD@fa0afd5 | api endpoints.md:32; current.js:23 | USER_WISHLIST | unknown |  |
| `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id` | - | - | - | unknown | unknown | not an HTTP API route (webapp: scheme); out of scope for /api matching |

## Remaining unmatched

These 8 routes have no exact match in either source. Near matches are noted; nothing is asserted beyond what the sources show.

- `/api/billing/popup-bridge/:id/callback/:id/:id` - near: gist BILLING_POPUP_BRIDGE_CALLBACK_REDIRECT_PREFIX '/billing/popup-bridge/[arg]/callback/[arg]/' (L431) and DD '/billing/popup-bridge/${e}/callback' have fewer segments
- `/api/game-organizations/%3Aid` - near: DD has '/game-organizations' and '/game-organizations/${e}/${t}/invites'; '%3Aid' is a url-encoded ':id' segment, exact form not found
- `/api/guilds/:id/products/listings/:id` - near: gist GUILD_PRODUCT_LISTINGS '/guilds/[arg]/products/listings' (L700); DD has '/guilds/${e}/products/listings/${t}/attachments/${n}/download'
- `/api/guilds/:id/role-subscriptions/group-listings/:id` - near: gist GUILD_ROLE_SUBSCRIPTION_LISTINGS (L674) ends at '/subscription-listings'; DD has '.../group-listings/${t}/subscription-listings/${n}/archive'
- `/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id` - near: gist GUILD_ROLE_SUBSCRIPTION_LISTINGS '/guilds/[arg]/role-subscriptions/group-listings/[arg]/subscription-listings' (L674) lacks the trailing arg
- `/api/users/:id/sessions/:id/activities/:id/metadata` - near: DD '/users/${e}/sessions/${t}/activities/${n}/1' (suffix differs: metadata vs 1)
- `/api/users/@me/notification-center/items/:id` - near: gist NOTIF_CENTER_ITEMS_ACK '/users/@me/notification-center/items/[arg]/ack' (L744) and DD same; missing route lacks '/ack'
- `webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id` - not an HTTP API route (webapp: scheme); out of scope for /api matching

## Notes on confidence

- Datamining `current.js` is a minified bundle; a fragment match proves the path string exists in the client build, not that it is reachable or what its HTTP method is. Most fragments sit on `current.js:23`.
- The gist table has no method column, so every method above is `unknown`.
- Commit-level attribution (which build first introduced a route) is not available without diffing multi-GB historical snapshots; it is left as unknown rather than guessed.
