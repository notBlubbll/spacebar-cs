# Members, roles and join-flow parity sweep

Upstream reference: discord-oss `e9d908f3` (`5ca66ac3` is an ancestor). Tree read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`. Everything below is in
`spacebar-cs-snapshot`; nothing was committed or pushed, and the old-layout tree was not touched.

Owned files audited: `Guilds/GuildMembers.cs`, `Guilds/GuildRoles.cs`, `Guilds/JoinRequests.cs`,
`Guilds/Onboarding.cs`, the member-verification handlers in `Guilds/GuildExtras.cs`, and
`Community/Invites.cs`.

## Root cause of the `POST /guilds/{id}/roles` 409

The role write itself was fine; the ROLE_CREATE audit row was not. `GuildRoles.AuditRole` wrote the
role snowflake into `dbo.audit_logs.target_id`, and `0001_schema.sql` had
`fk_audit_log_target_user_id` on that polymorphic column. SQL Server raised **547** (FK violation),
which `GuildEndpoints.Map` turns into **409 Conflicting guild operation**. Upstream's
`audit_logs.target_id` has no FK. Migration `Spacebar.DbModel/Sql/0048_audit_log_target_fk.sql`
(dropping that FK) fixes it; `AuditRole` now stores the role id in `target_id` exactly like upstream.

## Fixed in this pass

| Area | Upstream | Native before | Fix |
| --- | --- | --- | --- |
| Role create/update/delete audit | `AuditLog.log` ROLE_CREATE/UPDATE/DELETE (30/31/32) with `AuditLog.diff` over name/permissions/color/colors/hoist/mentionable/icon/unicode_emoji | No audit rows | Added `AuditRole` (`GuildRoles.cs`). |
| `PATCH /guilds/{id}/roles` (reorder) | `authorizeRolePositions`, direct `Role.update` per entry, answers **all** guild roles ordered by position, emits GUILD_ROLE_UPDATE for every body role | Shifted neighbours via `MoveRole`, answered only changed roles, duplicate id was 400 | Direct position assignment, duplicate id -> 403, returns all roles (`GuildRoles.cs`). |
| Role permission authorization | `authorizeRolePermissions`: non-owner may only *add* bits they hold; removing bits is unrestricted | Masked requested bits with the actor's, and used XOR (rejected removals) | Added `AuthorizeRolePermissions` used by create and edit (`GuildRoles.cs`). |
| `DELETE /guilds/{id}/roles/{id}` for @everyone | plain 400 "You can't delete the @everyone role" | 403 | 400 (`GuildRoles.cs`). |
| `PATCH /guilds/{id}/roles/{roleId}/members` | `member_ids` <= 30 numeric strings, add-only, responds 200 with `{member_id: member}` | No cap, also removed roles, responded 204 | Rewritten to the upstream shape (`GuildRoles.cs`). |
| Member GET / list / search | GET member and list strip the implicit @everyone role; search is a case-insensitive *prefix* on username/global_name/nick ordered by `joined_at` | @everyone leaked; search was a substring match ordered by id | `MemberRoleIds` filter; prefix `LIKE ... ESCAPE` + `ORDER BY joined_at` for search (`GuildMembers.cs`). |
| Member PATCH audit | MEMBER_UPDATE (24) diff of nick/mute/deaf/timeout, MEMBER_ROLE_UPDATE (25) $add/$remove | None | `AuditMemberUpdate` / `AuditMemberRoles` (`GuildMembers.cs`). |
| Member PATCH timeout | a timestamp in the past is stored as null | Stored the past timestamp | `until > now ? until : null` (`GuildMembers.cs`). |
| Member PATCH / role PUT-DELETE events | GUILD_MEMBER_UPDATE roles exclude @everyone | Included @everyone | Filtered in `EditMember` and `AssignRole` (`GuildMembers.cs`). |
| Member kick audit | MEMBER_KICK (20) | None | `AuditMemberAction` in `RemoveMember` (`GuildMembers.cs`). |
| Member role PUT/DELETE audit | MEMBER_ROLE_UPDATE (25) | None | Added to `ChangeMemberRole` (`GuildMembers.cs`). |
| `PUT /guilds/{id}/members/@me` for an existing member | Returns the hydrated guild (no DISCOVERABLE/ban re-check) | 404 unless DISCOVERABLE, then 400 "Already a member" | Early hydrated-guild return (`GuildMembers.cs`). |
| Invite join expiry | `Invite.isExpired()` deletes the invite and answers UNKNOWN_INVITE (also for group DMs and apply guilds) | Not checked on the apply/group paths | Checked before the guild/group branches (`Invites.cs`). |
| Invite join as an existing member | Grants the invite's roles, returns the invite with `new_member:false`, does not bump `uses` or post the welcome message | 400 "Already a member" | Implemented (`Invites.cs`). |
| Invite creation with `role_ids` | `getRoleAuthority` requires MANAGE_ROLES | Position check only | `GuildPermission(guild, MANAGE_ROLES)` in `ValidateInviteRoles` (`Invites.cs`). |
| Guild ban CRUD | `bans.ts`: list default/max 1000 with before/after cursors, owner self-ban 403 vs banning the owner 400, `delete_message_seconds` purges messages, voice state and primary guild tag are cleared, MEMBER_BAN_ADD audit carries `delete_member_days` | Routes existed in `Community/Moderation.cs` but list had no cursors/1000 cap, owner target was 403, and a single ban did not delete messages or clear voice/tag | Extended `Moderation.cs`; contract checks added to `guild_depth_contract.py`. |
| Member-verification `version` | `new Date().toISOString()` | `DateTime.UtcNow.ToString("o")` (7 fractional digits) | Millisecond ISO form (`GuildExtras.cs`). |
| `GET /guilds/{id}/member-verification` with no configured form | 200 with `{version:null, form_fields:[], description:null}` | 404 `10068` | Default document 200 (`GuildExtras.cs`); `onboarding_contract.py` updated to assert it. |

## Files changed

- `Spacebar.API/Controllers/API/Guilds/GuildMembers.cs`
- `Spacebar.API/Controllers/API/Guilds/GuildRoles.cs`
- `Spacebar.API/Controllers/API/Guilds/GuildExtras.cs` (member-verification only)
- `Spacebar.API/Controllers/API/Community/Invites.cs`
- `Spacebar.API/Controllers/API/Community/Moderation.cs` (guild ban list pagination/limit, owner status codes, message/voice/tag cleanup, audit options)
- `Test/Spacebar.Server/contracts/guild_depth_contract.py` (non-member 403 and ban CRUD assertions)
- `Test/Spacebar.Server/contracts/onboarding_contract.py` (member-verification default document)

`JoinRequests.cs` and `Onboarding.cs` were audited against their upstream files and needed no change.

## Contracts

Run against the DLL built from this tree (`dotnet build Spacebar.sln --artifacts-path ...\artifacts\members`,
**0 errors**) after `0048_audit_log_target_fk.sql` was applied:

- `automod_policy_contract.py`: **PASS: 118** (was failing at `POST /guilds/{id}/roles` 409).
- `join_requests_contract.py`: **PASS: 57**.
- `onboarding_contract.py`: **PASS: 38**.
- `guild_depth_contract.py`: **PASS: 173** (154 + 6 non-member 403 assertions + 13 ban CRUD assertions).
- `latest_parity_routes_contract.py`: **PASS**.
- `admin_surface_contract.py`: **PASS** in the latest run (an earlier run failed at `POST /admin/guilds/{id}/invites` because the contract picked `guild["channels"][0]`, a category; fixed contract-side by another worker).
- `soundboard_contract.py`: **PASS**.

Manual disposable-host exercise: role create x2, role PATCH, role DELETE, channel create/PATCH,
`POST /guilds/{id}/bulk-ban/v2` and guild DELETE all returned their expected status with no 409.

## Checked, not a gap

- Non-member access to the member-scoped routes already answers **403 `50001` Missing Access**
  (not 404) for `GET /guilds/{id}/members`, `GET/PATCH/DELETE /guilds/{id}/members/{id}`,
  `PATCH /guilds/{id}/members/@me`, member role PUT/DELETE and `PATCH /guilds/{id}/roles/{id}/members`;
  unknown ids only 404 once the caller is a member. Probed against a disposable host and now asserted
  in `guild_depth_contract.py`.

## Remaining gaps / `unverified:`

- Guild ban CRUD lives in `Community/Moderation.cs` (not absent as first reported): `GET /bans`, `GET /bans/search`, `GET/PUT/DELETE /bans/{user_id}` and `POST /bulk-ban`. `unverified:` the DELETE handler still filters self-bans out before deleting (upstream deletes the row it finds), and the MESSAGE_DELETE_BULK permission filter for a single ban reuses `VIEW_CHANNEL` like bulk-ban-v2.
- `PUT /guilds/{id}/members/@me?lurker=true` (temporary guild preview: GUILD_CREATE with empty members and `joined_at:null`) is not implemented. `unverified:` no contract.
- Group-DM invite join returns the raw invite row rather than the public invite JSON, does not enforce `maxGroupDmRecipients`, and does not send the RECIPIENT_ADD system message. `unverified:` `guild_depth` only asserts `channel_id`.
- Guild invite join returns the raw invite row (plus `new_member`) instead of `Invite.toPublicJSON()`. `unverified:` no contract asserts the full key set.
- `POST /guilds/{id}/roles` shifts only roles at/above the requested position; upstream shifts every non-@everyone role. `unverified:` no contract.
- `DELETE /guilds/{id}/roles/{id}` renumbers later positions; upstream leaves the gap. `unverified:` no contract.
- `PATCH /guilds/{id}/members/{id}` profile route returns the full member row, while upstream `profile/index.ts` returns `profileMetadata(member)` and handles collectibles/effect ids. `unverified:` no contract.
- Timeout also disconnects the member from voice upstream (`VoiceChannels.move(..., null)`); the native handler does not. `unverified:` no contract.
- `GET /guilds/{id}/onboarding` upstream does not require membership; native calls `Authority` (403 for a non-member). `unverified:` no contract.
- `PUT /guilds/{id}/requests/@me` on a non-apply guild echoes `[]` when `form_fields` is omitted; upstream falls back to the stored member-verification form fields. `unverified:` no contract.
- Member projection lacks upstream's `unusual_dm_activity_until`, per-member `avatar_decoration_data`, `collectibles` and `display_name_styles` columns (schema difference). `unverified:` serialization shape only.
