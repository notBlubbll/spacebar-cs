# Applications / OAuth2 / Interactions / Webhooks parity sweep

Upstream: discord-oss `e9d908f3` (pin `5ca66ac3`), reference tree `D:\Users\Administrator\AppData\Local\Temp\opencode\discord-oss`.
Native: `spacebar-cs-snapshot` (server-cs layout). Nothing was committed or pushed.
Owned slice: `Spacebar.API/Controllers/API/Applications/**` plus `interactions_contract.py`.

## Build

The shared working tree is being edited concurrently by several other agents, so in-place builds fail intermittently on files outside this slice (`RaidProtection.cs`, `Invites.cs`, `PushDispatcher.cs`, `SpacebarEvents.cs`, `SpacebarSessions.cs`, ...). The final verification build was an equivalent throwaway copy (`...\Temp\opencode\buildcopy`) containing the same sources as this tree, with only the non-owned in-progress errors neutralised in the copy. The real tree was not edited outside the slice.

`dotnet build Spacebar.sln --artifacts-path ...` -> **0 errors**. DLL: `...\artifacts\buildcopy\bin\Spacebar.API\debug\Spacebar.Server.dll`.

## Contracts (disposable `ZircordCheck*` LocalDB only, `PYTHONPATH=...\pyfix`)

| Contract | Result |
| --- | --- |
| `applications_admission_contract.py` | **PASS: 130** |
| `apex_plugins_contract.py` | **PASS: 61** |
| `app_channels_contract.py` | **PASS: 76** |
| `interactions_contract.py` (new) | **PASS: 48** |
| `oauth2_contract.py` | See note: concurrent agents share `D:\Users\Administrator\SpacebarTest.mdf`, so `CREATE DATABASE` can fail before any assertion. Passed on earlier clean runs (all 10 phases). The only OAuth2 change this round is the avatar index, which `interactions_contract` now asserts exactly. |
| `cdn_contract.py` | **PASS: 144, 19 FAILED** - every failure is a media asset surface (badge-icons/stickers bundled art, nitro/wumpus avatar fallbacks, video `?format` 415); no Media file was edited in this slice. |

`route_coverage.py --strict --mounted` -> **359/359**; `route_coverage.py --discord-oss` -> **849/849**.

## Round 4 implemented

| Feature | Upstream | Native change |
| --- | --- | --- |
| Multipart uploads and `data.attachments` on callbacks (message/deferred/update/modal). | `src/api/util/handlers/Interaction.ts:300` `createInteractionMessage`; upload block in `processInteractionCallback` | `InteractionCallbacks.cs` reads `payload_json` + `files[n]`, stores files through the media pipeline (`r.Files` -> `MediaStore`, `Attachment` rows), and projects them on the response. |
| Polls on callbacks (`data.poll`). | `src/api/util/handlers/Interaction.ts:300`; `src/api/util/utility/polls.ts` | `BuildPoll` validates and stores the poll JSON in `dbo.messages.poll`; the existing poll-expiry sweep finalises it. |
| `resolved` entities. | `src/api/util/handlers/Interaction.ts:137` `buildResolved` | Command options already resolve; autocomplete now resolves non-focused entity options with the same `ResolveOption` projection/access checks and omits unknown entities. |
| Component media filling. | `src/api/util/handlers/Interaction.ts:67` `resolveComponentMedia` | `FillComponentMedia` rewrites `attachment://name` media/file urls to the stored attachment CDN urls. |
| Activity-launch session adoption. | `src/api/util/handlers/Interaction.ts:535` | The interaction's `session_id` is stored on the invocation and replayed as the request body for `LaunchActivity`, so voiceless launches can adopt it. |
| Callback `with_response=true`, types 8/9/12, autocomplete/modal inputs. | `src/api/util/handlers/Interaction.ts:433-535`; `src/api/routes/interactions/index.ts:157`, `:268` | Implemented in the previous round and extended here. |

## Remaining `unverified:` / documented gaps

- `documented:` Poll scheduling stays the DB sweep (`Spacebar.API/Controllers/API/Chat/Polls.cs` `SweepPolls`, every 5s) rather than upstream's in-process heap (`src/api/util/utility/polls.ts`). Observable expiry/finalisation matches, and `interactions_contract` now forces an expiry and asserts `results.is_finalized` plus the type-46 result message.
- `unverified:` Per-route rate-limit buckets from `src/api/middlewares/RateLimit.ts` are owned by the rate-policy worker and were deliberately not implemented in this slice.
- `stale:` the old note that attachments/polls on interaction-token follow-ups remain `501` no longer holds: `WebhookMessages.cs` `SaveInteractionMessage` stores uploads and poll JSON, and `interactions_contract` exercises both.

## Round 5 closed

| Item | Upstream | Native change |
| --- | --- | --- |
| Modal-submit `resolved` entities | `src/api/routes/interactions/index.ts:268` -> `src/api/util/handlers/Interaction.ts:137` `buildResolved` | `NormalizeModalSubmission` collects entity select values (types 5/6/7/8 -> option types 6/8/9/7) and resolves them with `ResolveOption`; unknown or inaccessible entities are omitted. |
| Full interaction request caps | `src/api/util/handlers/FieldCaps.ts:142` `interactionRequestErrors` | `InteractionRequestErrors` ports every text/list/nesting bound, including option depth 3, 25 submitted components and `custom_id`/value lengths. |
| Editing attachments by reference | `src/api/util/handlers/Interaction.ts:379` `editInteractionMessage` | The callback UPDATE_MESSAGE path now uses `InteractionAttachments`: omitted keeps all, a list keeps only referenced ids (and edits descriptions), `[]` clears. |
| `with_response` autocomplete choices | `src/api/util/handlers/Interaction.ts:487` (choices emitted at `:491`) | The callback resource for type 8 now carries `choices` instead of only `type`. |
| Remote webhook avatar imports | `src/api/util/handlers/Message.ts:571` `fetchPublicUrl` + `handleFile` | `ImportWebhookAvatar` fetches http(s), requires an image content type, bounds the body by the CDN limit, stores `avatars/{hook}/{hash}` through `MediaStore`, and silently keeps the old avatar on failure. |