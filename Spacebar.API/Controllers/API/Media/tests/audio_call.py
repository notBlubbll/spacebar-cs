"""Two independent aiortc peers. Each must decode the other peer's distinctive tone."""
import asyncio
from contextlib import AsyncExitStack
from fractions import Fraction
import json
import sys
import time

from aiortc import AudioStreamTrack, RTCConfiguration, RTCPeerConnection, RTCSessionDescription, VideoStreamTrack
import aioice.ice
import av
import numpy as np
from websockets import connect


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
        frame.pts, frame.time_base, frame.sample_rate = self.pts, Fraction(1,48000), 48000
        self.pts += 960
        return frame


# The camera is enabled after both peers are in the room, like a user turning video on:
# a keyframe produced before the subscriber exists cannot be replayed by a passthrough relay.
video_start = asyncio.Event()


class Video(VideoStreamTrack):
    """A moving colour band: enough changing pixels that the encoder emits real frames."""
    def __init__(self, colour):
        super().__init__()
        self.colour = colour
        self.start = None
        self.pts = 0

    async def recv(self):
        await video_start.wait()
        if self.start is None: self.start = time.monotonic()
        await asyncio.sleep(max(0, self.start + self.pts / 30 - time.monotonic()))
        image = np.zeros((240, 320, 3), dtype=np.uint8)
        left = (self.pts * 4) % 320
        image[:, left:left + 40, self.colour] = 255
        frame = av.VideoFrame.from_ndarray(image, format='rgb24')
        frame.pts, frame.time_base = self.pts, Fraction(1, 30)
        self.pts += 1
        return frame


async def next_frame(socket, op=None, event=None):
    while True:
        obj=json.loads(await socket.recv())
        if obj.get('op')==op and obj.get('t')==event: return obj['d']


async def join(stack,base,room,token,hz,compact=False,video=False):
    gw=await stack.enter_async_context(connect(base+'/gateway?v=9&encoding=json'))
    await next_frame(gw,10)
    await gw.send(json.dumps({'op':2,'d':{'token':token,'properties':{'os':'test','browser':'aiortc','device':'test'}}}))
    ready=await next_frame(gw,0,'READY')
    await gw.send(json.dumps({'op':4,'d':{'guild_id':None,'channel_id':room,'self_deaf':False,'self_mute':False,'self_video':False}}))
    # The voice-state session id is the one the voice WebSocket authenticates with; it is not
    # the gateway READY session id. Skip a leave/channel-change for another channel.
    while True:
        state=await next_frame(gw,0,'VOICE_STATE_UPDATE')
        if str(state.get('channel_id'))==str(room) and str(state.get('user_id'))==str(ready['user']['id']): break
    ticket=await next_frame(gw,0,'VOICE_SERVER_UPDATE')
    ws=await stack.enter_async_context(connect('ws://'+ticket['endpoint']+'?v=9'))
    await next_frame(ws,8)
    await ws.send(json.dumps({'op':0,'d':{'server_id':room,'user_id':ready['user']['id'],'session_id':state['session_id'],'token':ticket['token']}}))
    transport=await next_frame(ws,2)
    pc=RTCPeerConnection(RTCConfiguration(iceServers=[]))
    stack.push_async_callback(pc.close)
    pc.addTrack(Tone(hz))
    if video: pc.addTrack(Video(1 if hz == 440 else 2))
    await pc.setLocalDescription(await pc.createOffer())
    offer=pc.localDescription.sdp
    if compact:
        lines=offer.splitlines()
        opus=next(l for l in lines if l.lower().endswith(' opus/48000/2')).split(':',1)[1].split()[0]
        offer='\n'.join(l for l in lines if l.startswith(('a=ice-ufrag:','a=ice-pwd:','a=fingerprint:sha-256 ','a=ssrc:')))
    await ws.send(json.dumps({'op':1,'d':{'protocol':'webrtc','sdp':offer,**({'codecs':[{'name':'opus','payload_type':int(opus)}]} if compact else {})}}))
    answer=await next_frame(ws,4)
    sdp=answer['sdp']
    if compact:
        # A Spacebar-compatible client supplies the negotiated media description around the server's ICE/SDP fragment.
        lines=sdp.splitlines()
        assert lines[0]==f'm=audio {transport["port"]} ICE/SDP'
        attrs=[l for l in lines if l.startswith(('a=ice-pwd:','a=ice-ufrag:','a=fingerprint:','a=candidate:'))]
        sdp='\r\n'.join(['v=0','o=- 2 2 IN IP4 0.0.0.0','s=-','t=0 0','a=group:BUNDLE 0',f'm=audio {transport["port"]} UDP/TLS/RTP/SAVPF {opus}',
                          'c=IN IP4 '+transport['ip'],'a=mid:0','a=sendrecv','a=rtcp-mux','a=setup:passive',f'a=rtpmap:{opus} opus/48000/2',f'a=ssrc:{transport["ssrc"]} cname:spacebar',*attrs,'a=end-of-candidates',''])
    await pc.setRemoteDescription(RTCSessionDescription(sdp=sdp,type='answer'))
    await ws.send(json.dumps({'op':3,'d':123})); ack=await next_frame(ws,6)
    # v>=8 answers {t: nonce} (Heartbeat.ts); older versions echo the number.
    assert ack=={'t':123} or ack==123, ack
    return pc, ws


async def verify(pc,hz):
    receiver=next(r for r in pc.getReceivers() if r.track.kind=='audio')
    track=receiver.track
    for _ in range(150):
        try: frame=await asyncio.wait_for(track.recv(),12)
        except asyncio.TimeoutError:
            stats=[s for s in (await pc.getStats()).values() if s.type in ('outbound-rtp','inbound-rtp','transport')]
            raise RuntimeError(f'No decoded frame: ICE={pc.iceConnectionState}, DTLS={receiver.transport.state}, stats={stats}')
        # aiortc decodes Opus to interleaved stereo s16.
        data=frame.to_ndarray().reshape(-1)[::len(frame.layout.channels)].astype(float)
        spectrum=np.abs(np.fft.rfft(data * np.hanning(len(data))))
        peak=np.argmax(spectrum) * frame.sample_rate / len(data)
        if abs(peak-hz)<30 and np.max(np.abs(data))>500:
            print(f'Decoded remote {hz} Hz tone (FFT peak {peak:.1f} Hz, PCM peak {max(abs(data)):.0f}, DTLS {receiver.transport.state})',flush=True)
            assert receiver.transport.state=='connected'
            return
    raise RuntimeError(f'No decoded {hz} Hz audio')


async def verify_video(pc):
    receiver=next(r for r in pc.getReceivers() if r.track.kind=='video')
    for _ in range(300):
        try: frame=await asyncio.wait_for(receiver.track.recv(),12)
        except asyncio.TimeoutError:
            stats=[s for s in (await pc.getStats()).values() if s.type in ('outbound-rtp','inbound-rtp','transport','candidate-pair')]
            raise RuntimeError(f'No decoded video frame: ICE={pc.iceConnectionState}, DTLS={receiver.transport.state}, stats={stats}')
        if frame.width and frame.height:
            print(f'Decoded remote video {frame.width}x{frame.height} ({frame.format.name}, DTLS {receiver.transport.state})',flush=True)
            assert receiver.transport.state=='connected'
            return
    raise RuntimeError('No decoded video frame')


async def main():
    base,room=sys.argv[1:3]; video='--video' in sys.argv[3:]; tokens=json.load(sys.stdin)
    # aioice normally excludes loopback; this fixture deliberately binds both sides there.
    aioice.ice.get_host_addresses=lambda use_ipv4,use_ipv6: ['127.0.0.1'] if use_ipv4 else []
    async with AsyncExitStack() as stack:
        peers=[await join(stack,base,room,token,hz,compact=(hz==660 and not video),video=video) for token,hz in zip(tokens,[440,660])]
        if video:
            # Both legs are in the room now, so each VIDEO publish finds a partner to announce to.
            for pc,ws in peers:
                await ws.send(json.dumps({'op':12,'d':{'audio_ssrc':1,'video_ssrc':9001,'rtx_ssrc':0,
                    'streams':[{'type':'video','rid':'100','ssrc':9001,'active':True,'quality':100,'max_bitrate':2500000,
                                'max_framerate':30,'max_resolution':{'type':'fixed','width':320,'height':240}}]}}))
            await asyncio.sleep(0.5)
            video_start.set()
            await asyncio.gather(verify_video(peers[0][0]),verify_video(peers[1][0]))
        else:
            await asyncio.gather(verify(peers[0][0],660),verify(peers[1][0],440))


if __name__=='__main__': asyncio.run(asyncio.wait_for(main(),45))
