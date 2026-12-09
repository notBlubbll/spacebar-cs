# Messages and chat extras parity sweep

Upstream reference: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c` (`5ca66ac3` ancestor).
Tree: `spacebar-cs-snapshot` (server-cs layout). Nothing was committed.

Owned files audited: `MessageWrites.cs`, `MessageReads.cs`, `MessageProjection.cs`,
`MessageAttachments.cs`, `MessageComponents.cs`, `MessageFeeds.cs`, `ReactionsAndPins.cs`,
`Polls.cs`, `ThreadsExtra.cs`, `ThreadArchiver.cs`, `ScheduledMessages.cs`, `SavedMessages.cs`,
`SearchTabs.cs`, `AnnouncementMessages.cs`, `ChatLinkPreviews.cs`, `ChatEndpoints.cs`.

## Fixed in this pass

| Feature | Upstream | Native before | Contract | Fix |
| --- | --- | --- | --- | --- |
| Send absolute rate limit counted every author in the channel | `messages/index.ts` `Message.count({channel_id, author_id: req.user_id, ...})` | `MessageWrites.cs` counted `channel_id` only, so one busy sender throttled everyone | none | Added `author_id=@u` to the count. |
| `nonce` dedupe had no recency window | `messages/index.ts` requires `timestamp > now-5min` | `MessageWrites.cs` matched any older message with the same nonce | none | The probe result is accepted only when the row is within five minutes. |
| Pin/unpin permission | `messages/pins/index.ts`: `MANAGE_MESSAGES` only for guild messages; DMs need only VIEW | `ReactionsAndPins.cs` required permission bit 51 for every channel, including DMs | `chat_depth_contract` | Guild messages now require `MANAGE_MESSAGES`; DMs require none (channel view was already checked). |
| `GET reactions/{emoji}` on an emoji with no reaction | `reactions.ts` answers `[]` | `ReactionsAndPins.cs` threw 404 Unknown reaction | none | Returns `[]`; a missing message still throws Unknown Message. |
| `MESSAGE_REACTION_ADD`/`REMOVE` payload | `reactions.ts`: `type`, `burst`, `burst_colors`, `message_author_id` (add) | `ReactionsAndPins.cs` omitted `burst`, `burst_colors` and `message_author_id` | `chat_depth_contract` (add/clear) | Added `type=0`, `burst=false`, `burst_colors=[]` and the author id on add; `burst=false` on remove. |
| Reminder cap when a bookmark is turned into a reminder | `saved-messages/#channel_id/#message_id.ts`: checks whenever `due_at` appears | `SavedMessages.cs` checked only for a brand-new row | none | The cap is checked when the row is new **or** previously had no `due_at`. |
| `GET messages` channel-type gate | `messages/index.ts`: forum/media answer `[]`; store/category/directory throw 400 via `isTextChannel` | `MessageReads.cs` listed any channel the caller could view | `chat_accounts_extra_contract` | Forum/media return an empty array; type 4/6/14 return 400 `not a text channel`. |
| `POST preload-messages` oversize error | `preload-messages.ts` sends `{code:400, message:"Cannot preload more than N channels at once."}` | `MessageFeeds.cs` sent code 50035, "Too many channels to preload" | none | Exact code and message. |
| `GET messages/search` response and paging | `MessageSearch.ts`: limit default 25, offset 0..5000 validated, case-insensitive sort, `id` min/max, count capped at 10000, response has `analytics_id`/`doing_deep_historical_index`/`threads`/`members` | `MessageReads.cs`: default 50, `int.MaxValue` offset, case-sensitive sort, timestamp min/max, no cap, only `{messages,total_results}` | `calls_search_contract` (tabs) | Matched all of those. |
| Search-tabs paging validation | `searchMessages` rejects (422) instead of clamping; count capped | `SearchTabs.cs` clamped limit/offset, timestamp min/max, uncapped count | `calls_search_contract` | Strict limit/offset errors, `id` comparisons, 10000 cap. |
| Send channel types | `Channel.isWritable`: category/forum/media/directory are not writable; stage/voice/news/store/text/threads/DMs are | `MessageWrites.cs` rejected type 4 and 13, accepted 6/14/15/16 | none | Rejects 4/14/15/16 with `Cannot send messages to channel of type N`. |
| Poll channel types | `isTextChannel(channel.type)` | `Polls.cs` allowed only 0/1/2/3/5/10/11/12 (rejected stage 13, allowed nothing else) | none | Rejects only store/category/forum/directory (4/6/14/15). |
| Missing `DELETE /api/channels/{channel_id}/threads/ack` | Documented in `openapi.json` (`AcknowledgeDeleteSchema`, 204). No TS handler exists in the checked-out reference, so the shape is taken from the spec and the sibling `DELETE .../messages/ack`. | No route. | `chat_depth_contract` + `route_coverage --strict` | `ThreadsExtra.cs` `AckThreads`: requires version 2 / `read_state_type` 0, deletes the caller's read states for every type 10/11/12 child of the parent (single EF DELETE on the request connection), returns 204. Added the fixture entry and a create-thread / send / ack / assert-read-state check. |

## Gaps found, not fixed

| Feature | Upstream | Native | Severity |
| --- | --- | --- | --- |
| Burst (super) reactions | `reactions.ts` keeps `burst_user_ids`/`burst_colors`, honours `type`/`burst` query and the `/:emoji/:type/:user_id` delete, emits `burst:true`. | `ReactionsAndPins.cs` stores one flat `user_ids` list; the burst delete route is registered but is treated as a normal delete; events always say `burst:false`. | Medium |
| Search filters | `MessageSearch.ts`: multi-word content (all words), `has` (link/embed/file/image/video/sound/sticker/poll/forward/snapshot), `author_type`, `mention_everyone`, `pinned`, `include_nsfw`, searchable message types. | Native GET search and tabs support content substring, author, mentions, min/max only. | Medium |
| Send-path safety guards | `assertNoHarmfulLinks`, `enforceQuarantine`, `checkSpam` run on create (and edit where applicable). | `MessageWrites.cs` calls automode only; the scam list is stored by `ScamListRefresh` but never consulted on send, and spam/quarantine are not applied (spam automod trigger is also a stub). | Medium |
| Scheduled message JSON | `ScheduledMessages.ts` `scheduledMessageJSON`: `{user_id, scheduled_message_id, send_at_timestamp, state, create_args, attachment_uploads, message_preview}`. | `ScheduledMessages.cs` returns `{id, scheduled_message_id, user_id, channel_id, send_at, scheduled_timestamp, content}`. | Medium |
| Scheduled delivery checks | `sendScheduledMessage` re-checks VIEW/SEND, rights, writability, DM block and automod at delivery. | `DeliverScheduled` writes directly (creation-time checks only). | Low |
| Components from non-bots | `messages/index.ts` and the edit route reject components unless `req.user_bot`. | Accepted for everyone. `automod_components_contract` deliberately sends a menu as a normal member and expects 200, so this is a recorded intentional divergence, not changed. | Low (by contract) |
| Button validation | `ComponentValidation.ts`: style 1..5, link buttons need an HTTP(S) `url` and no `custom_id`, interactive buttons need no `url`, label 1..80, label-or-emoji required. | `MessageComponents.cs` allows style 6, does not validate link URL/label, allows `custom_id` on link buttons. | Low |
| `nonce` in history projection | `Message.toJSON` emits `nonce` only when encrypted and without `mid` (create/dedupe responses append it explicitly). | `MessageReads.cs` emits a stored nonce on every read. | Low |
| Empty bulk-delete | `bulk-delete.ts` accepts `messages: []` (no-op + event). | `MessageWrites.cs` rejects an empty array. | Low |
| Saving an authored message without READ_MESSAGE_HISTORY | `canReadMessage` allows the author. | `SavedMessages.cs` requires READ_MESSAGE_HISTORY. | Low |
| Thread `message_count` on delete | `#message_id/index.ts` decrements it. | `MessageWrites.cs` does not. | Low |
| Backfill id parsing/duplicate scope | 400 "Message IDs must be positive integers"; existence checked by id **and** channel. | 422/50035 snowflake error; existence checked by id only. | Low |

## Verification

- `route_coverage.py --strict`: **356/356** documented upstream method/path pairs registered.
- `route_coverage.py --strict --mounted`: **359/359** mounted upstream pairs (the fixture now carries
  `DELETE /api/channels/:channel_id/threads/ack`).
- `chat_depth_contract.py`: **PASS: 82 chat-depth checks** on the final build (includes the new
  create-thread / send / threads-ack / read-state-cleared check, plus the pin, reaction and archiver checks).
- `chat_contract.py`: **PASS: 9 upstream authenticated workflow observations**. It is not a standalone
  runner (it exports `capture_chat` for `smoke.py --workflows`). `openssl` is unavailable here, so the
  harness ran from a temp copy that mints the JWT key with `cryptography`, skips the unrelated reference HTTP
  compare (this host's instance defaults differ from the checked-in fixture) and skips the oauth2 workflow;
  `capture_chat` itself ran unmodified and matched `fixtures/upstream-chat.json`.
- `chat_accounts_extra_contract.py`: **PASS: 73 HTTP checks**.
- `automod_components_contract.py`: **PASS: 42 automod-application and overflow-menu checks**.
- `games_invite_contract.py`: **PASS: 53 games and invite-activity checks**.
- `calls_search_contract.py` (extra, covers search tabs): **PASS: 60 checks**.

### Build note

The shared snapshot is edited concurrently by several workers, so `dotnet build Spacebar.sln --artifacts-path
...\artifacts\messages` repeatedly failed in files this sweep does not own (`Accounts/*`, `Gateway/SpacebarEvents.cs`,
`Community/Moderation.cs`, `Community/PushDispatcher.cs`, `ValidationErrors.cs`, `E2eeEndpoints.cs`).
For a deterministic final verification the source was copied to a temp directory and only those unrelated
compile breaks were patched there (never in the snapshot); `dotnet build` then reported **0 errors** and the
contracts above ran against that DLL. A later retry of the shared tree built green as well
(`0 errors`), and `route_coverage.py --strict` on that DLL is also **356/356**. Nothing outside the
owned files was changed in the snapshot.

## Forum/media, component cap and saved/scheduled pass

Contracts added or extended (all on disposable `ZircordCheck*` LocalDB hosts):

| Contract | Result | Covers |
| --- | --- | --- |
| `forum_threads_contract.py` (new) | **PASS: 63** | forum (15) and media (16) post creation gated on `SEND_MESSAGES` (member has no `CREATE_PUBLIC_THREADS`), starter message reuses the thread id for message and channel id and is type 0, parent `last_message_id` advances, `/threads/search` name/tag/match_all/archived/sort/paging plus `owner`, `first_messages`, `most_recent_messages`, channel and guild active listings, `REQUIRE_TAG` 40067 and its `MANAGE_THREADS` bypass. A message-created thread still gets the type 21 starter with a `message_reference`. |
| `automod_components_contract.py` (extended) | **PASS: 102** | exactly 40 nodes accepted (section + text + overflow with 37 actions), the 41st rejected, the budget shared across groups (20+17 accepted, 20+18 rejected), a single group over 40 rejected, plus the `ComponentValidation.ts` rules: component `id` unsigned 32 bit and unique (0 repeated), button style 1..5, link URL 1..512 HTTP(S) and no `custom_id`, interactive no URL, unique 1..100 `custom_id` (buttons and selects share the set), `sku_id` rejected, label 1..80, label-or-emoji, action-row types [2,3,5,6,7,8] and select-menus-alone, select bounds/placeholder/options (type 3), section max three text displays, media/gallery description 0..1024, container `accent_color` 0..0xffffff/null and its type-17-only placement, text-display 1..4000, separator spacing 1/2, legacy five-action-row cap. |
| `saved_scheduled_contract.py` (new) | **PASS: 61** | save/list/unsave, bookmark vs reminder split (`?bookmark_ids=true`), `due_at` future-only validation, bookmarks page `limit`/`before`/`has_more`, per-user isolation, DM privacy, scheduled create/list/edit/delete/send-now, cross-user edit 404 and cross-user delete leaving the row intact. |
| `app_channels_contract.py` | **PASS: 76** | unchanged, re-run on the same DLL. |
| `route_coverage.py --strict --mounted` | **359/359** | |
| `route_coverage.py --discord-oss` | **849/849** | |

Thread code fixed in `Community/Threads*.cs`:

- A forum/media post checks `SEND_MESSAGES` instead of `CREATE_PUBLIC_THREADS`, always creates a type 11 thread, defaults auto-archive to 10080, ignores the body slowmode in favour of the parent default, and advances the parent `last_message_id` (discord-oss `src/api/routes/channels/#channel_id/threads.ts:48-124`, `src/api/util/handlers/Thread.ts:66-128`).
- `REQUIRE_TAG` is waived for `MANAGE_THREADS` and answers `TAG_REQUIRED` 40067 (`threads.ts:57`).
- `/threads/search` matches `threadSearchExtras`: `first_messages` / `most_recent_messages`, per-thread `owner`, id/archive-time sort keys including `archive_time` and `relevance`, and the upstream `limit`/`offset` clamp instead of 422 (`threads.ts:217-273`).
- The forum starter response carries `message` (`threads.ts:167`).

`Chat/MessageComponents.cs` now ports the `ComponentValidation.ts` `visit()` rules (upstream `src/api/util/handlers/ComponentValidation.ts`): component `id` (unsigned 32 bit, unique except 0), the type 2 button branch (style 1..5, link URL 1..512 HTTP(S) with no `custom_id`, no URL on interactive buttons, `sku_id` rejected, label 1..80, label-or-emoji), the shared 1..100 unique `custom_id` set for buttons and selects, select-menu bounds/placeholder and the type 3 option list (1..25 unique options, label/value 1..100, description 0..100, `max_values` not above the option count), a select menu alone in its action row, action-row child types [2,3,5,6,7,8], section max three text displays, media/gallery descriptions 0..1024, text-display content 1..4000, separator spacing 1/2, container 1..39 children, container `accent_color` (integer 0..0xffffff or null, read only on type 17), file components requiring `attachment://`, and the legacy five-action-row cap.

The shared working tree did not compile during this pass (other workers' in-progress `MessageWrites.cs`/`DirectMessages.cs` edits), so the contracts ran against a frozen copy of the working tree with only those unrelated compile breaks patched in the copy. The snapshot itself was only changed in the owned files.

Known divergences the new contracts had to tolerate (not fixed here, outside ownership):

- `GET /users/@me/saved-messages?bookmark_ids=true` returns numeric `bookmark_ids`; upstream returns string snowflakes (`src/api/routes/users/@me/saved-messages/index.ts:28`).
- Saving another user's DM message answers 403 `MISSING_ACCESS`/`50013`; upstream `canReadMessage` swallows the permission error and answers 404 `UNKNOWN_MESSAGE` (`src/api/util/handlers/SavedMessages.ts:20-26`).
- Deleting another user's scheduled message answers 204 (no-op); upstream `findOwn` answers 404 (`src/api/routes/users/@me/scheduled-messages/#scheduled_message_id/index.ts:9-13`).
- Scheduled-message JSON is the native `{id, scheduled_message_id, user_id, channel_id, send_at, scheduled_timestamp, content}` shape, not upstream `scheduledMessageJSON` (`src/api/util/handlers/ScheduledMessages.ts:55-115`) - already listed in the gap table above.

## Remaining `unverified:`

- `unverified:` E2EE envelope interplay on create/edit: blocked in the current tree. `HpkeBase`'s static constructor throws `FormatException: The key BLOB is not in the correct format` (`Spacebar.API/Util/Security/HpkeBase.cs:50`, `Open` at `:63`), so `user_safety_contract.py:317` gets a 500 on encrypted create, and `e2ee_rest_contract.py:427` aborts because a fresh DM is already E2EE-enabled. Upstream: `src/api/util/utility/e2ee.ts:326` `applyE2eeToMessage` (called from `src/api/util/handlers/Message.ts:499`).
- `unverified:` `MESSAGE_ACK` / read-state `mention_count` arithmetic (owned by another worker). `chat_depth_contract.py:211` currently fails the DM `mention_count=1` assertion while that worker's read-state changes are in progress. Upstream `src/api/util/utility/notifications.ts:134`, `src/api/routes/channels/#channel_id/messages/#message_id/ack.ts:30`.
- `unverified:` signed attachment URL bytes and CDN cache behaviour (owned by the media worker; projection only re-issues them).
