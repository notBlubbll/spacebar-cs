#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Simulcast/RID and RTX checks for Spacebar.Sfu.

Two phases:

1. Runs the in-process self-test (--self-test), whose synthetic harness asserts
   layer selection, layer switching, the per-layer keyframe cache, RFC 4588 RTX wrapping
   and the SDP simulcast/RTX lines.
2. Starts a real Spacebar.Sfu process and drives a simulcast offer through the IPC,
   asserting the answer carries the receive-side simulcast/RID/RTX attributes.

aiortc cannot express simulcast senders, so the media-level assertions live in the C#
synthetic harness (phase 1) rather than in a browser-style client; the IPC phase covers
the real SDP negotiation path.

Usage (works without the aiortc venv for phase 1):
  python Spacebar.Sfu/tests/simulcast_rtx.py
  python Spacebar.Sfu/tests/simulcast_rtx.py --sfu-exe path/to/Spacebar.Sfu.exe --no-signalling
"""
from __future__ import annotations

import argparse
import asyncio
import os
import random
import subprocess
import sys
import uuid
from pathlib import Path


class Results:
    def __init__(self) -> None:
        self.passed = 0
        self.failed = 0
        self.skipped = 0
        self.failures: list[str] = []

    def check(self, name: str, ok: bool, detail: str = "") -> bool:
        if ok:
            self.passed += 1
            print(f"  PASS {name}" + (f" ({detail})" if detail else ""))
        else:
            self.failed += 1
            self.failures.append(name + (f": {detail}" if detail else ""))
            print(f"  FAIL {name}" + (f": {detail}" if detail else ""))
        return ok

    def skip(self, name: str, reason: str) -> None:
        self.skipped += 1
        print(f"  SKIP {name} ({reason})")

    def summary(self) -> int:
        print(f"\n==== simulcast/RTX: {self.passed} PASS, {self.failed} FAIL, {self.skipped} SKIP ====")
        for failure in self.failures:
            print(f"  FAILED: {failure}")
        return 0 if self.failed == 0 else 1


def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for parent in [here.parent, *here.parents]:
        if (parent / "Spacebar.sln").exists():
            return parent
    return here.parents[3]


def default_sfu_executable(repo: Path) -> Path:
    name = "Spacebar.Sfu.exe" if os.name == "nt" else "Spacebar.Sfu"
    return repo / "Spacebar.Sfu" / "bin" / "Release" / "net11.0" / name


def resolve_executable(repo: Path, explicit: str | None) -> Path:
    if explicit:
        return Path(explicit)
    release = default_sfu_executable(repo)
    candidates = [release] if release.exists() else []
    artifacts = repo / ".artifacts" / "bin" / "Spacebar.Sfu" / "debug"
    if artifacts.exists():
        candidates += [c for c in artifacts.glob("**/Spacebar.Sfu*")
                       if c.suffix.lower() in (".exe", ".dll")]
    if not candidates:
        return release
    # Prefer the newest build so a stale Release binary cannot shadow the working tree.
    return max(candidates, key=lambda c: c.stat().st_mtime)


def run_self_test(executable: Path, repo: Path) -> tuple[int, str]:
    command = [str(executable), "--self-test"]
    if executable.suffix.lower() == ".dll":
        command = ["dotnet", *command]
    completed = subprocess.run(command, cwd=repo, capture_output=True, text=True, timeout=180)
    return completed.returncode, completed.stdout + completed.stderr


def phase_self_test(results: Results, executable: Path, repo: Path) -> None:
    print(f"[1/2] self-test: {executable}")
    if not executable.exists():
        results.skip("in-process simulcast/RTX self-test", f"executable not found: {executable}")
        return
    code, output = run_self_test(executable, repo)
    ok_lines = [line for line in output.splitlines() if line.strip().startswith("ok:")]
    for _ in ok_lines:
        results.passed += 1
    required = [
        "subscriber receives only the selected (highest) layer",
        "layer switch forwards only the new layer",
        "cached keyframe belongs to the selected layer",
        "RTX packet uses the negotiated RTX payload type",
        "RTX packet uses the negotiated RTX SSRC",
        "RTX payload carries the original sequence number",
        "answer has simulcast recv",
        "answer negotiates RTX",
    ]
    for marker in required:
        if marker not in output:
            results.check(marker, False, "marker missing from self-test output")
    results.check("self-test exit code", code == 0, f"exit {code}")
    print(f"  ({len(ok_lines)} in-process assertions reported ok)")


SIMULCAST_OFFER = (
    "v=0\r\no=- 4611731400430051336 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n"
    "a=group:BUNDLE 0 1\r\n"
    "a=ice-ufrag:remoteUfrag\r\na=ice-pwd:remotePwdRemotePwdRemotePwd12\r\n"
    "a=fingerprint:sha-256 AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99\r\n"
    "a=setup:active\r\n"
    "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n"
    "c=IN IP4 0.0.0.0\r\na=mid:0\r\na=sendrecv\r\na=rtcp-mux\r\n"
    "a=rtpmap:111 opus/48000/2\r\na=fmtp:111 minptime=10;usedtx=1;useinbandfec=1\r\n"
    "m=video 9 UDP/TLS/RTP/SAVPF 103 104\r\n"
    "c=IN IP4 0.0.0.0\r\na=mid:1\r\na=sendrecv\r\na=rtcp-mux\r\n"
    "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id\r\n"
    "a=extmap:5 urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id\r\n"
    "a=rid:low send\r\na=rid:mid send\r\na=rid:high send\r\n"
    "a=simulcast:send low;mid;high\r\n"
    "a=ssrc-group:SIM 111 222 333\r\n"
    "a=rtpmap:103 H264/90000\r\n"
    "a=fmtp:103 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f\r\n"
    "a=rtpmap:104 rtx/90000\r\na=fmtp:104 apt=103\r\n"
)


async def phase_signalling(results: Results, executable: Path, repo: Path) -> None:
    print("[2/2] IPC signalling: simulcast offer -> answer")
    try:
        sys.path.insert(0, str(Path(__file__).parent))
        from interop import SfuProcess, connect_ipc, in_daemon_thread  # noqa: PLC0415
    except Exception as exc:  # noqa: BLE001 - aiortc or interop.py unavailable
        results.skip("IPC simulcast/RTX answer attributes", f"aiortc harness unavailable: {exc}")
        return
    if not executable.exists():
        results.skip("IPC simulcast/RTX answer attributes", f"executable not found: {executable}")
        return

    name = f"sfu-simulcast-{uuid.uuid4().hex[:8]}"
    port_min = random.randrange(20000, 59000, 2)
    sfu = SfuProcess(executable, ["--pipe", name, "--public-ip", "127.0.0.1",
                                  "--port-min", str(port_min), "--port-max", str(port_min + 50)], repo)
    sfu.start()
    ipc = None
    try:
        await in_daemon_thread(sfu.wait_for_listening)
        ipc = await in_daemon_thread(connect_ipc, ("pipe", name), 20.0)
        joined = await in_daemon_thread(ipc.request, "join", clientId="simulcast-peer")
        results.check("join for the simulcast offer", joined.get("payload", {}).get("type") == "joined",
                      str(joined.get("error") or joined.get("payload")))
        answer = await in_daemon_thread(ipc.request, "offer", clientId="simulcast-peer", sdp=SIMULCAST_OFFER)
        if answer.get("error"):
            results.check("offer with simulcast attributes accepted", False, answer["error"])
            return
        sdp = answer["payload"].get("sdp") or ""
        results.check("offer with simulcast attributes accepted", bool(sdp))
        for attr in ("a=simulcast:recv low;mid;high", "a=rid:low recv",
                     "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id",
                     "a=ssrc-group:SIM 111 222 333", "a=rtpmap:104 rtx/90000",
                     "a=fmtp:104 apt=103", "a=ssrc-group:FID"):
            results.check(f"answer contains {attr}", attr in sdp)

        # DAVE/E2EE flag over the real IPC path. The payload stays opaque, so the live
        # harness can only prove the flag is accepted and a subscription still forms;
        # the opaque NACK -> byte-identical RTX assertion is in the C# self-test.
        dave_joined = await in_daemon_thread(ipc.request, "join", clientId="dave-peer")
        results.check("join for the encrypted peer",
                      dave_joined.get("payload", {}).get("type") == "joined",
                      str(dave_joined.get("error") or dave_joined.get("payload")))
        await in_daemon_thread(ipc.request, "publish", expect_response=False,
                               clientId="simulcast-peer", trackType="video",
                               ssrc=0x1234, rtxSsrc=0x1235, encrypted=True)
        dave_subscribed = await in_daemon_thread(ipc.request, "subscribe", clientId="dave-peer",
                                                 publisherId="simulcast-peer", trackType="video",
                                                 encrypted=True)
        results.check("encrypted publish/subscribe accepted",
                      not dave_subscribed.get("error") and
                      dave_subscribed.get("payload", {}).get("type") == "subscribed",
                      str(dave_subscribed.get("error") or dave_subscribed.get("payload")))
        await in_daemon_thread(ipc.request, "leave", clientId="dave-peer")
        await in_daemon_thread(ipc.request, "leave", clientId="simulcast-peer")
    except Exception as exc:  # noqa: BLE001
        results.check("IPC simulcast signalling completed", False, f"{type(exc).__name__}: {exc}")
    finally:
        sfu.stop()
        if ipc is not None:
            try:
                ipc.close()
            except Exception:  # noqa: BLE001
                pass


async def main_async(args) -> int:
    repo = find_repo_root()
    executable = resolve_executable(repo, args.sfu_exe)
    results = Results()
    phase_self_test(results, executable, repo)
    if args.signalling:
        await phase_signalling(results, executable, repo)
    else:
        results.skip("IPC simulcast/RTX answer attributes", "--no-signalling")
    return results.summary()


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--sfu-exe", help="Spacebar.Sfu executable or dll")
    parser.add_argument("--no-signalling", dest="signalling", action="store_false",
                        help="skip the live IPC offer/answer phase")
    parser.set_defaults(signalling=True)
    return parser.parse_args(argv)


if __name__ == "__main__":
    sys.exit(asyncio.run(main_async(parse_args())))
