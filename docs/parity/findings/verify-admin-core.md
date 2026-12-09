# verify-admin-core: admin core parity (users, guilds, staff, system, store)

Upstream reference: discord-oss `e9d908f3` / `5ca66ac3` (`src/api/routes/admin/**`,
`src/util/util/Rights.ts`, `StaffRoles.ts`, `src/api/util/utility/staffRoleRules.ts`,
`adminTargets.ts`, `staffBadge.ts`).
Tree: `spacebar-cs-snapshot` only. Nothing committed.

## Owned files

`AdminAccess.cs`, `AdminGuilds.cs`, `AdminGuildResources.cs`, `AdminUserDirectory.cs`,
`AdminSystem.cs`, `AdminCommerce.cs`, `AdminStoreWrites.cs`, `AdminStickerWrites.cs`,
`StaffEndpoints.cs`, `BadgeEndpoints.cs`.

Note: the brief names `Protocol/BadgeEndpoints.cs`, but the file in this snapshot is
`Spacebar.API/Controllers/API/BadgeEndpoints.cs` (no `Protocol/` folder). That is the file audited.

## Gaps found and fixed

All fixes are in `Spacebar.API/Controllers/Admin/StaffEndpoints.cs`.

| # | Gap | Upstream | Before | Fix |
| --- | --- | --- | --- | --- |
| 1 | `PATCH /admin/staff/roles/{id}` ignored `position` | `AdminStaffRoleModifySchema.position` (1..1000), `assertBelowActor` | `AssignStaffRole` had no `position` case, so a body with `position` hit the `default` and threw `InvalidOperationException` (500) | Added a `position` column update with range and hierarchy checks |
| 2 | Staff role JSON omitted `badge` | `serializeStaffRole` -> `roleBadge()` / `isModeratorRole()` | No `badge` key on list/get/create | Added `badge` (staff / moderator_alumni / null) to list, get and create |
| 3 | `assignable_rights` / `grantable_rights` counted UNUSED bits | `ASSIGNABLE_RIGHTS` = named flags except OPERATOR and UNUSED_* | `0x1FFFFFFFFFFFFFF & ~OPERATOR` admitted every UNUSED gap | Replaced with the exact named-flag mask |
| 4 | Role create/update accepted unknown rights bits, over-long names, bad color/position | `parseRoleRights` (decimal string, no OPERATOR, no unknown bits), schema limits | Only OPERATOR was rejected | Added `ParseRoleRights`, name <= 64, color 0..16777215, position 1..1000 |
| 5 | New role default position was always MAX+1 | Non-operator: `level - 1`, 400 "There is no room below your own role for a new one" if < 1; operator: MAX+1 | MAX(position)+1 for everyone | Aligned |
| 6 | Role reorder accepted the same role twice | 400 "Each role can appear once" | No duplicate check | Added duplicate-id and position-range checks |
| 7 | Deleting a staff role left its assignments | `staff/roles/#role_id` deletes `StaffRoleMember` first | Deleted only `staff_roles` | Delete `staff_role_members` first |

## Follow-up items

- `Test/Spacebar.Server/contracts/admin_surface_contract.py` (test fixture, not server code): guild creation now seeds the upstream default channels, so `channels[0]` is the "Text Channels" category (type 4). The fixture now picks the first type-0 text channel via `default_channel(0)` and asserts that `POST /admin/guilds/{id}/invites` on the category still returns 400 with code 50035.
- `Spacebar.API/Admin/AdminMutations.cs` `AdminUnlinkChannel`: added `safety_alerts_channel_id=NULLIF(safety_alerts_channel_id,@c)`, matching the public channel-delete cleanup in `GuildChannels.cs` and the guild projection that carries the column (migration 0049).

## Checked, not a gap

- Rights matrix: `AdminAccess` bit numbers, `IMPLIED` (MANAGE_USERS -> VIEW_USERS/MODERATE_USERS/VIEW_MODERATION/SUPPORT_USERS, MODERATE_USERS -> VIEW_MODERATION), `ALL_RIGHTS` for OPERATOR, role rights masked with `~OPERATOR`, `STAFF_RIGHTS`, `ADMIN_PANEL_RIGHTS`, `canActOn` (self always; otherwise strictly higher level) and `canAssignRole` (strictly below) match `Rights.ts` / `StaffRoles.ts` / `adminTargets.ts`.
- `admin_surface_contract.py` passed (240 checks over 47 routes) on the build from before the concurrent `GuildRoles.cs` edit: plain-user 403s, staff-role-without-right 403s, effective-rights admission, staff hierarchy, and the MANAGE_STAFF/MANAGE_USERS gate renumbering.
- Guild, guild-resource, user-directory, system and store handlers are exercised end-to-end by the contracts below.

## Contracts (against `artifacts/admincore/bin/Spacebar.API/debug/Spacebar.Server.dll`)

| Contract | Result |
| --- | --- |
| `admin_users_config_contract.py` | PASS: 63 |
| `admin_staff_workers_contract.py` | PASS: 66 |
| `store_directory_contract.py` | PASS: 202 |
| `admin_surface_contract.py` | PASS: 241 (after the contract fix described below) |

Build: `dotnet build Spacebar.sln --artifacts-path ...\admincore` -> **Build succeeded, 0 errors** with these changes.

## Remaining `unverified:`

- `unverified:` `BadgeEndpoints.cs` admin routes diverge from upstream shapes: `GET /admin/badges` returns `{badges: []}` where upstream returns an array with `holders`; the gate is MANAGE_USERS where upstream uses VIEW_USERS for reads and OPERATOR for writes; `icon_data`, `rarity` and `details` are unsupported; extra `GET /{id}` and grant/revoke routes exist. `admin_surface_contract.py` pins the current `{badges: []}` shape, so they were left unchanged.
- `unverified:` `GET/PUT/DELETE /admin/staff/roles/{id}/members` and `GET /admin/staff/audit-log` have no counterpart under upstream `admin/staff/roles`; kept as extra surface.
- `unverified:` role reorder still returns the full list payload (roles + level + operator + assignable/grantable rights) instead of upstream's `{ roles }`; it is a superset.
- `unverified:` staff changes do not run upstream's `syncModeratorAlumni` badge sync (no alumni badge ledger in this port).
- `unverified:` store/sticker deletion does not remove CDN media (`DeleteStickerFiles` is a no-op).
- `unverified:` `/admin/stats/timeseries` `automod_actions` and `attachment_bytes` are empty series (no source tables) and `stored_bytes` is null.
- `unverified:` the `AdminCommerce.cs` comment "custom packs are not merged into the public collectibles catalogue" is stale; `store_directory_contract.py` proves custom packs do appear in `/collectibles-categories/v2`.
