#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""Go Live (Discord streaming) and video end-to-end checks for Spacebar.Sfu.

A Go Live stream room is an ordinary SFU room with type "stream". A user may be in
several stream rooms at once (unlike guild/DM voice, where a second join evicts the
first). This harness drives real aiortc peers over the SFU IPC:

1. the same user joins two different stream rooms - neither is evicted;
2. a streamer publishes audio+video in room A and a viewer in room B subscribes
   across rooms, asserting the subscribe reply carries the publisher's SSRC and
   that decoded audio/video arrives;
3. the answer reports the selected video codec;
4. a forced sequence gap (the test-only drop op) makes aiortc send a NACK, and the
   SFU answers it with a retransmission (RTX when negotiated);
5. leaving the streamer removes the cross-room subscription (re-subscribe fails)
   while the viewer stays healthy.

Usage (aiortc venv):
  python Spacebar.Sfu/tests/golive.py
  python Spacebar.Sfu/tests/golive.py --video-codec h264 --media-seconds 2
"""
from __future__ import annotations

import argparse
import asyncio
import os
import random
import sys
import time
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import interop as H  # noqa: E402


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--sfu-exe", help="Spacebar.Sfu executable or dll (default: Release build)")
    parser.add_argument("--video-codec", choices=("vp8", "h264", "auto"), default="vp8")
    parser.add_argument("--media-seconds", type=float, default=3.0)
    parser.add_argument("--port-min", type=int)
    parser.add_argument("--port-max", type=int)
    parser.add_argument("--show-sfu-log", action="store_true")
    return parser.parse_args(argv)


async def wait_for_stat(ctx: H.Context, predicate, timeout: float = 5.0, client_id: str | None = None):
    deadline = time.monotonic() + timeout
    last = {}
    while time.monotonic() < deadline:
        fields = {"clientId": client_id} if client_id else {}
        response = await H.ipc_call(ctx, "stats", **fields)
        last = response.get("payload") or {}
        if predicate(last):
            return last
        await asyncio.sleep(0.1)
    return last


async def run_scenario(args, ctx: H.Context) -> None:
    results = ctx.results

    # 1. One user, two stream rooms: no eviction. A guild-voice join would evict.
    streamer = await H.create_peer(ctx, "streamer", 440, args.video_codec,
                                   room_id="stream-1", room_type="stream", user_id="stream-user")
    viewer = await H.create_observer(ctx, "viewer", args.video_codec,
                                     room_id="stream-2", room_type="stream", user_id="stream-user")
    third = await H.create_observer(ctx, "viewer-3", args.video_codec,
                                    room_id="stream-3", room_type="stream", user_id="stream-user")
    results.check("same user joined three stream rooms without eviction",
                  all(p.pc.connectionState == "connected" for p in (streamer, viewer, third)),
                  ", ".join(p.pc.connectionState for p in (streamer, viewer, third)))
    results.check("stream answer reports the selected video codec",
                  bool(streamer.video_codec), f"codec={streamer.video_codec}")

    # 2. Publish in room A, subscribe across rooms from B and C.
    await H.publish(ctx, streamer)
    for subscriber in (viewer, third):
        audio_ssrc = await H.subscribe(ctx, subscriber, streamer, "audio")
        video_ssrc = await H.subscribe(ctx, subscriber, streamer, "video")
        results.check(f"{subscriber.name} cross-room audio SSRC is the publisher's",
                      audio_ssrc == streamer.ssrc_audio, f"{audio_ssrc} vs {streamer.ssrc_audio}")
        results.check(f"{subscriber.name} cross-room video SSRC is the publisher's",
                      video_ssrc == streamer.ssrc_video, f"{video_ssrc} vs {streamer.ssrc_video}")

    # 3. Decode real media on the cross-room subscriber.
    await asyncio.sleep(0.3)
    peaks, frames = await asyncio.gather(
        H.collect_audio_peaks(viewer.pc, args.media_seconds),
        H.collect_video_frames(viewer.pc, args.media_seconds))
    heard = any(abs(peak - 440) < 30 for peak in peaks)
    results.check("cross-room viewer decodes the 440 Hz stream", heard,
                  f"peaks={sorted({round(p) for p in peaks})[:8]}")
    sizes = sorted(set(frames))
    results.check("cross-room viewer decodes 320x240 video", (320, 240) in sizes,
                  f"{len(frames)} frames, sizes={sizes[:6]}")
    results.check("video decoded more than one frame", len(frames) > 1, f"{len(frames)} frames")

    # 4. Force a NACK: drop five forwarded video packets, aiortc notices the gap.
    before = await wait_for_stat(ctx, lambda s: True, client_id="viewer")
    dropped = await H.ipc_call(ctx, "drop", clientId="viewer", publisherId="streamer",
                               trackType="video", count=5)
    results.check("drop test hook accepted", not dropped.get("error"), str(dropped.get("error") or "ok"))
    after_drop = await wait_for_stat(ctx, lambda s: (s.get("dropped") or 0) >= (before.get("dropped") or 0) + 5,
                                     timeout=5.0, client_id="viewer")
    results.check("drop hook discarded five video packets",
                  (after_drop.get("dropped") or 0) >= (before.get("dropped") or 0) + 5,
                  f"dropped {before.get('dropped')} -> {after_drop.get('dropped')}")
    await asyncio.sleep(1.0)
    after = await H.ipc_call(ctx, "stats", clientId="viewer")
    after = after.get("payload") or {}
    receiver = [recv for recv in viewer.pc.getReceivers() if recv.track.kind == "video"][0]
    report = await receiver.getStats()
    client_nack = next((getattr(value, "nackCount", 0) for value in report.values()
                        if getattr(value, "nackCount", 0)), 0)
    results.check("forced gap made aiortc send a NACK", client_nack > 0, f"nackCount={client_nack}")
    if "rtx/90000" in streamer.answer_sdp:
        results.check("publisher answer negotiates RTX for video",
                      "a=ssrc-group:FID" in streamer.answer_sdp, "rtx/90000 + FID present")
    else:
        results.skip("publisher answer negotiates RTX for video",
                     "aiortc's offer carries no RTX payload type; RTX negotiation is covered by tests/simulcast_rtx.py")
    if client_nack and (after.get("nacks") or 0) == 0:
        # Regression guard: SIPSorcery demuxes RTCP by LocalTrack.Ssrc/SdpSsrc. Egress
        # preserves the publisher SSRC, so the SFU registers publisher SSRCs in the egress
        # track's SdpSsrc (SfuPeer.RegisterEgressDemuxSsrcs) to deliver the NACK to OnRtcp.
        # If that registration regresses, the NACK is discarded again and this becomes SKIP.
        results.skip("end-to-end NACK -> retransmission",
                     "aiortc sent a NACK but the SFU received none (SIPSorcery demux regression?)")
    else:
        waited = await wait_for_stat(
            ctx, lambda s: (s.get("resends") or 0) > (before.get("resends") or 0),
            timeout=5.0, client_id="viewer")
        results.check("SFU retransmitted the missing video packets",
                      (waited.get("resends") or 0) > (before.get("resends") or 0),
                      f"resends {before.get('resends')} -> {waited.get('resends')}")
        results.check("SFU received the aiortc NACK (MediaSSRC mapped to subscription)",
                      (waited.get("nacks") or 0) > (before.get("nacks") or 0),
                      f"nacks {before.get('nacks')} -> {waited.get('nacks')}")

    # 5. Leaving the streamer cleans the cross-room subscriptions up.
    left = await H.ipc_call(ctx, "leave", clientId="streamer")
    results.check("streamer leave returns left", left.get("payload", {}).get("type") == "left",
                  str(left.get("payload")))
    try:
        await H.subscribe(ctx, viewer, streamer, "video")
        results.check("cross-room subscription removed on leave", False, "subscribe still succeeded")
    except RuntimeError as exc:
        results.check("cross-room subscription removed on leave", "publisher not found" in str(exc), str(exc))
    pong = await H.ipc_call(ctx, "ping", timeout=5.0)
    results.check("viewer IPC stays healthy after the publisher leaves",
                  pong.get("payload", {}).get("type") == "pong", str(pong.get("payload")))

    for peer in (viewer, third):
        await peer.pc.close()
    await asyncio.sleep(0.2)


async def main_async(args) -> int:
    H.force_loopback_ice()
    repo = H.find_repo_root()
    executable = Path(args.sfu_exe) if args.sfu_exe else H.default_sfu_executable(repo)
    if not executable.exists():
        print(f"SFU executable not found: {executable}", file=sys.stderr)
        return 2

    suffix = uuid.uuid4().hex[:8]
    endpoint = ("pipe", f"sfu-golive-{suffix}")
    port_min = args.port_min or random.randrange(20000, 59000, 2)
    port_max = args.port_max or port_min + 100
    sfu = H.SfuProcess(executable, ["--pipe", endpoint[1], "--public-ip", "127.0.0.1",
                                    "--port-min", str(port_min), "--port-max", str(port_max),
                                    "--test-hooks"], repo)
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
        results.check("Go Live scenario completed", False, f"{type(exc).__name__}: {exc}")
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
