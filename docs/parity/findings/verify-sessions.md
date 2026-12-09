# SESSIONS / DEVICES / PUSH parity sweep

Upstream: discord-oss `e9d908f3` (pin `5ca66ac3`), read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`.
Native: `spacebar-cs-snapshot` (server-cs layout). Nothing committed.

Files touched across the sweep: `Accounts/SessionEndpoints.cs`, `Accounts/SpacebarSessions.cs`,
`Accounts/RemoteAuth.cs`, `Accounts/WebPushDevices.cs`, `Accounts/AccountRecovery.cs`,
`Accounts/TotpManagement.cs`, `Community/PushDispatcher.cs`, `Util/Security/E2eeEndpoints.cs`,
and contracts `e2ee_rest_contract.py`, `admin_users_config_contract.py`, `web_push_contract.py`.
No entity change was needed: `Session.cs` / `PushDevice.cs` already carry every upstream column.

## Gaps fixed

| # | Area | Upstream | Native (fixed) | Severity |
| --- | --- | --- | --- | --- |
| 1 | Session list (extended) leaked hashed `last_seen_ip` | `Session.ts:91` `getExtendedDeviceInfo` | `SessionEndpoints.cs:88` removes it | Medium (IP-hash exposure) |
| 2 | Session list timestamp format/fallback | `Session.ts:79,98` `(last_seen ?? created_at ?? new Date()).toISOString()` | `SessionEndpoints.cs:56` `IsoTimestamp` (`.fffZ`), `:83` `last_seen ?? created_at ?? now`; `created_at` fetched for never-seen rows at `:71` | Medium (JSON shape) |
| 3 | Session list `platform` | `Session.ts:82` `[browser ?? platform, version, nickname && "(nickname)"].filter(Boolean).join(" ") || undefined` | `SessionEndpoints.cs:102-115`; empty -> `null` | Low |
| 4 | Self logout ignored `{provider,token}` push unregister | `auth/logout.ts:18-31` | `SessionEndpoints.cs:15-48` deletes the caller's device (endpoint extracted from subscription JSON) | Medium |
| 5 | `POST /auth/sessions/logout` list caps swapped | `CappedLists.ts`: ShortIdList 64, HashList 128 | `SessionEndpoints.cs:133-134` | Low |
| 6 | `POST /auth/sessions/logout` excluded admin sessions | `auth/sessions.ts:45` filters only `user_id` | `SessionEndpoints.cs:137-140` | Low |
| 7 | Remote-auth REST error shape | `remote-auth/{index,finish,login}.ts` `ResponseError(400,{message,code:10061})` | `RemoteAuth.cs:72,94,115` | Medium |
| 8 | Missing `valid_tokens_since` rejected the user | `Token.ts:122` invalid Date -> NaN -> accepted | `SpacebarSessions.cs:95-96`, `WebPushDevices.cs:202-203` | Low |
| 9 | Required-auth REST status bodies | `Token.ts:77` invalid token 401; `:113` 401 `User not found`; `:118` 401 `Invalid Token` (revoked); `:124` 401 (valid_tokens_since); `:129` 401 `User disabled`; `:134` 401 `User not found`; `:140` **418** `Invalid Token` (ban) | `SpacebarSessions.cs` `Fail`/`AuthFailure`/`ThrowAuthFailureAsync`: 40001 only when no token was supplied; a supplied-but-unusable token gets 401, the post-lookup cases get the exact upstream 401/418. Optional-auth (`FindUserAsync`) and the rate limiter stay anonymous, matching upstream's swallowed middleware errors. Gateway keeps its 4004 close. | Medium |
| 10 | `?extended=` parsing | `auth/sessions.ts:20-24` JS truthiness | `SessionEndpoints.cs:63` any non-empty string | Low |
| 11 | Admin-session tokens rejected | `Token.ts:103` looks up any session (admin sessions excluded only from presence, `Identify.ts:393`/`Presence.ts:255`, and the self list, `auth/sessions.ts:23`) | `SpacebarSessions.cs:140` no `is_admin_session` filter | Low |
| 12 | JWT `exp`/`nbf`/`scopes` | `jwt.verify` enforces `exp`/`nbf`; `scopes` is a harmless claim in `checkToken` | `SpacebarSessions.cs:243-247` enforces both and accepts an array `scopes` (unknown extra claims still rejected) | Low |
| 13 | E2EE devices not revoked on logout | `e2ee.ts:225`; `auth/logout.ts:45`, `auth/sessions.ts:68` | `E2eeEndpoints.cs:222`; called at `SessionEndpoints.cs:47,148` | Medium |
| 14 | E2EE devices not revoked on password reset / TOTP enable | `auth/reset.ts:95` -> `mfa.ts revokeSessions`; `mfa/totp/enable.ts:40` -> `restartOtherSessions` | `AccountRecovery.cs` (reset with/without MFA) and `TotpManagement.cs` call `E2eeEndpoints.RevokeStaleE2eeDevices`; `admin_users_config_contract.py` seeds a device and asserts it is revoked by `POST /auth/reset` | Medium |
| 15 | Web push had no payload encryption | `webPush.ts#encryptWebPushPayload` (RFC 8188 aes128gcm, RFC 8291) | `PushDispatcher.cs` `WebPushPayload.Encrypt` (ECDH P-256 raw secret + HKDF-SHA256 + AES-128-GCM); `web_push_contract.py` now decrypts the delivered body with the subscription's private key and asserts `channel_id`/`message_id`/`user_id` | Medium |

## Audited, no gap

- `SB_SESSION_REMOVE` -> gateway op 9 + close 4006, including when the row is deleted before the queued control frame drains (`GatewayEndpoints.cs:225-237,255-260`).
- Web-push register/unregister/dedupe: global provider+token delete, newest-20 prune, endpoint extraction (`WebPushDevices.cs:129-160,280-317`); unique `(provider_token_hash,user_id)` in `0013_web_push.sql`.
- VAPID ES256 JWT (aud/exp/sub) and TTL/Urgency headers (`PushDispatcher.cs` `VapidToken`).
- Device locks: one SQL session per host, shared/exclusive `sp_getapplock` per user+device with a generation guard (`GatewayDeviceLocks.cs`).
- `auth_session_id_hash` in READY is `sha256(session_id)` hex, same as `getDiscordDeviceInfo().id_hash` (`GatewayState.cs:168`).
- Admin MFA delete (`AdminUsersAndConfig.cs:431`): upstream `admin/users/#user_id/mfa.ts:52` does **not** call `revokeSessions`, so there is nothing to add.

## Reported call sites (files owned by other workers, not edited)

- Admin logout: `Spacebar.API/Controllers/API/Community/AdminUsersAndConfig.cs:156` `LogoutUserSessions` deletes sessions and bumps `valid_tokens_since` but never calls `RevokeStaleE2eeDevices`; upstream is `admin/users/#user_id/sessions/index.ts:85` (`if (sessions.length) await revokeStaleE2eeDevices(user.id)`).
- Admin password reset: `AdminUsersAndConfig.cs:218` revokes sessions without the E2EE sweep; upstream `admin/users/#user_id/password-reset.ts:40` calls `revokeSessions`, which includes `revokeStaleE2eeDevices`.

## Still open / unverified

| Area | Upstream | Native | Severity | Why not fixed |
| --- | --- | --- | --- | --- |
| Admin session list shape | `admin/.../sessions/index.ts` includes `last_seen_ip_fingerprint` | `AdminUsersAndConfig.cs:129-148` omits it | Low | EF-owned file |
| Admin logout / password-reset E2EE | see call sites above | not called | Low | EF-owned file |
| `PATCH /users/@me` password change, account disable, SMS MFA enable/disable | `revokeSessions` (`users/@me/index.ts:154`, `users/@me/disable.ts:22`) | Session rows are deleted without the E2EE sweep | Low | Outside the requested reset paths |
| Remote-auth handoff | shared event bus, signed `ra_login` JWT | In-memory hub, random ticket map | Low | Single-process limitation documented at `RemoteAuth.cs:14-21` |
| Web-push audience / notification prefs | online/dnd/mute filtering, rich title/body/icon | Every mention dispatched; minimal payload fields | Low | Audience logic is a larger port than the crypto; documented in `PushDispatcher.cs` |
| VAPID availability | also requires `externalRequests.thirdParty` | enabled + keys only | Low | `web_push_contract.py` asserts the native behavior |
| Legacy token session | no session row for legacy tokens | `ClaimLegacySession` inserts a visible synthetic row | Low | Needed so legacy credentials are revocable (`SpacebarSessions.cs:102-110`) |

## Verification

- `dotnet build Spacebar.sln --artifacts-path <temp>/artifacts/sessions`: **0 errors**.
- Contracts against the final DLL with `PYTHONPATH=<temp>/pyfix` (disposable `ZircordCheck*` LocalDB only):
  - `admin_users_config_contract.py`: **PASS: 63** (includes the new password-reset E2EE assertion).
  - `web_push_contract.py`: **PASS: 3** (VAPID unconfigured) + **PASS: 11** (VAPID configured, decrypted payload asserted).
  - `gateway_delivery_contract.py`: **PASS: 6** (op 9 + 4006 local and cross-process).
  - `e2ee_rest_contract.py`: **PASS: 90** checks + 3 gateway delivery assertions (includes the logout-revocation check).
- `gateway_delivery_contract.py` had one flaky run where a stray `PRESENCE_UPDATE` arrived before `GUILD_MEMBERS_CHUNK`; the rerun passed all 6 checks.

Remaining `unverified:`

- `unverified:` admin session list fingerprint and admin logout/password-reset E2EE sweeps (`AdminUsersAndConfig.cs`, EF-owned).
- `unverified:` E2EE sweep on password change, account disable and SMS MFA toggles.
- `unverified:` web-push audience selection and notification-preference filtering.
- `unverified:` multi-instance remote-auth pairing.

---

# Round 4: follow-ups

- E2EE-03 is already asserted in `e2ee_rest_contract.py` (password change, account disable, SMS enable/disable flip the seeded device rows to `revoked`); no contract change was needed.
- Multi-instance remote-auth pairing stays deployment-only: `RemoteAuth.cs:14-21` documents the in-memory single-process hub and the shared-bus requirement.

