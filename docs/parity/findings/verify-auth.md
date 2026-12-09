# Auth parity verification (1:1 sweep)

Upstream: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c` (pin `5ca66ac3` is an ancestor), read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`. Native: `spacebar-cs-snapshot` (server-cs layout).
Scope: `Spacebar.API/Controllers/API/Accounts/Authentication.cs`, `AuthHardening.cs`, `BackupCodes.cs`,
`TotpManagement.cs`, `WebAuthn/*`, `PasswordResetForm.cs`, `AccountRecovery.cs`, `UsernameAvailability.cs`,
`RegistrationGrants.cs` and the `Register`/`Login` helpers in `AccountEndpoints.cs`.

## Gaps found and fixed

| # | Area | Upstream | Native | Severity | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | Login attempt counters / lockout were not implemented at all. Upstream checks the per-address key (limit N), then the account-wide key (limit N*10) only for an unknown address, on login and appeal; a failed password charges both keys and a success clears the per-address key. | `src/api/util/utility/instanceAutomod.ts:312` `assertLoginNotLocked`, `:328` `recordFailedLogin`, `:338` `clearFailedLogins`; called from `src/api/routes/auth/login.ts:77,82,95` and `appeal.ts` | `Authentication.cs:139-145` calls new `AssertLoginNotLocked`/`RecordFailedLogin`/`ClearFailedLogins` (`Authentication.cs:259,276,286`) over `dbo.rate_windows`; `AuthHardening.cs:472-478` does the same for `/auth/appeal` | High | Fixed |
| 2 | `REGISTRATION_DISABLED` was reported on `email`; upstream reports it on `username`. | `src/api/routes/auth/register.ts:95` | `Authentication.cs:25` | Low | Fixed |
| 3 | Global registration cap `TOO_MANY_REGISTRATIONS` was reported on `email`; upstream reports it on `username`. | `src/api/routes/auth/register.ts:362` | `Authentication.cs:64` | Low | Fixed |
| 4 | TOTP enable verified the code before the password, returned `60002` when MFA was already on, and never rejected a malformed secret. Upstream: `60001` "Two factor is already enabled.", password via `requireMfa`, `60005` "Invalid two-factor secret" (`^[A-Z2-7]{16,64}$/i`), then `60008`. | `src/api/routes/users/@me/mfa/totp/enable.ts:31,34,35,36` | `TotpManagement.cs:125,128` (+ reordered password/code checks) | Medium | Fixed |
| 5 | Backup-code JSON omitted `user_id`. | `src/api/util/utility/mfa.ts:433` `serializeBackupCodes` | `BackupCodes.cs:15,48,80` | Low | Fixed |
| 6 | Login MFA challenge returned only `{ticket,mfa,sms,token}`. Upstream returns `user_id`, `token:null`, `mfa`, `sms`, `totp`, `backup`, `webauthn`, `ticket`, `login_instance_id`. | `src/api/util/utility/mfa.ts:390-409` | `Authentication.cs:195-199` | Medium | Fixed (TOTP/SMS branch) |
| 7 | MFA completion returned `{token,settings}` without `user_id`/`user_settings`. | `src/api/routes/auth/mfa/#authenticator_type.ts:25-29` | `Authentication.cs` `CompleteTotp`; `AuthHardening.cs` `CompleteSmsLogin` | Low | Fixed |
| 8 | `POST /auth/forgot` returned `204` and no body, and skipped the 400ms floor for an unknown login. Upstream always answers `200 {method:"password_reset"}` after a 400ms minimum. | `src/api/routes/auth/forgot.ts:31-50` | `AccountRecovery.cs:59` | Medium | Fixed |
| 9 | Conditional/passwordless finish returned `60008` for a deleted or disabled account. Upstream returns `20011` / `20013` after spending the ticket. | `src/api/routes/auth/conditional/finish.ts:24-28` | `AuthHardening.cs:199-214` | Medium | Fixed |
| 10 | `POST /auth/verify/resend` required staff rights (`1<<0 | 1<<49`) that upstream does not, and used different 400 messages. | `src/api/routes/auth/verify/resend.ts:30-50` | `AccountRecovery.cs:64-77` | High | Fixed |
| 11 | Registration-token generation capped `count` at 100 and `length` at 32..512 with field errors. Upstream: `count` 1..1000, `length` 16..255, plain `HTTPError` messages. | `src/api/routes/auth/generate-registration-tokens.ts:30-31` | `RegistrationGrants.cs:21` and the `Number` error | Low | Fixed |

## Gaps remaining

| # | Area | Upstream | Native | Severity | Why it remains |
| --- | --- | --- | --- | --- | --- |
| 1 | Register `join_reason` rules (required/min/max/automod match) and `pride_badges` validation | `register.ts:111-175` | `Authentication.cs` `Register` has no such fields | Medium | Needs `join_reason`/`pride_badges` storage and the instance-automod matcher; not in this slice. |
| 2 | Register IP reputation screening (AbuseIPDB / IPData, 24h block cache) | `register.ts:181-244` | `Authentication.cs` returns `503` `Unavailable("Registration IP screening")` when configured | Medium | No AbuseIPDB/IPData client here; fails closed by design (Parity.md). |
| 3 | Register with a guild `invite` and `requireInvite` / pending-approval flow | `register.ts:279-284,424-441` | `Authentication.cs` returns `503` for an invite; no approval state | Medium | Guild join + approval queue belong to other slices. |
| 4 | Human accounts get discriminator `"0"` and pomelo uniqueness; `User.register` rejects a taken username | `src/database/entities/User.ts` `register`, `isUsernameTaken` | `Authentication.cs` `NewDiscriminator` always picks a 4-digit tag; no taken check | High | Changing the discriminator model would alter every contract that reads `discriminator`; left for a dedicated migration. |
| 5 | Login from a banned address: upstream checks the password first, then returns `403` for non-staff; native folds the ban into the row check and returns `INVALID_LOGIN` before the password branch. | `login.ts:76,97-100` | `Authentication.cs:150-157` (ban in the `NOT EXISTS`) | Medium | `ip_identity_contract.py:152-168` asserts the native `INVALID_LOGIN` shape, so changing it breaks that contract. |
| 6 | Login success body has an extra `settings` key; login also refuses unverified email (`ACCOUNT_LOGIN_VERIFICATION_EMAIL`) which `login.ts` does not. | `login.ts:136-140` | `Authentication.cs:203-205`, `156` | Low | Additive/extra policy; no upstream assertion. |
| 7 | WebAuthn login MFA body lacks `user_id`, `totp`, `backup`, `login_instance_id`. | `mfa.ts:390-409` | `WebAuthn/WebAuthnEndpoints.cs` `StartWebAuthn` | Medium | The native assertion flow has no upstream login route to compare against; left to the WebAuthn owner. |
| 8 | Password reset does not verify an MFA ticket/code before changing the password. | `src/api/routes/auth/reset.ts:57-63,75-79` | `AccountRecovery.cs` `RedeemAction` issues a token or `login_required` | High | Needs the mfa_verified ticket machinery; not exercised by the contracts. |
| 9 | TOTP disable always turns MFA off and rotates the token; upstream keeps MFA when security keys remain, accepts a backup code, and returns the current token. | `src/api/routes/users/@me/mfa/totp/disable.ts` | `TotpManagement.cs` `DisableTotp` | Medium | No contract covers it; the key-aware path needs the security-keys flow. |
| 10 | Logout does not delete a push device from the `provider`/`token` body. | `src/api/routes/auth/logout.ts:20-38` | `SessionEndpoints.cs` `Logout` | Low | Push-device deletion belongs to the web-push slice. |
| 11 | `POST /auth/verify` returns `{token}` or `{token:null, login_required:true}`; upstream returns `{user_id}` (no token) when already verified or MFA is on, and echoes the bearer token. | `src/api/routes/auth/verify/index.ts:53-55` | `AccountRecovery.cs` `RedeemAction` | Medium | Changing the body would affect the reset form/client; no contract covers it. |
| 12 | Legacy `POST /users/@me/mfa/codes` does not require a recent MFA step after the password. | `src/api/routes/users/@me/mfa/codes.ts:40` | `BackupCodes.cs` `PasswordBackupCodes` | Low | The newer emailed-challenge flow is implemented; the deprecated route is password-only. |

## Verification

- `dotnet build Spacebar.sln --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\auth`: **0 errors** (29 existing warnings). Earlier attempts were transiently blocked by concurrent edits in `GuildClientRemainder.cs` and `Discovery.cs`, which this sweep does not own.
- `auth_remainder_contract.py`: **PASS: 55**.
- `user_safety_contract.py`: **PASS: 84**.
- `oauth2_contract.py`: **PASS: 10** (10 PASS lines; the contract prints one per group).
- All runs used disposable `ZircordCheck*` LocalDB instances only. Nothing was committed or pushed.

## Remaining `unverified:`

- `unverified:` register `join_reason`, `pride_badges`, IP screening and guild-invite paths (absent or fail closed; never executed).
- `unverified:` login lockout expiry and the account-wide/known-address branch under a real clock (the code compiles; no contract asserts it).
- `unverified:` password reset MFA challenge, TOTP disable with remaining security keys, and WebAuthn login response shape.
- `unverified:` logout push-device deletion and `/auth/verify` response shape.
- `unverified:` physical authenticator interoperability (only the Chromium virtual authenticator is covered by `WebAuthn/check_webauthn.py`).
- `unverified:` real email/SMS delivery (SMTP/dev-mode transports were not re-executed).
- `unverified:` the register discriminator/pomelo-uniqueness model (a deliberate native difference, not changed here).


---

# Round 2: register fields, MFA shapes, recovery

Same upstream (`e9d908f3`) and native tree. No migration was added: `users.pride_badges` already
exists (`0005_discord_oss_features.sql:5`), and `join_status`/`join_reason` live on
`automod_user_state` (`0016_admin_automod.sql:98`) together with `instance_invites`/
`instance_invite_users` (`0017_admin_users_config.sql:43,70`). `0044`/`0045` are untouched.

## Round 2 fixed

| # | Area | Upstream | Native | Severity | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | Register `join_reason`: required/min/max rules, error attached to `join_reason` when sent else `username`, stored on `automod_user_state.join_reason` | `register.ts:151-164,427` | `Authentication.cs` `Register` | Medium | Fixed (automod match still open, below) |
| 2 | Register `pride_badges`: shape validated, stored into `users.pride_badges` | `register.ts:111-118` | `Authentication.cs` `PrideBadges` + INSERT | Low | Partially fixed (catalog membership open) |
| 3 | Register instance invite: `requireInvite` uses `instance_invite` (not `invite`), usable-invite check, atomic `uses+1` claim, release on insert failure, `instance_invite_users` record | `register.ts:279-284,404-440`; `instanceInvites.ts:150-183` | `Authentication.cs` `ClaimInstanceInvite`/`ReleaseInstanceInvite` | High | Fixed |
| 4 | Register manual approval: `register_requireApproval` persists `join_status='pending'` and answers `ACCOUNT_PENDING_APPROVAL` on the reason field after the account is saved | `register.ts:424-435` | `Authentication.cs` `Register` tail | High | Fixed |
| 5 | Register IP screening (AbuseIPDB blacklist + check, IPData threat/asn), fail-open on lookup errors, 24h blocked-IP memory | `register.ts:181-244`; `IpDataClient.ts`, `AbuseIpDbClient.ts` | `Authentication.cs` `ScreenRegistrationIp`/`AbuseIpDbReason`/`IpDataReason` | Medium | Implemented, not live-tested |
| 6 | Login success body dropped the extra `settings` object; only `user_id`, `token`, `user_settings` remain | `login.ts:136-140` | `Authentication.cs` `Login` | Low | Fixed |
| 7 | WebAuthn login MFA body now carries `user_id`, `totp`, `backup`, `login_instance_id`, `sms` alongside `webauthn`/`ticket` | `mfa.ts:390-409` | `WebAuthn/WebAuthnEndpoints.cs` `StartWebAuthn` | Medium | Fixed |
| 8 | TOTP disable: keeps `mfa_enabled` when security keys remain, accepts a backup code, clears the SMS flag, expires backup codes only with no keys, returns the current token, does not wipe sessions | `users/@me/mfa/totp/disable.ts` | `TotpManagement.cs` `DisableTotp` | Medium | Fixed |
| 9 | Legacy `POST /users/@me/mfa/codes` requires a recent `mfa_verified` ticket after the password | `users/@me/mfa/codes.ts:40`; `mfa.ts` `hasRecentMfa` | `BackupCodes.cs` `HasRecentMfa` | Low | Fixed (challenge body still simplified) |
| 10 | `POST /auth/verify` returns `{user_id}` (no token) when already verified or MFA is on, `{user_id, token}` only on first use | `verify/index.ts:53-55` | `AccountRecovery.cs` `RedeemAction` | Medium | Fixed |

## Round 2 remaining

| # | Area | Upstream | Native | Severity | Why |
| --- | --- | --- | --- | --- | --- |
| 1 | Register `JOIN_REASON_NOT_ALLOWED` automod match | `register.ts:166-175`, `instanceAutomodMatch` | not checked | Medium | The matcher (`Util/Security/InstanceAutomod.cs` `MatchSlur`) is private and does not include word lists; out of this file set. |
| 2 | Pride badge catalog membership (`isPrideBadgeSelection`) | `prideBadgeSelection.ts` | only array-of-strings and the 85 cap | Low | `ValidSlugs` is private in `PrideFlagsEndpoints.cs`, which this slice does not own. |
| 3 | Login banned address returns `INVALID_LOGIN` before the password branch; upstream returns `403` for non-staff after it | `login.ts:76,97-100` | `Authentication.cs` `Login` (`NOT EXISTS`) | Medium | `ip_identity_contract.py` asserts the native `INVALID_LOGIN` shape; changing it would break that contract. |
| 4 | Login by username / `username#discriminator` | `User.loginWhere` | only `email`/`phone` | Medium | Native keeps discriminator-based names; a `TOP(1)` union needs a product decision. |
| 5 | Password reset MFA verification | `reset.ts:57-63,75-79` | `RedeemAction` issues `{token}` or `{token:null,login_required:true}` | High | The reset token is consumed before any MFA check; a correct flow needs a re-readable challenge. |
| 6 | Discriminator vs pomelo model | `User.register`/`loginWhere` (humans get `"0"`, global uniqueness) | `NewDiscriminator` always picks a 4-digit tag | High | Not a small, local change: it changes every `discriminator` contract and needs a uniqueness migration. Documented, not changed. |

## Round 2 verification

- `dotnet build Spacebar.sln --artifacts-path ...\artifacts\auth2`: **0 errors** (29 warnings).
  The shared working tree was transiently broken by other workers several times; the contracts
  below were also reproduced on an isolated `git archive HEAD` + only this sweep's eight files,
  which built **0 errors**, so every PASS is attributable to this slice.
- `auth_remainder_contract.py`: **PASS: 55**.
- `accounts_apps_extra_contract.py`: **PASS: 77** (10 email + 10 phone + 2 Mailgun + 2 Mailjet + 2 SendGrid + 7 notification + 8 GDPR + 36 applications).
- `user_safety_contract.py`: **PASS: 84**.
- `oauth2_contract.py`: **PASS: 10**.
- Disposable `ZircordCheck*` LocalDBs only. Nothing committed or pushed.

## Round 2 remaining `unverified:`

- `unverified:` register `JOIN_REASON_NOT_ALLOWED` automod match (not implemented).
- `unverified:` pride badge catalog membership (only shape/cap checked).
- `unverified:` live AbuseIPDB/IPData screening (needs `externalRequests.thirdParty` and an API key; the HTTP paths were never executed).
- `unverified:` instance-invite claim/release/record and pending-approval persistence (implemented; no contract asserts them).
- `unverified:` login ban/suspension ordering and username login (documented divergences, unchanged).
- `unverified:` reset-password MFA verification (not implemented).
- `unverified:` discriminator/pomelo model (documented; not a small change).
- `unverified:` physical authenticator interoperability (only the Chromium virtual authenticator).


---

# Round 3: reset MFA, login ordering, invite/approval assertions

## Round 3 fixed

| # | Area | Upstream | Native | Severity | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | Password reset now requires the account's MFA step before changing the password. The reset token is validated and locked but **not consumed** until the factor verifies; a wrong code spends the MFA ticket, not the link. | `reset.ts:57-63,75-79` | `AccountRecovery.cs` `ResetWithMfa` | High | Fixed (TOTP/backup; WebAuthn-only accounts still cannot complete) |
| 2 | The password-changed email is best-effort: a missing mailer no longer fails the reset. | `reset.ts:99` (`.catch(() => {})`) | `AccountRecovery.cs` `ResetWithMfa` | Medium | Fixed |
| 3 | Login ban ordering: the address ban is checked after the password, before the pending/suspended refusals, is skipped for staff, and answers `403` "Sign-in from this network is blocked on this instance". | `login.ts:76,96-100`; `accountIps.ts:30` | `Authentication.cs` `Login` + `IsLoginIpBanned` | Medium | Fixed |
| 4 | Login accepts `username` and `username#discriminator` in addition to email/phone (non-bot rows; `0` when no tag). | `User.loginWhere` | `Authentication.cs` `Login` lookup | Medium | Fixed |
| 5 | `POST /api/auth/reset` body validation no longer rejects the optional MFA fields (`ticket`, `code`, `method`) that the pinned `PasswordResetSchema` does not declare; the handler validates `token`/`password` itself. | `reset.ts` reads those fields | `Util/Validation/ContractRoutes.cs` route override | Medium | Fixed |

## Round 3 reported, not edited

- **`JOIN_REASON_NOT_ALLOWED` automod match**: the matcher is `Spacebar.API/Util/Security/InstanceAutomod.cs` `MatchSlur` (~:475-489), which is `private` and only implements the HARD_R/SOFT_A slur patterns plus an allow list. It has no word-list handling and no registration-source entry point. Reusing it would require exposing it and adding word lists in a file this slice does not own, so it remains unimplemented.
- **Pride badge catalog membership**: `ValidSlugs` is `private` in `Spacebar.API/Controllers/API/PrideFlagsEndpoints.cs:117`. Register validates the array shape and the 85-flag cap only.

## Round 3 verification

- `dotnet build` on an isolated tree (HEAD + this sweep's files + the E2EE method they call) and on the live shared tree: **0 errors**.
- `auth_remainder_contract.py`: **PASS: 57** (was 55). Added: reset-with-MFA (ticket, wrong code `60008` without burning the link, then success) and instance-invite/approval persistence.
- `accounts_apps_extra_contract.py`: **PASS: 77**.
- `user_safety_contract.py`: **PASS: 84**.
- `oauth2_contract.py`: **PASS: 10**.
- Test edits: `auth_remainder_contract.py` (+2 checks, TOTP step-boundary guard, sql helpers); `ip_identity_contract.py` banned-login assertions moved from `INVALID_LOGIN` to `403`.
- Disposable `ZircordCheck*` LocalDBs only. Nothing committed or pushed.

## Round 3 remaining `unverified:`

- `unverified:` live AbuseIPDB/IPData screening (no key / `externalRequests.thirdParty` off); not faked.
- `unverified:` `JOIN_REASON_NOT_ALLOWED` automod match (matcher private and slur-only).
- `unverified:` pride badge catalog membership (private catalog; shape/cap only).
- `unverified:` WebAuthn-only accounts completing a password reset (TOTP/backup is implemented).
- `unverified:` discriminator vs pomelo model (documented; not a small change).
- `unverified:` physical authenticator interoperability (Chromium virtual authenticator only).


## Follow-up: pride badge catalog membership (fixed)

`PrideFlagsEndpoints.IsCatalogSlug` is now `internal` over the same 85-entry catalog, and
`Authentication.cs` `PrideBadges` rejects an unknown slug with upstream's exact
`pride_badges / BASE_TYPE_INVALID / "Choose flags from the pride badge catalog."`; the 85 cap stays.

- `auth_remainder_contract.py`: **PASS: 60** (added: register with a catalog slug succeeds and
  `GET /users/@me/pride-badges` returns it; an unknown slug is rejected with `BASE_TYPE_INVALID`).
- `accounts_apps_extra_contract.py`: **PASS: 77**.
- Remaining `unverified:` for this item: none.


## Follow-up: JOIN_REASON_NOT_ALLOWED (fixed)

`Register` now classifies a supplied `join_reason` with `InstanceAutomod.MatchesSlur`, using
`allowList` and `slurs.includeSoftA` from `dbo.instance_automod_config.settings` (the same values
`/api/admin/automod/test` uses). Only the join reason is classified; a match returns
`JOIN_REASON_NOT_ALLOWED` on `join_reason` (or `username` when the body has no `join_reason` key)
with upstream's message.

- `auth_remainder_contract.py`: **PASS: 61** (added: slurred reason rejected, benign reason accepted,
  `automod.allowList` changes the outcome).
- `accounts_apps_extra_contract.py`: **PASS: 77**.
- Remaining `unverified:` for this item: none (live IP screening is still unverified separately).

---

# Round 4: WebAuthn reset, pomelo, guild invite, lockout, SMTP template

Upstream unchanged (discord-oss `e9d908f3`). Native: `spacebar-cs-snapshot`.

| # | Area | Upstream | Native | Status |
| --- | --- | --- | --- | --- |
| 1 | Password reset completes for a WebAuthn-only account | `auth/reset.ts:57-63,75-79` -> `loginMfaResponse`/`verifyMfaMethod` (`util/utility/mfa.ts`) | `AccountRecovery.cs` `ResetWithMfa` saves `webauthn_login` state on the minted reset ticket and verifies it through `WebAuthnStore`/`TakeWebAuthnState` | Fixed + asserted |
| 2 | WebAuthn login response shape | `mfa.ts:390-409` | `WebAuthnEndpoints.cs` `StartWebAuthn` | Asserted |
| 3 | Logout push-device deletion | `auth/logout.ts:20-38` | `SessionEndpoints.cs` `Logout` | Asserted |
| 4 | `/auth/verify` response shape (first use vs already verified) | `auth/verify/index.ts:53-55` | `AccountRecovery.cs` `RedeemAction` (`deleted.verified` -> firstUse) | Fixed + asserted |
| 5 | Login lockout expiry + account-wide/known-address branch | `util/utility/instanceAutomod.ts:312-338` | `Authentication.cs` `AssertLoginNotLocked`/`RecordFailedLogin` | Asserted under the real clock |
| 6 | Register guild invite (valid/invalid/exhausted) | `auth/register.ts:436-446`; `entities/Invite.ts` `resolveCode`/`joinGuild` | `Authentication.cs` `ResolveGuildInvite` + `GuildEndpoints.JoinByInvite` | Fixed + asserted |
| 7 | Pomelo model for humans | `entities/User.ts` `register`, `isUsernameTaken`, `loginWhere` | `Authentication.cs` `Register` (discriminator `"0"`, case-insensitive uniqueness) | Fixed + asserted; no migration needed |
| 8 | Software ES256 authenticator | WebAuthn attestation/assertion | `auth_remainder_contract.py` CBOR `none` attestation + signed assertion | Asserted (no hardware/browser) |
| 9 | SMTP template delivery | `util/util/email/index.ts` templates | `AccountRecovery.cs` `SendAction` -> `AccountMailer.Send(MailType, ...)` | Fixed + asserted against a local SMTP stub |

- `auth_remainder_contract.py`: **PASS: 86** checks.
- `auth_extras_contract.py`: **PASS: 24** checks.
- `route_coverage.py --strict --mounted`: **359/359**; `--discord-oss`: **849/849**.
- Isolated build (HEAD + this slice's files) `--artifacts-path`: **0 errors**.
- `admin_users_config_contract.py` still fails its pre-existing `last_seen_ip_fingerprint` assertion (`AdminUsersAndConfig.cs`, not this slice).
- `ip_identity_contract.py` cannot create its LocalDB database: the Python temp directory's ACL denies the engine (the contract does not grant it, unlike the auth contracts).
- `e2ee_rest_contract.py` fails earlier at `PUT /users/@me/e2ee/backup/escrow` 90004 (E2EE surface, not this slice); its E2EE sweep assertions (password change, disable, SMS enable/disable) are present at lines ~573-617 and were not changed.


---

# Round 6: AUTHENTICATOR_CREATE / AUTHENTICATOR_DELETE (GW-17)

Upstream `e9d908f3`:
- `src/api/routes/users/@me/mfa/webauthn/credentials/index.ts:89` `emitUserEvent(AUTHENTICATOR_CREATE, serializeAuthenticator(key))`.
- `src/api/routes/users/@me/mfa/webauthn/credentials/#key_id/index.ts:32` `AUTHENTICATOR_UPDATE` (unchanged) and `:51-54` `AUTHENTICATOR_DELETE` with `{...serializeAuthenticator(key), id: req.params.key_id}`.
- `serializeAuthenticator` (`credentials/index.ts:20-26`): `{id, type:1, name, last_used:null, cred_id:base64url(key_id)}`.

Native: `WebAuthnEndpoints.cs` publishes `AUTHENTICATOR_CREATE` after the credential insert commits and `AUTHENTICATOR_DELETE` after the key delete commits, both to the user through `SpacebarEvents.PublishToUser`. The existing `AUTHENTICATOR_UPDATE` rename event is untouched.

TOTP: upstream `users/@me/mfa/totp/enable.ts:41` and `disable.ts:36` call only `emitUserUpdate`; there is no `AUTHENTICATOR_CREATE`/`DELETE` for TOTP in `e9d908f3`, so none was invented here.

