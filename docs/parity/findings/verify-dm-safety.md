# DM safety / message-request / MFA catch-all

Upstream: discord-oss `e9d908f3` (tree read at `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`).
Native: `spacebar-cs-snapshot`. Nothing committed.

## Fixed

| Feature | Upstream | Native | Notes |
| --- | --- | --- | --- |
| Paused-DM incident on DM open | `src/api/routes/users/@me/channels.ts:71-94` reads `guilds.incidents_data.dms_disabled_until` and refuses a non-friend DM with 403 unless the caller has KICK/BAN/MODERATE/MANAGE_GUILD | `Spacebar.API/Controllers/API/Chat/DirectMessages.cs` `CheckDmCreation` reads the native `dbo.guild_raid_state.dms_paused_until` (there is no `guilds.incidents_data` column) for shared guilds | Same 403 text |
| Contact spam on DM create | `spamGuard.checkContactSpam` | `InstanceAutomod.CheckDmAsync` (single-target: only for a new non-friend conversation; group: every target), 429 `40003` on a blocking action | Does not yet cover quarantine |
| Group-DM recipient system messages | `Channel.ts:500` RECIPIENT_REMOVE; `recipients.ts:140` RECIPIENT_ADD (types 1/2) | `DirectMessages.cs` `DmSystemMessage` inserts the type row, advances `last_message_id`, saves mentions and dispatches MESSAGE_CREATE | Not emitted when the group is deleted |
| members-search global_name | `members-search.ts:59` names() = nick/username/global_name | `GuildClientRemainder.cs` `MembersSearch` loads id -> `JSON_VALUE(users.data,'$.global_name')` and `NamesOf` includes it | |
| Email change verified policy | `users/@me/index.ts:146` sets `verified = false` on every email change | `UserEndpoints.cs` used to set `defaults_user_verified` | The verification mail now also sends on the default policy |
| DM greet | `channels/#channel_id/greet.ts`: exactly one sticker; `message_reference` optional, and without it only a DM is valid; `markDirectMessageStarted` clears HAS_ONLY_SYSTEM_MESSAGES (1<<23) and re-emits the private channel | `MessageWrites.SendMessage`: the reference is no longer required, a guild greet without one is 50024, and `MarkDirectMessageStarted` runs on every 1:1 DM message | `channel_extras_contract` asserts the 50024 path; `chat_depth_contract` seeds flag 1<<23 and asserts it is cleared |
| Klipy proxy HEAD / busy text | `KlipyProxy.ts:13` "Media capacity is busy"; `:61` HEAD sends headers and no body | `ExternalMediaRoutes.cs` maps GET+HEAD, forwards HEAD, and uses the upstream wording per proxy | |

## Route surface

- `PUT/DELETE /api/channels/{channel_id}/recipients/@me` now have literal registrations (they previously matched only the `{userId}` template). The handler is the same `ChangeRecipient`; `chat_depth_contract` already exercises consent 1, consent 2 and close.
- `POST /api/auth/mfa/:authenticator_type` is already registered by `Spacebar.API/Extras/AuthExtras.cs` (regex fallback excluding the four literal types). This pass did not add a second registration; `auth_remainder_contract` asserts a bad ticket is 60006 and unknown/password types are 60008.

## Round 2

- **Quarantine**: `Chat/DmSafety.cs` reads `instance_automod_config` (`quarantine.enabled/hours/allowLinks/allowAttachments/allowEmbeds/maxMentions/maxDms`, upstream defaults, disabled unless explicitly enabled) and `automod_user_state.quarantine_cleared_at`. `EnforceQuarantineMessage` runs in `SendMessage` (links/files/embeds/mentions, 400 `200000`); `EnforceQuarantineDm` runs from `CheckDmCreation` (429 `40003`). Asserted by `user_safety_contract`.
- **DM raid**: `SendMessage` calls `RaidProtection.OnDmSentAsync` once per 1:1 DM for every mutual guild; the raid branch now stamps `members.unusual_dm_activity_until = now + 24h` (upstream `safety.ts recordGuildMemberDm`).
- **Mention raid**: `RaidProtection.OnMentionSpamAsync` ports `recordMentionSpam` (distinct accounts in the window, `raid_incidents` row, `AUTO_MODERATION_MENTION_RAID_DETECTION`); `MessageWrites` calls it when the guild automod mention trigger fires.
- **Member source columns**: `0063_member_search_sources.sql` adds `unusual_dm_activity_until datetime2(6) NULL`, `source_invite_code nvarchar(32) NULL`, `join_source_type int NULL` (upstream `Member.ts:125,128,177`). `AddMember` writes the invite code/source, @me joins pass 1, and `MembersSearch` filters and projects them. Asserted by `guild_depth_contract`.
- **toLegacy**: `UserSettings.ApplyLegacyOnly` adds `activity_restricted_guild_ids`, `activity_joining_restricted_guild_ids`, `allow_activity_party_privacy_friends/voice_channel`, `passwordless`, `view_nsfw_commands` and proto `guildFolders` (folders + positions). Asserted by `user_safety_contract`.
- **preload-messages**: `MessageFeeds.Preload` now keeps the newest message when it is non-ephemeral or its `interaction_metadata.user_id` is the requester, and `LoadMessages` has an opt-in for that one selected ephemeral row. Asserted by `chat_depth_contract`.

## Still open / unverified

- `unverified:` Quarantine enforcement (`quarantine.ts`, `enforceQuarantineDm`) is not wired. The native `automod_user_state.quarantine_cleared_at` column exists, but there is no request-path check for new accounts.
- `unverified:` Mention raids / `recordMentionSpam` / `OnDmSentAsync` call sites. `RaidProtection.OnDmSentAsync` still has no caller; the paused-DM read above covers the pause side only.
- `unverified:` `?format` video-frame extraction. Native has no video decoder or ffmpeg; returning the original video would not match upstream, which returns a JPEG frame or 415.
- `unverified:` automod trigger 3 still uses `AutomodEnforcer.EvaluateSpam` / `InstanceAutomod` instead of upstream's `SpamDetector` (a full class port was out of scope here).
- `unverified:` members-search `unusual_dm_activity_until`, `source_invite_code`, `join_source_type`: no member columns exist.
- `unverified:` `UserSettings.toLegacy` still omits activity restricted guilds, party-privacy flags, `passwordless`, `view_nsfw_commands` and proto guild folders.
- `unverified:` interaction-token follow-up attachments/polls (still 501; owned by another worker now).
- `unverified:` DM/mention raid detection has no contract assertion: the default thresholds (10 DMs, 5 accounts) would need many fixture accounts, and `RaidProtection` caches its config for five minutes so a test cannot lower them after the first guild join.
- `unverified:` `members.inviter_id` / `integration_type` are still not stored (`members-search.ts` returns them through `toSupplementalMember`); only the three columns named by the round-2 scope were added.
