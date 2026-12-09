# Store / monetization / quests / entitlements parity

Upstream: discord-oss `e9d908f3` (`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss-e9d908f3`).
Native: `spacebar-cs-snapshot` (`main`, uncommitted subagent work).

## What changed

| File | Change |
| --- | --- |
| `Spacebar.DbModel/Sql/0073_store_skus_entitlements.sql` | New `dbo.store_skus` (SKU catalog metadata) and `dbo.entitlements` (grant rows: sku, application, user/guild, type, deleted/consumed, gift flags, validity). FK `sku_id -> store_skus`, FK `user_id -> users ON DELETE CASCADE`, indexes for user/application/guild listings. Guarded and idempotent. |
| `Controllers/API/Community/Entitlements.cs` | `GET users/@me/entitlements`, `GET users/@me/entitlements/gifts`, `GET users/@me/applications/{app}/entitlements`, `GET guilds/{guild}/entitlements`, `DELETE users/@me/entitlements/{id}` (native revoke: marks `deleted=1`, keeps the row). Shared grant/projection helpers. |
| `Controllers/API/Community/CollectiblePurchases.cs` | Virtual-currency redeem and premium collectible claim now persist SKU + entitlement rows and return the persisted projection. |
| `Controllers/API/Applications/ApplicationMonetization.cs` | `GET applications/{app}/entitlements` (honours `exclude_consumed`) and `GET applications/{app}/skus` read the new tables. |
| `Controllers/API/Community/StoreCatalog.cs` | `GET shop/search` now actually searches the merged catalog (item-type filter, 100-char query cap, alphabetical/price/popularity/relevance ordering, direction, offset/limit 1..200, first-party and orbs filters) instead of always returning an empty page. `GET collectibles-categories` (v1) returns the same catalog as v2, and `GET collectibles-shop` ports `Collectibles.shop(tab)` (`{shop_blocks, categories}`, hero/featured/ranked blocks, orbs tab). |
| `Controllers/API/InstanceEndpoints.cs`, `Controllers/API/AvatarDecorations.cs` | Removed the `[]` v1 fixture and the native shop GET; the native free purchase route stays. |
| `Test/Spacebar.Server/contracts/store_directory_contract.py` | Extended to 232 checks: entitlement/SKU projections, `exclude_consumed`, gifts, guild filtering, revoke + 404, and shop search over a seeded custom SKU. |

The upstream entitlement handlers are fixtures (`res.json([])`), so an account with no grants still answers `[]` exactly as before. Rows only appear for real grants.

## Audit table

| Route | Upstream `e9d908f3` | Native | Status |
| --- | --- | --- | --- |
| GET store/published-listings/skus | guild-powerup fixture for the powerups app, else `[]` | same fixture catalog | parity |
| GET store/published-listings/skus/:sku | hardcoded empty listing fixture | `store.json` fixture | parity |
| GET store/published-listings/skus/:sku/subscription-plans | SKU map, 404 unknown | `store.json` map, 404 unknown | parity |
| GET store/published-listings/applications/:id | hardcoded empty listing fixture | `store.json` fixture | parity |
| GET store/published-listings/applications/:id/subscription-plans | one-element fixture array | `store.json` fixture | parity |
| GET storefront/collections | requested ids, only categories with products | same | parity |
| GET storefront/collections/applications | foreign app short-circuits, anchor/offset/limit | same | parity |
| GET storefront/products/skus | `{products:[]}` | same | parity |
| GET storefront/promotions | `{promotions:[]}` | same | parity |
| GET shop/search | `Collectibles.search` over the merged catalog | **now searches the merged catalog** | fixed |
| GET collectibles-categories | `Collectibles.categories()` (Orbs category + custom) | same catalog as v2 | fixed |
| GET collectibles-categories/v2 | `{categories, collections:[]}` | same | parity |
| GET collectibles-products/:sku | product or 404/10027 | same | parity |
| GET collectibles-shop | `Collectibles.shop(tab)`: `{shop_blocks, categories}` | same projection from the merged catalog | fixed |
| GET collectibles-collection-sequenced-offers | empty offers fixture | same | parity |
| GET quests/@me, @me/claimed, decision, get-decisions | fixed empty fixtures | same | parity |
| GET promotions | `[]` | same | parity |
| GET outbound-promotions | `[]` | same | parity |
| GET users/@me/outbound-promotions/codes | `[]` | same | parity |
| GET users/@me/entitlements | `[]` fixture | reads `dbo.entitlements` (still `[]` with no grants) | deepened |
| GET users/@me/entitlements/gifts | `[]` fixture | gift-type rows from `dbo.entitlements` | deepened |
| GET users/@me/applications/:app/entitlements | `[]` fixture | reads `dbo.entitlements` | deepened |
| GET guilds/:guild/entitlements | `[]` fixture | reads `dbo.entitlements` | deepened |
| GET applications/:app/entitlements | `[]` fixture | reads `dbo.entitlements`, honours `exclude_consumed` | deepened |
| GET applications/:app/skus | `[]` fixture | reads `dbo.store_skus` (still `[]` until a grant) | deepened |
| PUT users/@me/claim-premium-collectibles-product | grant or 404/10027 | same + persisted entitlement | parity |
| POST virtual-currency/skus/:sku/redeem | orb-priced SKU only, one type-12 entitlement per granted SKU | same + persisted rows | parity |
| GET users/@me/collectibles-purchases | owned products, newest first | same | parity |
| GET users/@me/virtual-currency/balance, total-redeemed | `{balance:0}`, `{total_redeemed:0}` | same | parity |
| GET users/@me/billing/{country-code,location-info} | IP country | same | parity |
| GET/POST/PATCH/DELETE users/@me/billing/payment-sources | documented example source | same fixture | parity (provider blocked) |
| GET users/@me/billing/subscriptions | `[]` | same | parity (provider blocked) |
| GET content-inventory/users/@me and /:id/outbox | empty fixtures | same | parity |
| GET data-packages/:token | signed harvest ticket, 404 unknown | same | parity |
| GET/POST teams | owned teams list; create requires MFA | member list; create requires MFA + extra team routes | parity (native extras kept) |

## External / blocked

- Payment-provider flows are **blocked**, not faked: checkout, subscriptions, refunds and real payment sources need Stripe/PayPal/Xsolla and are not contacted. The billing routes keep the upstream documentation fixtures; nothing charges money.
- Quest ad decisioning and outbound promotion codes are upstream fixtures too; there is no ad/offer provider to port against.

## Verification

```
dotnet build Spacebar.sln --artifacts-path <isolated>                       0 errors
route_coverage.py --strict --mounted --dll <dll>                            359/359
route_coverage.py --strict --discord-oss --dll <dll>                        849/849
store_directory_contract.py                                                 PASS: 240
activities_extras_contract.py                                               PASS: 21
guild_misc_stubs_contract.py                                                PASS: 46 exact fixtures / 97 observations
apex_plugins_contract.py                                                    PASS: 61
admin_surface_contract.py                                                   PASS: 254 over 47 routes
```

`applications_admission_contract.py`, `accounts_apps_extra_contract.py`, `guild_extras_contract.py`
and `ip_identity_contract.py` were re-run and currently fail on concurrent, uncommitted edits
outside this ownership (command-permissions outsider `403/50001` became `404/10007`,
`PATCH users/@me` returned 500 instead of 503, `new-member-action` returned 500). None touch the
store/entitlement code; retry after the other workers settle.
