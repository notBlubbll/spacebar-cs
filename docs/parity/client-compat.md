# Client compatibility — patched Phoenix and Gravecord desktop (Windows, local instance)

Canonical repo: `spacebar-cs-snapshot`. Live stack under test:
`local-instance` at `Rust\PhoenixWASM-local\local-instance` — TLS terminator
`127.0.0.1:443` (`tls-terminator.mjs`, local CA in the Root store) → route-probe
proxy `127.0.0.1:3000` (`logs\route-probe.log`) → Spacebar backend `127.0.0.1:3002`
(`start-server-3002.ps1`, `server-bin`). Hosts entries point `discord.com`,
`gateway.discord.gg`, `remote-auth-gateway.discord.gg`, `status.discord.com`,
`cdn.discordapp.com` and `media.discordcdn.com` (last two added in this pass) at
`127.0.0.1`; the server cert SANs already cover `*.discord.com`,
`*.discord.gg`, `*.discordapp.com` and `*.discordcdn.com`.

All four issues below were reproduced from `logs\route-probe.log` and the Phoenix
client log (`%LOCALAPPDATA%\ZircordPhoenix\logs\discord-desktop.log`), patched
server-side, built to `%TEMP%\opencode\client-compat-build` (0 errors), deployed
by robocopy into `server-bin`, and re-verified live on port 3002.

---

## 1. Gateway closed 45 s after connect ("Session timed out") → stable session

### Before

Every Phoenix gateway connection died exactly ~45 s after the WebSocket upgrade,
with close reason `Session timed out` (server `GatewayError 4009`), followed by a
client `Reconnecting { reason: SessionTimeout }` and then `AuthFailed` /
`Disconnected` — the login bounce:

| Upgrade (route-probe) | Close |
|---|---|
| 08:51:08.787Z | 08:51:53.820Z |
| 08:55:07.171Z | 08:55:52.187Z |
| 09:07:20.405Z | 09:08:05.527Z |
| 09:08:11.436Z | 09:08:56.445Z |
| 09:09:00.085Z | 09:09:45.095Z |

Client log matches, e.g. `09:08:05.560Z Reconnecting { reason: SessionTimeout }`,
then `09:08:07.653Z AuthFailed` → login screen.

Root cause is three layers deep:

1. **Server:** `GatewayConnection.lastHeartbeat` started at 0 and was only
   refreshed by decoded op 1/40 frames, so the post-identify deadline was
   effectively *connect + 45 s*, regardless of Identify time.
2. **Transport:** ASP.NET Core's built-in WebSocket answers WS ping frames
   internally and never surfaces them to `ReceiveAsync`, so ping traffic cannot
   refresh any application timer.
3. **Client:** libdiscord's gateway heartbeat is a WebSocket **ping** every
   `heartbeat_interval` (30 s as advertised in our HELLO). The Sunbird relay in
   the then-running `phoenix.dll` answered those pings locally and never
   forwarded an op 1. The proxy log shows the evidence: a masked empty ping
   (6 B on the wire) at upgrade+30 s in every doomed session —
   09:07:51.398Z, 09:08:42.023Z, 09:09:30.734Z — and no decoded heartbeat frame
   before the 45 s close.

### Fix (`Spacebar.API/Gateway/GatewayEndpoints.cs`, new `Gateway/RawWebSocket.cs`)

- New raw RFC 6455 transport over the HTTP/1.1 upgrade stream
  (`IHttpUpgradeFeature`): handles ping (answers pong), pong, close and
  fragmentation itself, and stamps **every inbound frame**. The gateway loop
  receives a `wireActivity` probe (`RawWebSocket.LastFrameElapsed`).
- Liveness is now `max(last decoded frame, last wire frame)`: `lastHeartbeat`
  is set on Identify and Resume completion and on **any** decoded inbound frame
  (not just op 1/40), and wire-level ping/pong/data frames count via the probe.
- Grace: 90 s pre-identify from connect, 90 s post-identify from last activity
  (upstream discord-oss uses 30 s / 45 s — deviation noted under Limits).
  Op 1/40 still gets the `{op:11,d:{}}` ACK exactly as before.
- Handshake detail: Kestrel's `UpgradeAsync()` writes the 101 status line and
  accumulated response headers itself, so `Upgrade: websocket` and
  `Sec-WebSocket-Accept` are set as response headers *before* upgrading and
  nothing is written to the stream afterwards. No extensions are negotiated
  (no permessage-deflate), matching the previous `AcceptWebSocketAsync()`
  handshake; Discord-level zlib/zstd-stream and ETF are above this layer and
  unaffected (covered by `gateway_behavior`).

### HTTP/2 fallback

The raw transport only applies to HTTP/1.1 upgrades. HTTP/2 (`CONNECT`)
gateways keep the built-in transport: decoded-frame activity still counts, but
control frames remain invisible there, so a ping-only HTTP/2 client would still
be closed at the 90 s grace. The local Phoenix and Gravecord paths are
HTTP/1.1 (direct `ws://127.0.0.1:3000/gateway`, or via the TLS terminator,
which forces HTTP/1.1), so both take the raw path.

### After

Phoenix relaunched against the new build (2026-12-11 09:47:20Z):

- `READY` 09:47:33.312Z; first `{"op":11,"d":{}}` ACK captured at 09:47:33.329Z.
- That connection stayed up until 09:56:51Z (**9m18s**, no `SessionTimeout`),
  then one `Other`/`ConnectionLost` reconnect that recovered via
  resume/re-identify to `Connected` at 09:57:14Z — no `AuthFailed`, no login bounce.
- Relaunched again 09:58:47Z (pid 13968, window title `Friends - Zircord`); that
  connection then held from 09:58:55Z to a 10:42:10Z reconnect (**~43 min**).
  Full route-probe slice since the 09:47:20Z relaunch (to 10:53Z, 24 WS
  upgrades): **0 `Session timed out`** and no `AuthFailed` in the client log;
  the later `Other`/`ConnectionLost` reconnects (10:42Z, 10:46Z, 10:49Z) all
  recovered to `Connected` (last at 10:49:42Z), and op 11 ACKs continue to be
  returned for decoded heartbeats.

## 2. Startup bursts → 429 on `/users/@me` → login/account-chooser bounce

### Before

53 HTTP 429s in the route-probe log up to the restart, concentrated in exactly
the startup-burst routes: `/users/@me` (6), `/users/@me/billing/subscriptions`
(4), `/users/@me/library` (4), `/users/@me/collectibles-marketing` (4),
`/users/@me/badges` (4), and 2–3 each of `settings-proto/2`, `survey`,
`entitlements`, `applications/{id}/entitlements`, `saved-messages`,
`affinities/guilds`, `auth/sessions` (2). All of these classify to the `User`
rate scope (`OperationRoutes.Classify`); the pre-fix GET budget was 10/10 s,
already raised to 60/10 s in the working tree before this pass.

Sizing from the same log: peak **59 User-scope GETs in any rolling 10 s**,
65 requests of any kind in 5 s (well under the 250/5 s Global and 500/5 s IP
buckets), 1 profile GET per 60 s. At 60/10 s the client survives single bursts
but reconnect storms (issue 1) re-burst inside the same window and clip again.

### Fix (`Spacebar.API/Util/Operations/RatePolicy.cs`)

- `User` GET budget **60 → 120 per 10 s** (modify budget stays 10/10 s).
  `UserProfile` keeps the already-applied 60/60 s GET budget.
- `DomainConnection` (`/users/@me/connections`) gains a GET budget of 60/60 s
  (modify stays 10/60 s); it had none and fell back to the modify count.
- Untouched, per `rate_limit_contract`: message-send (Channel modify 10/5 s),
  login 5/60 s, register 2/12 h.

### After

No GET-burst 429s on the named startup routes since the 09:47:20Z relaunch.
The full slice to 10:53Z contains exactly one 429: a POST
/users/@me/billing/user-offer at 10:39:20Z (client discord/1.0.9267) --
that spends the User *modify* budget (10/10 s), not the GET budget, and did
not bounce the session.

## 3. `GET /avatars/{unknown_user}/{hash}.webp` 404 for stale cached accounts

### Before

`GET /avatars/1477315326696886415/93141706900c3636dfceb96d393339bd.webp?size=80`
returned 404 three times (08:59:13Z, 09:01:52Z, 09:05:31Z). User
`1477315326696886415` is a stale cached account from another instance — it has
no row in this instance's `users` table and no files in the avatar store, so
the account chooser rendered a broken image.

### Fix (`Spacebar.API/Controllers/API/Media/MediaEndpoints.cs`)

`Avatar()` now falls back to the bundled default avatar
(index `((user_id >> 22) % 6)`, as elsewhere for embed avatars) **only when the
id is unknown to both** the `users` table **and** the avatar store. A known
user — or a store-only id that has uploaded art — with a missing/wrong hash
keeps upstream's 404. Wumpus (`47835198259242069`) behaviour is unchanged.
The `cdn_contract` premise "a non-wumpus missing avatar is 404" was updated to
the unknown-user case, with a new known-hash 404 check added beside it.

### After (live probes via `127.0.0.1:3000`)

- `200` PNG — the exact stale-account URL above (`?size=80`, bytes ignored by
  the fallback path, like wumpus).
- `404` — known user `1580869302267936768` with hash `deadbeef.png`.
- `200` PNG — wumpus and `/embed/avatars/0.png` (unchanged).
- 0 avatar 404s in the route-probe slice since relaunch.

## 4. `status.discord.com` paths 404 → served locally

### Before

With hosts redirecting `status.discord.com` to the TLS terminator, requests are
rewritten `/api/v2/* → /api/*` and proxied to the backend. Only
`/api/scheduled-maintenances/*.json` and `/api/incidents/unresolved.json`
existed on the server; the other Statuspage paths the client/logs probe
(`/api/v2/summary.json`, `incidents.json`, `components.json`, `status.json`)
landed on `/api/summary.json` etc. and 404'd.

### Fix (`Spacebar.API/Controllers/API/StubCosmetics.cs`)

Added Statuspage-shaped aliases on the existing `Status()` projection:
`/api/summary.json` (page + components + incidents + scheduled maintenances +
status indicator), `/api/incidents.json` (all open), `/api/components.json`,
`/api/status.json`. Existing feeds' shapes are unchanged.

### After (end-to-end: `https://status.discord.com` → terminator → backend)

All `200`: `/api/v2/summary.json`, `/api/v2/incidents.json`,
`/api/v2/components.json`, `/api/v2/status.json`,
`/api/v2/scheduled-maintenances/upcoming.json`,
`/api/v2/scheduled-maintenances/active.json`, `/api/v2/incidents/unresolved.json`.
(Probe note: `curl.exe` needs `--ssl-no-revoke` in this environment —
schannel `CRYPT_E_NO_REVOCATION_CHECK` on the local CA; probe-side only.
The terminator rewrite, backend routes and Root-store CA are otherwise as set up.)

## Verification

Build: `dotnet build Spacebar.API -o %TEMP%\opencode\client-compat-build` —
**0 errors** (warnings pre-existing). Deployed by robocopy into `server-bin`,
3002 restarted via `local-instance\start-server-3002.ps1`, Phoenix relaunched.

Contracts against the compat-build DLL (each on a disposable LocalDB), all green:

| Contract | Result |
|---|---|
| `gateway_behavior` | 101 checks |
| `gateway_delivery` | 9 checks |
| `gateway_resume` | 30 checks |
| `rate_limit` | 11 checks |
| `cdn` | 205 checks |
| `ip_identity` | 116 checks |

## Limits and known deviations

- **Heartbeat is still client-driven.** The HELLO still advertises
  `heartbeat_interval: 30000` unchanged; the server only *measures* inbound
  activity (decoded frames and, on the raw HTTP/1.1 path, wire ping/pong/data).
  A client that sends nothing at all for 90 s post-identify (or never identifies
  within 90 s of connect) is still closed 4009. The 90 s/90 s grace replaces
  upstream's 30 s/45 s — deliberately more forgiving, still bounded.
- **HTTP/2 gateways** keep the built-in transport and cannot see ping/pong
  (see HTTP/2 fallback above).
- **No real Discord API/gateway traffic** in the observed local run: the
  discord.com/discordapp.com hostnames above terminate at the local TLS
  terminator (hosts file + Root-store CA), and no non-local 443 connections
  from the client process were observed. The one remaining outbound path is
  **server-initiated upstream asset fetches** (`CdnAssetRoutes` standard
  stickers / badge art not stored locally) — asset CDN only, never
  API or gateway traffic, and not client-driven.
- **Gravecord** was not launched in this pass (its exe was still linking; the
  generated endpoint pin was verified instead:
  `http://127.0.0.1:3000/api/v9`, `ws://127.0.0.1:3000/gateway`,
  CDN/media `127.0.0.1:3000`). Its launch test is left to the operator; the
  `SPACEBAR_*` values are baked in at build time by its `dc-proto` build
  script, so a runtime-only env change would not retarget it.
- Files changed: `Spacebar.API/Gateway/GatewayEndpoints.cs`,
  `Spacebar.API/Gateway/RawWebSocket.cs` (new),
  `Spacebar.API/Util/Operations/RatePolicy.cs`,
  `Spacebar.API/Controllers/API/Media/MediaEndpoints.cs`,
  `Spacebar.API/Controllers/API/StubCosmetics.cs`,
  `Test/Spacebar.Server/contracts/cdn_contract.py`, this file.
  Not committed, per instructions.