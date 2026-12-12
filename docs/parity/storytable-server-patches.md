# storytable-server-patches audit

Source: https://github.com/createusernam/storytable-server-patches
Pinned commit: `ddc10149422f66612eb5470ab13a044edd1169e2` (2026-02-17, "Publish Spacebar Server patches (AGPL-3.0 Section 13 compliance)")
Audited: 2026-12-12 against `spacebar-cs-snapshot` (native C# port).

## What the repo is

Not a git patch series against a pinned upstream commit. It is a deployment-time patcher
(`apply-patches.sh` + `patch-message-relations.py` + README) that rewrites **compiled JS** of
`spacebarchat/server` and `node_modules/@spacebarchat/medooze-webrtc`. The README pins no
Spacebar revision; the target is whatever build is installed at `/opt/spacebar/server`.
Published for AGPL-3.0 §13 network-use compliance. It contains **3 patches**.

Patch kinds: two are Medooze voice-engine workarounds (the dormant Node media engine),
one is a message-query performance fix for the TypeORM eager-load.

## Classification

| # | Patch | Touches | Classification | Evidence |
| --- | --- | --- | --- | --- |
| 1 | SRTP protection profiles: `setDefaultSRTProtectionProfiles("SRTP_AES128_CM_SHA1_80:SRTP_AES128_CM_SHA1_32")` after `MediaServer.createEndpoint()` | `node_modules/@spacebarchat/medooze-webrtc/dist/MedoozeSignalingDelegate.js` | **excluded** | The port does not use Medooze. Voice SFU is the operator-run Go Pion process (default) or the native `Spacebar.Sfu` (SIPSorcery 10.0.21): `Spacebar.API/Util/Pion/PionRegistration.cs:17-35`, `Spacebar.Sfu/README.md:3`. `docs/parity/sfu-implementation-notes.md:13` records Medooze as "a media engine, not a Spacebar voice server", and `:63` notes it is Linux/macOS/Raspberry Pi only. No `medooze` reference exists outside `docs/`. SIPSorcery negotiates DTLS-SRTP profiles itself; there is no empty-default bug to patch (`Spacebar.Sfu/Media/SipsorceryMedia.cs:630-647` uses its SRTP context). |
| 2 | Strip `Message.find()` relations to `author + attachments + mentions` (10s → ~100ms) | `dist/api/routes/channels/#channel_id/messages/index.js` | **already** | The C# read path never does the 12+-relation eager load. `Spacebar.API/Controllers/API/Chat/MessageReads.cs:26` loads a page with one set-based SQL projection over `OPENJSON(@ids)`; replies are a second batched query limited to the referenced ids (`:119-131`, `LoadMessages(..., false)`), not per-message nested includes. The patch's goal (fast list reads) is met, and `referenced_message` is still returned correctly for replies, which the JS patch drops. |
| 3 | DTLS setup direction: inject `a=setup:passive` into the SDP answer in `onOffer()` | `node_modules/@spacebarchat/medooze-webrtc/dist/MedoozeSignalingDelegate.js` | **excluded** | Medooze-specific DTLS role requirement. The native SFU deliberately answers `a=setup:active` (DTLS client): `Spacebar.Sfu/Media/SipsorceryMedia.cs:473-475` normalises `actpass` → `active`, and `Spacebar.Sfu/README.md:146` documents SIPSorcery 10.0.21 always answering active for an offer. On the Pion path the port only relays SDP and carries the SFU's actual `a=setup` role (`Spacebar.API/Util/Pion/README.md:139`). The port has no Medooze endpoint whose answer could need `passive`. |

Counts: **3 patches — 0 needed / 1 already / 2 excluded**.

## What to implement

None. No patch in this repo describes a route or behavior the native port lacks:
- Patches 1 and 3 fix bugs in the Medooze engine, which the port does not use.
- Patch 2 is a TypeORM eager-load performance fix; the C# read path is already a single
  set-based page query plus one batched reply query.

## Caveats

- The repo pins no upstream Spacebar commit, so this audit is of the three patches as
  published at `ddc1014`, not of a specific Spacebar build they were applied to.
- Patch 2 is a performance trade-off, not a Discord behavior: it also removes
  `referenced_message` from list payloads. The port keeps the field and stays fast, so
  there is nothing to port.
