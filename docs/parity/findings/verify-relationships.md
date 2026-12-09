# Relationships, friend invites and connections parity sweep

Reference: discord-oss `e9d908f3d373fe4b18621e6862300739814c600c` / pin `5ca66ac3`, read from
`D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`.
Native tree: `spacebar-cs-snapshot` (reordered layout). Nothing was committed or pushed by this agent.

Owned files: `Accounts/RelationshipEndpoints.cs`, `RelationshipsIgnore.cs`, `Integrations/**`.
`NetworkInvites.cs` (friend-invite accept) was free and was edited. A new
`Test/Spacebar.Server/contracts/friend_invite_contract.py` was added.

## Gaps found and fixed

### Relationships

| Feature | Upstream | Native before | Fix |
| --- | --- | --- | --- |
| Accept | Both rows FRIEND, `since = now`, `note = null`, `stranger_request` untouched | Only `type` changed; `stranger_request` nulled | `Set` gained `writeStranger/writeNote/stampSince`; accept stamps `since`, clears `note`, keeps `stranger_request` |
| Friend cap | Every non-block action, including accept | Only a brand-new request | Cap check at the top of the non-block branch |
| Request note | Sanitized, 120 max (`BASE_TYPE_MAX_LENGTH`), sender row, hidden by `privacy.hideFriendRequestNotes`, cleared on accept | Ignored | `RequestNote` + `HidesFriendRequestNotes` |
| Add by username | Non-zero tag padded to 4 digits; otherwise `discriminator = "0"` + case-insensitive name | Missing/zero tag threw `DISCRIMINATOR_INVALID` | Pomelo fallback, no discriminator error |
| Error shapes | 80003 self, 80001 blocked, 80007 already friends, plain 400 otherwise, 404 "You are not friends with the user" | Mixed 50007/0 | Reordered and aligned to `Constants.ts` |
| Presence on accept | `PRESENCE_UPDATE` to both new friends | Not emitted | Targeted `PublishPresenceTo` for each side after commit |
| DM system message | `FRIEND_REQUEST_ACCEPTED` (type 67), note as content, advances `last_message_id`, `MESSAGE_CREATE` | No message | `SendFriendAcceptedMessage` |
| DM message-request reset | New DM has `HAS_ONLY_SYSTEM_MESSAGES`; existing DM restores it when it has no user message and clears `closed`/`message_request_timestamp` | Flags 0; only `closed` cleared | Raw reset matching `newFriends.ts` |
| Spam gate | `checkContactSpam` on a new request, not accept, skips bots | Not called | `InstanceAutomod.CheckDmAsync(..., isFriendRequest:true, ...)`, 429/40003 |
| Block remove event | Counterpart row emitted as `toPartialRelationship` | Full public relationship | `Remove(..., partial:true)` for the block branch |

### Connections

| Feature | Upstream | Native before | Fix |
| --- | --- | --- | --- |
| `GET /users/@me/connections` | DTO with `user_id`, `metadata_`, real flags, token only if unexpired | Missing fields, hardcoded 0s, expired token returned | Mirrored `ConnectedAccountDTO` + `isTokenExpired` |
| Access token | spotify/twitch/youtube; refresh any refreshable; 400 when not | spotify missing, only Twitch refreshed, 500, no margin | Spotify Basic-auth refresh; 400 otherwise; 60s margin |
| Twitter | `offline.access`, `x.com`/`api.x.com`, name `username` | Different scope, hosts and name field | Corrected |
| Discord name | `username#tag` only for a real non-zero tag | Always appended (threw when absent) | `DiscordAccountName` |
| Spotify scopes | Fixed order | Different order | Reordered |
| Third-party gate | `ConnectionLoader` proxy disables every provider when third-party is off | Only Bluesky/Last.fm/domain | ANDed in `ConnectionsAsync` |
| Domain authorize | `DOMAIN_VERIFIED_THROUGH_DNS` after availability | Generic unknown provider | Special-cased |
| `GET /connections` | Public (optional auth), full provider map | Session required, incomplete map | `OptionalSession`; the map now has all 17 upstream providers |
| Callback body | `friend_sync`/`insecure` optional | Both required | Only a present value is type-checked |
| Domain callback | State validated first, then `DOMAIN_VERIFIED_THROUGH_DNS` | Unknown provider | `INVALID_OAUTH_STATE` after the state check |
| Bungie / Roblox / Steam | Three providers in `ConnectionLoader` | Absent | Added to `ConnectionProviders`; Bungie (API key, Basic token), Roblox (numeric sub, preferred name), Steam (OpenID 2.0 in `SteamLinking.cs`) |

Item 2 (code required): in the pinned tree only Steam's `handleCallback` does not read `code` (it uses
`openid_params`); Domain validates the state and never exchanges one. Every other provider consumes `code`,
so the generic path still requires it, and Steam/Domain are handled before that check.

### Friend invites (`NetworkInvites.cs`)

| Feature | Upstream `friendInvites.ts` | Native before | Fix |
| --- | --- | --- | --- |
| Accept side effects | `PRESENCE_UPDATE` to both, then `openNewFriendDirectMessage` | Only `RELATIONSHIP_ADD` | Calls the shared `OpenFriendDirectMessageAfterAccept` |

## Contracts (isolated DLL)

- `user_safety_contract.py`: **PASS: 84**
- `connections_linking_contract.py`: **PASS: 22** (run as an identical copy with a unique database name because the shared LocalDB default directory had a locked `SpacebarTest.mdf`)
- `admin_staff_workers_contract.py`: **PASS: 66** (68 was the pre-commit contract; HEAD `0f6371f` changed the contract itself)
- `friend_invite_contract.py` (new): **PASS: 10** (relationship both ways, targeted presence both ways, DM system message stored and delivered)

## Build

- The required live `dotnet build Spacebar.sln --artifacts-path ...\artifacts\rel` stayed red from other
  workers' in-progress files (`StatusEndpoints`, `AccountRecovery`, `Authentication`, `GatewayIntents`,
  `GatewayEndpoints`, `PublicSitePages`, `SpacebarEvents`, `GatewayState`, `GuildMembers`,
  `GuildTemplates`, `GatewayProjections`). No owned file produced an error.
- Isolated verification: `HEAD` extracted to `...\rel-verify3`, only my owned files (plus `NetworkInvites.cs`)
  overlaid: **Build succeeded, 0 errors** (32 warnings). Every contract above ran against
  `rel-verify3\artifacts\bin\Spacebar.API\debug\Spacebar.Server.dll`.

## Remaining `unverified:`

- `unverified:` The `MESSAGE_CREATE` for the accepted-friend system message is a hand-built subset of
  `Message.toJSON()`; no `e2ee_enabled_at`/default private encryption is set on the new DM.
- `unverified:` `checkContactSpam` is only the native `InstanceAutomod` friend-request window; contact
  heuristics, exemptions and the timeout/suspend actions themselves are not applied (a non-`log` result is a 429).
- `unverified:` Bungie and Steam API keys are read from configuration / `connection_config` but are not exposed
  by the admin PATCH (still clientId/clientSecret only); the admin view shows Steam `configured=false` because it
  has no client credentials. Live Bungie/Steam/Roblox token exchanges were not run against real services.
- `unverified:` The generic callback still returns a field error when `code` is absent; upstream providers throw
  their own errors at that point (different status/message, same rejection).
- `unverified:` Presence fan-out for the accept path is now two targeted events, but the payload is a
  re-implementation of `UserSettings.BroadcastPresence`'s query rather than a shared helper.
