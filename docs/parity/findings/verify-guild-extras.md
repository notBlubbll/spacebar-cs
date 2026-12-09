# Guild extras (meowcord harvest) depth audit

Oracle: discord-oss `e9d908f3` `src/api/routes/guilds/#guild_id/**`; meowcord `main` used only as a hint.
All assigned method+path pairs were already registered natively, so no duplicate routes were added.
`Spacebar.API/Extras/GuildExtras2.cs` implements the empty `MapGuildExtras2` hook for this family.

## Deepened

- **GET/POST /guilds/:id/prune** (`Community/Moderation.cs`). Before: ignored `joined_at`, kept any
  member holding an included role, answered `{purged}`. After: `joined_at < cutoff`, excludes members
  with non-@everyone roles outside `include_roles`, answers `{pruned}` / `{pruned:null}`.
- **GET /guilds/:id/regions** (`Media/VoiceEndpoint.cs`, `Media/EfMediaReads.cs`). Before: membership
  required. After: only guild existence, matching discord-oss `regions.ts`.
- **GET /guilds/:id/discovery-requirements** (`Community/Discovery.cs`). Before: membership-gated.
  After: authentication only, matching `route({})`.
- **GET /guilds/:id/roles/:role_id/member-ids** (`Guilds/GuildRoles.cs`). Before: unknown role 404.
  After: `[]`, matching discord-oss (the role is never loaded).
- **GET /guilds/:id/requests** (`Guilds/JoinRequests.cs`). Before: invalid `limit` and malformed
  `before`/`after` were 400. After: JS `parseInt || 100` clamped 1..100; non-snowflake cursors are
  ignored while a truthy `after` still flips the sort to ASC.
- **POST /guilds/:id/new-member-action/:channel_id** (`Guilds/SpaceHome.cs`). Before: only the
  completion row. After: also sets member `flags` STARTED (1<<5)/COMPLETED (1<<6) and emits
  `GUILD_MEMBER_UPDATE` with the public member (roles minus @everyone).
- **PUT /guilds/:id/incident-actions** (`Guilds/SpaceHome.cs`). Before: stored pauses only. After:
  also emits `GUILD_UPDATE` and inserts the `GUILD_INCIDENT_ALERT_MODE_ENABLED` (36) /
  `DISABLED` (37) system message in `safety_alerts_channel_id ?? public_updates_channel_id`,
  with the upstream `until || wasLocked` trigger and expiry/empty content.
- **GET/PATCH /guilds/:id/theme** (`Guilds/GuildThemes.cs`). Before: unknown guild GET was 403 and the
  response leaked fork-only `guild_id`/`theme_colors`/`theme_gradient_angle`/`theme_base_mix`.
  After: GET loads the guild first (404) then checks membership (403); the response is exactly
  `{theme,preset_id,custom_user_theme_settings,enabled}`.

## meowcord-only (not ported)

None in this batch: every assigned method+path exists in discord-oss.

## Verification

- `guild_extras_contract.py`: **PASS 83** HTTP checks (was 71).
- `guild_depth_contract.py`: **PASS 173** (theme assertion updated to the upstream shape).
- `join_requests_contract.py`: **PASS 57**.
- `route_coverage.py --strict --mounted`: **359/359**, no duplicates.
- Also green earlier: `space_home_contract.py` 51, `guild_misc_stubs_contract.py` 94.

## unverified

- `new-member-action`: the `GUILD_MEMBER_UPDATE` gateway payload is emitted but the contract observes
  only the persisted `flags` over REST (it does not attach a gateway client).
- `incident-actions`: the contract checks the persisted message rows over REST, not the
  `MESSAGE_CREATE`/`GUILD_UPDATE` gateway payloads.
- `PATCH /new-member-actions/:channel_id`: emoji caps remain shape-only (no emoji id/name caps).
- `shield.svg` disabled-widget error path and `powerups` exact SKU catalog are asserted by shape only.
- `GET /regions` and `GET /role-subscriptions/*` payloads depend on instance region/config fixtures;
  the contract asserts shape/defaults, not every configured value.
