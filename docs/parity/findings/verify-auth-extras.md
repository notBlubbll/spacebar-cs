# Auth extras depth audit (meowcord / discord-oss e9d908f3)

Upstream: discord-oss `e9d908f3` `src/api/routes/auth/**`, read from GitHub; meowcord `main`
used only as a secondary hint. Native: `spacebar-cs-snapshot`.

Every assigned method+path was already registered natively, so no existing registration was
duplicated. The one genuinely absent shape, the generic `POST /auth/mfa/:authenticator_type`
fallback, is added in `Spacebar.API/Extras/AuthExtras.cs` behind a regex constraint that excludes
the four literal `totp`/`backup`/`sms`/`webauthn` routes.

## Gaps found and fixed

| # | Area | Upstream | Native | Severity | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | `GET /auth/location-metadata` omitted `country_code` entirely for loopback/no lookup and sent `promotional_email_opt_in.required=true`. Upstream always answers `{consent_required:false, country_code:(lookup ?? "US"), promotional_email_opt_in:{required:false,pre_checked:false}}`. | `auth/location-metadata.ts:15-23` | `Accounts/AccountProviders.cs` `LocationMetadata` | Medium | Fixed |
| 2 | `POST /auth/mfa/sms/send` answered `60008` for a valid ticket whose account has no SMS factor (and for a malformed ticket). Upstream: malformed/unknown ticket is `60006` `MfaInvalidTicket`, a real ticket without `smsPhone()` is `60002` "SMS authentication is not enabled." | `auth/mfa/sms/send.ts:8-14`; `mfa.ts` `smsPhone` | `Accounts/AuthHardening.cs` `SendLoginSms` | Medium | Fixed |
| 3 | `redactPhone` kept only the last two digits without the leading `+`; upstream keeps `+` and the last four. | `mfa.ts` `redactPhone` | `AuthHardening.cs` `RedactPhone` | Low | Fixed |
| 4 | `GET /auth/instance-invite` resolved an invite whose creator is disabled/deleted and always returned `inviter.global_name=null`. Upstream `findUsableInvite` rejects a disabled/deleted creator and serialises `global_name`. | `auth/instance-invite.ts:24-33`; `instanceInvites.ts` `findUsableInvite` | `AuthHardening.cs` `GetInstanceInvite` | Low | Fixed |
| 5 | The generic `POST /auth/mfa/:authenticator_type` fallback was absent: `password` and unknown types must answer `60008`, a missing/garbage ticket `60006`. | `auth/mfa/#authenticator_type.ts` | `Extras/AuthExtras.cs` `CompleteMfaType` | Medium | Fixed |

## meowcord-only (not ported)

- `auth/cap.ts` and `auth/captcha.ts` are the instance's own `@cap.js`-style captcha provider.
  They are already mounted natively (`AuthHardening.cs` `GetCaptchaConfig`/`GetCapAsset`/
  `CapChallenge`/`CapRedeem`, `LocalCapChallenges`) but were **not deepened** in this pass per the
  scope gate; the native challenge/redeem shape is covered by `auth_remainder_contract.py`.

## Verification

- Build: `dotnet build Spacebar.sln --artifacts-path ...\Temp\opencode\zbuild-authx`: **0 errors**
  (32 warnings). The shared tree was transiently broken by other workers' in-flight files; the
  final build was clean.
- `auth_extras_contract.py`: **PASS** (7 grouped PASS lines, **19 checks**): fingerprint/location
  shapes, instance-invite resolve+redeem, passwordless/conditional start + single-use finish,
  MFA fallback lookup, SMS send gating, backup-codes challenge (email sink), appeal intake.
- `auth_remainder_contract.py`: **PASS: 62**.
- `admin_users_config_contract.py`: **PASS: 63**.
- `route_coverage.py --strict --mounted`: **359/359**, no duplicate registrations.
- All runs used disposable `ZircordCheck*` LocalDB instances only. Nothing committed or pushed.

## Remaining `unverified:`

- `unverified:` `auth/cap` + `auth/captcha` provider parity (meowcord-only per the scope gate; not deepened).
- `unverified:` a successful conditional/passwordless WebAuthn assertion with a real authenticator
  (contract covers start options and the rejected/spent-ticket path).
- `unverified:` the generic MFA fallback's success paths for `totp`/`backup` (the literal routes own
  those types) and its `sms`/`webauthn` branches (literal routes again; the fallback only reaches
  `password`/unknown types).
- `unverified:` `verify/view-backup-codes-challenge` nonce -> `/users/@me/mfa/codes-verification`
  round trip. Native also requires an MFA-enabled user and a configured mailer, while discord-oss
  returns the nonces for any authenticated user and only logs when mail is unavailable
  (`BackupCodes.cs` is read-only in this slice).
- `unverified:` `appeal` MFA ticket dance, age-appeal branch and the moderator decision queue
  (contract covers login/password intake, pending/submitted/duplicate and invalid password).
- `unverified:` a real IPData country lookup (loopback exercises the `"US"` default).
- `unverified:` the disabled/deleted invite-creator branch (fixed, not contract-asserted).

---

# Round 4: backup-codes round trip, appeal age/queue

- `verify/view-backup-codes-challenge` no longer requires MFA to be enabled (upstream reads the caller's email/hash only) and logs instead of failing when mail is unavailable; the mailed key now completes `/users/@me/mfa/codes-verification` in `auth_extras_contract.py`.
- The appeal age-restriction branch (`AgeVerification.AgeRestrictedAppeal`) and the `dbo.account_appeals` moderator queue row are asserted. The MFA ticket dance in `auth/appeal.ts` is still not implemented.
- `auth_extras_contract.py`: **PASS: 24** checks.


---

# Round 5: appeal MFA ticket dance + moderator queue

Upstream `e9d908f3` `src/api/routes/auth/appeal.ts` (lines 1-140) and `src/api/util/utility/automodAppeals.ts`.

| # | Area | Upstream | Native | Status |
| --- | --- | --- | --- | --- |
| 1 | Appeal MFA challenge before acceptance | `appeal.ts:68-77` `loginMfaResponse(req,user,{appeal})` | `AuthHardening.cs` `StartAppealMfa` returns `{mfa,ticket,totp,backup,webauthn}` | Fixed + asserted |
| 2 | MFA ticket typing/expiry and errors | `appeal.ts:69-75`; `mfa.ts` `readTicket`/`guardedMfaAttempt` (`MFA_INVALID_TICKET` 60006, `MFA_INVALID_CODE` 60008) | `VerifyAppealMfa` (5-minute `<ts>.<80hex>`, TOTP/backup via `UseFactor`, WebAuthn via `TakeWebAuthnState`) | Fixed + asserted |
| 3 | `appeal_ticket` short-circuit | `appeal.ts:68` `readTicket(appeal_ticket,"appeal")?.uid !== user.id`; `verified` at `:78-82` | `SignedTicket` purpose `appeal`, 30 minutes, returned on every accepted response | Fixed + asserted |
| 4 | Age-appeal branch after the same gate | `appeal.ts:83-88,113-118` | `AgeVerification.AgeRestrictedAppeal` after committing the MFA transaction | Asserted (MFA first, then age response) |
| 5 | Moderator decision queue | `automodAppeals.ts` `submitAppeal`/`publicAppealState`; admin `automod/appeals/index.ts` GET/POST | `dbo.automod_appeals` row; `GET /admin/automod/appeals` + `POST /admin/automod/appeals/{id} {decision}` | Fixed + asserted |

Native keeps `appeal_submitted` on its response in addition to the upstream state fields; the age branch is owned by `AgeVerification.cs` and returns its own age ticket.

- `auth_extras_contract.py`: **PASS: 34** checks.

