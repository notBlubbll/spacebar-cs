"""Live native-host tests. Python 3.14+, websockets, cryptography; Windows SQL Server 2022+ LocalDB and sqlcmd.

Run after building: python Gateway/tests/gateway_smoke.py bin/Debug/net11.0/Spacebar.Server.dll
Creates and drops a fresh uniquely named LocalDB database, binds only loopback, uses temporary keys.
"""
import contextlib
import json
import os
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid
import zlib
from compression import zstd
from pathlib import Path

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect


def pack(term):
    if isinstance(term, dict):
        return b't' + struct.pack('>I', len(term)) + b''.join(pack(k) + pack(v) for k, v in term.items())
    if isinstance(term, str):
        raw = term.encode()
        return b'm' + struct.pack('>I', len(raw)) + raw
    if term is None or isinstance(term, bool):
        atom = {None: b'nil', True: b'true', False: b'false'}[term]
        return b's' + bytes([len(atom)]) + atom
    if isinstance(term, list):
        return b'l' + struct.pack('>I', len(term)) + b''.join(map(pack, term)) + b'j'
    return b'b' + struct.pack('>i', term)


def unpack(data):
    cursor = 0

    def take(n):
        nonlocal cursor
        chunk = data[cursor:cursor+n]
        assert len(chunk) == n
        cursor += n
        return chunk

    def integer(n):
        return int.from_bytes(take(n), 'big')

    def value():
        tag = take(1)
        if tag == b't': return {value(): value() for _ in range(integer(4))}
        if tag == b'l':
            result = [value() for _ in range(integer(4))]
            assert take(1) == b'j'
            return result
        if tag == b'm': return take(integer(4)).decode()
        if tag == b's': return {b'true': True, b'false': False, b'nil': None}[take(integer(1))]
        if tag == b'a': return integer(1)
        if tag == b'b': return struct.unpack('>i', take(4))[0]
        if tag == b'n':
            n, sign = take(2)
            return int.from_bytes(take(n), 'little') * (-1 if sign else 1)
        raise AssertionError('Unknown ETF tag: ' + str(tag))

    assert take(1) == b'\x83'
    result = value()
    assert cursor == len(data)
    return result


@contextlib.contextmanager
def instance(dll, overrides=None, details=None):
    assert dll.is_file(), dll
    name = 'SpacebarGatewayTest_' + uuid.uuid4().hex
    localdb = r'(localdb)\MSSQLLocalDB'

    def sql(statement):
        subprocess.run(['sqlcmd', '-S', localdb, '-d', 'master', '-E', '-C', '-b', '-l', '90', '-Q', statement], check=True)

    with tempfile.TemporaryDirectory() as temp, socket.socket() as port_finder:
        port_finder.bind(('127.0.0.1', 0))
        port = port_finder.getsockname()[1]
        port_finder.close()
        origin = f'http://127.0.0.1:{port}'
        subprocess.run(['sqllocaldb', 'start', 'MSSQLLocalDB'], check=True)
        key_path = Path(temp, 'instance.pem')
        key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        sql(f'CREATE DATABASE [{name}]')
        try:
            env = dict(os.environ, ConnectionStrings__Spacebar=f'Server={localdb};Database={name};Integrated Security=true;TrustServerCertificate=true',
                       ASPNETCORE_URLS=origin, Spacebar__PublicOrigin=origin, Spacebar__Voice__Enabled='true', Spacebar__Auth__PrivateKeyPath=str(key_path),
                       Logging__LogLevel__Default='Warning', Spacebar__register__defaultRights='875069521787905')
            env.update(overrides or {})
            if details is not None: details.update(env=env, cwd=temp, db=name, sql_instance=localdb)
            with tempfile.TemporaryFile(mode='w+') as log, subprocess.Popen(['dotnet', str(dll)], env=env, cwd=temp, stdout=log, stderr=log) as server:
                try:
                    until = time.monotonic() + 90
                    while True:
                        try:
                            with urllib.request.urlopen(origin + '/api/gateway', timeout=1): break
                        except OSError:
                            if server.poll() is not None or time.monotonic() > until: raise RuntimeError('Server failed to start')
                            time.sleep(.15)
                    yield origin
                except BaseException:
                    log.seek(0)
                    print(log.read()[-5000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    server.wait(timeout=15)
        finally:
            sql(f'ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]')


def smoke(origin):
    wsurl = origin.replace('http:', 'ws:')

    def api(method, path, token=None, body=None):
        headers = {'Content-Type': 'application/json'}
        if token: headers['Authorization'] = token
        req = urllib.request.Request(origin + '/api/' + path, method=method, headers=headers, data=json.dumps(body).encode() if body is not None else None)
        with urllib.request.urlopen(req, timeout=45) as res:
            raw = res.read()
            return json.loads(raw) if raw else None

    def frame(ws, op, data): ws.send(json.dumps({'op': op, 'd': data}))

    def until(ws, name):
        while True:
            item = json.loads(ws.recv(timeout=25))
            if item.get('t') == name: return item['d']

    def ident(ws, token, caps=0):
        assert json.loads(ws.recv(timeout=25))['op'] == 10
        frame(ws, 2, {'token': token, 'capabilities': caps, 'presence': {'status': 'online', 'activities': []}})
        ready = json.loads(ws.recv(timeout=25)); assert (ready['t'], ready['s']) == ('READY', 0)
        assert json.loads(ws.recv(timeout=25))['t'] == 'READY_SUPPLEMENTAL'
        return ready['d']

    for codec in ['json', 'etf']:
        for compression in ['', 'zlib-stream', 'zstd-stream']:
            with connect(wsurl + f'/?v=9&encoding={codec}&compress={compression}', compression=None) as ws:
                inflater, deflater = zlib.decompressobj(), zlib.compressobj()

                def recv():
                    data = ws.recv(timeout=5)
                    if compression == 'zlib-stream':
                        assert data.endswith(b'\x00\x00\xff\xff')
                        data = inflater.decompress(data)
                    if compression == 'zstd-stream': data = zstd.decompress(data)
                    return unpack(data) if codec == 'etf' else json.loads(data)

                assert recv() == {'op': 10, 'd': {'heartbeat_interval': 30000}}
                for op, expected in [(1, {'op': 11, 'd': {}}), (40, {'op': 11, 'd': {}}), (6, {'op': 9, 'd': False})]:
                    obj = {'op': op, 'd': None}
                    raw = b'\x83' + pack(obj) if codec == 'etf' else json.dumps(obj).encode()
                    if compression == 'zlib-stream': raw = deflater.compress(raw) + deflater.flush(zlib.Z_SYNC_FLUSH)
                    if compression == 'zstd-stream': raw = zstd.compress(raw)
                    ws.send(raw if compression or codec == 'etf' else raw.decode())
                    assert recv() == expected
            print('PASS', codec, compression or 'uncompressed')

    for query, code in [('encoding=bogus', 4002), ('version=7', 4012), ('compress=bogus', 4002)]:
        with connect(wsurl + '/gateway?' + query) as ws:
            try: ws.recv(timeout=5); raise AssertionError('Expected close')
            except ConnectionClosed as e: assert e.rcvd.code == code
    with connect(wsurl + '/gateway') as ws:
        ws.recv(timeout=5); frame(ws, 2, {'token': 'invalid'})
        try: ws.recv(timeout=5); raise AssertionError('Expected authentication failure')
        except ConnectionClosed as e: assert e.rcvd.code == 4004
    print('PASS negotiation and invalid authentication')

    def register(name):
        return api('POST', 'auth/register', body={'username': name, 'email': name + '@example.invalid', 'consent': True, 'date_of_birth': '1990-01-01'})['token']

    owner, outsider, peer = register('gateway-owner'), register('gateway-outsider'), register('gateway-peer')
    uid = api('GET', 'users/@me', owner)['id']
    pid = api('GET', 'users/@me', peer)['id']
    dm = api('POST', 'users/@me/channels', owner, {'recipients':[pid]})['id']
    api('PUT', 'users/@me/relationships/' + pid, owner, {'type':1})
    api('PUT', 'users/@me/relationships/' + uid, peer, {'type':1})
    guild = api('POST', 'guilds', owner, {'name': 'gateway-smoke', 'channels': [{'type': 0, 'name':'text'}, {'type':2, 'name':'voice'}]})['id']
    with connect(wsurl + '/gateway') as first, connect(wsurl + '/gateway') as second:
        ready = ident(first, owner, 1024)
        assert ready['user']['email'] == 'gateway-owner@example.invalid'
        assert 'data' not in ready['user'] and 'totp_secret' not in ready['user']
        assert [c['id'] for c in ready['private_channels']] == [dm]
        assert [u['id'] for u in ready['private_channels'][0]['recipients']] == [pid]
        assert [(r['id'],r['type']) for r in ready['relationships']] == [(pid,1)]
        assert [u['id'] for u in ready['users']] == [pid] and 'email' not in ready['users'][0]
        assert [g['properties']['name'] for g in ready['guilds']] == ['gateway-smoke']
        text, voice = sorted(ready['guilds'][0]['channels'], key=lambda c: c['type'])
        stranger = ident(second, outsider)
        assert not stranger['guilds'] and not stranger['private_channels'] and not stranger['relationships']
        frame(first, 8, {'guild_id': guild, 'query':'', 'nonce':'one', 'presences':True}); chunk = until(first, 'GUILD_MEMBERS_CHUNK')
        assert chunk['nonce'] == 'one' and chunk['members'][0]['user']['username'] == 'gateway-owner'
        assert 'email' not in chunk['members'][0]['user'] and chunk['presences'][0]['status'] == 'online'
        frame(first, 37, {'subscriptions':{guild:{'channels':{text['id']:[[0,99]]}}}})
        listing = until(first,'GUILD_MEMBER_LIST_UPDATE'); assert listing['ops'][0]['op'] == 'SYNC' and listing['member_count'] == 1
        frame(first, 12, [guild]); assert until(first,'GUILD_SYNC')['id'] == guild
        frame(first, 36, {'guild_id':guild}); assert until(first,'CHANNEL_STATUSES')['guild_id'] == guild
        frame(first, 43, {'guild_id':guild,'fields':['status']}); assert until(first,'CHANNEL_INFO')['channels'] == []
        frame(first, 3, {'status':'idle', 'activities':[]}); assert until(first, 'PRESENCE_UPDATE')['status'] == 'idle'
        api('PATCH', 'guilds/' + guild, owner, {'name':'renamed'}); assert until(first,'GUILD_UPDATE')['name'] == 'renamed'
        frame(first, 4, {'guild_id':guild,'channel_id':voice['id'],'self_deaf':False,'self_mute':False}); voice_state=until(first,'VOICE_STATE_UPDATE')
        assert voice_state['channel_id'] == voice['id'] and 'token' not in voice_state
        assert until(first,'VOICE_SERVER_UPDATE')['token']
        frame(first, 4, {'guild_id':None,'channel_id':None}); assert until(first,'VOICE_STATE_UPDATE')['channel_id'] is None
        frame(second, 37, {'subscriptions':{guild:{'channels':{text['id']:[[0,99]]}}}}); frame(second, 12, [guild]); frame(second, 1, None)
        while True:
            item = json.loads(second.recv(timeout=5))
            if item['op'] == 11: break
            assert item.get('t') in ('SESSIONS_REPLACE', 'PRESENCE_UPDATE')
            if item.get('t') == 'PRESENCE_UPDATE': assert item['d']['user']['username'] == 'gateway-outsider'
        api('POST','auth/logout',owner,{})
        frame(first, 1, None)
        try: first.recv(timeout=25); raise AssertionError('Revoked session received an ACK')
        except ConnectionClosed as e: assert e.rcvd.code == 4004
    print('PASS SQL READY, DMs, relationships, members, presence, subscriptions, committed HTTP event, voice issue/leave, isolation and revocation')


if __name__ == '__main__':
    with instance(Path(sys.argv[1]).resolve()) as url: smoke(url)
