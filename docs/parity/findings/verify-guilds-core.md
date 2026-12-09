# Guilds core verification (round 3: boost persistence, safety alerts, widget cache)

Upstream: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c`, pin `5ca66ac3`.
Reference tree: `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`. Native tree: `spacebar-cs-snapshot`.
Nothing was committed. Only disposable `ZircordCheck*` LocalDB instances were used.

## Verification

The shared working tree was again left uncompilable by concurrent agents (`PushDispatcher.cs` this time).
A temporary detached worktree at `HEAD` was built with only my changed files copied in, using
`--artifacts-path ...\artifacts\guildcore-r3`; it was removed afterwards. The shared tree keeps every edit.

| Contract | Result |
| --- | --- |
| `guild_depth_contract.py` | **PASS: 160** |
| `guild_misc_stubs_contract.py` | **PASS: 46** exact fixture pairs, **PASS: 94** HTTP observations |
| `store_directory_contract.py` | **PASS: 202** |

Build: **0 errors**.

## Round 3 items

| # | Item | Upstream | Result |
| --- | --- | --- | --- |
| 1 | Boost values were projection-only | `src/database/entities/Guild.ts:421` `applyBoostPerks`, `:553` create role, `:581` channels | Guild create now persists `premium_tier=3`, `premium_subscription_count=33` and the `GuildBoostFeatures` set in `dbo.guilds`; `ApplyBoostPerks` no longer invents tier/count and only ensures the feature set plus `premium_features`. `premium_progress_bar_enabled` stays a stored column on every guild projection. |
| 2 | `safety_alerts_channel_id` | `src/database/entities/Guild.ts` (channel relation) | Added `Spacebar.DbModel/Sql/0049_guild_safety_alerts.sql` (idempotent `bigint NULL`) and the entity property. Accepted on create (channel alias) and edit, validated against `dbo.channels` for the guild, and projected in `GuildFields`, `LoadGuild`, `MyGuilds` and `GET /guilds/{id}`. |
| 3 | Widget cache header | `src/api/routes/guilds/#guild_id/widget.json.ts:53` | `widget.json` now keeps a 5-minute per-guild entry keyed by `enabled:channel:name`, and `Cache-Control` uses the remaining TTL for `max-age`/`s-maxage`. |
| 4 | `DiscoveryIndexWorker` term weights | `src/util/util/DiscoverySearch.ts` `DiscoveryTermWeight` | Weights (exact 4, name 3, keyword 2, description 1, category 0), term cap 120, keyword cap 10, category cap 5, term length 32 and exact length 96 already match. One difference fixed: the description is now sliced by UTF-16 code units (`String.slice`), not code points. |

Also updated in this round: weekly/monthly analytics recompute distinct metrics over the whole bucket
(`src/database/insights/GuildInsights.ts:448`).

## Earlier rounds (still in the tree)

- `VIEW_GUILD_INSIGHTS` is `1 << 19` (`src/util/util/Permissions.ts:50`); `guild_depth_contract.py` grants `524288`.
- Default `@everyone` permissions `2248473465835073` and the four upstream default channels.
- Non-member `GET /guilds/{id}` → 403; non-owner `DELETE` → 401; unknown guild → 404.
- `members-search` safety signals and source/join filters (emulated where columns are absent).
- Clan private-user response, template `creator`/`is_dirty`, `EditGuild` widget/nsfw/mfa allowlist and audit row.

## Remaining `unverified:`

- `unverified:` Pre-existing `dbo.guilds` rows created before round 3 still store `premium_tier=0`/`premium_subscription_count=0`; no data migration backfills them (upstream forces the values on every load: `src/database/entities/Guild.ts:421`).
- `unverified:` Boost-related update paths outside this surface (store purchases, admin guild mutations) were not re-audited.
- `unverified:` A deleted channel referenced by `safety_alerts_channel_id` is not cleared: the column has no FK and the channel-delete handler (`Spacebar.API/Controllers/API/Guilds/GuildChannels.cs`) is outside the owned files. The API revalidates on the next edit.
- `unverified:` Channel and member non-member status codes live in `GuildChannels.cs`/`GuildMembers.cs` (outside ownership). Upstream returns 403 `MISSING_ACCESS` for an existing channel without `VIEW_CHANNEL` (`src/api/middlewares/Route.ts:191`); native `RequireChannel` returns 404.
- Fixed: `members-search` username matching now includes `global_name` (`members-search.ts:59`). `MemberSelect` still does not project it, so `MembersSearch` loads id -> `JSON_VALUE(users.data,'$.global_name')` once and `NamesOf` reads that map (GuildClientRemainder.cs).
- `unverified:` `unusual_dm_activity_until` (`members-search.ts:63`) and `source_invite_code`/`join_source_type` (`:91`) have no native columns; the filters are emulated as never-match / null-0. Adding them needs a migration plus writes on join/removal, which this pass did not do.

## Round 4: boost backfill migration

`Spacebar.DbModel/Sql/0050_guild_boost_defaults.sql` backfills pre-round-3 rows: it only matches
`premium_tier=0 AND ISNULL(premium_subscription_count,0)=0 AND ISNULL(premium_progress_bar_enabled,0)=0`,
sets tier 3 / count 33 / progress bar false, and merges the boost features by value (existing order kept,
duplicates collapsed). It is idempotent and a no-op on fresh databases.

- Semantic check on a scratch disposable LocalDB: an old row `["DISCOVERABLE","BANNER"]` became
  `["DISCOVERABLE","BANNER","ANIMATED_BANNER",...]` (BANNER not duplicated), a `[]` row gained every boost
  feature, an already-boosted row was untouched, and a second run updated **0 rows**.
- `guild_depth_contract.py`: **PASS: 160**.
- `store_directory_contract.py`: **PASS: 202**.

The shared tree was again uncompilable from concurrent edits (`SpacebarEvents.cs`); the two contracts ran
against an isolated worktree build at HEAD with only the owned files plus migrations 0049/0050 applied.
