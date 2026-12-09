# Voice / Stage / WebRTC parity verification

Upstream reference: discord-oss `e9d908f3` (pin `5ca66ac3`) - `src/gateway/**` voice, `src/api/routes/**` voice/stage/streams, WebRTC.
Native tree: `spacebar-cs-snapshot` (reordered layout). Only this tree was touched; nothing was committed or pushed.

Owned and audited: `Spacebar.API/Controllers/API/Media/{VoiceEndpoint,VoiceSessions,VoiceDave,DaveMediaFrame,StageVoice,StageInstances,VoiceStreamTickets,VoiceMaintenance,StreamPreviews}.cs`, `Spacebar.API/Util/Pion/**`, plus the voice/stream opcode surface in `Gateway/GatewayVoice.cs` (read-only, not owned). Follow-up edits also touched `Media/Parity.md` and the voice assertions in `Test/Spacebar.Server/contracts/voice_contract.py`.

## Changed in this pass

| File | Gap | Fix |
| --- | --- | --- |
| `Media/VoiceEndpoint.cs` | `Ticket.Suppress` was declared but never assigned (build warning CS0649), so the stage video rule could not see suppression. | `Authenticate` now projects `vs.suppress` as a 7th column and populates `Ticket.Suppress`. |
| `Media/VoiceEndpoint.cs` | `ApplyModeration` documented `video = (stage && suppress) || !STREAM` but implemented `stage && ServerMute`; `ServerMute` also folds in member mute and plain server mute, over-blocking stage video. | Uses `(stage && ticket.Suppress) || !ticket.CanStream`, matching the `Identify.ts moderate()` rule. |
| `Media/VoiceEndpoint.cs` | Opcode 3 HEARTBEAT is explicitly allowed before IDENTIFY, then dereferenced `client!`; a pre-auth heartbeat threw `NullReferenceException` instead of being answered. | Validates the heartbeat as before and, when no session exists, answers `HEARTBEAT_ACK` (op 6) directly on the socket via a new `SendRaw` helper (unsequenced, as upstream). |
| `Media/VoiceEndpoint.cs` | `?v=` parsing rejected any non-numeric or `0` value with 4020. `Connection.ts` computes `Math.min(Number(v) || 3, 9)`, so NaN/0 fall back to 3 and only values below 3 are refused. | Parses leniently, falls back to 3, clamps at 9, and refuses only `< 3` with 4000. |
| `Media/VoiceDave.cs` | `DaveSession.Leave` iterated `transitions.Keys` while `Execute` removed entries, which throws "collection was modified" when the last member left with a pending transition. | Snapshots the keys with `ToArray()` before executing. |
| `Media/VoiceMaintenance.cs` | The stream-time sampler kept watch seconds only in-process; `dbo.user_activity_stats.streaming_seconds` was never written. | `VoiceStreamTimeSampler` now writes each tick's credited seconds into the owner's `user_activity_stats` row (create if absent, `streaming_seconds += seconds`, `updated_at = now`), mirroring `GameTimeSampler` including its personalization-consent filter. The tick interval is `Spacebar:Voice:StreamSampleIntervalSeconds` (default 60 s, the game sampler's cadence). |
| `Test/.../voice_powerups_contract.py` | No coverage of stream-time persistence. | Opens a Go Live stream with two stream voice sessions, overrides the sampler interval to 2 s, and asserts `streaming_seconds` moves. |
| `Test/.../voice_contract.py` | The four fixes above had no regression assertions. | Added: `?v=abc`/`?v=0` -> HELLO v3 while `?v=1`/`?v=2` close 4000; a pre-IDENTIFY HEARTBEAT (number and `{t}`) is answered with an unsequenced HEARTBEAT_ACK; stage suppression true/false is persisted and broadcast, and a suppressed stage session still IDENTIFYs and heartbeats. |
| `Media/Parity.md` | The Voice section still claimed no stage CRUD, DAVE, resume or Go Live. | Rewritten to the current port: opcode/close-code list, DAVE 21-31, resume/replay, Go Live, stage CRUD and stage voice-state PATCH, two-peer path, SFU caveats and the verification commands. |

No payload or opcode mapping change was needed for the paths the contracts exercise; those already matched (READY/SESSION_DESCRIPTION shapes, seq/replay, 4000/4001/4002/4003/4004/4005/4006/4009/4011/4012/4013/4014, DAVE 21-31, stream tickets).

## Contracts

Run against the built `Spacebar.Server.dll` under `...\artifacts\voice\bin\Spacebar.API\debug\`, disposable `ZircordCheck*` LocalDB only, with `PYTHONPATH=...\pyfix`.

| Contract | Result |
| --- | --- |
| `voice_contract.py` | **PASS: 52 checks** on the final DLL (all prior checks plus the new version-fallback, pre-IDENTIFY heartbeat and stage-suppression assertions). |
| `voice_powerups_contract.py` | **PASS: 61 checks** on the final DLL (voice-channel-effects, guild powerups, and Go Live watch time persisted to `user_activity_stats.streaming_seconds`). |
| `background_sweeps_contract.py` | **PASS: 12 observations** on the final DLL (the seven discord-oss background sweeps plus insights rollup/status metrics). |
| `calls_search_contract.py` | **PASS: 60 checks** earlier in this pass. |
| `gateway_room_disconnect_contract.py` | **PASS: 18 checks** on an earlier DLL; it flaked under concurrent load (gateway 45 s heartbeat timeout, a vanished LocalDB instance). |
| `scheduled_events_contract.py` | **PASS: 79 checks** on an earlier DLL; a later run hit an unrelated HTTP 409 at `POST /guilds/{id}/roles` from another worker's role changes. |

Build: `dotnet build Spacebar.sln --artifacts-path ...\artifacts\voice` - **Build succeeded** for the final DLL (shared-tree edits by other workers broke it intermittently during the pass; the final build that produced the tested DLL is clean).

## Remaining `unverified:`

- `unverified:` real libdave/MLS client interoperability: no mlspp epoch exporter is linked, so epoch keys are not derived and the local Opus cryptor is an AES-128-GCM stand-in (the contract prints the same caveat).
- `unverified:` stage suppression media effects (speaking relayed as 0, video blocked): with a Pion SFU `ApplyModeration` enforces them, but on the two-peer contract `RelaySpeaking` has no outgoing ssrc and VIDEO is 4012 for everyone, so they are not observable; the contract prints this and asserts the suppression state and session liveness instead.
- `unverified:` end-to-end Pion SFU media/video, native UDP transport and Go Live over the SFU: no Go toolchain/SFU binary here, and the pinned Go listener has no Windows IPC transport. `Pion/tests/Verify.ps1` tier 1/2 and `interop_audio.py` were not run.
- `unverified:` real Discord client interop for the voice WebSocket opcodes (only the Python contract client was used).
- `unverified:` two-party WebRTC audio through libdatachannel (`Media/tests/verify.py` / `audio_call.py` were not run).
- `unverified:` SFU moderation (`moderate` blockAudio/blockVideo/deaf) against a live Go SFU; the IPC message shape is ported but was not exercised here.

## VOI-07 re-diff (WebRTC opcodes)

Reference: discord-oss `e9d908f3` (= `5ca66ac3` for `src/webrtc`, `git diff --stat` is empty)
`src/webrtc/opcodes/index.ts` + `util/Constants.ts`. Every opcode the reference dispatches is
handled, every opcode it only sends is produced, and the rest are declared-but-unused upstream.
The table lives in `Media/Parity.md` ("Voice opcode coverage"); the short version:

- inbound handled: 0, 1, 3, 5, 7, 12, 16, 23, 26, 28, 31; ignored: 14, 15, 32.
- outbound produced: 2, 4, 5, 6, 8, 9, 11, 12, 13, 18, 20, 21, 22, 24, 25, 27, 29, 30.
- never produced or handled by the reference: 10 (unnamed), 17 (enum only). Inbound 13/18/20
  are unknown opcodes (4001), as upstream.
- Gateway stream ops 18/19/20 are handled in `GatewayVoice.cs`; gateway 21/22 are enum-only
  upstream and never dispatched.

Gaps fixed in this pass:

| File | Gap | Fix |
| --- | --- | --- |
| `Media/VoiceEndpoint.cs` | `Message.ts` command window (10 per 10 s before IDENTIFY, 200 after, close 4008) was documented but not implemented. | Counts every received frame per 10 s window and closes 4008. |
| `Media/VoiceEndpoint.cs` | SPEAKING (5) was rejected with 4003 before SELECT_PROTOCOL; `Speaking.ts` has no such gate. | Accepts it whenever a media client exists; the two-peer relay is a no-op. |
| `Media/VoiceEndpoint.cs` | RESUME with a live `session_id` but no `token` hit `GetProperty` and closed 4002; `Resume.ts` compares `undefined` and closes 4006. | Missing `session_id`/`token` are read as null and refused with 4006. |
| `Media/VoiceEndpoint.cs` | Version < 3 closed 4020; `Connection.ts` uses `CLOSECODES.Unknown_error` (4000). | Closes 4000. |
| `Test/.../voice_contract.py` | No assertions for the four behaviours above. | Asserts 4000 for v=1/2, 4008 on the 11th pre-IDENTIFY frame, SPEAKING before SELECT_PROTOCOL, and RESUME without a token -> 4006. |

Contracts on the final DLL (isolated `--artifacts-path`): `voice_contract` **PASS: 52**,
`voice_powerups_contract` **PASS: 64**, `calls_search_contract` **PASS: 60**,
`gateway_room_disconnect_contract` **PASS: 18**, route coverage **359/359 mounted** and
**356/356 discord-oss**. The two contracts that use `tempfile.mkdtemp` for the LocalDB files
need a plain-ACL temp directory on this box (the mkdtemp 0o700 ACL is not openable by the
LocalDB worker); a `sitecustomize` that makes mkdtemp use `os.makedirs` was supplied via
`PYTHONPATH` for the run, no contract was changed for it.

Genuinely absent upstream: voice opcodes 10 and 17 have no handler and are never sent; nothing
else in the 0..32 enum is unaccounted for.

## Native SFU provider behind the Pion adapter (2026-12-09)

Integrated `Spacebar.Sfu` (SIPSorcery) as `Spacebar:Voice:Sfu:Provider=sipsorcery` behind the
existing `Spacebar.API/Util/Pion` adapter. `pion` remains the default and its Go path is
unchanged. No commit or push.

| File | Change |
| --- | --- |
| `Util/Pion/SipsorcerySfuProcess.cs` | New: mirrors `PionSfuProcess` for the `Spacebar.Sfu` executable (bounded restart, graceful stop, log piping, no shell). Builds `--ipc`/`--pipe`, `--public-ip`, `--port-min`, `--port-max`, `--cert`, `--cert-password` from configuration only. |
| `Util/Pion/PionRegistration.cs` | Reads `Provider` (`pion` default / `sipsorcery`); for `sipsorcery` registers the same `PionIpcClient`/`PionSignalingAdapter` against the configured endpoint and adds `SipsorcerySfuProcess` only when `Sipsorcery:BinaryPath` is set. Go path unchanged. |
| `Util/Pion/PionSignalingAdapter.cs` | Compact answer now uses the `a=candidate` port for `m=audio`/`a=rtcp` (falling back to the configured `Port` when the answer has no candidate, so Pion is unchanged) and returns the answer's video codec instead of a fixed `H264`. |
| `Util/Pion/PionIpcClient.cs` | Optional null-suppressed `videoCodec`/`video_codec` fields on `PionIpcPayload`; outgoing frames are unchanged while they are null. |
| `Util/Pion/tests/Spacebar.Pion.Verify/Program.cs` | Added a `ping` command (waits for the IPC connection, then `RequestAsync`); `offer` now defaults to the most recently joined client. |
| `Util/Pion/tests/SfuProviderSmoke.ps1` | New: builds `Spacebar.Sfu` and the harness, starts the SFU on a temporary AF_UNIX socket, then asserts a ping/pong round trip and that the compact offer answer uses the SFU candidate port (not the configured one) and the answer codec. `-SfuDll` reuses a prebuilt SFU. No Go SDK, no aiortc. |
| `Util/Pion/README.md`, `Media/Parity.md`, `docs/parity/native-sfu-design.md` | Documented the provider switch, native SFU flags/config, and the smoke test. |

Config keys: `Spacebar:Voice:Sfu:Provider` (`pion`|`sipsorcery`), `Spacebar:Voice:Sfu:Sipsorcery:BinaryPath`,
`...:Sipsorcery:PortMin`/`PortMax` (fallback top-level `PortMin`/`PortMax`),
`...:Sipsorcery:CertificatePath`/`CertificatePassword` (fallback top-level), plus the existing
`Enabled`, `PublicIp`, `Port`, `IpcTransport`, `IpcPath`, `RequestTimeoutMs`.

Verification: `dotnet build Spacebar.sln -c Debug` -> **0 errors**;
`SfuProviderSmoke.ps1` -> **PASS: ping/pong round trip; compact answer used SFU candidate port
52000 (not 5000) and codec H264** (run under Windows PowerShell 5.1; `pwsh` is not installed
here). The harness is invoked with configured port 5000 while the SFU runs 52000-52100, so the
port assertion proves the candidate port wins.

Adapter hook (closed). Exact lines in `Spacebar.API/Util/Pion/PionSignalingAdapter.cs`:
`:408` (`var answerPort = port;`), `:417` (`answerPort = parsedPort;`), `:428`
(`var selectedVideoCodec = response.VideoCodec ?? response.VideoCodecSnake ??
ParseVideoCodec(answerLines) ?? "H264";`), `:433` (`var compact = $"m=audio {answerPort}
ICE/SDP\n" +`), `:436` (`$"a=rtcp:{answerPort}\n" +`), `:441` (`return (compact,
selectedVideoCodec);`), `:300` (`ParseVideoCodec`); optional IPC fields at
`PionIpcClient.cs:92-93`. Desired IPC field (not yet emitted by the media worker): an optional
`videoCodec` (camelCase; `video_codec` also accepted) on the offer response, set from
`SfuPeer.SelectedVideoCodec`. The note for the media worker is in `Spacebar.Sfu/README.md`;
no media-worker source file was edited.