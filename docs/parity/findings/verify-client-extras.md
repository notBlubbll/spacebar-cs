# verify-client-extras

MISC CLIENT surface harvested from meowcord `main` (c50a4f8) and audited against the
discord-oss `e9d908f3` oracle. All assigned method+path pairs were already registered, so this
batch added no routes and no migrations; it deepened behavior and pinned it with a contract.

## Depth audit

| Route | Native owner | Result |
| --- | --- | --- |
| `GET /api/gifs/providers` | `Community/GifsAndBadges.cs` | shape matches (defaultProvider + providers map) |
| `GET /api/gifs/search` | `Integrations/KlipyGifs.cs` | **fixed** caps, limit clamp, 503/502 bodies |
| `GET /api/gifs/trending` | `Integrations/KlipyGifs.cs` | **fixed** 503/502 and limit is ignored |
| `GET /api/gifs/trending-gifs` | `Integrations/KlipyGifs.cs` | **fixed** caps, limit clamp, 503/502 |
| `GET /api/gifs/suggest` | `Community/GifsAndBadges.cs` | matches (empty result without a provider) |
| `GET /api/gifs/trending-search` | `Community/GifsAndBadges.cs` | matches (empty result without a provider) |
| `POST /api/gifs/select` | `API/StubCosmetics.cs` | matches (204) |
| `GET /api/games/autocomplete` | `Community/Games.cs` | matches discord-oss (platform availability filled) |
| `GET /api/games/detectable/exclusions` | `API/StubCosmetics.cs` | matches (`{executables:[],patterns:[]}`) |
| `GET /api/gateway/bot` | `API/InstanceEndpoints.cs` | matches (url, shards 1, session_start_limit) |
| `POST /api/beaker` | `API/InstanceEndpoints.cs` | matches (204, authenticated) |
| `POST /api/attachments/refresh-urls` | `Media/AttachmentIndex.cs` | **fixed** auth/body errors, 50 item / 2048 char caps |
| `POST /api/attachments/report-false-positive` | `API/StubCosmetics.cs` | matches (204) |
| `POST /api/attachments/sender-report-false-positive` | `API/StubCosmetics.cs` | matches (204) |
| `GET /api/guild-recommendations` | `Community/Discovery.cs` | shape matches (recommended_guilds + server_recs load_id) |
| `POST /api/hub-waitlist/signup` | `API/ClientCompatibility.cs` | matches (email, email_domain, school, user_id; 50035 on bad body) |
| `GET /api/family-center/@me` | `API/StubCosmetics.cs` | matches exact fixture (authenticated) |
| `GET /api/content-inventory/users/@me` | `API/StubCosmetics.cs` | matches exact fixture (authenticated) |
| `GET /api/content-inventory/users/:user_id/outbox` | `API/StubCosmetics.cs` | matches (`{entries:[]}`, authenticated) |
| `GET /api/content-inventory/users/@me/similar-games/:game_id` | `Community/GifsAndBadges.cs` | matches shape (`{similar_games:[]}` for a game with no themes) |
| `GET /api/incidents/unresolved.json` | `API/StubCosmetics.cs` | matches `{page,incidents}`, anonymous |

## Gaps fixed

1. **GIF query validation and provider errors** (`KlipyGifs.cs`, discord-oss
   `src/api/routes/gifs/{search,trending,trending-gifs}.ts`, `GifRequest.gifLimit`).
   - Before: q capped at 512, locale capped at 35 with an extra charset restriction, no
     provider cap, limit was `int.MaxValue` (0 returned nothing, negative returned nothing),
     `trending` truncated by an undocumented `limit`, and a missing provider was
     `500 {code:500,message:"Unknown GIF provider, or it is not enabled."}`; provider failures
     were also 500.
   - After: `GIF_QUERY_LIMITS` q 200 / locale 16 / media_format 32 / provider 32 with
     `BASE_TYPE_BAD_LENGTH`; missing q is `BASE_TYPE_REQUIRED`; `gifLimit` floors and clamps
     1..50; `trending` returns the provider's full list; no provider is the upstream
     `503 {message:...}`; provider failure is `502 {message:...}`.
   - Severity: medium (wrong status codes and observable truncation).

2. **Attachments refresh-urls request validation** (`AttachmentIndex.cs`, discord-oss
   `src/api/routes/attachments/refresh-urls.ts` + `RefreshUrlsRequestSchema`).
   - Before: anonymous callers got an empty 401, malformed bodies got an empty 400,
     `attachment_urls` was unbounded in length and accepted up to 100 entries.
   - After: anonymous callers get the standard `400 {code:40001}`, malformed bodies get
     `400 {code:50035,message:"Invalid Form Body"}`, and the schema caps are enforced
     (required array, at most 50 entries, each at most 2048 characters).
   - Severity: low-medium (contract-visible error shape and unbounded input).

## meowcord-only (not ported)

none

All assigned routes are present in the checked-in discord-oss fixture
`Test/Spacebar.Server/fixtures/discord-oss-routes.json` (pinned `e9d908f3d373...`). The five
handlers above were re-audited against `oss-e9d908f3` and match: fixed JSON fixtures for
family-center and content-inventory, the echoed waitlist signup, and `{page,incidents}` from
the status summary. No behavioral changes were needed.

## Verification

- `client_extras_contract.py`: **PASS 48** checks (extended with similar-games and auth gating).
- `cdn_contract.py`: **PASS 120** checks.
- `games_invite_contract.py`: **PASS 53** checks (run with an icacls-permissive temp dir; the
  stock script's private TemporaryDirectory is unreadable by the LocalDB service account).
- `admin_staff_workers_contract.py`: **PASS 66** checks.
- `route_coverage.py --strict --mounted`: **359/359**, 0 duplicates.
- `dotnet build Spacebar.sln`: 0 errors.

## unverified

- Live Klipy/Tenor `search`, `suggest`, `trending`, `trending-gifs` and category payloads:
  no API key is configured on the disposable host and external requests are off.
- Tenor is not initialised natively (Klipy only), so its provider-specific responses are unverified.
- `refresh-urls`: upstream signs any supplied URL; the native handler still verifies channel
  access and the attachment row (404 otherwise). That hardening is deliberate and unverified
  against upstream.
- The fixed client fixtures (family-center, content-inventory, incidents) are asserted for shape/content only; live Discord data for them is outside the oracle.
