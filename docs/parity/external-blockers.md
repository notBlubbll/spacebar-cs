# External / deployment blockers audit

Research-only audit of every `blocked` row in `unverified-register.md` (12 rows at audit time:
AUTH-02, AUTH-07, AUTH-08, AUTH-14, AUTH-18, ACC-05, VOI-04, INST-04, INST-07,
SPEC-18, SFU-S03, SFU-S04). Date: 2026-12-11. No server code or register rows
were edited. Follow-up re-runs on 2026-12-11 (see "Confirmed locally / split"
at the end) executed the AUTH-02 IP-screening phase and an extended AUTH-14
virtual-authenticator harness against disposable databases; the only tree
change from those runs is the harness extension in
`Spacebar.API/Controllers/API/Accounts/WebAuthn/check_webauthn.py`
(uncommitted). Items not re-run cite recorded PASS results from
`docs/parity/findings/` and the current tree. **No live/external claim below
is passed**; "confirmed locally" means the native code path only.

**Reclassified 2026-12-11:** AUTH-02 and AUTH-14 are closed-for-path/protocol
in the register; SFU-S03 is split (fixture audio closed, deployment + video in
the new blocked SFU-S03b). The 10 rows still blocked are AUTH-07, AUTH-08,
AUTH-18, ACC-05, VOI-04, INST-04, INST-07, SPEC-18, SFU-S03b, SFU-S04.

## Host probes (this machine, 2026-12-11)

| Probe | Result |
| --- | --- |
| `where.exe initdb / pg_ctl / psql` | NOT FOUND (no PostgreSQL toolchain on PATH) |
| `where.exe go` | NOT FOUND (Verify.ps1 downloads a pinned Go SDK itself; see SFU-S03) |
| `where.exe node / npm` | present (`D:\\Program Files\\nodejs\\`) |
| `where.exe Discord` | NOT FOUND; no `%LOCALAPPDATA%\\Discord\\Update.exe`, no `%APPDATA%\\Discord\\` |
| Chrome | not found on PATH / Program Files |
| Edge | present at `D:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe` (note: `check_webauthn.py:40-41` probes the non-x86 path unless `CHROMIUM_PATH` is set) |
| e9d908f3 checkouts in Temp | `discord-oss-full` and `oss-full3` have `git HEAD == e9d908f3d373fe4b18621e6862300739814c600c` but are source-only slices: no `dist/api/Server.js`, no `node_modules/`, no root `package.json`. `discord-oss-e9d908f3` likewise has no `dist/` (and no `.git`). |

## Reconciliation with gap-inventory.md

`gap-inventory.md:72-96` lists VOI-01, VOI-03, VOI-05, VOI-06, JOB-05 and
INST-08 as still blocked. The register (newer) has since closed all six
(VOI-01 libdave clients, VOI-03 Pion Tier 2 fixture, VOI-05 Media tests,
VOI-06 moderation vs native SFU, JOB-05 scam-list loopback stub,
INST-08 `fixtures/discord-oss-routes.json` 849/849 at e9d908f3). This audit
follows the register's 12 blocked rows as authoritative.

## Table

| ID | Blocker | Exact missing resource | Local alternative tried | Why it cannot close | Minimal repro / next step when available | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| AUTH-02 | Register IP screening path (AbuseIPDB blacklist+check, IPData threat/asn, fail-open, 24h block) | Live provider fidelity only: real AbuseIPDB/IPData API keys + reachable real endpoints (`https://api.abuseipdb.com`, `https://eu-api.ipdata.co/`) with `externalRequests.thirdParty=true` | Loopback stub redirect built into production code: `ScreeningProviders` (`AccountProviders.cs:88-139`) accepts only https or loopback-http base overrides and rewrites the two provider hosts; `phase_ip_screening` (`accounts_apps_extra_contract.py:760-851`, env wiring :897-901) exercises non-blocked threat pass, provider-error fail-open, score 74 pass / 75 block, 24h remembered block with no second lookup. Recorded PASS "IP screening 9" in `verify-accounts.md:138,174,195` | The stub proves the native code path (request shape, auth header/query key, threshold, fail-open, 24h cache). It cannot prove fidelity to real provider responses (real schema drift, rate limits, real IP verdicts). Register evidence "no key; thirdParty off" is stale for the code path, not for live fidelity | With real keys: set `register_enableAbuseIpDb`/`register_enableIpData=true`, `security_abuseIpDbApiKey`/`security_ipdataApiKey`, `Spacebar__externalRequests__thirdParty=true`, remove `Spacebar__Security__*BaseUrl` overrides, register from a known-bad IP and a known-clean IP, assert block/pass | **Confirmed locally 2026-12-11 (code path)** — re-run PASS: 9 IP screening checks (see follow-up section); parent may reclassify AUTH-02 closed-for-path and split live-provider fidelity as blocked |
| AUTH-18 | Real IPData country lookup | Real IPData service + API key reachable for a **non-loopback** source IP | Billing country lookup against loopback stub: 502 on provider 500, then `{"country_code":"CA"}` projected and cached with no second call, `api-key` asserted (`accounts_apps_extra_contract.py:783-804`); location-metadata loopback `"US"` default with zero provider calls (:806-814, `AccountProviders.cs:53`) | The stub proves parsing/cache/502 behaviour of `CountryLookup` (`UserClientEndpoints.cs:52-90`). Genuinely external remainder: (a) `LocationMetadata` non-loopback branch (`AccountProviders.cs:62`) short-circuits on loopback and is not exercised by any loopback client; (b) real-service fidelity (real IP -> real `country_code`) cannot be shown by a stub | Expose the instance on a non-loopback address (or via a non-loopback peer) with a real `security_ipdataApiKey` and no base-URL override; `GET /auth/location-metadata` and `GET /users/@me/billing/country-code` from a known-country exit IP; assert the real code and 12h/720m caching | **Partially locally closable** (billing lookup path already stub-passed); real-service claim remains blocked |
| AUTH-08 | Real email/SMS delivery | Live provider delivery: SMTP relay account/credentials (or Mailgun/Mailjet/SendGrid API keys + verified sending domain) and, for SMS, `Spacebar:Sms:WebhookUrl` replaced by a real carrier gateway; a real inbox/handset to receive | Local stubs with recorded PASS: SMTP templates asserted against a local SMTP stub (Round 4 #9, `verify-auth.md:200`); `FakeSmtp` + loopback Mailgun/Mailjet/SendGrid HTTP stubs + SMS webhook stub in `accounts_apps_extra_contract.py` (header :12-22, phases :910-914) — recorded email 11 / phone 11 / Mailgun 4 / Mailjet 4 / SendGrid 4 (`verify-accounts.md:138`). Production transports are real: SMTP STARTTLS/implicit-TLS/loopback-plain (`AccountMailer.cs:54-75`, `MailTransports.cs`), HTTP provider APIs with overridable endpoints | Stubs prove templates, provider request shapes, auth, and failure mapping (503). They cannot prove live acceptance: provider auth/TLS/SPF/DKIM/domain verification, inbox placement, carrier delivery to a real handset. AUTH-08 is worded "real delivery", so a stub pass does not close it as worded | Configure one provider with real credentials and a verified sender domain, trigger a mail flow (forgot-password / verify), and confirm receipt; for SMS, point at a real gateway and confirm handset receipt. Record provider, domain auth state, and message outcome | **Blocked (live delivery)**; code path already locally verified — register evidence is accurate for the live claim |
| ACC-05 | Live SMTP/SMS delivery with real provider credentials | Same external resources as AUTH-08 (provider accounts/credentials, verified domain, real SMS gateway + handset) | Same stubs as AUTH-08 (FakeSmtp, three HTTP provider stubs, SMS webhook stub capturing `{phone, code}`, `AuthHardening.cs:288-310`); dev-mode SMS echo (`Spacebar:Sms:DevMode`) also exists for tests | Identical to AUTH-08: residual is live provider/carrier behaviour, not native request construction. Register evidence "dev-mode transport only" understates the tree (stub phases exist and have recorded passes) — evidence column is stale, status is not | Same as AUTH-08, plus one end-to-end phone-verification round trip delivered by the real gateway to a real number | **Blocked (live delivery)**; suggest parent refresh ACC-05 evidence text (stubs exist), keep blocked |
| AUTH-07 | Physical authenticator interoperability | Physical FIDO2/CTAP2 authenticator hardware (USB security key; ideally also platform authenticator / BLE / NFC) usable from a browser on the instance origin, plus the browser/OS to drive it | Chromium virtual CTAP2 authenticator (`WebAuthn/check_webauthn.py:88-89`: `protocol=ctap2, transport=usb, hasResidentKey, hasUserVerification, isUserVerified`) with a recorded real-ceremony pass (registration, password-MFA login, counter/replay/origin checks, :275); software ES256 authenticator (CBOR `none` attestation + signed assertion) asserted in `auth_remainder_contract.py` (Round 4 #8, `verify-auth.md:199`) | Virtual/software authenticators prove server-side verification logic. They cannot prove physical interop: real attestation formats (packed/fido-u2f/android-key vs `none`), transport quirks, discoverable-credential storage limits, UV/PIN entry, signature-counter behaviour of real firmware, platform authenticators (Windows Hello/TPM). Item is explicitly "physical", so emulator passes do not close it as worded | Plug in a physical key, run the `check_webauthn.py` ceremonies against a real device authenticator (register + MFA login + conditional login), record make/model/firmware, attestation format received, and transport | **Blocked (hardware)** |
| AUTH-14 | Successful conditional/passwordless WebAuthn assertion with a real authenticator | Real authenticator holding a discoverable credential with user verification (same hardware class as AUTH-07) | Negative path only in contracts: start issues real single-use ticket + `userVerification:"required"` (`auth_extras_contract.py:214-227`, `auth_remainder_contract.py:646-658`); garbage assertion rejected 60008 and ticket spent. Adjacent successes exist: normal WebAuthn MFA login success via virtual authenticator (`check_webauthn.py:212-214`) and via software ES256 authenticator (Round 4 #8).conditional finish success path is implemented (`AuthHardening.cs:167-220`: UV flag required, `security_keys` lookup by credential id, assertion verify, deleted 20011 / disabled 20013) | As worded ("with a real authenticator") it needs the hardware; additionally no contract yet drives a *successful* conditional finish even with a virtual/software authenticator (virtual profile already sets residentKey+UV, so the protocol half is locally drivable). A local success run would close the protocol half, not the real-hardware claim | Local first: extend the virtual-authenticator harness to conditional start -> discoverable-credential assertion -> finish, assert token issued and ticket single-use. Then repeat with a physical key (UV via PIN/biometric) to close as worded | **Protocol half confirmed locally 2026-12-11; physical half blocked** — extended `check_webauthn.py` run exit 0: successful conditional + passwordless finish with the Chromium virtual authenticator (see follow-up section). AUTH-14 as worded ("with a real authenticator") stays blocked; AUTH-07 unchanged |
| SPEC-18 | Partner external identity-provider introspection (OIDC / Epic / Steam / Unity / Apple / PSN) | Per-provider validation endpoints and credentials: OIDC issuer discovery/JWKS + client registration, Steam Web API key + session-ticket validation, Epic Online Services, Unity Services, Apple JWKS, PlayStation Network — each needs its endpoint reachable plus a real token issued by that provider to validate | Refusal path asserted: `partner_sdk_contract.py:165-180` (OIDC token -> 401 `40001` "cannot be verified by this instance"); Discord-bot-issued token path passes locally (`PartnerSdkEndpoints.cs:200-214`, contract :145-167). No introspection/JWKS client exists in tree: `ValidateExternalAuth` refuses every non- `DISCORD_BOT_ISSUED_ACCESS_TOKEN` type unconditionally (`PartnerSdkEndpoints.cs:200-202`, header comment :6-9) | No local stub can close this: there is no caller to stub against. Closing it requires implementing per-provider token validation (new code, out of scope for this audit) *and* real provider endpoints/credentials/tokens. A public test IdP does not help — the code calls no issuer, and Steam/Epic/Unity/Apple/PSN tokens/recognition need registered apps. Trusting tokens blindly via a stub would fake production auth | Implement one provider at a time (start OIDC): add issuer/JWKS discovery + signature/introspection verification behind the existing auth-type switch, configure a real issuer + client, submit a real issued ID/access token to `POST /partner-sdk/token`, assert provisional account + partner token issued; repeat per provider | **Blocked (endpoints + unimplemented client)**; do not reclassify on stub evidence |
| VOI-04 | Real Discord client interop for voice WebSocket opcodes | Official Discord client (desktop/web) able to join voice on this instance — i.e. a client build/configurable gateway+media endpoints pointed at the native server, plus a Discord account/session to join with | Python contract client implementing the ported opcode surface (`voice_contract.py` header :1-44 — explicitly a stand-in: its frame cryptor is "not a libdave MLS exporter, so a real client cannot decrypt it", :24-26); aiortc peers and real libdave clients cover adjacent media paths (VOI-01 closed, `dave_libdave_contract.py` PASS: 11) | Contract/aiortc/libdave clients prove the server implements the documented opcodes. They are not the Discord client: its exact IDENTIFY/SELECT_PROTOCOL/DAVE negotiation, crypto, and close-code handling are what is unverified. Host probe: no Discord client installed. Even installed, the official client targets discord.com endpoints; aiming it at a self-hosted instance requires a modified client, which would no longer be production behaviour | Install an official Discord client build that can be pointed at the instance (or use a Discord-provided test harness if one exists), join a voice channel, and record opcode trace (HELLO/IDENTIFY/READY/SELECT_PROTOCOL/SESSION_DESCRIPTION, heartbeat, DAVE if negotiated) against the native endpoint | **Blocked (no Discord client on host)** |
| INST-04 | ClientCompatibility store/partner/hub-waitlist fixtures vs fresh captures | Running built discord-oss `e9d908f3` instance (same prerequisite as INST-07) with an authenticated session token to capture store listing responses | Embedded fixture served by `ClientCompatibility.cs:38-47` (`Resources/Assets/store.json` keys `skuListing`, `applicationListing`, `applicationPlans`, `skuPlans` — all present); `/partners/{id}/requirements` and `/hub-waitlist/signup` are computed routes already covered by HTTP checks (`ClientCompatibility.cs:14-33`, `verify-instance.md:242-243`) | The computed half is already locally covered. The store-listing half is source-derived fixture data: freshness vs a live upstream (fields added/renamed by the client team, plan nesting) cannot be shown without capturing from a running upstream. Hand-editing the fixture from source is exactly the derivation INST-07 already flags as not-a-capture | Once INST-07's upstream runs: `curl -H "Authorization: <token>"` the four store URLs in `verify-instance.md:236-239`, merge under the existing `store.json` keys, diff against the embedded fixture | **Blocked (needs running upstream + token)**; partner/hub half already covered locally |
| INST-07 | True `reference_responses.py` capture at `e9d908f3` | (1) Built upstream checkout: git HEAD exactly `e9d908f3d373fe4b18621e6862300739814c600c` **and** `dist/api/Server.js` present (`reference_responses.py:33-36` raises otherwise); (2) PostgreSQL toolchain `initdb` + `pg_ctl` on PATH (invoked :93-94,133). The script spins a throwaway PG cluster itself (`DATABASE=postgres://fixture@127.0.0.1:<port>/postgres`, env scrubbed :86-90) | Source-derived fixture: `fixtures/upstream-http.json` refreshed by hand from e9d908f3 source (`verify-instance.md:77-97`), `REVISION` pin updated to e9d908f3 (`reference_responses.py:17`); `fixtures/discord-oss-routes.json` (849 routes, revision e9d908f3) exists for INST-08 while `upstream-routes.json` remains the fb69198 mounted capture (359) | A source-derived fixture is not a capture: only a live upstream proves actual status codes/bodies (defaults from config/DB, random fields like `/api/experiments` fingerprints, `/.well-known/*` bodies). Host probes: `initdb`/`pg_ctl`/`psql` NOT FOUND; Temp checkouts at e9d908f3 are source-only slices without `dist/`/`node_modules/`/root `package.json`. Node/npm exist, so building upstream is possible *in principle* with a full checkout + `npm install` + `npm run build:src`, but PostgreSQL is still absent — that is deployment work outside this tree, not a local alternative | On a host with full e9d908f3 checkout + PostgreSQL: `npm install && npm run build:src` in the checkout, put `initdb`/`pg_ctl` on PATH, then `python Test/Spacebar.Server/reference_responses.py <built-checkout> Test/Spacebar.Server/fixtures/upstream-http.json` (and `--routes-only` for `upstream-routes.json`); diff and commit fixture changes only | **Blocked (built upstream + PostgreSQL)**; do not relabel the source-derived fixture as captured |
| SFU-S03 | Pion SFU Tier 2 media (deployment) | Production deployment of the **unmodified** pinned Go listener: a Linux/macOS host (upstream-supported platform) running pinned `pion-sfu` (f5ec90bd) over its real Unix-socket IPC + non-loopback UDP mux; for Windows, upstream Windows IPC that does not exist (`pion-sfu/ipc.go:getListener` returns "Windows Named Pipe not implemented yet", `Pion/README.md:112`) | Fixture-tier workaround already tried and passed for audio: `Verify.ps1` applies one documented test-only patch (Unix-socket listener via `PION_FIXTURE_SOCKET`, loopback mux bind, `SetIncludeLoopbackCandidate(true)`, `Verify.ps1:25-28,100-111`) to the genuine Go engine; Tier 2 audio passed 2026-12-10 — two aiortc peers, real ICE/DTLS/SRTP to the real Go SFU UDP socket, FFT-verified tones (`Pion/README.md:139`, basis for VOI-03 closed). Native `Spacebar.Sfu` separately passed aiortc interop/moderation/golive (`sfu-implementation-notes.md:444-452`) | The fixture proves the Go *engine logic*, not a deployable unmodified listener: the patched transport/binding is never shipped (`Pion/README.md:116,149-150`), and "a real Linux/macOS deployment" is explicitly listed unverified (:150). Remainder also includes video through the Go SFU (Tier 2 covers audio only, :145-147). Register evidence "ICE/STUN unanswered in the Windows fixture" is superseded for audio by the 2026-12-10 Tier 2 pass under the loopback-candidate fix | On Linux/macOS: build pinned `pion-sfu` unmodified, run `Spacebar.API/Util/Pion/tests/Verify.ps1` Tier 1+2 without the fixture patch (or the equivalent `interop_audio.py` + a video tier), and point the native host's `PionIpcClient` at the real Unix socket in a full voice session | **Split confirmed 2026-12-11 from in-tree evidence (no Go re-run): fixture audio closed (Tier 2 passed 2026-12-10, `Pion/README.md:139`); deployment of the unmodified listener on Linux/macOS + Go-SFU video remain blocked** (`Pion/README.md:112,145-150`). Parent may reclassify the fixture half; keep deployment blocked |
| SFU-S04 | Real Discord client interop (native SFU media) | Official Discord client joining voice media through `Spacebar.Sfu` (same missing client as VOI-04, media-plane sibling) | aiortc synthetic harnesses only: `Spacebar.Sfu/tests/{interop,golive,moderation,simulcast_rtx}.py` — recorded interop 39 PASS (3 aiortc peers, 440/660/880 Hz, 320x240 VP8), golive 15, moderation 14, simulcast_rtx 100 (`sfu-implementation-notes.md:446-452`); real libdave clients verified DAVE forwarding through the native SFU (VOI-01/SFU-S02 closed) | aiortc/libdave peers prove standards-based WebRTC/DAVE media through the SFU. The Discord client's own media negotiation (codec/SSRC/RTX expectations, DAVE epoch exporter interop over a full session) is precisely the unverified remainder, and no Discord client exists on this host (VOI-04 probe). Substituting aiortc and calling it Discord interop would fake the claim | Same client prerequisite as VOI-04; join a guild/DM voice room hosted on `Spacebar.Sfu` (`Provider=native`) with the official client, publish/subscribe audio+video, and record decoded media + moderation/DAVE behaviour | **Blocked (no Discord client on host)** |

## Candidates for parent reclassification (evidence-backed, not claimed here)

1. **AUTH-02 — locally closable as a code path.** `ScreeningProviders`
   (`AccountProviders.cs:88-139`) + `phase_ip_screening`
   (`accounts_apps_extra_contract.py:760-851`) exist in-tree and have a
   recorded PASS ("IP screening 9", `verify-accounts.md:138`). Before
   reclassifying, re-run `accounts_apps_extra_contract.py` on a current build
   (this audit did not re-run it). Any reclassification should split out
   live-provider fidelity as a separate blocked note.
2. **AUTH-18 — split.** Billing country-lookup path is stub-passed (above);
   the non-loopback `LocationMetadata` branch and real-service fidelity
   remain external. Reclassify only as a split, not as fully closed.
3. **AUTH-14 — protocol half locally closable, not yet run.** Success code
   exists (`AuthHardening.cs:167-220`) and the virtual authenticator profile
   matches (`check_webauthn.py:88-89`); a conditional-finish *success*
   contract run with the virtual/software authenticator would close the
   protocol half. The register wording ("with a real authenticator") stays
   blocked until physical hardware is used.
4. **SFU-S03 — split.** Fixture audio Tier 2 passed 2026-12-10
   (`Pion/README.md:139`); register evidence text ("ICE/STUN unanswered in
   the Windows fixture") is superseded for that half. Deployment of the
   unmodified listener and Go-SFU video remain genuinely blocked.
5. **AUTH-08 / ACC-05 — evidence refresh only.** Stub coverage is broader
   than ACC-05's register evidence ("dev-mode transport only") states, but
   both items are worded as *live/real* delivery and must stay blocked.

Everything else (AUTH-07, SPEC-18, VOI-04, INST-04, INST-07, SFU-S04) has no
local alternative in-tree that closes it without faking production behaviour:
AUTH-07 needs physical hardware by definition; SPEC-18 has no introspection
client to stub; VOI-04/SFU-S04 need the official client; INST-04/INST-07 need
a built, running e9d908f3 with PostgreSQL.
## Confirmed locally / split — follow-up re-runs 2026-12-11

Method for both runs: isolated `git archive HEAD` (e76ddf6) extracted to
`%TEMP%\\opencode\\extblock-iso`, built with
`dotnet build Spacebar.sln --artifacts-path %TEMP%\\opencode\\extblock-artifacts`
(**0 errors**, 38 warnings), DLL at `extblock-artifacts\\bin\\Spacebar.API\\debug\\Spacebar.Server.dll`.
Disposable databases only. Nothing committed or pushed.

### AUTH-02 — code path locally closed (live fidelity still blocked)

Command: `python Test/Spacebar.Server/contracts/accounts_apps_extra_contract.py --dll <isolated DLL>`
against disposable LocalDB `ZircordCheck84ed95989074`. Exit 0. Output:

```
PASS: 11 email verification + email-settings HTTP checks (real SMTP-delivered code round trip)
PASS: 13 phone verification HTTP checks (seeded-hash verify path + optional-auth reachability)
PASS: 4 mailgun HTTP email checks (local stub, success + 4xx/5xx)
PASS: 4 mailjet HTTP email checks (local stub, success + 4xx/5xx)
PASS: 4 sendgrid HTTP email checks (local stub, success + 4xx/5xx)
PASS: 7 notification-settings + notification-center HTTP checks (real persisted flags + real keyset pagination)
PASS: 12 GDPR data-package HTTP checks (real pending->completed lifecycle + real downloaded zip contents)
PASS: 36 applications/developers extra-surface HTTP checks (...)
PASS: 9 IP screening checks (IPData country lookup + 502, location-metadata US default, IPData/AbuseIPDB gates, fail-open, 24h block)
```

The 9-check IP-screening phase (`phase_ip_screening`, lines 760-851) asserts, against the
loopback stubs via `ScreeningProviders`: billing country lookup answers 502 on provider 500,
then `{"country_code":"CA"}` projected and cached with no second provider call (api-key asserted);
`/auth/location-metadata` loopback `US` default with zero provider calls; IPData threat type
outside the blocked list passes registration; AbuseIPDB provider error fails open (registration
succeeds); score 74 (< 75 threshold) passes; score 75 blocks with 400 "Your IP is blocked from
registration"; the block is remembered 24h with no second lookup.

Conclusion: **AUTH-02's native code path (threshold, fail-open, 24h block, country-lookup
projection/cache) is locally closed.** Only live-provider fidelity remains blocked (no real
AbuseIPDB/IPData keys or endpoints were contacted; `Spacebar__Security__*BaseUrl` pointed at
loopback stubs, `externalRequests.thirdParty=true` in the disposable host). The same phase
re-confirms the billing-country-lookup half of AUTH-18; AUTH-18's non-loopback/real-service
half is unchanged. No register edit made here — parent may reclassify AUTH-02
closed-for-path and split the live-fidelity note.

### AUTH-14 — protocol half locally closed (physical-authenticator half still blocked)

Harness extension (working-tree change, uncommitted; `git diff` +41/-6 in
`Spacebar.API/Controllers/API/Accounts/WebAuthn/check_webauthn.py`, no server code changed):

- `Browser.credential(..., mediation=None, resident=False)`: new optional mediation parameter
  and base64url->base64 normalization before `atob` (conditional/passwordless start options
  carry raw base64url fields).
- Alice's key is now created with client-side `residentKey: 'required'` (a usernameless
  `get()` can only find discoverable credentials; the server-issued creation options do not
  request a resident credential — verified empirically: without it, usernameless `get()`
  fails `NotAllowedError`).
- New block after the first password-MFA login success: for both
  `POST /auth/conditional/start` and `POST /auth/passwordless/start`, assert
  `userVerification == "required"` and the `mediation` envelope field, obtain an assertion
  from the Chromium virtual authenticator (CTAP2, resident key, UV, `check_webauthn.py:88-89`
  profile), `POST /auth/conditional/finish` expecting 200 + token, assert
  `GET /auth/whoami` resolves to Alice, then replay the same ticket+assertion expecting 400.
- Disposable harness server env now sets `Spacebar__Limits__Rate__Enabled=false` (rate limiting
  is covered by its own contracts; without this the replay assert is answered 429 before the
  handler — observed on the first extended run).

Run: `python check_webauthn.py <isolated DLL>` (Edge x86 virtual authenticator, disposable
`SpacebarWebAuthnCheck_*` database on `(localdb)\\MSSQLLocalDB`). **Exit 0.** Final line:

```
Passed real CTAP2 registration, password-MFA, conditional/passwordless success + replay, imported PEM, origin, ownership, counter, replay, expiry, ban and revocation checks.
```

Proven: both conditional and passwordless starts issue real options; a discoverable-credential
assertion with UV succeeds at finish and issues a session token for the right account; the
ticket is single-use (replay refused 400). All pre-existing harness checks still pass.

Recorded caveats (exact blockers for the remaining halves):

- **Conditional-mediation UI not proven:** `navigator.credentials.get({mediation: 'conditional'})`
  in headless Edge with the virtual authenticator fails `NotAllowedError` (no autofill UI).
  The harness falls back to a plain `get()` on the same start ticket — the assertion ceremony,
  UV requirement, discoverable-credential resolution, and finish endpoint are shared, and the
  `mediation: "conditional"` start options are still asserted. A headed/browser-autofill run
  would be needed to prove the mediation UI itself.
- **Resident key is client-requested**, not server-requested: server creation options
  (`WebAuthnEndpoints.cs:187-190` via Identity defaults) do not set `residentKey`, so a
  client that does not request a discoverable credential cannot do usernameless login against
  this registration flow. Whether upstream-parity clients are expected to request it is a
  product question for the parent; no server change was made in this audit.
- **Physical authenticator still blocked:** AUTH-07 unchanged, and AUTH-14 as worded
  ("with a real authenticator") stays blocked. This closes only the protocol half.

### SFU-S03 — split re-verified from in-tree evidence (no Go run)

No Go build was run (`go` not on PATH; `Verify.ps1` would download pinned go1.27.5 and clone
pinned `pion-webrtc`, per instructions not attempted). In-tree evidence re-checked 2026-12-11:

- `Spacebar.API/Util/Pion/README.md:139` — Tier 2 passed on 2026-12-10: two aiortc peers completed
  real ICE/DTLS/SRTP against the genuine Go SFU and decoded each other's tones (fixture-only
  Windows socket + loopback candidate). Register VOI-03 is closed on this evidence.
- `Pion/README.md:145-147` — video through the SFU, native UDP transport with a real client, and
  real Discord/libdave clients remain unverified.
- `Pion/README.md:112,149-150` — the unmodified pinned listener returns "Windows Named Pipe not
  implemented yet" on Windows; every engine run uses the test-only fixture patch and loopback mux;
  a real Linux/macOS deployment has not been exercised.

Split: **fixture Tier 2 audio — closed (in-tree evidence). Unmodified Linux/macOS listener
deployment + Go-SFU video — remain blocked.** SFU-S03's register evidence text
("ICE/STUN unanswered in the Windows fixture; no Windows IPC") is superseded for the fixture-audio
half and still accurate for deployment. Parent may reclassify SFU-S03 as split
(closed-for-fixture / blocked-for-deployment); no register edit made here.

### Register guidance after these runs

- **AUTH-02:** eligible for closed-for-path (split live-provider fidelity as blocked).
- **AUTH-14:** eligible for split — protocol half closed locally (with the mediation-UI and
  client-requested-resident caveats above); real-authenticator half stays blocked. AUTH-07 stays blocked.
- **SFU-S03:** eligible for split — fixture audio closed; unmodified-listener deployment and
  Go-SFU video stay blocked.
- **Still blocked, unchanged:** AUTH-07, AUTH-08, AUTH-18 (real-service half), ACC-05, SPEC-18,
  VOI-04, INST-04, INST-07, SFU-S04. (AUTH-18 billing-lookup half re-confirmed within the
  AUTH-02 run's 9 checks; its real-service claim is unchanged.)

