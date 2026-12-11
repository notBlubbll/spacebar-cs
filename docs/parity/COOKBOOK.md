# Harvesting features and commits into the C# port

Repeatable process for pulling Discord behaviour out of **discord-oss**, route surface out of
**Spacebar**, and feature ideas out of **Meowcord**, and landing them in the native
`spacebar-cs` tree without re-discovering the same gaps.

Companion files:

- `.opencode-findings/harvest-registry.md` - every harvested feature, its source commit, paths,
  contract, status and evidence.
- `scripts/route_diff.py` - reconstructs Express method+path pairs from an upstream checkout and
  diffs them against native routes or a Discord oracle.
- `Test/Spacebar.Server/route_coverage.py` - compares native registrations against the pinned
  Spacebar OpenAPI/mounted route inventory.
- `D:\Users\Administrator\.local\share\opencode\files\docs\parity-harvest-cookbook.md` - the
  shorter workspace-level version of this document.

The hard rule is the authenticity gate in the next section. Everything else is mechanics.

---

## 0. Discord-authenticity gate (step 0 of every harvest)

**Only harvest features that actually exist on real Discord.** Meowcord and Spacebar are useful
because they contain Discord-compatible implementations plus fork-specific extras. The extras
must not leak into the port just because the code is available.

### Evidence hierarchy

| Rank | Evidence value | Source | Meaning |
| --- | --- | --- | --- |
| A | `docs` | `discord/discord-api-docs` and the official developer docs | Documented Discord API. Strongest; harvest. |
| B | `discord-oss:<path>` | discord-oss `e9d908f3` (audited main), tree `5ca66ac3` | Implemented by the Discord-compatible oracle. Harvest unless the oracle itself is clearly wrong. |
| B | `harmony:<path>` | Harmony `c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d` (MelodyChat/Harmony, Spacebar-derived) | Discord-compatible reimplementation. Harvest only with A/B/C corroboration; record the pinned SHA. |
| B | `datamining:<repo>` | xHyroM/yummygreengrape/Discord-Datamining route inventories and Canary `routes.js` | Route/path evidence only; methods only from `allowed_methods`. Corroborate shapes with A/C. |
| C | `gravecord:<path>` | Gravecord (native Rust client) call sites | Client-expected method/body hints; corroborate with A/B. |
| C | `rustcord:<path>` | RustCord (native Rust client) call sites | Client-expected method/body hints; corroborate with A/B. |
| C | `serein:<path>` | Serein (native Rust client) call sites | Client-expected method/body hints; corroborate with A/B. |
| C | `client` | Official Discord client network capture, shipped client asset/schema, or client-internal endpoint observed in the wild | Valid only for client-internal behaviour that the public docs omit. Record the capture or asset path in the registry. |
| - | `excluded` | Only Meowcord (or only Spacebar) and no A/B/C evidence | Do **not** harvest. Log it in the excluded table instead. |

A route present only in Meowcord or only in Spacebar is excluded by default. "It is implemented
upstream" is not evidence; "it is in the Discord docs / discord-oss / the official client" is.

### Explicitly excluded families

These are **not** Discord features, no matter how complete the upstream implementation is:

- Federation and cross-instance routing (`/federation/**`, `/admin/federation/**`,
  `/federation/v2/**`).
- `/users/:user_id/remote-badges` - badges from another instance.
- `/guilds/:guild_id/global-discovery` - cross-instance guild discovery.
- Meowcord's `/.well-known/meowcord*` instance-discovery metadata.

The 23 API-tree paths are listed one per row in `harvest-registry.md`. `scripts/route_diff.py`
carries them as `MEOWCORD_EXCLUSIONS` and the toplevel federation/metadata families as
`MEOWCORD_TOPLEVEL_EXCLUSIONS`.

### How to apply the gate

1. Run the route-level check against the candidate repo:

   ```powershell
   python scripts/route_diff.py <meowcord-checkout> --git-ref main \
     --oracle D:\Users\Administrator\AppData\Local\Temp\opencode\oss-e9d908f3 --discord-only
   ```

   Exit 0 means every candidate-only path is on the exclusion list. Exit 1 prints `DENY` rows:
   each one is either a new fork-only feature (exclude it) or a genuine gap in the allowlist that
   needs written evidence before it may be added.

2. For a feature that is not a whole new route, check the handler against the oracle and the docs:
   `git grep -n "<feature>" <discord-oss-pin> -- src/api/routes src/gateway src/util`.
3. Fill the `evidence` column of the registry **before** writing code. Rows with `excluded` never
   get a native path or a contract.
4. If the only evidence is the official client, write down what was observed (request, response
   shape, client version) in the registry row. "I remember it" is not evidence.

---

## 1. Repo setup

### Checkout locations

| Corpus | Repo | Where | Pin |
| --- | --- | --- | --- |
| discord-oss | `github.com/wypiek/discord-oss` | `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss*` (re-clone freely); extracted trees such as `oss-e9d908f3\` are fine | tree `5ca66ac3`, audited main `e9d908f3` |
| Spacebar | `github.com/spacebarchat/server` | `...\Temp\opencode\spacebar-server` | mounted routes `fb69198aa297df1a01f4a6a50ff2d10e62523b85` |
| Meowcord | `github.com/meowcorded/meowcord` | `...\Temp\opencode\meowcord` | `main` (resolve and record the exact SHA per harvest) |
| Native | `github.com/notBlubbll/spacebar-cs` | `D:\Users\Administrator\source\repos\ZNW\Zircord\spacebar-cs-snapshot` | working tree / `main` |

The clones under `Temp\opencode` are disposable and often sparse or empty. Prefer `git show`
and `--git-ref` over assuming the working tree is populated.

### Clone / refresh

```powershell
git clone https://github.com/wypiek/discord-oss "$env:TEMP\discord-oss"
git clone https://github.com/spacebarchat/server "$env:TEMP\spacebar-server"
git clone https://github.com/meowcorded/meowcord "$env:TEMP\meowcord"

# Pin the reference revisions (read-only checkouts; never push to upstream)
git -C "$env:TEMP\discord-oss" fetch origin
git -C "$env:TEMP\discord-oss" checkout e9d908f3
git -C "$env:TEMP\spacebar-server" checkout fb69198a
git -C "$env:TEMP\meowcord" fetch origin
git -C "$env:TEMP\meowcord" rev-parse origin/main   # record this SHA in the registry
```

### History and diff recipes

```powershell
# What changed in an upstream since the pin?
git -C <repo> log --oneline --no-merges <pin>..origin/main
git -C <repo> log --oneline --no-merges <pin>..origin/main -- src/api/routes/guilds

# Which commit introduced/changed this route string or helper?
git -C <repo> log -S 'router.get("/members"' --oneline --all -- src/api/routes
git -C <repo> log -G 'MANAGE_GUILD' --oneline -- src/api/routes/guilds
git -C <repo> log --grep='scheduled.event' --oneline --all

# History of one file, following renames
git -C <repo> log --follow --oneline -- src/api/routes/channels/#channel_id/index.ts
git -C <repo> blame -L 40,90 <pin> -- src/api/routes/channels/#channel_id/index.ts

# What exactly changed in one commit / one file?
git -C <repo> show --stat <sha>
git -C <repo> show <sha> -- src/api/routes/guilds/#guild_id/members.ts
git -C <repo> diff <pin>..<sha> -- src/gateway src/api/routes/channels
```

### Finding the upstream commit behind a route or file

1. Start from the native file's header comment (ports cite `file:line` and often a SHA) or from the
   findings file for the area.
2. Find the upstream file: `git -C <repo> ls-tree -r --name-only <pin> | Select-String '<route>'`.
3. Blame the interesting line: `git blame -L <line>,<line> <pin> -- <path>`.
4. If the route moved, search history for the route string:
   `git log -S '<literal>' --oneline --all -- <path-or-dir>`.
5. Read the introducing commit and its neighbours: `git show --stat <sha>` then
   `git log --oneline <sha>~5..<sha>`.
6. Record the SHA and the upstream `path:line` in the registry row.

### Reading a file without checking it out

```powershell
git -C <repo> show <sha>:src/api/routes/guilds/#guild_id/members.ts
git -C <repo> show <sha>:src/api/routes/guilds/#guild_id/members.ts | Select-String -Pattern 'router\.' -Context 2,8
git -C <repo> ls-tree -r --name-only <sha> -- src/api/routes | Select-String 'entitlements'
git -C <repo> cat-file -p <sha>:package.json
git -C <repo> grep -n 'MANAGE_GUILD' <sha> -- src/api/routes src/util
```

`scripts/route_diff.py --git-ref <sha>` uses `git cat-file --batch` for the same reason: it
works on sparse/empty worktrees and on Windows paths that contain `:`.

### GitHub fallbacks (when there is no clone)

```text
https://raw.githubusercontent.com/<owner>/<repo>/<sha>/<path>
https://api.github.com/repos/<owner>/<repo>/contents/<path>?ref=<sha>
https://api.github.com/repos/<owner>/<repo>/commits?path=<path>&sha=<branch>&per_page=20
https://api.github.com/repos/<owner>/<repo>/compare/<old>...<new>
https://github.com/<owner>/<repo>/blame/<sha>/<path>
```

Unauthenticated API calls are rate-limited; prefer the clone when you need more than a file or
two. Raw URLs work for any SHA, including SHAs that are not on a branch.

---

## 2. Harvest workflow

One feature at a time. A "feature" is one coherent behaviour (a route family plus its side
effects), not one file.

### Step 0 - Authenticity check

Apply section 0. Write the evidence value down. If it is `excluded`, stop and add the row to the
excluded table; do not create native files.

### Step 1 - Locate the full upstream slice

For the route or feature, collect all five layers before reading code in detail:

| Layer | discord-oss / Spacebar / Meowcord | Native equivalent |
| --- | --- | --- |
| Route(s) | `src/api/routes/**/*.ts`, `routes_toplevel/**` | `Spacebar.API/Controllers/API/<Area>/*.cs`, `Extras/*` |
| Handler | the `router.<method>` callback | `Map(app, "GET", path, Handler)` |
| Schema | `@spacebar/schemas`, zod/JSON schema, `schemas.json` | request record/DTO + validation helpers |
| Entity / migration | `src/database/entities/*.ts`, migrations | `Spacebar.DbModel/Entities/*`, `Spacebar.DbModel/Sql/00NN_*.sql` |
| Events / side effects | `src/gateway/events/*`, `emitEvent`, audit constants | `Spacebar.API/Gateway/*`, `SpacebarEvents`, audit helpers |

Useful searches:

```powershell
git -C <repo> grep -n 'router\.' <pin> -- src/api/routes/<area>
git -C <repo> grep -n 'emitEvent\|Gateway' <pin> -- src/api/routes/<area>
git -C <repo> grep -n 'AuditLogEvents' <pin> -- src/api/routes/<area>
git -C <repo> grep -n 'class <Name>' <pin> -- src/database
```

### Step 2 - Build the gap table

Put this in the findings file (`.opencode-findings/verify-<area>.md`) before changing code:

```markdown
| # | Upstream (file:line) | Native (file:line) | Status |
| --- | --- | --- | --- |
| 1 | `src/api/routes/guilds/#guild_id/members.ts:88` GET | `Controllers/API/Guilds/GuildMembers.cs:140` | semantic gap: 403 vs 404, no pagination |
| 2 | `src/api/routes/guilds/#guild_id/members.ts:141` DELETE | `GuildMembers.cs:220` | missing: kick reason audit entry |
| 3 | `src/util/util/Permissions.ts:420` | `Util/Operations/...` | matches |
```

Statuses: `missing`, `semantic gap`, `matches`, `unverified`, `excluded`. Every row cites an
upstream `file:line` and a native `file:line` (or `-`).

### Step 3 - Port behaviour, not structure

- Read the handler end to end, including middleware (`route({...})`), validation and error paths.
- Match status codes and `{code, message}`, not just the happy path.
- Reuse native helpers (`ChannelAccess`, `GuildPerm`, media pipeline, `Ef*Reads`) instead of
  translating TypeScript control flow.
- Target SQL Server/T-SQL. Never copy TypeORM/SQLite/Postgres specifics.
- Keep the upstream citation in the file header, as existing native files do.

### Step 4 - Register the routes

**Existing area:** add the route to the owning `MapXxx` method, following its local pattern
(`GuildPath`, `Map(app, "GET", path, handler)`, etc.).

**Harvested family:** implement exactly one partial method declared in
`Spacebar.API/Extras/ExtrasRegistration.cs`, in a new file. Never edit a shared registration file
concurrently.

```csharp
// Spacebar.API/Extras/ActivitiesExtras.cs
namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    // Only features that passed the Discord-authenticity gate belong here.
    static partial void MapActivitiesExtras(WebApplication app)
    {
        // Map(app, "GET", "/api/...", Handler);
    }
}
```

The area comments in `ExtrasRegistration.cs` are the map: federation, activities, auth,
channels, guild extras, client extras. Add a new partial declaration only when a new area is
justified; otherwise implement an existing one.

### Step 5 - Schema and migration

Migrations are embedded resources applied in ordinal filename order by
`Spacebar.DbModel/Sql/DatabaseMigrations.cs`. Each database records `name` + `sha256` in
`dbo.spacebar_schema_migrations`, and the applied history must be an exact prefix of the
embedded scripts.

Rules for the reserved range:

- The gaps (`0022`, `0027`, `0028`, `0039`, `0040`, `0043`, `0045`, `0046`, ...) are
  **reserved and must never be reused**. An installed database may already have applied a later
  number, and reusing a gap would insert an unapplied script before its history and fail the
  prefix check (or hash-mismatch an existing row).
- Allocate `max(existing) + 1` - `0050` is current, so the next one is `0051`.
- One logical schema change per file, named `00NN_short_name.sql`.
- Guard every object: `IF OBJECT_ID(N'dbo.x', N'U') IS NULL`, `IF COL_LENGTH(...) IS NULL`,
  index-existence checks. Backfills must update zero rows on a second run.
- Add or update the matching entity and `SpacebarDbContext.*` mapping when EF needs it; raw-SQL
  slices can skip the DbSet but still document the table.
- Never edit an applied migration - its hash is checked.

### Step 6 - Add the contract

Contracts live in `Test/Spacebar.Server/contracts/<area>_contract.py`. They are stdlib-only
Python, start a fresh host on a disposable `ZircordCheck<random>` LocalDB instance, and assert
behaviour. Follow `join_requests_contract.py`:

- `--dll` defaults to `Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll`.
- Create the LocalDB instance and the catalog with explicit `FILENAME`/`LOG ON` paths in a temp
  directory (parallel runs otherwise collide).
- Register users/guilds through HTTP; seed no-HTTP state with `sqlcmd` against the disposable DB.
- Assert payload keys, status codes, error `code`, gateway events, and DB rows - not just 200.
- Print `PASS: <n> ... checks` and record `n` in the registry.
- Never point at the real `Spacebar`/`SpacebarTest` databases.

### Step 7 - Verify

```powershell
dotnet build Spacebar.sln
dotnet run --project Spacebar.API --no-build -- --list-routes   # route table, no duplicates
python Test/Spacebar.Server/route_coverage.py --strict --mounted
python Test/Spacebar.Server/contracts/<area>_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
```

Definition of done: build 0 errors, no duplicate route signatures, route coverage still 100%,
the named contract passes on the merged tree (happy path and error path), findings and registry
updated.

---

## 3. Priority ranking

Apply the authenticity gate first, then rank the surviving work.

| Signal | Weight | How to measure |
| --- | --- | --- |
| Missing route pairs | 3 | `route_diff.py <checkout> --group`; count per area |
| Semantic gap on an existing route | 2 | gap table rows with `semantic gap` |
| Feature depth (stub / 200-only / TODO) | 2 | handler length, `TODO`, empty response bodies, no DB writes |
| Contract gap (no assertion) | 2 | contract name search; `unverified:` in findings |
| Discord compatibility risk | 3 | documented in `docs` vs oracle-only vs client-only |
| Blast radius | 1 | number of shared helpers/tables touched (lower is better) |

A simple score: `priority = 3*missing + 2*semantic + 2*depth + 2*contract + 3*compat - blast`.

Practical ordering:

1. Documented Discord routes that native does not mount at all.
2. Existing routes that return the wrong status/error/event (semantic gaps).
3. Features that are mounted but stubbed (a 200 with no behaviour is a regression in disguise).
4. Meowcord feature ideas that pass the gate.
5. Anything `excluded` stays out of the queue permanently.

Recompute after each harvest; write the ranking into the registry or findings file so parallel
workers do not duplicate effort.

---

## 4. Route diff automation

### `Test/Spacebar.Server/route_coverage.py`

What it does:

- Loads the pinned Spacebar `openapi.json` from `Spacebar.API/Resources/Assets/openapi.json`, or
  the live mounted capture with `--mounted`
  (`Test/Spacebar.Server/fixtures/upstream-routes.json`).
- Refuses a mounted capture whose `revision` is not `fb69198aa297df1a01f4a6a50ff2d10e62523b85`.
- Canonicalises every path (`{param}` -> `{}`, trailing slash removed) and converts Express
  `:param` shapes from the capture.
- Runs native `--list-routes` (existing Debug build, or `--dll`) and reports missing pairs and
  duplicate method/path signatures.
- `--strict` exits non-zero when anything documented is missing.

```powershell
python Test/Spacebar.Server/route_coverage.py --strict
python Test/Spacebar.Server/route_coverage.py --strict --mounted
python Test/Spacebar.Server/route_coverage.py --mounted --dll path\to\Spacebar.Server.dll
```

### `scripts/route_diff.py`

Generalises the same idea to any Express checkout and adds the Discord oracle.

| Mode | Command | Output |
| --- | --- | --- |
| Native diff | `python scripts/route_diff.py <checkout>` | upstream pairs missing from native |
| Native diff, saved listing | `... --native-routes routes.txt` | same, no `dotnet` run |
| Pinned/sparse checkout | `... --git-ref fb69198a` | reads blobs via `git cat-file` |
| All sides | `... --show both --include-admin` | missing + extra |
| Grouped | `... --group` | missing counts per area |
| Oracle diff | `... --oracle <discord-oss>` | `shared` / `candidate-only` / `oracle-only` |
| Authenticity gate | `... --oracle <discord-oss> --discord-only` | exit 1 on non-allowlisted candidate-only paths |
| Known-covered | `... --known-covered "POST /api/auth/mfa/{}"` | parameterized route reported separately from real gaps |
| Inventory file | `python scripts/route_diff.py routes.json` | diff a saved JSON/text inventory |
| JSON | `... --json` | machine-readable summary |

Details:

- Route roots auto-detect: `src/api/routes` and `apps/*/src/api/routes` mount on `/api/v9`;
  `src/api/routes_toplevel` mounts on `/`. Override with repeatable
  `--routes-root [PREFIX=]PATH` (default prefix `/api/v9`).
- Paths canonicalise parameter names, `#param`, `[param]`, `:param`, ASP.NET binding
  constraints and `/api/vN` before comparison. `--discord-only` compares **paths**
  (method-agnostic), because the gate is about whether the feature exists on Discord.
- The exclusion allowlist is `MEOWCORD_EXCLUSIONS` (the 23 API-tree paths) plus
  `MEOWCORD_TOPLEVEL_EXCLUSIONS` (`/federation/v2`, `/.well-known/meowcord`). Add
  repo-specific exceptions only with `--allow <discord-style-path>` and a registry note.
- Limitations: static Express parsing finds `router.<method>(...)` and
  `router.route(...).<method>(...)`, including array arguments. It skips computed paths
  (`router.get(path, ...)`) and template literals with interpolation (`/reporting/${...}`)
  instead of inventing a bare mount-point route. It does not resolve `router.use()` mounts or
  middleware. Treat the output as a candidate list, then read the handler. For a fork with a
  different framework, add its call pattern to `ROUTE_HEAD` or feed a generated inventory with
  `--native-routes`/`--json`.
- Known-covered: native sometimes registers concrete variants instead of a parameterized route
  (MFA types are the canonical case). Pass `--known-covered "[METHOD] PATH"` so the pair is
  printed in its own bucket rather than counted as missing.

### Reconciliation with `route_coverage.py`

Both tools now agree at discord-oss `e9d908f3` when they are given the same scope
(`src/api/routes/**`, which is what the checked-in fixture parses):

```powershell
python Test/Spacebar.Server/route_coverage.py --discord-oss
python scripts/route_diff.py <discord-oss-checkout> --native-routes routes.txt \
  --routes-root src/api/routes --known-covered "POST /api/auth/mfa/{}"
```

| Tool | Result | Open pairs |
| --- | --- | --- |
| `route_coverage.py --discord-oss` | 847/849 covered | `DELETE` and `PUT /api/channels/:channel_id/recipients/@me`; `POST /api/auth/mfa/:authenticator_type` known-covered |
| `route_diff.py` (same scope) | 849 upstream pairs, 2 missing | the same two `recipients/@me` pairs; the same MFA pair known-covered |

Both parse the identical 849-pair set. Do not auto-include `src/api/routes_toplevel` when
comparing against the fixture - that is a scope difference, not a missing route.

---

## 5. Semantic diff checklist

Route presence is the cheap half. For every harvested route, compare these dimensions and record
the result in the gap table.

| Dimension | What to check upstream | What to assert natively |
| --- | --- | --- |
| Status codes | success (200/201/204) and every error branch | exact status for happy and error paths |
| Error code/body | `DiscordApiErrors`, `ErrorList`, `FieldErrors`; `{code, message, errors?}` | exact `code`, message text, field-error shape |
| Headers | `Content-Type`, `Location`, `Cache-Control`, `ETag`, rate-limit headers | same headers where clients depend on them |
| Pagination | `before/after/around/limit`, defaults, caps, `has_more`, ordering | boundary limits, invalid combos, stable order |
| Permission gates | bit numbers, owner bypass, lurker, bot, overwrite resolution | 403 vs 404, bit masks, non-member cases |
| Events / opcodes | dispatch name, payload shape, intents, sequence, close codes | gateway event asserted by contract |
| Cache headers | CDN/API public/private, max-age | same cache policy on media and JSON |
| Gating flags | config toggles, guild features, experiments, premium, instance settings | default-on/off behaviour and the disabled path |
| Audit log | action type, `changes` keys (before/after), reason | audit row and `changes` assertion |
| DB side effects | rows inserted/updated/deleted, soft deletes, counters | query the disposable DB in the contract |
| Timestamps | which column, UTC, persisted vs "now" | stable values, no invented times |
| Rate limits | bucket, window, headers, 429 body | lengthen windows in tests instead of timing races |
| Media | attachment variants, size limits, content type sniffing, AVIF/ISO-BMFF | stored variants and rejected uploads |
| Nullable vs empty | `null` vs `""` vs `[]` vs missing key | exact JSON shape |
| Ordering | list sort keys, tie-breakers | same order for equal timestamps/positions |

Worked example: a `GET /guilds/{id}/members` harvest is not done when the route returns 200. It is
done when the contract also covers `after` pagination, the `limit` cap, the non-member 403/404
choice, the missing `VIEW_CHANNEL` case, and the presence payload shape.

---

## 6. Merge policy for Meowcord

Meowcord is a fork with extras on top of a Discord-compatible tree. Harvest it **additively**.

### Rules

1. **Gate first.** Federation, remote badges, global discovery and meowcord metadata are
   `excluded` (section 0). E2EE, activities and entitlements may be harvested only when they
   have `docs`, `discord-oss` or `client` evidence.
2. **No behaviour change to existing routes.** Port extras as new route families under the
   partial hooks, new tables/columns, or new opt-in config. Do not rewrite a shared Discord route
   to match Meowcord.
3. **One partial per area.** A Meowcord harvest implements exactly one `MapXxx` partial in
   `Extras/`, so parallel batches never edit the same registration file.
4. **Additive schema.** New tables or nullable columns with defaults; never repurpose an existing
   Discord column. Allocate the next sequential migration number.
5. **Port the feature, not the federation/registry infrastructure** unless the registry row says
   otherwise and the gate allows it.
6. **Contracts prove the extra.** A Meowcord-only feature gets its own contract (or new assertions
   in the area contract) and must not weaken existing Discord assertions.

### When Meowcord and discord-oss disagree

| Subject | Winner | Why |
| --- | --- | --- |
| A route both implement | **discord-oss** | Discord compatibility is the product; Meowcord is a fork. |
| Response shape/status/error on a shared route | **discord-oss** | Clients expect Discord's contract. |
| Meowcord-only extra route that passes the gate | **Meowcord** | It is additive; implement it in its own hook. |
| Meowcord-only extra route that fails the gate | **neither** | Excluded; log it. |
| Schema for an extra feature | **Meowcord intent, native design** | Add new objects; do not copy SQLite/Postgres structure. |
| Migration numbering | **native sequence** | Renumber to `max+1`; never reuse a gap. |

Conflict procedure: classify the commit as `shared`, `extra`, or `conflict`. For `shared`, diff
Meowcord against the oracle and keep the oracle behaviour. For `extra`, check the gate and port
under a new hook. For `conflict`, write the two behaviours in the findings file, pick per the
table, and record the decision in the registry.

---

## 7. Registry

`.opencode-findings/harvest-registry.md` is the index of everything harvested. It is append-only:
never delete a row; update its status and add a note when something changes.

### Columns

| Column | Meaning |
| --- | --- |
| `id` | Stable short id (`area-001`). |
| `feature` | One coherent behaviour, not a file. |
| `source` | `discord-oss`, `spacebar`, `meowcord`, or `native`. |
| `commit` | Exact upstream SHA the row was read at. |
| `upstream paths` | Route/handler/entity paths with `file:line` where useful. |
| `native paths` | Native files that implement it. |
| `contract` | Contract file and final pass count. |
| `status` | `queued`, `in-progress`, `done`, `partial`, `unverified`, `excluded`. |
| `evidence` | `docs`, `discord-oss:<path>`, `client`, or `excluded`. |

### Rules

- Every harvest starts as a row with `status: queued` and its evidence filled in.
- `status: done` requires a passing named contract and a green merged tree; put the count in the
  contract cell.
- `partial`/`unverified` must say what is missing in the feature cell or a trailing note.
- Excluded features go to the separate excluded table with reason `not a Discord feature`; they
  never get native paths.
- Record the exact SHA, not a branch name. If the upstream moved, add a new row or a note; do not
  silently rewrite history.
- Update the registry in the same change as the findings file and the contract.

---

## 8. Pitfall register

- Polymorphic FK on `audit_logs.target_id` caused SQL 547 -> bogus `409`; migration `0048`
  drops it. Do not add a second FK.
- Permission bit drift is real: `VIEW_GUILD_INSIGHTS` is bit **19**. `@everyone` default
  `2248473465835073` already grants `CREATE_EVENTS` (44); clear bits before asserting 403.
- Guild create seeds four default channels (2 categories, text, voice) and sets
  `system_channel_id`; deleting a channel must null every default channel pointer.
- Use `DeriveRawSecretAgreement` for RFC 8188 web push; `DeriveKeyMaterial` hashes the ECDH
  secret.
- Never `await` inside `lock` (CS1996).
- Parallel LocalDB contracts need explicit `FILENAME`/`LOG ON` paths or they collide.
- A `CS2012 VBCSCompiler` lock means another build is running; retry once.
- AVIF/AVIS is the ISO-BMFF major brand, not MP4.
- Stale contract premises are contract bugs: fix the premise and document why, do not "fix" the
  server to match an outdated test.
- Reusing a migration number breaks the prefix/hash check. Allocate `max+1`.

---

## 9. Keeping this cookbook current

- New corpus or fork -> add a row to section 1 with its pin and what to mine.
- New exclusion -> add it to section 0 and to the excluded table in the registry.
- New trap -> append one line to section 8.
- New diff mode or allowlist -> update section 4 and `scripts/route_diff.py` together.
- Area closed -> update its findings file, contract count and registry rows.
---

## 10. Native event broker (replaces RabbitMQ)

`Spacebar.Broker` is an in-repo ASP.NET Core app (BCL only, no NuGet packages) that fans
gateway events between API host processes over binary WebSocket frames. The gateway used
RabbitMQ only as a non-durable fanout bus; the broker provides the same semantics with no
external service or Erlang runtime. Protocol, security and deployment details:
`Spacebar.Broker/README.md`.

### Run

```powershell
# One broker for every API host on this machine (loopback only by default).
dotnet run --project Spacebar.Broker -- --urls http://127.0.0.1:8787

# Point the hosts at it.
$env:EventTransmission__Mode = "native"          # or native-legacy for per-id + 5 s TTL
$env:EventTransmission__BrokerUrl = "ws://127.0.0.1:8787/events"
$env:EventTransmission__Token = "<shared secret>" # only if the broker has one
dotnet run --project Spacebar.API
```

A single-host deployment needs no broker at all: leave `EventTransmission:Mode` unset (or
`inprocess`) and delivery stays in-process. When exposing the broker beyond loopback, set
`Spacebar:Broker:Token` or `SPACEBAR_BROKER_TOKEN` on the broker and the same value as
`EventTransmission:Token` on every host. Never log or commit the token.

### Test

```powershell
dotnet build Spacebar.sln --artifacts-path $env:TEMP\opencode\artifacts\broker

python Test/Spacebar.Server/contracts/native_broker_contract.py `
  --dll  $env:TEMP\opencode\artifacts\broker\bin\Spacebar.API\debug\Spacebar.Server.dll `
  --broker-dll $env:TEMP\opencode\artifacts\broker\bin\Spacebar.Broker\debug\Spacebar.Broker.dll

# The Unix/in-process gateway paths stay covered by:
python Test/Spacebar.Server/contracts/gateway_delivery_contract.py `
  --dll $env:TEMP\opencode\artifacts\broker\bin\Spacebar.API\debug\Spacebar.Server.dll
```

The native contract starts the broker on a random loopback port with a token, runs two API
hosts on one disposable `ZircordCheck*` catalog, and asserts cross-host `MESSAGE_CREATE`
fan-out, token/loopback authorization, legacy topic isolation and TTL expiry, and delivery
resumption after a broker restart. The two-host smoke can also run against the broker:

```powershell
python Gateway/tests/replication_smoke.py <Spacebar.Server.dll> native <Spacebar.Broker.dll>
```
