# C# SFU options (evaluated 2026-12-09)

> **Status (2026-12-10):** implemented as `Spacebar.Sfu` (SIPSorcery) with simulcast/RID and
> RTX at the RTP/SDP layer. This evaluation is retained for context.

Goal: a C# media server that can replace the external Go `pion-sfu` for 3+ participant
calls, Go Live and stage channels. The existing `Util/Pion/**` adapter is C# but only speaks the
Go SFU's IPC; it is not an SFU.

## Candidates

| Candidate | Build/run result | Engine | Native binary? | License | Stars / last push |
| --- | --- | --- | --- | --- | --- |
| **Antelcat/mediasoup-sharp** (`v3`) | **Builds and runs** after sparse-checking `worker/fbs` (the `mediasoup` submodule was empty; 342 missing FlatBuffers types before that). Demo starts `mediasoup-worker 3.15.7`, UDP/TCP 44444, `https://[::]:4443`; `/`, `/swagger` 200; protoo WebSocket 101 + `mediasoup-version` notification. Browser UI not exercised (demo submodule absent). | mediasoup Router/Transport/Producer/Consumer | Yes — `mediasoup-worker.exe` win-x64 / linux-x64 | MIT | 12 / 2025-04 |
| **albyho/Tubumu.Mediasoup** | **Builds and runs** with `-p:NoWarn=NU1605` (Http.Abstractions 2.3.13→2.3.0). Meeting.Web on `http://[::]:9000`; worker 3.15.7; WebRtcServer 44444; `/`, `/swagger` 200. | mediasoup | Yes — same worker | MIT | 28 / 2025-05 |
| **dorisoy/Dorisoy.Mediasoup** | **Build fails**: 3× `CS0234 'Log' does not exist in namespace 'FBS'` in checked-in generated code, no `.fbs` sources. It is a rebrand of Tubumu (same layout, v6.2.0, author "Alby") and uses native runtime packages despite the "pure C#" claim. | mediasoup | Yes | MIT | 28 / 2026-10 |
| **sipsorcery-org/sipsorcery** | **Builds** (`net8.0`, `net9.0`, 0 errors). Not an SFU: per-peer `RTCPeerConnection`, `OnRtpPacketReceivedByIndex`, `SendRtpRaw`, RTCP PLI/NACK/FIR + resend buffers, but no router/consumer model, simulcast, per-consumer BWE or SDP fan-out. The `CloudflareSfu` example is a client for Cloudflare's hosted SFU; maintainers state in #1180/#1202 it was not built for SFU A/V performance. | WebRTC library | No (pure C#) | BSD-3-Clause | 1,966 / active |
| **Anapher/Strive** | No reusable C# SFU: its SFU is Node/TypeScript `mediasoup 3.7.12` under `src/Services/SFU`; the C# side is conference management over RabbitMQ. Last push 2023-02. | Node mediasoup | Node | Apache-2.0 | 212 / 2023 |

## Recommendation

Use **Antelcat/mediasoup-sharp** as the engine behind a new `Util/Mediasoup/**` adapter that maps
the existing Discord voice opcodes to `Router` / `WebRtcTransport` / `Producer` / `Consumer`, while
keeping the current Pion IPC adapter behind its config flag until parity. `Tubumu.Mediasoup` is the
fallback wrapper (same native worker 3.15.7), so the adapter is portable.

Why:
- mediasoup already owns ICE/DTLS/SRTP, RTP fan-out, simulcast, NACK/PLI, congestion control and BWE.
- A Pion-IPC facade over mediasoup would mean reimplementing the Go SFU's IPC + SDP semantics (two
  protocols), and SIPSorcery would mean building the entire SFU (4–8 weeks for a minimal prototype,
  2–4 months to harden, highest risk).
- The native two-peer libdatachannel path already proves C# can terminate WebRTC media; the SFU gap
  is fan-out, which mediasoup solves.

### First five steps

1. Pin `Antelcat/mediasoup-sharp` + the win-x64/linux-x64 `mediasoup-worker` runtime and retarget to
   net11 behind a disabled flag (`Spacebar:Voice:Sfu:Provider=mediasoup`).
2. Add a worker-hosted `IHostedService` that starts/supervises `mediasoup-worker` (one worker per
   host, configurable `NumberOfWorkers`).
3. Room → `Router` manager, reusing the existing voice-ticket auth and room ids.
4. Signaling mapping: `IDENTIFY` → create transport, `SELECT_PROTOCOL` → `connect` + `Produce`,
   `VIDEO` → `Consume`/`Pause`, SSRC maps, speaking via `AudioLevelObserver`.
5. Headless two-peer verification against the real worker, then a flagged cutover; keep Pion as the
   default until the mediasoup path passes the same contracts.

### Risks

- `mediasoup-sharp` is a 12-star single-maintainer project (last push 2025-04, net7 target, build
  depends on a submodule pin). `Dorisoy` is broken; `Tubumu` needs a NU1605 suppression.
- This still ships a native binary (the C++ `mediasoup-worker`), so it removes Go, not native
  deployment. If "pure C# source only" is mandatory, SIPSorcery is the only route and the SFU has
  to be written in this repo.