# Subagent batch: channels / members / media / invites / roles closing pass

Upstream discord-oss `e9d908f3` (pin `5ca66ac3`), read via raw GitHub fetch.
Native tree: `spacebar-cs-snapshot`. Nothing committed or pushed. Disposable `ZircordCheck*` LocalDB only.
Build: isolated worktree at HEAD + this pass's files, `--artifacts-path ...\artifacts\subagent-verify` -> **0 errors**.

## Closed

| # | Item | Upstream | Native change |
| --- | --- | --- | --- |
| 1 | `channels.rtc_region` | `src/api/routes/channels/#channel_id/index.ts:407-412` deletes it off voice/stage | Migration `0071`; `Channel.RtcRegion`; `GuildChannels` select/create/patch; removed for non-voice on PATCH. `Media/VoiceEndpoint.cs` untouched. |
| 2 | Group-DM name/icon system messages | `#channel_id/index.ts:423-430`; `Channel.sendSystemMessage` (`src/database/entities/Channel.ts:527`) | `GroupDmSystemMessage` posts type 4 (content = new name) / type 5 after CHANNEL_UPDATE. |
| 3 | `?format` video | `src/api/middlewares/ExternalProxy.ts`; `src/cdn/routes/attachments.ts:141-156` | No decoder: video answers **415 "Unable to render a preview frame"**; images keep proxying. Both asserted in `cdn_contract.py`. |
| 4 | `members.inviter_id` / `integration_type` | `src/database/entities/Member.ts:143`, `toSupplementalMember`; `members-search.ts` | `0071` guarded `integration_type`; inviter stored on invite join; supplemental projection returns both. |
| 5 | Lurker guild preview | `guilds/#guild_id/members/#member_id/index.ts:459-491` | `PUT /guilds/{id}/members/@me?lurker=true`: GUILD_CREATE with `members:[]`, `joined_at:null`, no membership row. |
| 6 | Group-DM invite join | `src/api/routes/invites/index.ts` `joinGroupDm` | Enforces `limits_channel_maxGroupDmRecipients` (30004), reopens closed recipients, sends RECIPIENT_ADD authored by the inviter, returns public invite JSON. |
| 7 | Guild invite join JSON | same POST route: `{...invite.toPublicJSON(), new_member}` | Returns the public invite document (apply path keeps `show_verification_form`/`join_request`). |
| 8 | Role positions | `guilds/#guild_id/roles/index.ts` POST; `roles/#role_id/index.ts` DELETE | Create shifts **every** non-@everyone role +1 and no longer caps to the count; delete leaves the gap. |
| 10 | Timeout disconnects voice | `members/#member_id/index.ts:352` `VoiceChannels.move(..., null)` | `MoveVoiceMember(..., null)` when the stored timeout is in the future and no explicit move was requested. |
| 11 | Onboarding GET without membership | `guilds/#guild_id/onboarding.ts` GET is `route({})` | Replaced `Authority` with a guild-existence probe. |
| 12 | `requests/@me` form fallback | `guilds/#guild_id/requests/@me.ts` PUT | Omitted `form_fields` uses the stored `member_verification.form_fields`. |
| 13 | Member projection | `src/schemas/api/users/Member.ts` `PublicMemberProjection` | `MemberSelect` projects `unusual_dm_activity_until`, `avatar_decoration_data`, `collectibles`, `display_name_styles` (columns already existed; no `0071` column needed). |
| 14 | Ban DELETE | `guilds/#guild_id/bans.ts` DELETE deletes by (guild,user) | Removed the executor/self-ban filter. MESSAGE_DELETE_BULK stays VIEW_CHANNEL, matching `src/gateway/listener/listener.ts:675-689`. |
| 16 | Raid-paused invite join | `src/api/routes/invites/index.ts` `invitesPaused` | Non-member join refused `403 {code:0,message:"Invites to this server are paused."}`; reads `guild_raid_state.invites_paused_until` and `guild_incident_actions.invites_disabled_until`, then `RaidProtection.AreInvitesPaused`. |
| CH-08 | Follower webhook delivery | announcement crosspost route | `channel_extras_contract.py` follows a NEWS channel, crossposts, and asserts the webhook copy in the destination. |
| GM-16 | Per-member decoration/collectibles/styles | `PublicMemberProjection` | Same as 13; columns exist (0063/0001), so no `0071` column was added. |
| GM-02 | Boost update paths | `src/database/entities/Guild.ts:421` | Audited writes: the only `premium_tier` writer outside guild create is the explicit admin override (`AdminGuilds.cs:343`). Store purchases do not write the guild row. No forced-default regression. |

## Verified already closed

| # | Item | Evidence |
| --- | --- | --- |
| 15 | Non-member access to an existing channel is 403 `MISSING_ACCESS` | `Route.ts:191`; `GuildChannels.RequireChannel` already maps known channel + no VIEW to `GuildError.NotMember()` (403 50001); asserted in `app_channels_contract.py:149-154`. |

## Blocked

- **#9 profile route / collectibles-effect ids**: the pinned upstream `e9d908f3` tree has **no** `profileMetadata` symbol and no profile route or profile utility (`src/**/profile*` is absent). The member PATCH (`members/#member_id/index.ts:219-313`) is where upstream handles `collectibles`, `display_name_effect_id`/`font_id`/`colors` and `avatar_decoration_sku_id`; its response is the member object (`:355-405`), not a `profileMetadata`. Native needs a `Collectibles` SKU lookup plus a member-profile projection to port that; no contract asserts it yet.
- **#3 attachment framing** is closed as the 415 failure path only (no native video decoder), exactly as requested.

## Contracts

Run against the isolated build (`--artifacts-path ...\artifacts\subagent-verify`), disposable `ZircordCheck*` LocalDB.

| Contract | Result |
| --- | --- |
| `guild_depth_contract.py` | **PASS: 203** |
| `chat_depth_contract.py` | **PASS: 89** |
| `guild_extras_contract.py` | **PASS: 84** |
| `join_requests_contract.py` | **PASS: 59** |
| `app_channels_contract.py` | **PASS: 76** |
| `channel_extras_contract.py` | **PASS: 86**, then the pre-existing rate-limit sub-check fails: `e2ee_channel` bucket is absent at HEAD (`git grep e2ee_channel HEAD` finds nothing), unrelated to this batch |
| `cdn_contract.py` | **PASS: 146, 17 failed** -- all pre-existing badge/sticker/wumpus/upstream-fetch gaps (the new `?format` checks pass) |
| `route_coverage.py --strict --mounted` | **359/359** |
| `route_coverage.py --strict --discord-oss` | **849/849** |

| `user_safety_contract.py` | **failed at line 269**: a DM message is accepted (200) where the message-request gate should refuse 400. The gate lives in the message-send path, outside this batch, and fails at HEAD. |

Harness fixes needed to run `join_requests_contract.py` here: grant the interactive user access to the Python temp directory (LocalDB's filtered token cannot use the inherited Administrators ACE), and build the seeded `member_verification` JSON with `CHAR(34)` because `sqlcmd -Q` mangles double quotes on Windows.

## Follow-up batch: with_guild and bulk join-request actions

Upstream clone `discord-oss-e9d908f3`. Isolated build at HEAD `80aa07f` + this pass's files -> **0 errors**.

| Item | Upstream | Result |
| --- | --- | --- |
| `?with_guild=true` | `src/api/routes/guilds/#guild_id/member-verification.ts:31-37` -- the only occurrence in the pinned tree (not the member list/search). | Already implemented in `Guilds/GuildExtras.cs:73-87` (invite-guild fields + both approximate counts). Strengthened `guild_depth_contract.py` to assert the guild name, a `features` list and `approximate_presence_count`. |
| Bulk join-request action | `src/api/routes/guilds/#guild_id/requests/index.ts:44-49` PATCH -> `src/api/util/utility/joinRequests.ts` `bulkActionJoinRequests`; schema `GuildJoinRequestBulkActionSchema` = `{ action }`. | Already implemented (`JoinRequests.cs` `BulkActionRequests`, `PATCH /guilds/{id}/requests`, `KICK_MEMBERS`, best-effort per row, 204). Tightened it to reject extra body keys (no `rejection_reason`) exactly like the upstream schema. `join_requests_contract.py` now covers a bulk REJECTED batch and the 400 for an extra key. |

Contracts: `join_requests_contract.py` **PASS: 65** (was 59); `guild_depth_contract.py` **PASS: 204**;
`guild_extras_contract.py` **PASS: 84**; `route_coverage --strict --mounted` **359/359**,
`--strict --discord-oss` **849/849**. The route table reports a duplicate
`GET /api/scheduled-maintenances/upcoming.json` registration introduced by a concurrent worker's
`StubCosmetics` change (not this batch).

## MFA hook on member kick

`Guilds/GuildMembers.cs` `RemoveMember` now calls `if (!self) await r.RequireMfa(gid, GuildPerm.Kick);`
after the authority check, matching `src/api/routes/guilds/#guild_id/members/#member_id/index.ts:520`.
`GuildRequest.RequireMfa` is the `GuildStore.cs` helper; `GuildMfa.RequireAsync` only gates elevated
permissions and throws `403 {code:60003,"Two factor is required for this operation"}` when the guild
`mfa_level` is raised and the caller has no MFA/WebAuthn.

| Check | Result |
| --- | --- |
| `guild_extras_contract.py` (kick without MFA -> 60003) | **PASS: 89** |
| `admin_surface_contract.py` | **PASS: 254** |
| `route_coverage --strict --mounted` | **359/359** |
| `route_coverage --strict --discord-oss` | **849/849** |
| `guild_depth_contract.py` | blocked by a pre-existing SQL error 334 in the image-sweep triggers (500 at `/mfa/finish`), owned by the jobs worker; the kick-MFA assertion is also present there for the rerun |
