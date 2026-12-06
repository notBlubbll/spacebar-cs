"""Tier 2 evidence: genuine end-to-end multi-party media through the real, unmodified
upstream Pion Go SFU engine (pion-sfu/*.go), signaled by the real C# adapter
(PionIpcClient + PionSignalingAdapter) via the harness console app, with real aiortc peers
completing real ICE/DTLS/SRTP directly against the Go process (never through this script or
the C# harness: they only relay SDP text, exactly like the upstream Node delegate).

This is NOT a test of Media/VoiceEndpoint.cs or the Spacebar WebSocket voice protocol (that
file belongs to another worker and is untouched); it drives PionSignalingAdapter directly, the
same way VoiceEndpoint.cs's SFU branch would. See ../README.md for what this does and does not
prove, and Verify.ps1 (Tier 1) for the IPC/signaling-only fidelity and reconnect checks that
don't require real media.

Usage: python interop_audio.py <harness.exe> <unix-socket-path> <publicIp> <port>
Requires: Python 3.10+, aiortc, av, numpy (same fixture packages as
Media/tests/audio_call.py). Exits non-zero and prints a diagnosis on failure.
"""
import asyncio
import json
import subprocess
import sys
import threading
import time
from fractions import Fraction

from aiortc import AudioStreamTrack, RTCConfiguration, RTCPeerConnection, RTCSessionDescription
import aioice.ice
import av
import numpy as np


class Tone(AudioStreamTrack):
    def __init__(self, hz):
        super().__init__()
        self.hz = hz
        self.start = time.monotonic()
        self.pts = 0

    async def recv(self):
        await asyncio.sleep(max(0, self.start + self.pts / 48000 - time.monotonic()))
        samples = (12000 * np.sin((np.arange(960) + self.pts) * 2 * np.pi * self.hz / 48000)).astype(np.int16)
        frame = av.AudioFrame.from_ndarray(samples.reshape(1, -1), format='s16', layout='mono')
        frame.pts, frame.time_base, frame.sample_rate = self.pts, Fraction(1, 48000), 48000
        self.pts += 960
        return frame


class Harness:
    """NDJSON client for Spacebar.Pion.Verify (see its Program.cs for the exact protocol)."""

    def __init__(self, exe, socket_path, public_ip, port):
        self.proc = subprocess.Popen([exe, socket_path, public_ip, str(port)], stdin=subprocess.PIPE,
                                      stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, bufsize=1)
        self._next_id = 0
        self._events = []
        # A pipe nobody drains fills and blocks the child's own log writes (it looks exactly
        # like a hang elsewhere). Drain stderr continuously on a background thread instead of
        # only reading it once the process has already died.
        self._stderr_lines = []
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self):
        for line in self.proc.stderr:
            self._stderr_lines.append(line)

    def _readline(self):
        while True:
            line = self.proc.stdout.readline()
            if not line:
                self.proc.wait(timeout=5)
                raise RuntimeError('harness exited unexpectedly: ' + ''.join(self._stderr_lines[-200:])[-4000:])
            obj = json.loads(line)
            if 'event' in obj:
                self._events.append(obj)
                continue
            return obj

    def call(self, cmd, **fields):
        self._next_id += 1
        rid = str(self._next_id)
        self.proc.stdin.write(json.dumps({'id': rid, 'cmd': cmd, **fields}) + '\n')
        self.proc.stdin.flush()
        while True:
            reply = self._readline()
            if reply.get('id') == rid:
                if 'error' in reply:
                    raise RuntimeError(f'{cmd} failed: {reply["error"]}')
                return reply

    def wait_event(self, event_type, client_id, timeout):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for e in self._events:
                if e.get('event') == event_type and e.get('clientId') == client_id:
                    self._events.remove(e)
                    return
            self.proc.stdout_timeout = 0.2
            try:
                self._events.append(self._readline())
            except RuntimeError:
                raise
        raise TimeoutError(f'No {event_type} event for {client_id} within {timeout}s')

    def close(self):
        try:
            self.proc.stdin.close()
        except OSError:
            pass
        self.proc.wait(timeout=10)


def parse_compact_answer(sdp, opus_pt):
    """Mirrors Media/tests/audio_call.py's compact-answer parsing: the same 'ICE/SDP'
    fragment shape, because PionSignalingAdapter.OnOfferAsync emits the identical upstream
    template (see its doc comment)."""
    lines = sdp.splitlines()
    assert lines[0].startswith('m=audio '), lines[0]
    port = lines[0].split()[1]
    attrs = [l for l in lines if l.startswith(('a=ice-pwd:', 'a=ice-ufrag:', 'a=fingerprint:', 'a=candidate:'))]
    ip = next(l for l in lines if l.startswith('c=IN IP4 ')).split()[-1]
    return '\r\n'.join([
        'v=0', 'o=- 2 2 IN IP4 0.0.0.0', 's=-', 't=0 0', 'a=group:BUNDLE 0',
        f'm=audio {port} UDP/TLS/RTP/SAVPF {opus_pt}', f'c=IN IP4 {ip}', 'a=mid:0', 'a=sendrecv', 'a=rtcp-mux',
        'a=setup:passive', f'a=rtpmap:{opus_pt} opus/48000/2', f'a=ssrc:0 cname:spacebar', *attrs, 'a=end-of-candidates', '',
    ])


async def one_peer(harness, room, user_id, hz):
    pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
    pc.addTrack(Tone(hz))
    await pc.setLocalDescription(await pc.createOffer())
    offer = pc.localDescription.sdp
    opus_pt = next(l for l in offer.splitlines() if l.lower().endswith(' opus/48000/2')).split(':', 1)[1].split()[0]

    joined = harness.call('join', room=room, user=user_id, type='guild-voice')
    client_id = joined['clientId']
    answered = harness.call('offer', clientId=client_id, sdp=offer, codecs=[{'name': 'opus', 'payloadType': int(opus_pt)}])
    real_answer = parse_compact_answer(answered['sdp'], opus_pt)
    # The ssrc in our synthetic remote description is a placeholder; the real negotiated
    # SSRC only exists once the genuine DTLS/SRTP session is up, which aiortc derives itself.
    real_answer = real_answer.replace('a=ssrc:0 cname:spacebar\r\n', '')
    await pc.setRemoteDescription(RTCSessionDescription(sdp=real_answer, type='answer'))
    harness.wait_event('connected', client_id, timeout=20)
    harness.call('publish', clientId=client_id, trackType='audio', audioSsrc=1)
    return pc, client_id


async def verify_tone(pc, hz):
    track = pc.getReceivers()[0].track
    for _ in range(150):
        try:
            frame = await asyncio.wait_for(track.recv(), 12)
        except asyncio.TimeoutError:
            stats = [s for s in (await pc.getStats()).values() if s.type in ('outbound-rtp', 'inbound-rtp', 'transport')]
            raise RuntimeError(f'No decoded frame: ICE={pc.iceConnectionState}, stats={stats}')
        data = frame.to_ndarray().reshape(-1)[::len(frame.layout.channels)].astype(float)
        spectrum = np.abs(np.fft.rfft(data * np.hanning(len(data))))
        peak = np.argmax(spectrum) * frame.sample_rate / len(data)
        if abs(peak - hz) < 30 and np.max(np.abs(data)) > 500:
            print(f'PASS tier-2 end-to-end: decoded real {hz} Hz tone via the genuine Pion SFU '
                  f'(FFT peak {peak:.1f} Hz, DTLS {pc.getReceivers()[0].transport.state})', flush=True)
            assert pc.getReceivers()[0].transport.state == 'connected'
            return
    raise RuntimeError(f'No decoded {hz} Hz audio through the SFU')


async def main():
    exe, socket_path, public_ip, port = sys.argv[1:5]
    aioice.ice.get_host_addresses = lambda use_ipv4, use_ipv6: ['127.0.0.1'] if use_ipv4 else []
    harness = Harness(exe, socket_path, public_ip, port)
    try:
        room = 'interop-room'
        (pc_a, id_a), (pc_b, id_b) = await asyncio.gather(
            one_peer(harness, room, 'user-a', 440),
            one_peer(harness, room, 'user-b', 660),
        )
        ssrc_for_b_audio = harness.call('subscribe', clientId=id_a, publisherUserId='user-b', trackType='audio')['ssrc']
        ssrc_for_a_audio = harness.call('subscribe', clientId=id_b, publisherUserId='user-a', trackType='audio')['ssrc']
        assert ssrc_for_b_audio and ssrc_for_a_audio, 'Pion SFU did not return a real subscriber SSRC'
        print(f'Tier 1 (IPC-level) confirmed inline: real subscribe SSRCs {ssrc_for_b_audio}/{ssrc_for_a_audio}', flush=True)
        # Multiplexed onto ONE shared downstream track per peer (matching the real Go
        # MultiplexTrack design): both arrive on getReceivers()[0], demultiplexed by the SFU
        # writing only the subscribed SSRC's RTP into that peer's shared decode pipeline.
        await asyncio.gather(verify_tone(pc_a, 660), verify_tone(pc_b, 440))
        for cid in (id_a, id_b):
            harness.call('leave', clientId=cid)
    finally:
        for pc in (locals().get('pc_a'), locals().get('pc_b')):
            if pc is not None:
                await pc.close()
        harness.close()


if __name__ == '__main__':
    asyncio.run(asyncio.wait_for(main(), 90))
