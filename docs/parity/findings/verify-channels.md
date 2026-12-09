# Channels / permissions / DMs / calls parity sweep

Upstream discord-oss \`e9d908f3\` (pin \`5ca66ac3\`), read from
\`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss\`.
Native tree: \`spacebar-cs-snapshot\` (server-cs layout). Nothing was committed or pushed.

Owned files: \`Guilds/GuildChannels.cs\`, \`Guilds/ChannelAccess.cs\`, \`Guilds/GuildRooms.cs\`,
\`Chat/DirectMessages.cs\`, \`Chat/Calls.cs\`, \`Chat/ChatPolicy.cs\`.

## Fixed

| Feature | Upstream | Native before | Severity | Fix |
| --- | --- | --- | --- | --- |
| Guild channel list returned thread channels. | \`guilds/#guild_id/channels.ts:27,164\` filters \`THREAD_TYPES\`. | Every guild channel row. | Medium | \`ListGuildChannels\` excludes types 10/11/12. \`VisibleChannels\` is kept separately (thread-inclusive) for GUILD_CREATE/template/gateway callers. |
| Guild channel list filtered by VIEW_CHANNEL. | \`guilds/#guild_id/channels.ts:20-37\`: \`getPermission\`, then every non-thread channel; \`toJSON\` projects \`permission_overwrites\`, \`parent_id\`, forum tags. | Only viewable channels; non-member 403. | Medium | Exact upstream behavior: members and DISCOVERABLE lurkers get the full list via \`ChannelRow\`; a private-guild non-member gets \`404 10007 UNKNOWN_MEMBER\`. Contract asserts both lists, decoded overwrites, and string \`parent_id\`. |
| Voice/stage create did not seed defaults. | \`database/entities/Channel.ts:288\`. | NULL \`bitrate\`/\`user_limit\`. | Low | \`bitrate=64000\`, \`user_limit=0\` for types 2/13. |
| Category create rejected \`parent_id\`. | \`Channel.ts:305\`. | \`400 50035\`. | Low | Stores null. |
| PATCH \`topic: ""\`. | \`#channel_id/index.ts\` maps to null. | Empty string. | Low | Normalised to null. |
| PATCH kept voice-only fields off-voice. | Same route deletes \`bitrate\`/\`user_limit\`/\`rtc_region\`/\`video_quality_mode\`. | Written for any type. | Low | Removed for non-voice/stage. |
| Category overwrite propagation. | \`api/util/utility/categorySync.ts:18\`. | Children stale, no update event. | Medium | \`SyncCategoryChildren\` on channel PATCH and overwrite PUT/DELETE. |
| Automod member-flag quarantine in permissions. | \`util/util/Permissions.ts:420\` (128\|256\|1024). | Only user flag 44. | Low | Member query projects \`m.Flags\`; same mask. |
| Room letter validation order. | \`rooms/#room_id/index.ts\` letters handler. | Field error before \`CANNOT_MESSAGE_USER\`. | Low | Recipient/connected/blocked first. |
| Lurkers could not list channels. | \`Permissions.ts:392-393,421\`. | Non-member always null authority. | Medium | \`ChannelAccess.LurkerAsync\` (DISCOVERABLE, @everyone masked to VIEW\|HISTORY). |
| NEWS/COMMUNITY create gates. | \`guilds/#guild_id/channels.ts:76-90\`. | Unconditional. | Medium | \`400 50035\` with upstream allowed-type list; contracts enable the features. |
| PATCH 0<->5 conversion. | \`#channel_id/index.ts\` type block. | Any 0/5 pair, wrong code. | Medium | \`50024\` for other conversions, \`50035\` NEWS field error for 0->5 without NEWS. |
| Type 14 (\`GUILD_DIRECTORY\`). | \`Channel.ts:281-310\`. | Rejected. | Low | Admitted (20 stays rejected). |
| Group DM recipient cap. | \`users/@me/channels.ts:57-65\`; \`#channel_id/recipients.ts:114-116\`. | None. | Medium | Config limit (default 25) on create and add; code 30004 on add. |
| Group DM blocked checks. | \`users/@me/channels.ts:68\`; recipients PUT. | None. | Medium | \`403 50007\` for a blocked group participant or blocked recipient add. |
| DM create response recipients. | \`Channel.ts:446-455\` excludes the creator. | Creator included. | Low | Excluded unless note-to-self. |
| Group-DM owner transfer. | \`#channel_id/index.ts:353-359\` (50024/50013/50033). | Unsupported. | Medium | Implemented; type-1 DMs also accept name/icon. |
| DM list message-request state. | \`users/@me/channels.ts:31-49\`. | Missing. | Low | Added all four fields. |
| Call ring cap. | \`call/index.ts:20-22\`. | Constant 25. | Low | Config-driven through \`ChatPolicy\`. |
| Known channel without VIEW answered 404. | \`api/middlewares/Route.ts:191\` (\`MISSING_ACCESS\`). | Always UNKNOWN_CHANNEL. | Medium | No row -> 404 10003; row without VIEW -> 403 50001. |
| Delete did not clear \`safety_alerts_channel_id\`. | Guild column (migration 0049). | Cleared five other pointers only. | Medium | Added; contract seeds six pointers and asserts they clear. |
| Rate-limit body code in rooms. | Bare \`HTTPError(429)\`; lambert exposes 429 as \`code\`. | \`code:0\`. | Low | \`code:429\`. |
| Channel icon upload. | \`#channel_id/index.ts:385\` \`handleFile('/channel-icons/:id', icon)\`. | Rejected / ignored. | Medium | \`icon\` on PATCH (guild and DM/group DM) through \`AccountEndpoints.SaveGuildImage\`, project hash, null clears; contract asserts hash round-trip. |
| Nested living-room field errors. | \`rooms/#room_id/index.ts\` readPosition/readSeat \`FieldErrors\`. | Flat \`50035\` message. | Low | Room connect/update return \`errors.<field>._errors\` with \`BASE_TYPE_CHOICES\`. |

## Contracts

Final build: \`dotnet build Spacebar.sln -m:1 --artifacts-path D:\Users\Administrator\AppData\Local\Temp\opencode\artifacts\channels\`
-> **Build succeeded, 0 errors**. DLL: \`...\artifacts\channels\bin\Spacebar.API\debug\Spacebar.Server.dll\`.
Disposable \`ZircordCheck<random>\` LocalDB hosts only.

| Contract | Result |
| --- | --- |
| \`app_channels_contract.py\` | **PASS: 76** |
| \`guild_depth_contract.py\` | **PASS: 173** |
| \`chat_depth_contract.py\` | **PASS: 82** |
| \`calls_search_contract.py\` | **PASS: 60** |
| \`user_safety_contract.py\` | **PASS: 84** |
| \`gateway_room_disconnect_contract.py\` | **PASS: 18** |
| \`chat_contract.py\` | Helper module (\`capture_chat\`), no \`__main__\`; exits 0. |

\`gateway_room_disconnect_contract.py\` and \`chat_depth_contract.py\` intermittently hit gateway close **4009
"Session timed out"**: they hold a socket open without heartbeats through long HTTP phases, and native closes
45 s after the last heartbeat exactly like \`src/gateway/util/Heartbeat.ts:8\`. Timing flake under load, not parity.

## Remaining \`unverified:\` / known divergences

- \`unverified:\` DM spam and quarantine gating: \`src/api/util/utility/spamGuard.ts:221\` \`checkContactSpam\` and \`src/api/util/utility/quarantine.ts:82\` \`enforceQuarantineDm\` (RateLimit table, automod policy, exemptions), and the paused-DM incident check \`src/api/routes/users/@me/channels.ts:78-89\`. Not ported.
- \`unverified:\` Group-DM system messages: \`Channel.sendSystemMessage\` for RECIPIENT_ADD/REMOVE (\`src/database/entities/Channel.ts:499-502\`, \`src/api/routes/channels/#channel_id/recipients.ts\`) and name/icon change (\`src/api/routes/channels/#channel_id/index.ts:423+\`). Owner transfer sends none upstream. Not ported.
- \`unverified:\` \`rtc_region\` (no \`channels.rtc_region\` column) and call region: upstream uses \`regions.default\` (\`src/database/voice/PrivateCalls.ts:39-42\`); native call payloads still say \`"spacebar"\`.
- \`unverified:\` Media channels have no feature gate upstream either: \`guilds/#guild_id/channels.ts:76\` gates only NEWS/COMMUNITY and \`:86\` only lists forum/media as allowed.
- \`unverified:\` \`Spacebar.API/Admin/AdminMutations.cs\` clears guild channel pointers on delete but is outside this slice and was not updated for \`safety_alerts_channel_id\`.
