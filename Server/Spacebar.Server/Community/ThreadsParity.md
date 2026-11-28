# Community and thread coverage

Reference: `spacebarchat/server@fb69198aa297df1a01f4a6a50ff2d10e62523b85`. All paths here use the unversioned `/api` prefix; the host also normalizes its supported version prefixes.

| Family | Registered method/path pairs | Native implementation |
| --- | ---: | --- |
| Channel/guild invites, code lookup/use/revocation, vanity | 8 | `Invites.cs` |
| Discovery, recommendations and requirements | 4 | `Discovery.cs` |
| Bans, bulk bans, prune, audit log, automod rule configuration | 14 | `Moderation.cs`, `Automod.cs` |
| Guild emojis/stickers, emoji source, sticker lookup/source/packs | 14 | `Expressions.cs` |
| Threads, members, post data and forum tags | 13 | `Threads*.cs` |

Application emoji CRUD belongs to `Applications`; report menus/submission belong to `Protocol`. `--list-routes` reported 53 distinct method/path pairs for the table above.

## Thread routing and intentional differences

- Mounted TS handlers: `src/api/routes/channels/#channel_id/threads.ts:35,199`, `thread-members.ts:28,67,125,179`, `tags.ts:28,73,114`, `post-data.ts:32`, and `messages/#message_id/threads.ts:32`. Thread membership uses **POST** to add a user. `DELETE /threads/ack` is not a handler.
- Native `GET /threads` exposes the authorized thread listing; `GET /tags` exposes the forum's available tags. The corresponding TS files have search and tag mutations respectively, with no dedicated collection GET. Native `PATCH /thread-members/@me/settings` updates the caller's existing membership and sends `THREAD_MEMBER_UPDATE`; the pinned handler ends in an unimplemented error.
- A private thread requires the parent view permission plus membership or `MANAGE_THREADS`. Search counts, post data, member changes and dispatches apply that boundary. A private thread's name is never announced through a parent system message. Removing a user sends them a targeted deletion notification.
- Forum starters use the chat message/attachment store, membership projection and post-commit dispatch. Text, embeds, mentions, sticker references, multipart attachments, and parent-scoped cloud uploads are supported. Nonempty message components and application activities are explicitly rejected, not acknowledged and discarded. No background thread auto-archive scheduler is implemented here; creation persists the duration and search reads the archived state.
- The pinned CDN accepts image files for stickers; PNG/APNG/GIF are supported on the guild upload path. Lottie JSON is unsupported. Automod endpoints store and validate rules; message-time rule execution is not part of these endpoints. Ban events carry the requested `delete_message_secs` as upstream does; this workstream does not delete message history in response.
- The pinned `audit_logs.target_id` references **both** `guilds.id` and `users.id`. This port keeps native target IDs inside `options._target` and projects/filters them as `target_id`, alongside historic rows using the physical column.

## Verification

`tests/verify_community.py PATH_TO_BUILT_SERVER_DLL` launches the built host, registers real accounts, creates a uniquely named SQL Server LocalDB database, and removes it after the run. It invokes `ThreadsVerify.py` for the gateway checks. The combined host build completed with zero warnings and errors, and all eight test groups passed. The test checks:

- One successful redemption in a simultaneous single-use invite race, one persisted membership and welcome message, ban enforcement, unban, pruning, audit target lookup, guild permissions and localized discovery.
- Emoji/sticker bytes on disk, role changes and deletion; automod creation, update, rejection of unknown guild references and deletion.
- Three simultaneous WebSocket clients: only the creator receives a private thread before invitation, the invitee receives creation/settings/deletion events, and a third guild member sees the public synchronization events without receiving private-thread data.
- Parent-scoped forum tags and post data, member lookup with guild member details, starter retrieval, duplicate joins, unauthorized removals, rollback of channel ordering and rows after an invalid nested sticker, rollback of uploaded bytes after a validation failure, and a race to create a thread from one source message.

These checks use the filesystem CDN and local gateway. They are not a parity claim for all formats, cloud storage providers, distributed gateway delivery or administrative APIs outside this subtree.
