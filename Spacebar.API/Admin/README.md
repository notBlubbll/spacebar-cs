# Native Spacebar admin API and offload coverage

This module ports the active management handlers from [`spacebarchat/server@fb69198a/extra/admin-api`](https://github.com/spacebarchat/server/tree/fb69198aa297df1a01f4a6a50ff2d10e62523b85/extra/admin-api). `Models/` contains upstream's `UserModel`, `ApplicationModel`, `GuildModel`, `DiscoverableGuildModel` / `DiscoverableGuildUpdateModel`, `ForceJoinRequest` and `StickerModel`; the discovery lists have empty initializers for nullable checking. The handlers use the [native SQL Server schema](../Spacebar.Server/Database/README.md), `SpacebarDatabase`, `SpacebarSnowflake`, the core's guild projections and `SpacebarEvents`. There is no generated EF model or PostgreSQL runtime. License: [AGPL-3.0-or-later](../Spacebar.Server/COPYING), Spacebar and contributors.

## Enable the management listener

By default there is no admin socket. When explicitly enabled, the native process starts a second Kestrel listener at `https://127.0.0.1:<port>/_spacebar/admin`. Its routes are absent from the normal API listener. It has its own HTTPS configuration and no inherited public endpoints, reverse proxy, CORS policy, cookie authentication or user-token authentication.

| Native setting (environment form) | Required value |
|---|---|
| `Spacebar__Admin__Enabled` | `true` |
| `Spacebar__Admin__Port` | A dedicated free loopback TCP port, 1–65535. |
| `Spacebar__Admin__ServerCertificateSha256` | 64 hex digits: SHA-256 fingerprint of the valid server-auth leaf in the service account's `CurrentUser/My` certificate store, with its private key. The calling client must trust this server certificate and its endpoint name. |
| `Spacebar__Admin__ClientCertificateSha256__0` | SHA-256 fingerprint of the authorized operator's valid client-auth leaf. Use `__1`, `__2`, etc., for additional operators. The client proves possession of its private key during TLS. The server certificate cannot be an operator pin. |

Fingerprints identify **whole DER certificates**, not subject names, SHA-1 thumbprints or public-key hashes. These settings contain no private key or password. The exact pinned client leaf is the trust anchor, including for self-signed client certificates; public-CA trust alone grants no privileges. The service checks the pin, dates and client-auth EKU during TLS and again on each request. Remove its pin and restart the native host to revoke an operator or rotate certificates. Missing pins, invalid settings or a missing server certificate fail startup when admin is enabled.

Use an HTTPS client presenting the configured certificate. All non-GETs require `X-Spacebar-Admin-Action: 1`; send JSON with `Content-Type: application/json` where a body is specified. Browser requests carrying `Origin` or `Sec-Fetch-Site` are rejected. This listener is for local management clients; the upstream web test client is not enabled.

## Management operations

Paths below are relative to `/_spacebar/admin` **on the management port**. Lists accept `skip` (nonnegative) and `limit` (1–500, default 100). Snowflakes in the response DTOs are decimal strings. Mutations use one serializable transaction; constraint conflicts return 409, and gateway notifications are sent through the host only after commit.

| Method and resource | Behavior |
|---|---|
| `GET /ping`, `GET /whoami` | Liveness and the authenticated operator's role / certificate fingerprint. The operator is not a Spacebar user. |
| `GET /users`, `GET /users/{id}` | Upstream admin user projection, including contact fields, flags, rights and aggregate counts. List sorting accepts `orderBy` on scalar DTO fields and `ascending`. No raw user data, TOTP secrets, sessions, linked-provider credentials or message content. |
| `GET /guilds` | Upstream guild projection with channel, role, emoji, sticker, invite, message, ban and voice counts. |
| `POST /guilds/{id}/force_join` | `{"user_id":"…","make_admin":false,"make_owner":false}`. The target must be explicit and active. Adds native membership and `@everyone` once. `make_owner` takes precedence; `make_admin` assigns or creates an unmanaged administrator role. Repeating a request does not duplicate members/roles or increment the count again. |
| `GET /discovery/guilds`, `GET` / `PATCH /discovery/guilds/{id}` | Only guilds with the `DISCOVERABLE` feature. Sorted by discovery weight, member count, then ID. Excluded guilds require `includeExcluded=true`; PATCH accepts `discovery_excluded` and/or `discovery_weight`. |
| `GET /media/sticker`, `GET /media/user/{id}/attachments` | Sticker DTOs and attachment metadata for messages authored by this user. No file bytes, storage paths, message bodies or entity-graph dump. |
| `GET` / `POST /Configuration` | Reads and atomically merges nested JSON for explicitly supported SQL-backed registration, login and limit policies. [AdminConfiguration.cs](AdminConfiguration.cs) lists accepted keys, types and integer ranges. For example: `{"register":{"disabled":true}}`. Reads return stored overrides, not effective values from the host environment. Unknown fields, secrets and out-of-range values are rejected. |
| `POST /Configuration/ReloadConfig` | Compatibility acknowledgement. These native consumers reread SQL on each request; host environment overrides still take precedence. This does not restart the process or reload other hosts' startup settings. |
| `DELETE /channels/{id}` | Deletes the channel and dependent rows using native delete actions, updates guild ordering / references, and queues an event for authorized recipients. If the channel has children, move or remove those first (409). |
| `DELETE /users/{id}` | Hard-deletes the user, including messages in DMs, memberships, sessions and user settings. Recomputes affected channel counters. `ban=true` retains a user ban and linked bans for distinct session IPs; the native schema permits one derived row per origin, so each IP has a linked parent user ban. `messageDeleteChunkSize` (1–1000, default 100) controls gateway notification batches. Surviving restrictive references (e.g. team ownership) cause the entire request to roll back. |

Delete operations return 204 after commit, not a stream of partial results. User deletion gathers affected channel/message IDs and recipients in memory for notifications; it is not an offline bulk-purge tool. Deletions remove SQL metadata, not files in an external CDN/object store. The pinned `GuildController`'s `GET /guilds/{id}/delete` actually deletes a **user** with that ID; no alias or destructive GET is registered. The debug IPC/DM controllers, arbitrary configuration dumps, PostgreSQL `VACUUM`/`REINDEX` and global gateway broadcast hooks are not part of this API.

## Gateway offload and UApi

The native gateway handles these operations on the authenticated WebSocket. It does not expose the prototype's `POST /_spacebar/offload/gateway/*` RPCs or accept a caller-supplied user identity. See [native gateway behavior and limits](../Spacebar.Server/Gateway/Parity.md).

| Pinned controller | Native entry point |
|---|---|
| `Spacebar.Offload/Controllers/IdentifyController.cs` | Opcode 2: session validation, READY, READY_SUPPLEMENTAL and bot GUILD_CREATE in `Gateway/GatewayEndpoints.cs` and `Gateway/GatewayState.cs`. |
| `Op8Controller`, `Op12Controller`, `Op14Controller` | Opcodes 8 (member chunks), 12 (guild sync), 14 and 37 (single/bulk subscriptions), in `Gateway/GatewayMembers.cs`. Uses native guild/channel visibility. |
| `ChannelStatusController` | Opcode 36 returns the pinned TS empty status list; 43 returns requested stored statuses for visible occupied voice channels. The C# prototype fabricated statuses and start timestamps; these are not data in the database. |
| `Spacebar.UApi/Controllers/Auth/RegisterController.cs`, `GuildMembersController.cs` | Core registration and membership handlers (`Accounts/Authentication.cs`, `Guilds/GuildMembers.cs`); no fallback proxy or additional public authentication path. |
| `Applications/ApplicationRpcController.cs` | `UApiDisclosures.cs` ports the active GET and POST `/api/v{version}/applications/{id}/disclosures` handlers and their C# DTOs. GET returns empty lists with `all_acked=true`; POST echoes the submitted `disclosures`. As upstream, no disclosure state is persisted. Both use the native public API's normal session guard and do not enable admin. |
| `GuildStickerController`, `GuildTemplatesController`, `Messages/MessagesController` | No active actions in the pinned UApi controllers. The public operations live in `Community/Expressions.cs`, `Guilds/GuildTemplates.cs` and `Chat/` respectively. |

## Host integration and verification

The Admin sources live in `Spacebar.API/Admin` and compile with the host. Do not also import `Admin.props`; that linked the same files when they lived outside the project. Register `builder.Services.AddSpacebarAdmin(builder.Configuration)` before `Build()`, and call `app.MapUApiDisclosures()` with the normal public route registrations. No additional project, migrations or NuGet dependencies are needed.

On Windows with PowerShell 7.4+, .NET 11, SQL Server 2022+ `MSSQLLocalDB` and `sqlcmd`, from the repository root:

```powershell
dotnet build Spacebar.API/Spacebar.API.csproj
pwsh -NoProfile -File Spacebar.API/Admin/tests/Verify.ps1 -ServerDll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
```

The fixture creates a uniquely named LocalDB database, temporary non-exportable test certificates in `CurrentUser/My`, and a disposable signing identity. It tests the normal public API and the dedicated HTTPS socket: disabled mode, invalid configuration, rejected/unlisted client credentials, a valid ordinary user token, origin/write-header checks, disclosures, paging, projections, SQL config visibility and atomic writes, live registration policy, discovery exclusion, force join, constraint rollback, channel and user deletion, DM attachment cleanup, session bans and counters. The fixture removes only its own database, certificates/keys and temporary files on exit. No production connection string, private file, real account or external service is used.
