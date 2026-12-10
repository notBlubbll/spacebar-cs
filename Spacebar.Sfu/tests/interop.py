#!/usr/bin/env python3
# SPDX-License-Identifier: AGPL-3.0-or-later
"""aiortc interoperability harness for Spacebar.Sfu.

Drives a real Spacebar.Sfu process over its IPC (4-byte big-endian length + UTF-8 JSON)
with three real aiortc peers, then checks join/offer/answer, publish/subscribe, decoded
audio tones and VP8 video, PLI relay, unsubscribe, leave and reconnect.

The SFU's IPC endpoint is a Windows named pipe on win32 (Python there has no AF_UNIX) and
an AF_UNIX socket elsewhere; both speak the same framing.

Usage (aiortc venv):
  python Spacebar.Sfu/tests/interop.py
  python Spacebar.Sfu/tests/interop.py --signalling-only
  python Spacebar.Sfu/tests/interop.py --sfu-exe path/to/Spacebar.Sfu.exe --video-codec vp8

Exit code is non-zero when a required check fails. --signalling-only marks media checks
as SKIP so the signalling contract can be verified while the media slice is incomplete.
"""
from __future__ import annotations

import argparse
import asyncio
import concurrent.futures
import json
import os
import random
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from dataclasses import dataclass, field
from fractions import Fraction
from pathlib import Path

import aioice.ice
import av
import numpy as np
from aiortc import (
    AudioStreamTrack,
    RTCConfiguration,
    RTCPeerConnection,
    RTCRtpSender,
    RTCSessionDescription,
    VideoStreamTrack,
)


# --------------------------------------------------------------------------------------
# small helpers
# --------------------------------------------------------------------------------------

def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for parent in [here.parent, *here.parents]:
        if (parent / "Spacebar.sln").exists() or (parent / "Spacebar.Sfu").is_dir() and (parent / "docs").is_dir():
            return parent
    return here.parents[3]


def default_sfu_executable(repo: Path) -> Path:
    name = "Spacebar.Sfu.exe" if os.name == "nt" else "Spacebar.Sfu"
    return repo / "Spacebar.Sfu" / "bin" / "Release" / "net11.0" / name


def force_loopback_ice() -> None:
    # The SFU advertises 127.0.0.1; keep aiortc's host candidates on loopback too so
    # ICE nominates the same tuple the SFU sees (see sipsorcery-prototype.md pitfall 5).
    aioice.ice.get_host_addresses = (
        lambda use_ipv4, use_ipv6: ["127.0.0.1"] if use_ipv4 else [])


async def in_daemon_thread(func, *args, **kwargs):
    """Run blocking IPC work on a daemon thread.

    asyncio.to_thread uses a ThreadPoolExecutor whose threads are joined at interpreter
    exit; a Windows named-pipe read that never returns would then hang the harness even
    after asyncio.wait_for cancels the await. Daemon threads let us give up cleanly.
    """
    loop = asyncio.get_running_loop()
    future = loop.create_future()

    def deliver(setter, value):
        if not future.done():
            setter(value)

    def run():
        try:
            result = func(*args, **kwargs)
        except BaseException as exc:  # noqa: BLE001 - forwarded to the awaiting coroutine
            loop.call_soon_threadsafe(deliver, future.set_exception, exc)
        else:
            loop.call_soon_threadsafe(deliver, future.set_result, result)

    threading.Thread(target=run, daemon=True).start()
    return await future


def parse_ssrc(sdp: str, kind: str) -> int:
    media = None
    for line in sdp.splitlines():
        if line.startswith("m="):
            media = line[2:].split()[0]
        elif media == kind and line.startswith("a=ssrc:"):
            try:
                return int(line[len("a=ssrc:"):].split()[0])
            except ValueError:
                return 0
    return 0


# --------------------------------------------------------------------------------------
# media sources
# --------------------------------------------------------------------------------------

class Tone(AudioStreamTrack):
    """48 kHz mono sine tone in 20 ms frames."""

    def __init__(self, hz: int):
        super().__init__()
        self.hz = hz
        self._pts = 0
        self._start = time.monotonic()

    async def recv(self) -> av.AudioFrame:
        await asyncio.sleep(max(0.0, self._start + self._pts / 48000 - time.monotonic()))
        t = np.arange(960) + self._pts
        samples = (9000 * np.sin(2 * np.pi * self.hz * t / 48000)).astype(np.int16)
        frame = av.AudioFrame.from_ndarray(samples.reshape(1, -1), format="s16", layout="mono")
        frame.pts = self._pts
        frame.time_base = Fraction(1, 48000)
        frame.sample_rate = 48000
        self._pts += 960
        return frame


class PatternVideo(VideoStreamTrack):
    """320x240 RGB moving pattern at 30 fps; optionally skips one frame on demand."""

    def __init__(self, width: int = 320, height: int = 240, fps: int = 30):
        super().__init__()
        self.width = width
        self.height = height
        self.fps = fps
        self._pts = 0
        self._start = time.monotonic()
        self._drop_next = False
        self.dropped = 0

    def drop_next_frame(self) -> None:
        self._drop_next = True

    async def recv(self) -> av.VideoFrame:
        if self._drop_next:
            self._drop_next = False
            self.dropped += 1
            self._pts += 1
            return await self.recv()

        await asyncio.sleep(max(0.0, self._start + self._pts / self.fps - time.monotonic()))
        y = np.linspace(0, 255, self.height, dtype=np.uint8)[:, None]
        x = ((np.arange(self.width) + self._pts * 3) % 256).astype(np.uint8)[None, :]
        image = np.empty((self.height, self.width, 3), dtype=np.uint8)
        image[:, :, 0] = x
        image[:, :, 1] = y
        image[:, :, 2] = (x.astype(np.int32) + y.astype(np.int32)) % 256
        frame = av.VideoFrame.from_ndarray(image, format="rgb24")
        frame.pts = self._pts
        frame.time_base = Fraction(1, self.fps)
        self._pts += 1
        return frame


# --------------------------------------------------------------------------------------
# IPC client
# --------------------------------------------------------------------------------------

if os.name == "nt":
    import ctypes
    import ctypes.wintypes as wintypes
    import msvcrt

    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    _kernel32.ReadFile.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
                                  ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    _kernel32.ReadFile.restype = wintypes.BOOL
    _kernel32.WriteFile.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD,
                                   ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    _kernel32.WriteFile.restype = wintypes.BOOL


class _PipeTransport:
    """Windows named-pipe transport.

    A background reader thread and the writer share one pipe handle. The C runtime
    serialises its low-level read/write on an fd, so a blocked read would deadlock a write
    from another thread; Win32 ReadFile/WriteFile on the same handle do not. The OS handle
    supports concurrent reads and writes.
    """

    def __init__(self, name: str):
        prefix = "\\\\.\\pipe\\"
        self._file = open(prefix + name, "r+b", buffering=0)
        self._handle = msvcrt.get_osfhandle(self._file.fileno())

    def read(self, count: int) -> bytes:
        buffer = ctypes.create_string_buffer(count)
        total = 0
        while total < count:
            got = wintypes.DWORD(0)
            if not _kernel32.ReadFile(self._handle, ctypes.byref(buffer, total), count - total,
                                      ctypes.byref(got), None):
                raise OSError(ctypes.get_last_error(), "ReadFile failed")
            if got.value == 0:
                raise EOFError("IPC pipe closed")
            total += got.value
        return buffer.raw[:count]

    def write(self, data: bytes) -> None:
        offset = 0
        while offset < len(data):
            chunk = data[offset:]
            buffer = ctypes.create_string_buffer(chunk, len(chunk))
            sent = wintypes.DWORD(0)
            if not _kernel32.WriteFile(self._handle, buffer, len(chunk), ctypes.byref(sent), None):
                raise OSError(ctypes.get_last_error(), "WriteFile failed")
            offset += sent.value

    def close(self) -> None:
        try:
            self._file.close()
        except OSError:
            pass


class _UnixTransport:
    def __init__(self, path: str):
        self._socket = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self._socket.connect(path)

    def read(self, count: int) -> bytes:
        chunks = []
        while count:
            chunk = self._socket.recv(count)
            if not chunk:
                raise EOFError("IPC socket closed")
            chunks.append(chunk)
            count -= len(chunk)
        return b"".join(chunks)

    def write(self, data: bytes) -> None:
        self._socket.sendall(data)

    def close(self) -> None:
        try:
            self._socket.close()
        except OSError:
            pass


class IpcClient:
    """Length-prefixed JSON client with request ids.

    IPC is deliberately single-threaded: a non-overlapped Windows pipe handle cannot have
    a read and a write outstanding at the same time. Fire-and-forget operations only write;
    the next awaited request drains their responses. The unsubscribe/resubscribe churn
    regression sends an explicit ping afterwards to prove the loop still answers.
    """

    def __init__(self, transport):
        self._t = transport
        self._lock = threading.Lock()
        self._events: list[dict] = []
        self._next_id = 0

    @staticmethod
    def _debug(message: str) -> None:
        if os.environ.get("SFU_INTEROP_DEBUG"):
            print("[ipc] " + message, file=sys.stderr, flush=True)

    def _read_frame(self) -> dict:
        header = self._t.read(4)
        (length,) = struct.unpack(">I", header)
        body = self._t.read(length)
        message = json.loads(body.decode("utf-8"))
        self._debug(f"recv id={message.get('id')!r} "
                    f"payload={message.get('payload', {}).get('type')!r} "
                    f"error={message.get('error')!r}")
        return message

    def _write_request(self, request_id: str, op: str, fields: dict) -> None:
        body = json.dumps({"id": request_id, "type": "request",
                           "payload": {"type": op, **fields}}).encode("utf-8")
        self._debug(f"send {op} id={request_id}")
        self._t.write(struct.pack(">I", len(body)) + body)

    def request(self, op: str, *, expect_response: bool = True, timeout: float = 15.0, **fields):
        deadline = time.monotonic() + timeout
        with self._lock:
            self._next_id += 1
            request_id = str(self._next_id)
            self._write_request(request_id, op, fields)
            if not expect_response:
                return None
            while True:
                if time.monotonic() > deadline:
                    raise TimeoutError(f"no response to {op} id={request_id} within {timeout}s")
                message = self._read_frame()
                if (message.get("id") or "") == request_id:
                    return message
                self._events.append(message)

    def wait_event(self, predicate, timeout: float):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for index, event in enumerate(self._events):
                if predicate(event):
                    return self._events.pop(index)
            time.sleep(0.05)
        return None

    def drain_events(self) -> list[dict]:
        events, self._events = self._events, []
        return events

    def close(self) -> None:
        self._t.close()


# --------------------------------------------------------------------------------------
# SFU process
# --------------------------------------------------------------------------------------

class SfuProcess:
    def __init__(self, executable: Path, args: list[str], cwd: Path):
        self.executable = executable
        self.args = args
        self.cwd = cwd
        self.proc: subprocess.Popen | None = None
        self.lines: list[str] = []
        self._lock = threading.Lock()
        self._thread: threading.Thread | None = None

    def start(self) -> None:
        command = [str(self.executable), *self.args]
        if self.executable.suffix.lower() == ".dll":
            command = ["dotnet", *command]
        self.proc = subprocess.Popen(
            command, cwd=str(self.cwd), stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT, text=True, bufsize=1)
        self._thread = threading.Thread(target=self._drain, daemon=True)
        self._thread.start()

    def _drain(self) -> None:
        assert self.proc is not None and self.proc.stdout is not None
        for line in self.proc.stdout:
            with self._lock:
                self.lines.append(line.rstrip("\r\n"))

    def snapshot(self) -> int:
        with self._lock:
            return len(self.lines)

    def lines_since(self, index: int) -> list[str]:
        with self._lock:
            return self.lines[index:]

    def wait_for_listening(self, timeout: float = 20.0) -> None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if any("listening" in line for line in self.lines_since(0)):
                return
            if self.proc is not None and self.proc.poll() is not None:
                raise RuntimeError("SFU exited before listening:\n" + "\n".join(self.lines_since(0)[-40:]))
            time.sleep(0.05)
        raise TimeoutError("SFU did not start listening:\n" + "\n".join(self.lines_since(0)[-40:]))

    def restart(self) -> None:
        self.stop()
        with self._lock:
            self.lines.clear()
        self.start()

    def stop(self) -> None:
        if self.proc is not None and self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()


# --------------------------------------------------------------------------------------
# results
# --------------------------------------------------------------------------------------

@dataclass
class Results:
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    failures: list[str] = field(default_factory=list)

    def check(self, name: str, ok: bool, detail: str = "") -> bool:
        if ok:
            self.passed += 1
            print(f"  PASS {name}" + (f" ({detail})" if detail else ""))
        else:
            self.failed += 1
            message = name + (f": {detail}" if detail else "")
            self.failures.append(message)
            print(f"  FAIL {name}" + (f": {detail}" if detail else ""))
        return ok

    def skip(self, name: str, reason: str) -> None:
        self.skipped += 1
        print(f"  SKIP {name} ({reason})")

    def summary(self) -> int:
        print(f"\n==== Spacebar.Sfu interop: {self.passed} PASS, {self.failed} FAIL, {self.skipped} SKIP ====")
        for failure in self.failures:
            print(f"  FAILED: {failure}")
        return 0 if self.failed == 0 else 1


# --------------------------------------------------------------------------------------
# harness context
# --------------------------------------------------------------------------------------

@dataclass
class Context:
    sfu: SfuProcess
    ipc: IpcClient
    results: Results
    signalling_only: bool
    ipc_lock: asyncio.Lock = field(default_factory=asyncio.Lock)


async def ipc_call(ctx: Context, op: str, *, expect_response: bool = True, timeout: float = 15.0, **fields):
    async with ctx.ipc_lock:
        return await in_daemon_thread(
            ctx.ipc.request, op, expect_response=expect_response, timeout=timeout, **fields)


async def audio_only_probe(ctx: Context) -> None:
    """A single audio m-line is a valid offer; SIPSorcery's answerer rejects it today."""
    results = ctx.results
    joined = await ipc_call(ctx, "join", clientId="audio-only-probe")
    if joined.get("error"):
        results.check("audio-only offer accepted", False, joined["error"])
        return
    pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
    pc.addTrack(Tone(520))
    await pc.setLocalDescription(await pc.createOffer())
    answer = await ipc_call(ctx, "offer", clientId="audio-only-probe", sdp=pc.localDescription.sdp)
    results.check("audio-only offer accepted", not answer.get("error"),
                  str(answer.get("error") or "answered"))
    await pc.close()
    await ipc_call(ctx, "leave", clientId="audio-only-probe")


# --------------------------------------------------------------------------------------
# peers
# --------------------------------------------------------------------------------------

@dataclass
class Peer:
    name: str
    pc: RTCPeerConnection
    audio: Tone
    video: PatternVideo
    ssrc_audio: int = 0
    ssrc_video: int = 0
    video_codec: str | None = None
    answer_sdp: str = ""
    subscriptions: dict[tuple[str, str], int] = field(default_factory=dict)


async def create_peer(ctx: Context, name: str, tone_hz: int, video_codec: str,
                      room_id: str | None = None, room_type: str | None = None,
                      user_id: str | None = None) -> Peer:
    join_fields: dict = {"clientId": name}
    if room_id is not None:
        join_fields["roomId"] = room_id
    if room_type is not None:
        join_fields["roomType"] = room_type
    if user_id is not None:
        join_fields["userId"] = user_id
    joined = await ipc_call(ctx, "join", **join_fields)
    if joined.get("error"):
        raise RuntimeError(f"join({name}) failed: {joined['error']}")
    if joined["payload"]["type"] != "joined":
        raise RuntimeError(f"join({name}) returned {joined['payload']}")

    pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
    audio = Tone(tone_hz)
    video = PatternVideo()
    pc.addTrack(audio)
    pc.addTrack(video)

    if video_codec != "auto":
        capabilities = RTCRtpSender.getCapabilities("video")
        wanted = [codec for codec in capabilities.codecs if codec.name.upper() == video_codec.upper()]
        if wanted:
            for transceiver in pc.getTransceivers():
                if transceiver.kind == "video":
                    transceiver.setCodecPreferences(wanted)

    await pc.setLocalDescription(await pc.createOffer())
    offer_sdp = pc.localDescription.sdp

    answer = await ipc_call(ctx, "offer", clientId=name, sdp=offer_sdp)
    if answer.get("error"):
        raise RuntimeError(f"offer({name}) failed: {answer['error']}")
    answer_sdp = answer["payload"].get("sdp") or ""
    if not answer_sdp:
        raise RuntimeError(f"offer({name}) returned an empty answer")

    await pc.setRemoteDescription(RTCSessionDescription(sdp=answer_sdp, type="answer"))

    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and pc.connectionState not in ("connected", "failed", "closed"):
        await asyncio.sleep(0.2)
    if pc.connectionState != "connected":
        raise RuntimeError(f"peer {name} did not connect (ICE {pc.iceConnectionState}, state {pc.connectionState})")

    peer = Peer(name=name, pc=pc, audio=audio, video=video, answer_sdp=answer_sdp)
    peer.video_codec = answer["payload"].get("videoCodec")
    peer.ssrc_audio = parse_ssrc(offer_sdp, "audio")
    peer.ssrc_video = parse_ssrc(offer_sdp, "video")
    return peer


async def publish(ctx: Context, peer: Peer) -> None:
    audio_ssrc = peer.ssrc_audio or (0x0A000000 + abs(hash(peer.name)) % 0x1000)
    video_ssrc = peer.ssrc_video or (0x0B000000 + abs(hash(peer.name)) % 0x1000)
    await ipc_call(ctx, "publish", expect_response=False, clientId=peer.name, trackType="audio", ssrc=audio_ssrc)
    await ipc_call(ctx, "publish", expect_response=False, clientId=peer.name, trackType="video", ssrc=video_ssrc)
    peer.ssrc_audio, peer.ssrc_video = audio_ssrc, video_ssrc


async def subscribe(ctx: Context, subscriber: Peer, publisher: Peer, kind: str) -> int:
    response = await ipc_call(ctx, "subscribe", clientId=subscriber.name,
                              publisherId=publisher.name, trackType=kind)
    if response.get("error"):
        raise RuntimeError(f"subscribe({subscriber.name}->{publisher.name}, {kind}) failed: {response['error']}")
    payload = response["payload"]
    if payload.get("type") != "subscribed":
        raise RuntimeError(f"subscribe returned {payload}")
    ssrc = int(payload.get("ssrc") or 0)
    subscriber.subscriptions[(publisher.name, kind)] = ssrc
    return ssrc


# --------------------------------------------------------------------------------------
# media observation
# --------------------------------------------------------------------------------------

def audio_receiver(pc: RTCPeerConnection):
    receivers = [r for r in pc.getReceivers() if r.track.kind == "audio"]
    return receivers[0].track if receivers else None


def video_receiver(pc: RTCPeerConnection):
    receivers = [r for r in pc.getReceivers() if r.track.kind == "video"]
    return receivers[0].track if receivers else None


async def collect_audio_peaks(pc: RTCPeerConnection, seconds: float) -> list[float]:
    track = audio_receiver(pc)
    if track is None:
        return []
    peaks: list[float] = []
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            frame = await asyncio.wait_for(track.recv(), max(0.2, end - time.monotonic()))
        except asyncio.TimeoutError:
            break
        # Opus frames arrive packed (e.g. shape (1, 1920) for 960 stereo samples):
        # flattening without deinterleaving would halve the apparent frequency.
        channels = len(frame.layout.channels)
        data = frame.to_ndarray().astype(np.float64).reshape(-1)
        mono = data.reshape(-1, channels)[:, 0] if channels > 1 else data
        if len(mono) < 64:
            continue
        spectrum = np.abs(np.fft.rfft(mono * np.hanning(len(mono))))
        peaks.append(float(np.argmax(spectrum) * frame.sample_rate / len(mono)))
    return peaks


async def collect_video_frames(pc: RTCPeerConnection, seconds: float) -> list[tuple[int, int]]:
    track = video_receiver(pc)
    if track is None:
        return []
    frames: list[tuple[int, int]] = []
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        try:
            frame = await asyncio.wait_for(track.recv(), max(0.2, end - time.monotonic()))
        except asyncio.TimeoutError:
            break
        frames.append((frame.width, frame.height))
    return frames


# --------------------------------------------------------------------------------------
# main scenario
# --------------------------------------------------------------------------------------

async def run_scenario(args, ctx: Context) -> None:
    results = ctx.results

    # 1. ping and error shape ---------------------------------------------------------
    pong = await ipc_call(ctx, "ping")
    results.check("ping returns pong with the request id",
                  pong["payload"].get("type") == "pong" and pong.get("id") == "1", str(pong.get("payload")))

    unknown = await ipc_call(ctx, "definitely-not-an-op")
    results.check("unknown op returns an error", bool(unknown.get("error")), str(unknown.get("error")))

    await audio_only_probe(ctx)

    # 2. three peers: join / offer / answer --------------------------------------------
    frequencies = [440, 660, 880]
    peers: list[Peer] = []
    for index, hz in enumerate(frequencies):
        peer = await create_peer(ctx, f"peer-{index}", hz, args.video_codec)
        peers.append(peer)
        results.check(f"peer-{index} join/offer/answer connected",
                      peer.pc.connectionState == "connected",
                      f"ICE {peer.pc.iceConnectionState}")
        answer_has_audio = "m=audio " in peer.answer_sdp
        answer_has_video = "m=video " in peer.answer_sdp
        results.check(f"peer-{index} answer has audio+video m-lines", answer_has_audio and answer_has_video,
                      f"audio={answer_has_audio} video={answer_has_video}")

    results.check("offer answer reports the selected video codec",
                  all(peer.video_codec for peer in peers),
                  ", ".join(f"{p.name}={p.video_codec}" for p in peers))
    if args.video_codec != "auto":
        want = args.video_codec.upper()
        results.check(f"selected video codec is {want}",
                      all((p.video_codec or "").upper() == want for p in peers),
                      ", ".join(f"{p.name}={p.video_codec}" for p in peers))

    # 3. publish + subscribe -----------------------------------------------------------
    for peer in peers:
        await publish(ctx, peer)
    results.check("every offer carried an audio and a video SSRC",
                  all(peer.ssrc_audio and peer.ssrc_video for peer in peers),
                  ", ".join(f"{p.name}={p.ssrc_audio}/{p.ssrc_video}" for p in peers))

    subscribe_failures = []
    for subscriber in peers:
        for publisher in peers:
            if publisher is subscriber:
                continue
            for kind in ("audio", "video"):
                try:
                    ssrc = await subscribe(ctx, subscriber, publisher, kind)
                    expected = publisher.ssrc_audio if kind == "audio" else publisher.ssrc_video
                    results.check(f"subscribe {subscriber.name}->{publisher.name} {kind}",
                                  ssrc != 0 and (expected == 0 or ssrc == expected),
                                  f"ssrc={ssrc} expected={expected}")
                except Exception as exc:  # noqa: BLE001 - report, keep going
                    subscribe_failures.append(str(exc))
                    results.check(f"subscribe {subscriber.name}->{publisher.name} {kind}", False, str(exc))

    # 4. decoded media -----------------------------------------------------------------
    if args.signalling_only:
        results.skip("decoded audio tones", "signalling-only")
        results.skip("decoded VP8 video frames", "signalling-only")
        results.skip("PLI keyframe relay and recovery", "signalling-only")
    else:
        # aiortc has ONE jitter buffer and decoder per m-line (jitterbuffer.py keys by
        # sequence number, not SSRC), so it cannot demultiplex two publishers sharing one
        # multiplexed m-line. Verify each directed pair with a single active subscription
        # instead, and record the simultaneous case as a client limitation.
        results.skip("simultaneous multi-SSRC decode on one m-line",
                     "aiortc shares one jitter buffer/decoder per receiver and cannot demux SSRCs")
        await run_pli_test(args, ctx, peers)
        await verify_pairwise_media(args, ctx, peers)

    # 5. unsubscribe -------------------------------------------------------------------
    subscriber, publisher = peers[0], peers[1]
    # The pairwise media round left subscriptions in an arbitrary state; make sure this
    # one exists so the "second unsubscribe errors" check is meaningful.
    await ensure_subscribed(ctx, subscriber, publisher, "audio")
    await ipc_call(ctx, "unsubscribe", expect_response=False,
                   clientId=subscriber.name, publisherId=publisher.name, trackType="audio")
    second = await ipc_call(ctx, "unsubscribe",
                            clientId=subscriber.name, publisherId=publisher.name, trackType="audio")
    results.check("unsubscribe twice: second reports not subscribed", bool(second.get("error")),
                  str(second.get("error")))

    # 5b. unsubscribe/resubscribe churn must not wedge the IPC loop. Fire-and-forget
    # unsubscribes are not drained individually; the final ping has to get through.
    for _ in range(6):
        await ensure_subscribed(ctx, subscriber, publisher, "audio")
        await unsubscribe_pair(ctx, subscriber, publisher, "audio")
    pong = await ipc_call(ctx, "ping", timeout=5.0)
    results.check("IPC answers ping after unsubscribe/resubscribe churn",
                  pong["payload"].get("type") == "pong", str(pong.get("payload")))

    # 6. leave -------------------------------------------------------------------------
    leaving = peers[2]
    left = await ipc_call(ctx, "leave", clientId=leaving.name)
    results.check("leave returns left", left["payload"].get("type") == "left",
                  str(left.get("payload")))
    after_leave = await ipc_call(ctx, "subscribe", clientId=peers[0].name,
                                 publisherId=leaving.name, trackType="audio")
    results.check("subscribe to a left publisher fails", bool(after_leave.get("error")),
                  str(after_leave.get("error")))

    for peer in peers:
        await peer.pc.close()


async def unsubscribe_pair(ctx: Context, subscriber: Peer, publisher: Peer, kind: str) -> None:
    await ipc_call(ctx, "unsubscribe", expect_response=False,
                   clientId=subscriber.name, publisherId=publisher.name, trackType=kind)
    subscriber.subscriptions.pop((publisher.name, kind), None)


async def ensure_subscribed(ctx: Context, subscriber: Peer, publisher: Peer, kind: str) -> None:
    if (publisher.name, kind) in subscriber.subscriptions:
        return
    try:
        await subscribe(ctx, subscriber, publisher, kind)
    except RuntimeError as exc:
        if "already subscribed" not in str(exc):
            raise


@dataclass
class Observer:
    """A receive-only peer used to inspect one publisher's media with a clean decoder."""
    name: str
    pc: RTCPeerConnection
    subscriptions: dict = field(default_factory=dict)
    answer_sdp: str = ""


async def create_observer(ctx: Context, name: str, video_codec: str,
                          room_id: str | None = None, room_type: str | None = None,
                          user_id: str | None = None) -> Observer:
    join_fields: dict = {"clientId": name}
    if room_id is not None:
        join_fields["roomId"] = room_id
    if room_type is not None:
        join_fields["roomType"] = room_type
    if user_id is not None:
        join_fields["userId"] = user_id
    joined = await ipc_call(ctx, "join", **join_fields)
    if joined.get("error"):
        raise RuntimeError(f"join({name}) failed: {joined['error']}")
    pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
    pc.addTransceiver("audio", direction="recvonly")
    pc.addTransceiver("video", direction="recvonly")
    if video_codec != "auto":
        capabilities = RTCRtpSender.getCapabilities("video")
        wanted = [c for c in capabilities.codecs if c.name.upper() == video_codec.upper()]
        if wanted:
            for transceiver in pc.getTransceivers():
                if transceiver.kind == "video":
                    transceiver.setCodecPreferences(wanted)
    await pc.setLocalDescription(await pc.createOffer())
    answer = await ipc_call(ctx, "offer", clientId=name, sdp=pc.localDescription.sdp)
    if answer.get("error"):
        raise RuntimeError(f"offer({name}) failed: {answer['error']}")
    answer_sdp = answer["payload"]["sdp"]
    await pc.setRemoteDescription(RTCSessionDescription(sdp=answer_sdp, type="answer"))
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and pc.connectionState not in ("connected", "failed", "closed"):
        await asyncio.sleep(0.2)
    if pc.connectionState != "connected":
        raise RuntimeError(f"observer {name} did not connect (ICE {pc.iceConnectionState})")
    return Observer(name=name, pc=pc, answer_sdp=answer_sdp)


async def close_observer(ctx: Context, observer: Observer) -> None:
    await observer.pc.close()
    await ipc_call(ctx, "leave", clientId=observer.name)


async def run_pli_test(args, ctx: Context, peers: list[Peer]) -> None:
    """A late video subscriber has missed the keyframe; the SFU must relay its PLI and it must recover."""
    results = ctx.results
    publisher = peers[0]
    observer = await create_observer(ctx, "pli-observer", args.video_codec)
    try:
        await asyncio.sleep(0.6)  # clear the SFU's 500 ms keyframe rate limit
        mark = ctx.sfu.snapshot()
        await subscribe(ctx, observer, publisher, "video")
        await asyncio.sleep(0.4)
        logs = "\n".join(ctx.sfu.lines_since(mark))
        relayed = "PLI relayed" in logs or "Keyframe requested" in logs
        results.check("keyframe request (PLI) relayed to the publisher on subscribe", relayed,
                      "no PLI/keyframe log line" if not relayed else "PLI log line present")
        frames = await collect_video_frames(observer.pc, args.media_seconds)
        results.check("video recovers after the keyframe request", bool(frames),
                      f"{len(frames)} frames")
    finally:
        await close_observer(ctx, observer)


async def collect_video_with_retry(ctx: Context, observer: Observer, publisher: Peer,
                                   seconds: float, attempts: int = 2) -> list[tuple[int, int]]:
    frames: list[tuple[int, int]] = []
    for attempt in range(attempts):
        frames = await collect_video_frames(observer.pc, seconds)
        if frames or attempt + 1 == attempts:
            return frames
        # A late keyframe can miss a short collection window; ask again and retry.
        await ipc_call(ctx, "keyframe", expect_response=False, clientId=publisher.name)
        await asyncio.sleep(0.3)
    return frames


async def verify_pairwise_media(args, ctx: Context, peers: list[Peer]) -> None:
    """One fresh observer per publisher: aiortc keeps one decoder per m-line, so a clean
    receiver is the only way to attribute decoded media to a single publisher."""
    results = ctx.results
    for publisher in peers:
        observer = await create_observer(ctx, f"observer-{publisher.name}", args.video_codec)
        try:
            await subscribe(ctx, observer, publisher, "audio")
            await subscribe(ctx, observer, publisher, "video")
            await asyncio.sleep(0.3)
            peaks, frames = await asyncio.gather(
                collect_audio_peaks(observer.pc, args.media_seconds),
                collect_video_with_retry(ctx, observer, publisher, args.media_seconds))
            hz = publisher.audio.hz
            heard = any(abs(peak - hz) < 30 for peak in peaks)
            results.check(f"observer decodes {hz} Hz from {publisher.name}", heard,
                          f"peaks={sorted({round(p) for p in peaks})[:8]}")
            sizes = sorted(set(frames))
            results.check(f"observer decodes 320x240 video from {publisher.name}",
                          (320, 240) in sizes, f"{len(frames)} frames, sizes={sizes[:6]}")
        finally:
            await close_observer(ctx, observer)


async def reconnect_test(args, ctx: Context, endpoint) -> None:
    results = ctx.results
    # Restarting the SFU is the reliable way to test reconnect on Windows: closing a
    # named-pipe handle from Python does not interrupt a blocked read in the reader thread,
    # so the server would never see the disconnect. Killing the process closes the pipe.
    # Do not close() the pipe here: the reader thread is blocked in read and close would
    # wait on the same file lock forever. Killing the process unblocks it with EOF.
    ctx.sfu.restart()
    await in_daemon_thread(ctx.sfu.wait_for_listening)
    ctx.ipc = await in_daemon_thread(connect_ipc, endpoint, 20.0)
    joined = await ipc_call(ctx, "join", clientId="reconnect-peer")
    results.check("reconnect after close: join succeeds", joined["payload"].get("type") == "joined",
                  str(joined.get("payload")))
    pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
    pc.addTrack(Tone(520))
    pc.addTrack(PatternVideo())
    await pc.setLocalDescription(await pc.createOffer())
    answer = await ipc_call(ctx, "offer", clientId="reconnect-peer", sdp=pc.localDescription.sdp)
    ok = not answer.get("error") and bool(answer["payload"].get("sdp"))
    results.check("reconnect after close: offer/answer succeeds", ok, str(answer.get("error") or ""))
    if ok:
        await pc.setRemoteDescription(RTCSessionDescription(sdp=answer["payload"]["sdp"], type="answer"))
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline and pc.connectionState not in ("connected", "failed", "closed"):
            await asyncio.sleep(0.2)
        results.check("reconnect after close: peer connects", pc.connectionState == "connected",
                      f"state {pc.connectionState}")
    await pc.close()
    await ipc_call(ctx, "leave", clientId="reconnect-peer")


def connect_ipc(endpoint, timeout: float) -> IpcClient:
    kind, value = endpoint
    deadline = time.monotonic() + timeout
    last_error: Exception | None = None
    while time.monotonic() < deadline:
        try:
            if kind == "pipe":
                return IpcClient(_PipeTransport(value))
            if os.path.exists(value):
                return IpcClient(_UnixTransport(value))
        except OSError as exc:  # server not accepting yet
            last_error = exc
        time.sleep(0.1)
    raise TimeoutError(f"could not connect to SFU IPC endpoint {value}: {last_error}")


async def main_async(args) -> int:
    force_loopback_ice()
    repo = find_repo_root()
    executable = Path(args.sfu_exe) if args.sfu_exe else default_sfu_executable(repo)
    if not executable.exists():
        print(f"SFU executable not found: {executable}", file=sys.stderr)
        return 2

    use_pipe = args.transport == "pipe" or (args.transport == "auto" and os.name == "nt")
    suffix = uuid.uuid4().hex[:8]
    if use_pipe:
        endpoint = ("pipe", f"sfu-interop-{suffix}")
        transport_args = ["--pipe", endpoint[1]]
    else:
        socket_path = os.path.join(tempfile.gettempdir(), f"sfu-interop-{suffix}.sock")
        endpoint = ("unix", socket_path)
        transport_args = ["--ipc", socket_path]
        if os.path.exists(socket_path):
            os.unlink(socket_path)

    port_min = args.port_min or random.randrange(20000, 59000, 2)
    port_max = args.port_max or port_min + 100
    sfu_args = [*transport_args, "--public-ip", "127.0.0.1",
                "--port-min", str(port_min), "--port-max", str(port_max)]
    sfu = SfuProcess(executable, sfu_args, repo)
    results = Results()
    print(f"starting {executable.name} on {endpoint[0]} {endpoint[1]} (ports {port_min}-{port_max})", flush=True)
    sfu.start()
    ipc = None
    try:
        sfu.wait_for_listening()
        print("SFU is listening; connecting IPC client", flush=True)
        ipc = await in_daemon_thread(connect_ipc, endpoint, 20.0)
        print("IPC connected", flush=True)
        ctx = Context(sfu=sfu, ipc=ipc, results=results, signalling_only=args.signalling_only)
        await run_scenario(args, ctx)
        await reconnect_test(args, ctx, endpoint)
    except asyncio.CancelledError:
        print("\n---- harness cancelled (timeout); Spacebar.Sfu output (tail) ----", flush=True)
        print("\n".join(sfu.lines_since(0)[-120:]), flush=True)
        raise
    except Exception as exc:  # noqa: BLE001 - report as a failed check, not a traceback-only crash
        results.check("scenario completed", False, f"{type(exc).__name__}: {exc}")
    finally:
        # Stop the child first so a blocked pipe read returns EOF before we close it.
        sfu.stop()
        try:
            if ipc is not None:
                ipc.close()
        except Exception:  # noqa: BLE001
            pass
        if endpoint[0] == "unix":
            try:
                if os.path.exists(endpoint[1]):
                    os.unlink(endpoint[1])
            except OSError:
                pass
    code = results.summary()
    if code != 0 and args.show_sfu_log:
        print("\n---- Spacebar.Sfu output (tail) ----")
        print("\n".join(sfu.lines_since(0)[-80:]))
    return code


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--sfu-exe", help="Spacebar.Sfu executable or dll (default: Release build)")
    parser.add_argument("--transport", choices=("auto", "pipe", "unix"), default="auto")
    parser.add_argument("--video-codec", choices=("vp8", "h264", "auto"), default="vp8")
    parser.add_argument("--port-min", type=int)
    parser.add_argument("--port-max", type=int)
    parser.add_argument("--media-seconds", type=float, default=5.0,
                        help="how long to collect media for each peer")
    parser.add_argument("--signalling-only", action="store_true",
                        help="verify join/offer/answer/publish/subscribe/reconnect and SKIP media decode")
    parser.add_argument("--overall-timeout", type=float, default=180.0)
    parser.add_argument("--show-sfu-log", action="store_true",
                        help="print the SFU log tail when checks fail")
    return parser.parse_args(argv)


async def run_with_timeout(args) -> int:
    try:
        return await asyncio.wait_for(main_async(args), args.overall_timeout)
    except asyncio.TimeoutError:
        print(f"HARNESS TIMEOUT after {args.overall_timeout}s", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(asyncio.run(run_with_timeout(parse_args())))
