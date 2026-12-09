# Permission matrix audit

Read-only audit of the native C# server against discord-oss `e9d908f3`.
No code was changed, built or committed.

- Native tree: `spacebar-cs-snapshot`
- Upstream: `D:\\Users\\Administrator\\AppData\\Local\\Temp\\opencode\\discord-oss-e9d908f3`

## Inventory (counts)

| Surface | Count | Command basis |
| --- | --- | --- |
| Upstream declarative gates (`route({ permission: ... })`) | 140 | `rg 'permission:' src/api/routes src/api/routes_toplevel` |
| Upstream handler gates (`hasThrow` / `hasWithMfa`) | 93 | `rg 'hasThrow\\(|hasWithMfa\\(' ...` |
| Upstream staff-right gates (`rights.hasThrow` / `rights.has`) | 41 | `rg 'rights\\.has(Throw)?\\(' ...` |
| Native guild authority checks (`r.Authority(...)`) | 62 | `rg 'r\\.Authority\\(' Spacebar.API/Controllers` |
| Native named guild-permission references | 135 | `rg 'GuildPerm\\.[A-Za-z]+' Spacebar.API/Controllers` |
| Native instance-right checks (`HasRight` / `.Right`) | 27 | `rg 'HasRight\\(|\\.Right\\(' ...` |
| Native admin rights filters (`AdminAccess.Gate`) | 79 | `rg 'AdminAccess\\.Gate\\(' ...` |

Upstream enforces permissions in two places: the `route()` middleware
(`src/api/middlewares/Route.ts:181-191`) and handler-level `hasThrow`/`hasWithMfa`
(`src/util/util/Permissions.ts:123-130`). Native enforces them in `GuildRequest.Authority`
(`Controllers/API/Guilds/GuildStore.cs:121-125`), `ChannelAccess`, and `AdminAccess`.

## Verified mismatches

| method+path | upstream gate | native gate | status | exact native edit (file:line) |
| --- | --- | --- | --- | --- |
| GET `/guilds/{gid}/space/widgets/hydrate` | no permission bit, but `canViewGuildSpace(...)` -> 404 "Unknown Server Hub" (`space/widgets/hydrate.ts:17-18`) | `await r.Authority(gid)` only, then returns data (`SpaceHome.cs:341`) | missing | `SpaceHome.cs:341-343`: capture the authority (`var auth = ...`), and after the row load add `if (!(row.Enabled && ((auth.Bits & GuildPerm.Guild) != 0 || row.PublishStatus == 1))) throw new GuildError(404, 0, "Unknown Server Hub");` (same predicate as `GetSpace`, lines 216-219). |
| GET `/guilds/{gid}/new-member-welcome` | `getPermission(...)`; a non-member throws `EntityNotFoundError(Member)` -> 404 `10007 UNKNOWN_MEMBER` (`new-member-welcome.ts:18`, `ErrorHandler.ts:18,62`) | `r.Authority(gid)` -> 403 `50001 Missing Access` (`SpaceHome.cs:463`) | wrong-code | `SpaceHome.cs:463`: on a non-member answer `GuildError.Member()` (404 10007) instead of `NotMember()`. Route-local helper: `if (await ChannelAccess.GuildAsync(r.Db, r.User, gid) is null) throw GuildError.Member();` before the authority check. |
| GET `/guilds/{gid}/new-member-actions` | handler explicitly `if (!member) throw UNKNOWN_MEMBER` -> 404 (`new-member-actions.ts:18`) | `r.Authority(gid)` -> 403 50001 (`SpaceHome.cs:508`) | wrong-code | Same route-local 404 mapping at `SpaceHome.cs:508`. |
| POST `/guilds/{gid}/new-member-action/{channel_id}` | handler explicitly `if (!member) throw UNKNOWN_MEMBER` -> 404 (`new-member-action/#channel_id.ts:17`) | `r.Authority(gid)` -> 403 50001 (`SpaceHome.cs:555`) | wrong-code | Same route-local 404 mapping at `SpaceHome.cs:555`. |
| POST `/guilds/{gid}/soundboard-sounds` | `CREATE_GUILD_EXPRESSIONS` (owner/no sound) else `MANAGE_EMOJIS_AND_STICKERS` + MFA (`soundboard-sounds.ts:14-16`) | `MANAGE_GUILD` OR `MANAGE_EMOJIS_AND_STICKERS`, no MFA (`GuildSoundboard.cs:104`) | wrong-bit | `GuildSoundboard.cs:104`: replace `ManageGuild` with `1UL << 43` (CREATE_GUILD_EXPRESSIONS) and add the MFA check described below. |
| PATCH `/guilds/{gid}/soundboard-sounds/{sound_id}` | same `canManage` (owner branch only for the owner's sound) | `MANAGE_GUILD` OR owner, no MFA (`GuildSoundboard.cs:136`) | wrong-bit | `GuildSoundboard.cs:136`: use `(1UL << 43) && OwnsSound(...)` for the owner branch, else `ManageExpressions` + MFA. |
| DELETE `/guilds/{gid}/soundboard-sounds/{sound_id}` | same `canManage` | `MANAGE_GUILD` OR owner, no MFA (`GuildSoundboard.cs:170`) | wrong-bit | `GuildSoundboard.cs:170`: same as PATCH. |
| PATCH `/channels/{id}` (non-thread) | `VIEW_CHANNEL` at route, then `hasThrow("MANAGE_CHANNELS")`; `hasThrow` calls `assertMfa` (`channels/#channel_id/index.ts:198,335`; `Permissions.ts:123-130`) | `r.Authority(gid, GuildPerm.Channels)`, no MFA (`GuildChannels.cs:674`) | missing (MFA) | After `GuildChannels.cs:674`, run the MFA gate for MANAGE_CHANNELS. |
| POST/PATCH/DELETE `/guilds/{gid}/roles` | `MANAGE_ROLES` + MFA (`roles/index.ts:25`, `roles/#role_id/index.ts:39,90`) | `r.Authority(gid, GuildPerm.Roles)`, no MFA (`GuildRoles.cs:64,99,170,204,243,292,347`) | missing (MFA) | Add the MFA gate after each `Authority(... Roles)` call. |
| DELETE `/guilds/{gid}/members/{id}` (kick) | `KICK_MEMBERS` + MFA (`members/#member_id/index.ts:250-253,320`) | `r.Authority(gid, GuildPerm.Kick)`, no MFA (`GuildMembers.cs:217`) | missing (MFA) | Add the MFA gate after `GuildMembers.cs:217`. |
| PATCH `/guilds/{gid}` | `MANAGE_GUILD` + MFA (`guilds/#guild_id/index.ts:44`) | `r.Authority(gid, GuildPerm.Guild)`, no MFA (`GuildEndpoints.cs:353`) | missing (MFA) | Add the MFA gate after `GuildEndpoints.cs:353`. |
| All guild routes using `Authority(...)` | non-member -> 404 `10007 UNKNOWN_MEMBER` from `getPermission` (`Route.ts:181-191`, `Permissions.ts:392`) | non-member -> 403 `50001 Missing Access` (`GuildStore.cs:123`) | wrong-code (62 call sites) | Route-by-route: where upstream does not explicitly throw `MISSING_ACCESS`, map the non-member case to `GuildError.Member()`. Do not change `GuildStore.cs:123` globally: some handlers (e.g. `theme.ts:13`) intentionally answer 403. |
| Permission mask `ALL` | `ALL_PERMISSIONS` = OR of the defined flags, bits 0..52 (`Permissions.ts:50-91`) | `GuildPerm.All = (1UL << 54) - 1`, includes undefined bit 53 (`ChannelAccess.cs:17`) | extra | `ChannelAccess.cs:17`: `(1UL << 53) - 1` (and the same literal at `AdminGuildResources.cs:434`). |

### MFA gate pattern (for every "missing (MFA)" row)

There is no shared helper yet; `StageInstances.cs:96-100` already implements the exact
upstream semantics (only when the guild `mfa_level != 0` and the caller has MFA/WebAuthn):

```csharp
var mfaRequired = await db.Guilds.Where(g => g.Id == guild).Select(g => g.MfaLevel).SingleAsync(ct);
if (mfaRequired != 0 && !await db.Users.AnyAsync(u => u.Id == user && (u.MfaEnabled || u.WebauthnEnabled), ct))
    throw new GuildError(403, 60003, "Two factor is required for this operation");
```

Extracting that into a `GuildRequest.RequireMfa(ulong permission)` and calling it after each
elevated `Authority(...)` is the smallest fix that closes all five rows. Upstream only asserts
MFA for `ELEVATED_PERMISSIONS` (`Permissions.ts:96-108`), so the helper must take the checked bit.

## Permission bit definitions

`src/util/util/Permissions.ts` vs `Controllers/API/Guilds/ChannelAccess.cs:12-20`.

- **Values match** for every named native constant: KICK_MEMBERS=1, BAN_MEMBERS=2,
  ADMINISTRATOR=3, MANAGE_CHANNELS=4, MANAGE_GUILD=5, VIEW_CHANNEL=10, MANAGE_MESSAGES=13,
  READ_MESSAGE_HISTORY=16, CHANGE_NICKNAME=26, MANAGE_NICKNAMES=27, MANAGE_ROLES=28,
  MANAGE_THREADS=34, MODERATE_MEMBERS=40.
- **DM mask matches** the recipient branch of `Permissions.finalPermission`
  (`Permissions.ts`): bits 4,6,9,10,11,14,15,16,17,18,20,21.
- **Quarantine masks match**: member flags `128|256|1024` and the
  `VIEW_CHANNEL|READ_MESSAGE_HISTORY|CHANGE_NICKNAME` restriction are both applied in
  `ChannelAccess.GuildAsync`.
- **Only divergence:** `GuildPerm.All` has the extra bit 53 (see table). Everything else is
  expressed as numeric bit shifts in controllers (`1UL << N`), which is correct but has no
  named constant, so a typo would not be caught by the compiler.

## Staff rights and staff levels

`src/util/util/Rights.ts` + `StaffRoles.ts` vs `Controllers/Admin/AdminAccess.cs`.

- **Rights bit numbers match** for all named constants (OPERATOR=0, MANAGE_GUILDS=2,
  MANAGE_MESSAGES=3, MANAGE_USERS=7, BYPASS_RATE_LIMITS=9, SEND_BACKDATED_EVENTS=42,
  CREATE_REGISTRATION_TOKENS=50, VIEW_USERS=51, MODERATE_USERS=52, VIEW_MODERATION=53,
  SUPPORT_USERS=54, MANAGE_STAFF=55, VIEW_AUDIT_LOG=56).
- **Implied rights match**: MANAGE_USERS -> VIEW_USERS|MODERATE_USERS|VIEW_MODERATION|SUPPORT_USERS;
  MODERATE_USERS -> VIEW_MODERATION (`AdminAccess.Imply`).
- **Operator expansion and role masking match**: a role's rights are `& ~OPERATOR`; an operator
  gets `AllRights`.
- **Staff levels match**: OPERATOR = infinity / `int.MaxValue`; raw staff right =
  MAX_SAFE_INTEGER / `int.MaxValue - 1`; non-staff = -1; otherwise highest role position.
- **403 shape matches**: upstream `rights.hasThrow` throws a plain 403; native admin filters
  answer 403 `{code:50013,message:"Missing Permissions"}`. The policies/stats route was already
  corrected to upstream's `{code:403,message:"You are missing the following rights ..."}`
  (`InstanceEndpoints.cs:157-161`).

## Status tally for the verified table

- wrong-code: 5 rows (4 SpaceHome routes + the 62-call-site non-member class)
- missing (MFA): 5 rows
- wrong-bit: 3 rows (soundboard create/update/delete)
- extra: 1 row (`ALL` mask bit 53)

## Coverage and remaining `unverified:`

The counts above cover every gate occurrence mechanically. The row-by-row comparison is
complete for the guild-space, soundboard, channel, role, member, guild-settings and admin
rights surfaces listed here. The following were **not** re-audited line by line in this pass:

- `unverified:` The remaining ~120 upstream `permission:` declarations outside the files
  above (automod, emojis/stickers, webhooks, invites, threads, prune, templates, discovery,
  embedded applications, bans, audit logs). Each needs the same resource-by-resource pairing.
- `unverified:` Channel-level overwrite math is shared with `ChannelAccess.ApplyOverwrites`;
  it was spot-checked (everyone -> roles -> member order, ADMINISTRATOR excluded from
  overwrite allow) but not diffed against every upstream overwrite helper.
- `unverified:` Upstream's OAuth2 `authorize.ts` MANAGE_GUILD and application-command
  permission paths.
- `unverified:` The admin dashboard's extra badge routes (native `BadgeEndpoints.cs:25-30`
  has `GET /{badgeId}` and grant/revoke routes with no upstream counterpart; reads use
  VIEW_USERS, writes OPERATOR, which matches the current rights model).
