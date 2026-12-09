# verify-validation

Request-schema / validation parity for member-verification forms and join-request
responses. Upstream pin: discord-oss `wypiek/discord-oss` `e9d908f3d373fe4b18621e6862300739814c600c`.

Files reviewed: `Spacebar.API/Util/Validation/**`, `Spacebar.API/Controllers/API/Guilds/GuildExtras.cs`,
`Spacebar.API/Controllers/API/Guilds/JoinRequests.cs`, `Test/Spacebar.Server/contracts/join_requests_contract.py`,
`Spacebar.DbModel/Entities/JoinRequest.cs`.

## Inventory

The discord-oss route tree declares 177 distinct `requestBody` schema names. The native
middleware binds 86 request schemas from the embedded Spacebar `schemas.json`; the rest are
handled by their owning handlers. This slice covers the two form surfaces that had no complete
validation:

* `GuildMemberVerificationModifySchema` / `GuildMemberVerificationFormField`
  (`src/schemas/api/guilds/GuildManagement.ts:197-232`), used by
  `src/api/routes/guilds/#guild_id/member-verification.ts:42`.
* Join-request answers: `PUT /guilds/{guild_id}/requests/@me` has `route({})` and no
  `requestBody` upstream (`src/api/routes/guilds/#guild_id/requests/@me.ts:21-30`); answers are
  validated by `validateFormResponses` (`src/api/util/utility/joinRequests.ts:95-126`) and stored
  in `GuildJoinRequest.form_responses`.

The pinned OpenAPI document describes only `GET` member-verification. `ContractRoutes` now adds
the missing `PATCH` binding to `GuildMemberVerificationModifySchema`, so the Ajv-compatible native
schema layer produces upstream's `50035` field-error body for definition errors.

## Diff table

| schema | field | upstream rule | native rule | status |
| --- | --- | --- | --- | --- |
| GuildMemberVerificationModifySchema | `form_fields` | array, maxItems 5, items `$ref` form field | schema contract + handler cap 5 | matched |
| GuildMemberVerificationModifySchema | `description` | string or null, maxLength 300 | `String(..., 0, 300)` / null | matched |
| GuildMemberVerificationModifySchema | `enabled` | boolean | `Bool` | matched |
| GuildMemberVerificationModifySchema | `bulk_action` | enum APPROVED, REJECTED | schema enum; handler treats only REJECTED specially | matched |
| GuildMemberVerificationModifySchema | additional properties | `additionalProperties: false` | schema + `Only(...)` | matched |
| GuildMemberVerificationFormField | `field_type` | required string, maxLength 32 | required, max 32 (min-1 check removed) | matched |
| GuildMemberVerificationFormField | `label` | required string, maxLength 300 | required, max 300 (min-1 check removed) | matched |
| GuildMemberVerificationFormField | `description` | string or null, maxLength 300 | same | matched |
| GuildMemberVerificationFormField | `automations` | array maxItems 10 (unconstrained items) or null | array max 10 or null; other kinds rejected | matched |
| GuildMemberVerificationFormField | `required` | **required** boolean | now required boolean (was optional/false) | matched |
| GuildMemberVerificationFormField | `values` | array maxItems 16 of string maxLength 300, or null | same | matched |
| GuildMemberVerificationFormField | `choices` | array maxItems 8 of string maxLength 150, or null | same | matched |
| GuildMemberVerificationFormField | `response` | unconstrained | accepted and preserved | matched |
| GuildMemberVerificationFormField | `placeholder` | string or null, maxLength 300 | same | matched |
| GuildMemberVerificationFormField | additional properties | `additionalProperties: false` | schema + `Only(...)` | matched |
| join response | answers container | non-array is treated as `[]` | same | matched |
| join response | field matching | same `field_type` + `label`, else submitted index | same | matched |
| join response | `raw == null` or `""` | response null | same | matched |
| join response | TERMS | only boolean `true`; anything else null | same | matched |
| join response | MULTIPLE_CHOICE | integer `0 <= n < (choices ?? values ?? []).length` | same | matched |
| join response | other types | must be string; max 1000 (PARAGRAPH) else 150; trimmed; empty -> null | same | matched |
| join response | required + null | `BASE_TYPE_REQUIRED`, "This field is required" | same | matched |
| join response | over-long text | `BASE_TYPE_MAX_LENGTH`, "Must be N or fewer in length." | same | matched |
| join response | error key | `form_fields.<configured index>.response` | same | matched |
| join response | persisted value | `[{...field, response}]` | same | matched |

Intentionally unconstrained: `automations` items are `{}` upstream
(`GuildManagement.ts:181`), so no nested automation rule is invented; `response` is
`unknown` both in the stored definition and in the submitted answer container.

## Implementation

* `Spacebar.API/Util/Validation/ContractRoutes.cs` - synthetic authenticated `PATCH
  /api/guilds/{guild_id}/member-verification` -> `GuildMemberVerificationModifySchema`.
* `Spacebar.API/Controllers/API/Guilds/GuildExtras.cs` - `NormalizeFormField` now matches the
  schema exactly (required `required`, max-only string bounds, nullable arrays, `response`,
  non-array automations rejected).
* `Spacebar.API/Controllers/API/Guilds/JoinRequests.cs` - `ValidateFormResponses` ports
  `joinRequests.ts:95-126`; `SubmitOwnRequest` runs it before any request-state check and stores
  the normalized responses. Errors use the upstream FieldError body
  (`code 50035`, `message "Invalid Form Body"`, `errors.<key>._errors[]`, `request`).
* Typed storage: `JoinRequest.FormResponses` is still a JSON text column. The validated value is
  the upstream array of objects (field metadata plus `response`), so a typed/JSON column can store
  it unchanged; this slice does not alter the database model.

## Verification

Run in a clean detached worktree at HEAD plus these changes, because the active tree was
being edited concurrently (at the time, two untracked `0073_*.sql` migrations made
`--migrate` reject the duplicate number). Isolated `--artifacts-path`, disposable
`ZircordCheck<random>` LocalDB instances. A later merged-tree rerun passed
`interactions` (48) and `admin_surface` (254); `chat_depth`, `auth_remainder` and
`guild_depth` were red in unrelated websocket/MFA paths while other workers' changes were in
flight, and `join_requests` stopped at an unrelated 403-vs-404 assertion.

| check | result |
| --- | --- |
| `join_requests_contract.py` | **PASS: 68** (includes the new definition/response cases) |
| `interactions_contract.py` | **PASS: 48** |
| `chat_depth_contract.py` | **PASS: 89** |
| `admin_surface_contract.py` | **PASS: 250** |
| `auth_remainder_contract.py` | **PASS: 86** |
| `guild_depth_contract.py` | **PASS: 203** |
| `route_coverage.py --strict --mounted` | **359/359** |
| `route_coverage.py --strict --discord-oss` | **849/849** |
| `route_coverage.py --strict` (documented) | **356/356** |
| schema harness (Ajv 8.20.0 + pinned patch) | **3560/3560** comparisons across 86 request schemas; **26/26** for `GuildMemberVerificationModifySchema` |

Build: `dotnet build Spacebar.sln --artifacts-path <temp>` = **0 errors**.

Harness delta: adding `GuildMemberVerificationModifySchema` to `pinned-oracle.cjs` adds 26
comparisons (3,534 -> 3,560). The Ajv side was run against the repository's embedded pinned assets
because no matching Spacebar checkout with installed npm dependencies exists here; the native side
was driven through the real `RequestSchemas` from the built server assembly.

## Remaining / unverified

* `unverified:` `Spacebar.API/Util/Validation/Tests/Validation.Fixtures.csproj` is stale for the
  current repository layout: it still compiles `../../Protocol/...`, `../../Accounts/...` and
  `../../SpacebarDatabase.cs`, and its source set lacks `AgeVerification`, `WalletAge`,
  `SignedTicket`, `IpIdentity` and EF Core. It therefore cannot build as checked in. The schema
  oracle and native comparison above were run with the real built server assembly instead.
* `unverified:` the schema oracle's Ajv input is the embedded pinned `schemas.json`, not a fresh
  checkout of the original Spacebar revision; the harness still asserts that an upstream checkout
  has byte-identical assets before running.
