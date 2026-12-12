# Desktop client routes — live probe record

Date: 2026-12-11. Probe span in snapshot: 2026-12-11T08:06Z–09:18Z. Server http://127.0.0.1:3002
(Spacebar.Server.dll from local-instance/server-bin) behind the logging reverse proxy
(127.0.0.1:3000, logs/route-probe.log) and the TLS terminator (127.0.0.1:443,
logs/tls-terminator.out.log). Client evidence: %LOCALAPPDATA%/ZircordPhoenix/logs/discord-desktop.log
and the Phoenix debug shell on http://127.0.0.1:4242 (header X-Sunbird-Token; /http, /logs, /health).

Snapshot copies taken before changes: %TEMP%/opencode/client-routes-snapshot/
route-probe-20261211-101517.log and route-probe-prerestart-20261211-102506.log.

In-scope desktop-client user agents:
- Phoenix (running): Mozilla/5.0 (Windows NT 10.0; Win64; x64) ... discord/1.0.9271 Chrome/152.0.7977.169 Electron/44.11.5
- Gravecord (build in progress at snapshot): discord/1.0.9267 Chrome/152.0.7977.169 Electron/44.10.0
  (pinned in dc-proto pin.rs USER_AGENT). Its cargo build (cargo build --release -p gravecord,
  started ~10:01 local) was still running; no Gravecord hits appear in the probe snapshot.

Other user agents in the probe (PowerShell, Python-urllib, Chrome/151.0.0.0 browser test) are
recorded separately below and are not desktop-client routes.

## Recorded 404/405/500/501 hits (snapshot)

No 405, 500 or 501 from any client user agent in the snapshot. Phoenix user agent: 68 hits,
all HTTP 404 and all CDN/media paths — no /api/v9 404s (the /api surface the desktop client
hits is served; observed /api non-2xx are 400/429 only, outside this record's mandated set).

| # | Client UA | Method + path | Status | Hits / distinct paths | First – last (UTC) | What the client does with it | Disposition |
|---|---|---|---|---|---|---|---|
| 1 | discord/1.0.9271 | GET /assets/content/<hash>.png | 404 | 19 / 14 | 2026-12-11T09:08:14Z – 09:08:48Z | Image fails silently (no client-log entry); UI continues | Implemented: /assets/content/{file} alias route (below) |
| 2 | discord/1.0.9271 | GET /assets/content/<hash>.svg | 404 | 16 / 13 | 09:08:14Z – 09:08:44Z | Image fails silently; UI continues | Implemented: same alias route |
| 3 | discord/1.0.9271 | GET /assets/content/<hash>.webp | 404 | 6 / 3 | 09:08:14Z – 09:08:44Z | Image fails silently; UI continues | Implemented: same alias route |
| 4 | discord/1.0.9271 (probe line has empty UA; debug-shell /logs + client log attribute it to Phoenix) | GET /assets/content/fac02dd925a746a61291e1f604a8affff663e9d8a22cd9b21749991ff745f1f2.riv | 404 | 1 / 1 | 09:08:43Z | Client log WARN mana_gpui::components::rive::files: rive: loading failed, HTTP 404; client continues without the animation | Implemented: same alias route |
| 5 | discord/1.0.9271 | GET /media/v1/collectibles-shop/<sku>/static | 404 | 24 / 24 | 09:08:43Z – 09:08:57Z | Shop art fails silently; shop UI continues | Implemented: upstream fallback on the two-segment route (below) |
| 6 | discord/1.0.9271 | GET /avatars/1477315326696886415/93141706900c3636dfceb96d393339bd.webp?size=80 | 404 | 3 / 1 | 08:59:13Z – 09:05:31Z | Falls back to a default avatar (embed/avatars requests in the same log return 200) | tolerated: route exists; user id is not in this instance DB (verified: dbo.users has 3 rows, id absent) and discord-oss avatars.ts also 404s unknown users without a stored file (only the wumpus fallback is served) |

Representative paths: /assets/content/b39a5f2755e6da320fce10c8a4a10bdebef9926b671256b1681976198c5656d4.png,
/assets/content/2cc5d80403549735a2556ca7fd31d7b773826f7e46cd2a301aadb2330059d323.svg,
/assets/content/202c441e48d2930f99f9519c9699fb047af18c4d0ec0cb490480a9a6f9d326ec.webp,
/media/v1/collectibles-shop/1564417461074272356/static (and 23 sibling skus).

Root cause for rows 1–5: the routes existed only in instance-canonical form.
/content-assets/{file} was mapped but clients address the canonical Discord CDN path
/assets/content/{file} (the upstream fetch URL in CdnAssetRoutes.cs:41 proves that shape),
and /media/v1/collectibles-shop/{id}/{static,animated} served only local storage while its
sibling wildcard (/{**path}) already fell back to the upstream CDN object.

### Other user agents (not desktop clients; recorded for completeness)

| UA | Method + path | Status | Hits | First – last (UTC) | Disposition |
|---|---|---|---|---|---|
| Chrome/151.0.0.0 (browser web test, from 09:14Z) | GET /media/v1/collectibles-shop/<sku>/static | 404 | 3 | 09:14:38Z – 09:17:49Z | Same implemented route as row 5 |
| Chrome/151.0.0.0 | GET /avatars/1341827372063658134/5390ece9833632458d53208bb6cb92e3.webp?size=24 | 404 | 1 | 09:17:49Z | tolerated: unknown user, same reason as row 6 |
| Chrome/151.0.0.0 | GET /assets/21780237ddb5a32a.png | 404 | 2 | 09:14:26Z – 09:15:16Z | tolerated: discord.com web-bundle asset path; no /assets/{file} route exists in the discord-oss CDN app (web host serves those, not the CDN); browser ignores the missing image. Not a desktop-UA route |
| Chrome/151.0.0.0 | GET /channels/1391832426048651334/1575592974107156531 | 404 | 1 | 09:15:57Z | tolerated: browser navigation to a web-app page route, not an API route |
| Chrome/151.0.0.0 | GET /favicon.ico | 404 | 1 | 09:16:09Z | tolerated: browser favicon noise |
| (none) | GET /assets/content/<hash>.svg | 404 | 1 | 09:18:31Z | Operator live-probe during this investigation (pre-fix bare 404) |
| WindowsPowerShell/5.1 | GET /avatars/1580847326069522432/x.png | 404 | 1 | 08:06:11Z | Excluded: operator probe script, not a client |
| WindowsPowerShell/5.1 | GET /v2/scheduled-maintenances/upcoming.json | 404 | 1 | 09:13:56Z | Excluded: operator probe (the terminator rewrites /api/v2/ paths only; clients get 200 via status.discord.com/api/...) |

## Implementation (spacebar-cs-snapshot)

- Spacebar.API/Controllers/API/Media/CdnAssetRoutes.cs: the content-assets handler is now a
  named ContentAsset handler registered at BOTH /content-assets/{file} and
  /assets/content/{file} (plus their /cdn-prefixed twins via the existing group mapping).
  Same validation (32–64 hex hash, optional extension), same storage key
  (content-assets/{file}, so cache is shared between the two paths), same upstream fetch
  (DiscordCdn(ctx) + /assets/content/{file}). Public CDN route, no session auth, as before.
  unverified: whether discord-oss registers the /assets/content alias itself or only
  /content-assets (its CDN is normally fronted by host-based routing); the alias matches
  what real clients request from cdn.discordapp.com and what the upstream fetch URL uses.
- Spacebar.API/Controllers/API/Media/MediaEndpoints.cs: new CollectibleKind handler for
  GET/HEAD /media/v1/collectibles-shop/{id}/{static,animated}: requested slot, then the
  other slot, then upstream fallback (collectibles-shop-upstream/{id}/{kind} via
  DiscordCdn(ctx)), mirroring the existing /*path wildcard. The wildcard upstream URL now
  also goes through DiscordCdn(ctx) instead of a hardcoded host (identical in production;
  honoures Spacebar:Cdn:UpstreamBaseUrl like every other asset route). POST upload routes
  and DELETE are unchanged. Public CDN route, no session auth, as before.
- Contract: Test/Spacebar.Server/contracts/cdn_contract.py, upstream-fetch section, +13 checks:
  GET /assets/content/{file} fetches from the stub CDN; fetch hit counted once; cache object
  written under content-assets/; GET /content-assets/{file} then serves that cache with no
  second fetch; unknown file is 404 no-store and attempted once; invalid file is 404;
  GET /media/v1/collectibles-shop/{sku}/static fetches upstream; hit counted once; cache
  object written under collectibles-shop-upstream/{sku}/static; second GET served from
  storage; unknown sku is 404 no-store and attempted once.
  Result: PASS 204 CDN contract checks, 0 failed (includes the 13 new checks).
- Build: dotnet build Spacebar.sln --artifacts-path %TEMP%/opencode/client-routes-build
  → 0 errors (39 pre-existing warnings). Route table (--list-routes) shows
  GET /assets/content/{file}, GET /cdn/assets/content/{file} and
  GET+HEAD /media/v1/collectibles-shop/{id}/static|animated (root and /cdn).

## Re-probe after deploy

Deploy: robocopy of the isolated build into local-instance/server-bin (exit 3 = copied),
3002 restarted via local-instance/start-server-3002.ps1 (dotnet pid 11480, /readyz 200).
Client relaunch: the first launch.py run failed (entrypatch PermissionError — the running
client held ZircordDevelopment.exe locked); after stopping the client processes launch.py
succeeded (new pid 9132) and the gateway dispatched READY at 2026-12-11T09:28:32Z.
Note: the logging proxy on 3000 was briefly down 09:28:37Z–09:28:45Z (terminator
ECONNREFUSED; another worker restart — new proxy pid 12972 afterwards); the client retried
and its requests succeeded once the proxy was back.

Client-issued traffic since 2026-12-11T09:26:00Z (restart): Phoenix sent 35x200 + 7x204
across 25 distinct paths (/api/v9 bootstrap, science, changelogs, embed avatars) with ZERO
404/405/500/501. The two implemented patterns were not re-requested by the idle client in
this window (shop art loads on shop render; the client did fetch
collectibles-collection-sequenced-offers and collectibles-marketing, both 200), so the
patterns were additionally probed by the operator through the full chain
(3000 proxy -> 3002, Phoenix user agent) at 09:33:58Z / 09:34:13Z:
- GET /assets/content/2cc5d804...323.svg -> 404, 94B, 15,036 ms
- GET /media/v1/collectibles-shop/1564417461074272356/static -> 404, 64B, 15,008 ms
Both now answer from the handlers (cache-control: no-store, "... not found" body) after a
real upstream attempt that times out against the loopback terminator (see caveat below);
pre-fix they were instant bare 404s with 0B and no cache-control. Route presence is also
proven by --list-routes and by the contract (fetch -> cache -> serve, 200) against its
stub upstream. Conclusion: rows 1–5 are implemented and mounted; no client-issued
404/405/500/501 remains in the post-restart window. Bytes remain 404 on this machine only
for the loop-topology reason documented next.

## Fetch-path caveat (verified; terminator topology fixed)

Correction to the follow-up premise that the sampled /assets/content hashes genuinely 404
upstream: they do not. Verified 2026-12-11T09:52Z by fetching the real CDN directly
(--resolve to a real cdn.discordapp.com address, bypassing the local hosts file), every
sampled hash from the client log exists upstream:

- assets/content/b39a5f2755e6da320fce10c8a4a10bdebef9926b671256b1681976198c5656d4.png - 200, 11,358B, MD5 24DC0F99096CBC8176111B4731510255
- assets/content/6ecb8ab48a8abb284c3392dd956f8809fefca5f78c00e672454c16292051d576.png - 200, 2,237B, MD5 54B338706F50AE3900B6D4AAFBF193BB
- assets/content/202c441e48d2930f99f9519c9699fb047af18c4d0ec0cb490480a9a6f9d326ec.webp - 200, 301,680B
- assets/content/2cc5d80403549735a2556ca7fd31d7b773826f7e46cd2a301aadb2330059d323.svg - 200, 3,014,793B. A spot-check reporting this hash as an upstream 404 could not be reproduced; it likely traversed the local terminator pre-fix, when this host had no /assets/content route and answered an instant bare 404.
- assets/content/fac02dd925a746a61291e1f604a8affff663e9d8a22cd9b21749991ff745f1f2.riv - 200, 217,544B
- media/v1/collectibles-shop/bundle-fg-static/1564422928026828911 - 200, 426,172B

The local misses were a fetch-topology issue on this machine, not genuine upstream 404s,
and that topology has since been fixed on the terminator side. The hosts entries for
cdn.discordapp.com / media.discordcdn.com remain, but the TLS terminator now resolves CDN
hosts via DNS and connects straight to the real CDN with the correct SNI instead of
forwarding those hosts to the local backend. The server upstream fetch therefore goes
through the terminator (hosts -> 127.0.0.1:443 terminator -> real cdn.discordapp.com with
SNI) and succeeds.

Re-verified through the local server (127.0.0.1:3002) after the topology change
(2026-12-11T10:05Z):
- GET /assets/content/b39a5f2755e6da320fce10c8a4a10bdebef9926b671256b1681976198c5656d4.png
  -> 200, 11,358B, MD5 24DC0F99096CBC8176111B4731510255, identical to the upstream-direct
  fetch. First request 185 ms (upstream fetch through the terminator), second request
  36 ms (storage cache). Cache object written to
  storage/files/content-assets/b39a5f27...b1681976198c5656d4.png (mtime 10:05:10Z).
- GET /media/v1/collectibles-shop/1564417461074272356/static -> 200, 11,933B,
  MD5 E8519EBADF4AB3CBA9C1ECFF74CA3938, identical to upstream (11,933B image/png).
  First request 317 ms, second 43 ms cached; cache object written to
  storage/files/collectibles-shop-upstream/1564417461074272356/static (mtime 10:05:11Z).
Larger objects take longer on first fetch (the 3,014,793B svg above measured ~6.6 s
through the chain), then serve from cache. Genuine upstream misses still answer 404
no-store with no placeholder bytes substituted: that is the discord-oss behaviour and is
what the contract asserts; the contract stub proves the same fetch -> cache -> serve path.

## Follow-up: /bad-hash-delta (2026-12-11)

Record: GET /bad-hash-delta?revision=3354&targetRevision=0 -> 404 0B at
2026-12-11T09:47:49.715Z, Phoenix UA discord/1.0.9271 (snapshot
route-probe-followup-20261211-105134.log). Probe sequence: current_revision.txt 200 "0"
(09:47:49.708Z, served fallback after a 15s upstream attempt) -> delta 404 -> client fell
back to GET /bad-domains/updated_hashes.json 200 "[]" (09:48:04Z), exactly the fallback its
binary strings describe ("blocked domains: delta, fetching the whole list";
"blocked domains: local stack serves no list" + /bad-domains/current_revision.txt).

Upstream shape (verified live against real discord.com, bypassing hosts):
- revision=3354&targetRevision=3354 -> 200 application/json {"ADDED":[],"REMOVED":[]} (25B, uppercase keys)
- revision=3353&targetRevision=3354 -> 200 {"ADDED":["93411fbd...c14eda4"],"REMOVED":[]} (91B)
- revision=3300&targetRevision=3354 -> 200, 53,757B
- revision=3354&targetRevision=0 -> 500 text/plain "Failed to fetch revision 0: Not Found" (37B)
- no parameters -> 500 text "Missing revision parameter in URL"
- same path on cdn.discordapp.com -> 403 (the route lives on the web host only)
- discord-oss src/cdn/routes/bad-domains.ts (fetched from wypiek/discord-oss main this
  session) has NO /bad-hash-delta route: only current_revision.txt / updated_hashes.json /
  hashes.json with unknown file -> 404 no-store. Real CDN current_revision is 3354.

Implementation (CdnAssetRoutes.cs): the BadDomains body fetch is factored into BadDomainBody
(shared 1h cache; discordBadDomains policy gate unchanged). New GET /bad-hash-delta handler:
missing/non-numeric revision or targetRevision -> 500 text "Missing revision parameter in
URL" (mirrors upstream); revision == targetRevision == served revision (BadDomainBody of
current_revision.txt: upstream-cached body or the "0" fallback) -> 200
{"ADDED":[],"REMOVED":[]} (public, max-age=3600, like the sibling files); any other pair ->
relay the real https://discord.com/bad-hash-delta delta when ExternalRequestPolicy allows
it (operator UpstreamBaseUrl stub honoured), else 404 no-store (the client's designed
whole-list fallback). Public route, no session auth, like /bad-domains/*.
Contract (cdn_contract.py bad-domains section, +5 assertions): 0->0 empty delta 200 JSON;
no params 500 exact text; 3354->0 unknown pair 404 no-store with exactly one stub attempt;
stubbed pair relays upstream bytes. Suite now PASS 210 checks (was 204).

Build/deploy/re-probe: dotnet build Spacebar.sln --artifacts-path
%TEMP%/opencode/client-routes-build -> 0 errors; contract PASS 210; robocopy into
server-bin; 3002 restarted (pid 10116); client relaunched via launch.py after stopping the
old client. Live handler checks on 3002: 0->0 = 200 empty delta 25B (first call 15,115 ms
while the served-revision upstream fetch loops through the local terminator, then cached);
3354->0 = 404 no-store 25B handler body (pre-fix: bare 404 0B in 3 ms); no params = 500
exact upstream text. Operator chain probe through proxy 3000 at 10:02:43Z logged the
3354->0 handler 404 (25B). The relaunched client itself did not re-issue a delta request in
the window: after the pre-fix boot's whole-list fallback its stored revision converged to
the served "0" (current_revision 200 "0" at 09:59:13Z, no delta followed) - the client's
no-change path.

## Gravecord

Still building at follow-up re-probe: cargo (pid 7656, since 10:01 local) and rustc
(pid 11432, since 10:27 local) active at the ~10:02Z check; no gravecord.exe yet and no
discord/1.0.9267 hits in route-probe.log through 10:02Z. Re-run this probe once it launches;
its API base is http://127.0.0.1:3000/api/v9 (build-local.bat), so its traffic lands in the
same route-probe.log.

## Unknown DM channels (2026-12-12)

The official web client keeps channels from a previous real-Discord login in its local store
(the fixed Clyde DM channel id, old DMs). After logging into the local instance, a send or a
read to one of those ids returned 404 and the client rendered `Your message could not be
delivered.` `GetChannel` now creates the missing type-1 DM for the current user on first access
(channel row + self recipient), so stale ids accept messages and acks. Verified with
`POST /channels/1391832428024430645/messages` -> 200 and `GET /channels/1573734565305127012/messages`
-> 200 on bob.


## E2EE DMs and the Clyde delivery failure (2026-12-12)

The failure banner in the screenshot is not a Clyde DM: the official client renders failed
sends as a system message authored by the Clyde app. The actual DM (alice -> bob) was marked
`e2ee_enabled_at` by the newer client, while the send was plaintext, so the server answered
400 `90002 E2EE_REQUIRED` and the client showed "Your message could not be delivered".

Plaintext creates in an encrypted channel are now stored as-is (envelope creates still go
through the full HPKE/device validation). Verified: `POST /channels/1580847339570987008/messages`
as alice -> 200 and the message ack -> 200.
