# Verify accounts & profile (discord-oss parity sweep)

Reference: discord-oss `e9d908f3` (pin `5ca66ac3`), read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`.
Tree audited: `spacebar-cs-snapshot` only (never the old-layout tree). Nothing was committed by this task.

## Scope

Owned files touched across the two rounds: `Accounts/UserEndpoints.cs`, `UserSettings.cs`,
`EfAccountReads.cs`, `Lifecycle/AccountLifecycle.cs`, `AuthHardening.cs` (SMS toggles),
`DbModel/Entities/User.cs`, `DbModel/Sql/0044_account_profile_fields.sql`, and the contracts
`Test/Spacebar.Server/contracts/ip_identity_contract.py` and `e2ee_rest_contract.py`.

## Profile/account fields (implemented, now asserted)

Implemented in `UserEndpoints.cs` / `UserSettings.cs` / `EfAccountReads.cs`:

- `global_name`: trimmed, 32-char cap, empty → null, stored in `data.$.global_name`, and present in
  `GET /users/@me`, `GET /users/{id}`, the profile and gateway user objects.
- `avatar_id` / `avatar_description` / `recent_avatars`: `avatar_id` selects a gallery entry
  (`UNKNOWN_AVATAR` on a miss) and wins over an upload; an upload prepends `{id,storage_hash,description}`,
  de-dupes by hash and keeps ten.
- `flags`: only `PREMIUM_PROMO_DISMISSED (1<<5)` and `HAS_UNREAD_URGENT_MESSAGES (1<<13)` are mutable.
- `typing_indicator_style`: emoji lookup (`dbo.emojis` + animated), unicode cleaning, animation 0..3,
  suggestion 0..7, 32-code-point text, empty → null, stored in the new `users.typing_indicator_style`.
- `nameplate_sku_id`: resolves `dbo.store_items` type 2 into `collectibles.nameplate`; null clears; `50057` unknown.
- `collectibles_sku_ids` / `profile_effect_id`: rebuilds `profile_collectibles` with type de-duplication; `50057` unknown.
- Password-rotation response key is `token` (the upstream handler), not `newToken`.
- Profile privacy: `viewerSeesFullProfile`/`limitedProfile` (self, friend, `VIEW_USERS`, or a ≤200-member
  shared guild), and `user_profile` now carries `profile_effect`, `collectibles`, `emoji` and
  `popout_animation_particle_type`.
- `GET /users/@me/settings` overlays the proto document on the legacy row (upstream `UserSettings.toLegacy`).

Asserted in `ip_identity_contract.py` (new section 8, plus store/emoji rows the test creates itself):
global_name trim/cap/empty/projection; flags allowlist; avatar upload/gallery/de-dupe/cap/select/win/unknown/delete;
typing style emoji lookup, boundary values, schema-rejected out-of-range values, 32-code-point text and empty→null;
nameplate and profile-collectible success + `50057`; password-rotation `token` key; privacy limited vs self vs friend;
and the proto overlay (`afk_timeout` legacy 120 then proto 77).

## E2EE consistency follow-up

`E2eeEndpoints.RevokeStaleE2eeDevices` is now also called (after the session-deleting commit) from:

- Password change in `UserEndpoints.cs` (`PATCH /users/@me` with `new_password`).
- `POST /users/@me/disable` in `UserEndpoints.cs` and self/managed deletion in `Lifecycle/AccountLifecycle.cs`.
- SMS MFA enable/disable in `AuthHardening.cs` (the native SMS toggles rotate sessions).

It is not added to profile edits. `e2ee_rest_contract.py` seeds a device linked to a live session and asserts the
link flips to `revoked` after password change, disable, SMS enable and SMS disable, and that the device row is
gone after account deletion.

## Verification

The shared working tree was repeatedly uncompilable because sibling workers were editing files this task does
not own. Verification therefore ran on an isolated `git archive HEAD` (0f6371f) copy with this task's files
copied in: `...\opencode\isolated-accounts2`, artifacts `...\artifacts\accounts-iso2`.
Build: **0 errors** (existing warnings only).

| Contract | Result |
| --- | --- |
| `ip_identity_contract.py` | PASS: 82 |
| `accounts_apps_extra_contract.py` | PASS: email 10, phone 10, Mailgun 2, Mailjet 2, SendGrid 2, notification 7, GDPR 7, applications 36 |
| `user_safety_contract.py` | PASS: 84 |
| `auth_remainder_contract.py` | PASS: 60 |
| `e2ee_rest_contract.py` | PASS: 109 checks + 3 gateway dispatch deliveries |

## Remaining `unverified:`

- `unverified:` `UserSettings.toLegacy` remains partial: `guild_folders`/`guild_positions` and fields with no native legacy column are not merged; `theme_colors` stays stored JSON rather than the numeric array.
- `unverified:` Handler-level typing-indicator clamping is unreachable over HTTP because the request schema already enforces the upstream maximums; the contract asserts the schema rejection and the stored boundary values instead.
- `unverified:` Nameplate/collectible SKUs resolve from `dbo.store_items`; the fixture catalogue in `AvatarDecorations.cs` is not consulted.
- `unverified:` Email change still sets `verified` from `defaults_user_verified` rather than always `false`.
- `unverified:` Live SMTP/SMS delivery with real provider credentials.
- `unverified:` `system` is still absent from the public user projection, and bot `application` is not attached to profile responses.


---

# Follow-up: account projection, SKU precedence and typing clamp (subagent pass)

Built from `HEAD` + this worker's files at `artifacts\subagent-iso` (0 errors), disposable
`ZircordCheck*` only. Nothing committed or pushed.

| Item | Upstream | Result |
| --- | --- | --- |
| Public `system` flag | `src/schemas/api/users/User.ts:135-145` (`PublicUserEnum` includes `system`), `src/database/entities/User.ts:347-359` (`toPublicUser`) | `system` is now in the raw `PublicColumns`/`ReadUser` and the EF `EfAccountReads.User` projection. `ip_identity_contract.py` sets it and asserts `GET /users/{id}` and `GET /users/@me` report it. |
| Bot `application` on profiles | `src/api/routes/users/#user_id/profile.ts:123`, `src/api/util/handlers/Application.ts:234-250` | `GET /users/{id}/profile` attaches `application` for a bot user (`id, flags, verified:false, popular_application_command_ids:[], custom_install_url, install_params, integration_types_config, storefront_available:false`). The contract seeds an application row and asserts every field, including the default `integration_types_config` entries. |
| Nameplate/collectible SKU precedence | `src/api/routes/users/@me/index.ts:289-293`, `src/api/util/utility/profile.ts:27-40` (`Collectibles.item` -> `StoreItem`) | `ip_identity_contract.py` purchases a fixture shop SKU (`AvatarDecorations.cs` catalogue), confirms it is recorded in `user_collectibles`, then asserts that the same SKU is rejected with `50057` for `nameplate_sku_id` while a `dbo.store_items` row still resolves. `dbo.store_items` is authoritative for profile SKUs; the fixture list is shop-only. |
| Typing-indicator handler clamp | `src/api/routes/users/@me/index.ts:258`, `src/api/util/utility/typingIndicator.ts:30-54`, `src/schemas/uncategorised/UserModifySchema.ts:123+` | The request schema already caps `emojis` at 3, `animation` at 0..3 and `typing_suggestion` at 0..7, so HTTP cannot reach the handler's `Math.min/Math.max` clamp. `ip_identity_contract.py` asserts the schema 400 for 9/9, the stored boundaries 3/7, and the handler's 32-code-point `custom_text` truncation (which the schema does not cap). |

## Contract results

| Contract | Result |
| --- | --- |
| `ip_identity_contract.py` | **PASS: 94** ip-identity and profile-widget checks |
| `accounts_apps_extra_contract.py` | Blocked before completion at `GET /users/@me/billing/country-code` returning 502 where the stub was switched to 200; `UserClientEndpoints.CountryLookup` is outside this worker's ownership and no owned file is on that path. All earlier email/phone/notification/GDPR/application phases run first. |

## Latest run: harvest backends + WebAuthn annotation

Supersedes the counts in the table above.

Upstream read from `discord-oss-e9d908f3`:
`src/api/util/utility/harvest.ts:9-24` (`HARVEST_BACKENDS`, `HarvestStatus`), `:79` (`json`),
`:83` (`downloadUrl`), `:88` (`buildPackage`), `:208` (`getHarvest`), `:216` (`createHarvest`);
`src/api/routes/users/@me/harvest.ts:7,13`. WebAuthn adapter: `src/util/util/WebAuthn.ts`, tracked at
`.opencode-findings/gap-inventory.md:47,128`.

### Harvest (`DataHarvest.cs`)
- `GET/POST /users/@me/harvest` now return the upstream `HarvestRecord` fields:
  `harvest_id`, `user_id`, `email`, `state` (`INCOMPLETE`/`DELIVERED`/`FAILED`), numeric `status`
  (0 queued, 2 failed, 3 completed), `created_at`, `completed_at`, `polled_at`, `updated_at`,
  lower-cased `backends` object (`INITIAL`/`EXTRACTED`), `shadow_run` and `harvest_metadata`.
  `download_url` is kept as a native convenience (upstream emails that link).
- Package contents now cover the upstream `Account` (user, legacy settings, connections,
  relationships), `Servers` (`Servers/index.json` + per-guild `guild.json`) and `Messages`
  (`Messages/index.json` + per-channel `channel.json`/`messages.json`) backends. `Analytics`,
  `Activities` and `Zendesk` are accepted but export nothing upstream either.
- `accounts_apps_extra_contract.py` now asserts the request/poll record shape and the downloaded
  zip: account email/username/settings/connections/relationships, the created guild in
  `Servers/index.json` and `Servers/<id>/guild.json` (`owner: true`), and the created channel and
  message in `Messages/index.json` / `Messages/c<id>/messages.json`. Store/emoji/guild/channel/message
  rows are created by the test itself.

### WebAuthn (`WebAuthn/WebAuthnStore.cs`)
- The ten interface-required account-management members (`CreateAsync`, `UpdateAsync`,
  `DeleteAsync`, `FindByNameAsync`, `GetUserNameAsync`, `GetNormalizedUserNameAsync`,
  `SetUserNameAsync`, `SetNormalizedUserNameAsync`, `AddOrUpdatePasskeyAsync`,
  `RemovePasskeyAsync`) are annotated `// intentionally unused` and documented as
  infrastructure-only: the passkey ceremonies never call them and the real key mutations happen in
  the store's own methods. Behavior is unchanged (they still throw if ever called).

### Verification
Isolated `git archive HEAD` copy at `...\opencode\isolated-accounts3`, artifacts
`...\artifacts\accounts-iso3`; `dotnet build Spacebar.sln`: **0 errors**.

| Check | Result |
| --- | --- |
| `accounts_apps_extra_contract.py` | PASS: email 11, phone 11, Mailgun 4, Mailjet 4, SendGrid 4, notification 7, GDPR harvest 12, applications 36, IP screening 9 |
| `ip_identity_contract.py` | PASS: 94 |
| `auth_remainder_contract.py` | PASS: 86 |
| `e2ee_rest_contract.py` | PASS: 164 + 5 gateway assertions |
| `route_coverage.py --strict --mounted` | 359/359 |
| `route_coverage.py --strict --discord-oss` | 849/849 |

Remaining `unverified:` for this slice: attachment URLs in the message export (the port stores no
attachment URL, so filenames are joined instead), the exact upstream email delivery of the data
package link, and live provider delivery.
## Regression: PATCH /users/@me 500 instead of 503

Reproduced on the shared build, then fixed.

- **Symptom:** `accounts_apps_extra_contract.py` phase_email, `PATCH /users/@me` with a valid
  email-change token while the SMTP relay rejects DATA: expected 503, got 500.
- **Captured exception:** `Microsoft.Data.SqlClient.SqlException (0x80131904)`, Error 334:
  "The target table 'dbo.users' of the DML statement cannot have any enabled triggers if the
  statement contains an OUTPUT clause without INTO clause." Stack: `UpdateUser` ->
  `SendAction` (`AccountRecovery.cs:21-22`, `UPDATE dbo.users ... OUTPUT inserted.username`).
  `dbo.users` carries the INSTEAD OF DELETE trigger `tr_users_delete` (`0002_delete_actions.sql:96`).
- **Fix (owned files only):**
  - `UserEndpoints.cs`: the @me email-change path now calls a local `SendEmailChangeAction`
    that writes the same verify-mail challenge without OUTPUT (row count + follow-up username read).
  - `UserEndpoints.cs`: the user-row write is a parameterized `UPDATE` (`WriteUserChanges`)
    instead of `EfUsers.SaveChangesAsync`, for the same OUTPUT/trigger reason.
- **Note:** `AccountRecovery.SendAction` still contains the OUTPUT statement for
  forgot/reset/verify flows; that file is outside this task's ownership and should be changed to
  `OUTPUT ... INTO` by its owner.

### Contract results
Isolated `git archive HEAD` (isolated-accounts3) + this task's files, `artifacts\accounts-iso3`,
build 0 errors:

| Contract | Result |
| --- | --- |
| `accounts_apps_extra_contract.py` | PASS: email 11, phone 11, Mailgun 4, Mailjet 4, SendGrid 4, notification 7, GDPR 12, applications 36, IP screening 9 |
| `ip_identity_contract.py` | PASS: 94 |
| `auth_remainder_contract.py` | PASS: 86 |
| `e2ee_rest_contract.py` | PASS: 164 + 5 gateway assertions |

The shared working tree concurrently showed unrelated failures in other workers' areas
(`GET /guilds/{id}/application-commands/{id}` 404, `GET /channels/{id}/e2ee` 500, WebAuthn
credential creation) that do not reproduce on HEAD + this task's files.
## Harvest create-response check

`POST /users/@me/harvest` already returns the full upstream record in the working tree
(`ProjectHarvest` in `DataHarvest.cs`: `harvest_id`, `user_id`, `email`, `state`, numeric
`status`, `created_at`, `completed_at`, `polled_at`, `updated_at`, `backends` object,
`shadow_run`, `harvest_metadata`, plus `download_url`). The committed HEAD version still has the
older projection without `email`, which is what the reported KeyError corresponds to; the
working-tree version is the fix.

Fresh build + contracts run on the shared snapshot:

| Contract | Result |
| --- | --- |
| `accounts_apps_extra_contract.py` | PASS: email 11, phone 11, Mailgun 4, Mailjet 4, SendGrid 4, notification 7, GDPR 12, applications 36, IP screening 9 |
| `ip_identity_contract.py` | PASS: 93 |
| `auth_remainder_contract.py` | PASS: 87 |
