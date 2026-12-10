#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Moderation media effects for Spacebar.Sfu (VOI-06).

The old Pion evidence only asserted that the moderate frame was written to the
pipe. This harness observes the media plane with real aiortc peers:

  blockAudio  -> the publisher's audio stops at every subscriber, video continues
  blockVideo  -> the publisher's video stops, audio continues
  deaf        -> the moderated subscriber stops receiving audio, video continues
  unblocking  -> both directions resume

Usage (aiortc venv):
  python Spacebar.Sfu/tests/moderation.py
"""
from __future__ import annotations

import argparse
import asyncio
import random
import sys
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import interop as H  # noqa: E402


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--sfu-exe", help="Spacebar.Sfu executable or dll (default: Release build)")
    parser.add_argument("--video-codec", choices=("vp8", "h264", "auto"), default="vp8")
    parser.add_argument("--window", type=float, default=1.5, help="seconds per observation window")
    parser.add_argument("--port-min", type=int)
    parser.add_argument("--port-max", type=int)
    parser.add_argument("--show-sfu-log", action="store_true")
    return parser.parse_args(argv)


async def observe(pc, seconds: float):
    peaks, frames = await asyncio.gather(
        H.collect_audio_peaks(pc, seconds),
        H.collect_video_frames(pc, seconds))
    return peaks, frames


def heard(peaks, hz: int) -> bool:
    return any(abs(peak - hz) < 30 for peak in peaks)


async def run_scenario(args, ctx: H.Context) -> None:
    results = ctx.results
    publisher = await H.create_peer(ctx, "mod-pub", 440, args.video_codec)
    observer = await H.create_observer(ctx, "mod-sub", args.video_codec)
    await H.publish(ctx, publisher)
    await H.subscribe(ctx, observer, publisher, "audio")
    await H.subscribe(ctx, observer, publisher, "video")
    await asyncio.sleep(0.5)

    # moderate is fire-and-forget in the Pion adapter (no response is sent back).
    async def moderate(**fields):
        await H.ipc_call(ctx, "moderate", expect_response=False, clientId="mod-pub", **fields)

    async def moderate_sub(**fields):
        await H.ipc_call(ctx, "moderate", expect_response=False, clientId="mod-sub", **fields)

    # Forwarding counters are the authoritative media-plane effect: a client's jitter
    # buffer can keep playing already-delivered audio for a moment after the SFU stops.
    async def forwarded(client: str, kind: str) -> int:
        response = await H.ipc_call(ctx, "stats", clientId=client, trackType=kind)
        return int((response.get("payload") or {}).get("forwarded") or 0)

    async def assert_stopped(label: str, client: str, kind: str) -> None:
        await asyncio.sleep(0.6)
        before = await forwarded(client, kind)
        await asyncio.sleep(0.8)
        after = await forwarded(client, kind)
        results.check(label, after <= before + 1, f"forwarded {before} -> {after}")

    async def assert_flowing(label: str, client: str, kind: str) -> None:
        before = await forwarded(client, kind)
        await asyncio.sleep(0.8)
        after = await forwarded(client, kind)
        results.check(label, after > before, f"forwarded {before} -> {after}")

    peaks, frames = await observe(observer.pc, args.window)
    results.check("baseline audio reaches the subscriber", heard(peaks, 440),
                  f"peaks={sorted({round(p) for p in peaks})[:8]}")
    results.check("baseline video reaches the subscriber", bool(frames), f"{len(frames)} frames")

    # blockAudio ---------------------------------------------------------------
    await moderate(blockAudio=True, blockVideo=False, deaf=False)
    await assert_stopped("blockAudio stops audio forwarding", "mod-sub", "audio")
    _, frames = await observe(observer.pc, args.window)
    results.check("blockAudio leaves video flowing", bool(frames), f"{len(frames)} frames")

    await moderate(blockAudio=False, blockVideo=False, deaf=False)
    await assert_flowing("audio forwarding resumes after unblock", "mod-sub", "audio")
    peaks, _ = await observe(observer.pc, args.window)
    results.check("audio resumes after unblock", heard(peaks, 440),
                  f"peaks={sorted({round(p) for p in peaks})[:8]}")

    # blockVideo ---------------------------------------------------------------
    await moderate(blockAudio=False, blockVideo=True, deaf=False)
    await assert_stopped("blockVideo stops video forwarding", "mod-sub", "video")
    peaks, _ = await observe(observer.pc, args.window)
    results.check("blockVideo leaves audio flowing", heard(peaks, 440),
                  f"peaks={sorted({round(p) for p in peaks})[:8]}")

    await moderate(blockAudio=False, blockVideo=False, deaf=False)
    await assert_flowing("video forwarding resumes after unblock", "mod-sub", "video")
    _, frames = await observe(observer.pc, args.window)
    results.check("video resumes after unblock", bool(frames), f"{len(frames)} frames")

    # deaf (subscriber side) ---------------------------------------------------
    await moderate_sub(blockAudio=False, blockVideo=False, deaf=True)
    await assert_stopped("deaf stops inbound audio forwarding", "mod-sub", "audio")
    _, frames = await observe(observer.pc, args.window)
    results.check("deaf leaves video flowing", bool(frames), f"{len(frames)} frames")

    await moderate_sub(blockAudio=False, blockVideo=False, deaf=False)
    await assert_flowing("audio forwarding resumes after undeaf", "mod-sub", "audio")
    peaks, _ = await observe(observer.pc, args.window)
    results.check("audio resumes after undeaf", heard(peaks, 440),
                  f"peaks={sorted({round(p) for p in peaks})[:8]}")

    await observer.pc.close()
    await publisher.pc.close()


async def main_async(args) -> int:
    H.force_loopback_ice()
    repo = H.find_repo_root()
    from pathlib import Path as _Path
    executable = _Path(args.sfu_exe) if args.sfu_exe else H.default_sfu_executable(repo)
    if not executable.exists():
        print(f"SFU executable not found: {executable}", file=sys.stderr)
        return 2

    endpoint = ("pipe", f"sfu-moderation-{uuid.uuid4().hex[:8]}")
    port_min = args.port_min or random.randrange(20000, 59000, 2)
    port_max = args.port_max or port_min + 100
    sfu = H.SfuProcess(executable, ["--pipe", endpoint[1], "--public-ip", "127.0.0.1",
                                    "--port-min", str(port_min), "--port-max", str(port_max)], repo)
    results = H.Results()
    print(f"starting {executable.name} on pipe {endpoint[1]} (ports {port_min}-{port_max})", flush=True)
    sfu.start()
    ipc = None
    try:
        await H.in_daemon_thread(sfu.wait_for_listening)
        ipc = await H.in_daemon_thread(H.connect_ipc, endpoint, 20.0)
        ctx = H.Context(sfu=sfu, ipc=ipc, results=results, signalling_only=False)
        await run_scenario(args, ctx)
    except Exception as exc:  # noqa: BLE001
        results.check("moderation scenario completed", False, f"{type(exc).__name__}: {exc}")
    finally:
        sfu.stop()
        if ipc is not None:
            try:
                ipc.close()
            except Exception:  # noqa: BLE001
                pass
    code = results.summary()
    if code != 0 and args.show_sfu_log:
        print("\n---- Spacebar.Sfu output (tail) ----")
        print("\n".join(sfu.lines_since(0)[-80:]))
    return code


if __name__ == "__main__":
    sys.exit(asyncio.run(main_async(parse_args())))
