"""Two-host isolation + upstream envelope interoperability, against disposable SQL and IPC infrastructure.

    python replication_smoke.py path/to/Spacebar.Server.dll unix
    python replication_smoke.py path/to/Spacebar.Server.dll rabbitmq-single path/to/rabbitmq-server.bat

Windows: same requirements as gateway_smoke.py, plus pwsh for an independent AF_UNIX sender on Windows Python;
RabbitMQ test additionally needs pika, a portable RabbitMQ distribution, and ERLANG_HOME.
"""
import base64
import contextlib
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid

from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect
from gateway_smoke import instance


def port():
    with socket.socket() as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


class Rabbit:
    def __init__(self, server, root):
        self.server = server
        self.root = root
        self.port = port()
        self.epmd = port()
        self.env = dict(os.environ, RABBITMQ_BASE=str(root), RABBITMQ_NODENAME='gwtest' + uuid.uuid4().hex[:8] + '@localhost',
                        RABBITMQ_DIST_PORT=str(port()), ERL_EPMD_PORT=str(self.epmd), ERL_EPMD_ADDRESS='127.0.0.1',
                        RABBITMQ_CONFIG_FILE=str(root / 'rabbitmq.conf'), RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS='+S 2:2 -kernel inet_dist_use_interface {127,0,0,1}',
                        USERPROFILE=str(root), HOMEDRIVE=root.drive, HOMEPATH=str(root)[len(root.drive):])
        self.env.setdefault('ERLANG_HOME', r'C:\Program Files\Erlang OTP')
        (root / 'rabbitmq.conf').write_text(f'listeners.tcp.1 = 127.0.0.1:{self.port}\n', encoding='ascii')
        self.uri = f'amqp://guest:guest@127.0.0.1:{self.port}/%2f'
        self.server_proc = None
        self.client = None

    def start(self):
        import pika
        self.output = open(self.root / 'console.log', 'a+')
        self.server_proc = subprocess.Popen(['cmd', '/d', '/c', str(self.server)], env=self.env, cwd=self.root, stdout=self.output, stderr=self.output)
        until = time.monotonic() + 100
        while time.monotonic() < until and self.server_proc.poll() is None:
            try:
                self.client = pika.BlockingConnection(pika.URLParameters(self.uri))
                self.channel = self.client.channel()
                self.channel.exchange_declare(exchange='-', exchange_type='fanout', durable=False)
                return
            except pika.exceptions.AMQPConnectionError: time.sleep(.15)
        self.output.flush(); self.output.seek(0)
        raise RuntimeError('RabbitMQ did not boot:\n' + self.output.read()[-6000:])

    def publish(self, frames):
        for obj in frames:
            self.channel.basic_publish(exchange='-', routing_key='', body=json.dumps(obj).encode())

    def stop(self):
        if self.client and self.client.is_open: self.client.close()
        if self.server_proc and self.server_proc.poll() is None:
            # This exact process tree is the private foreground test node, not a service or a pre-existing broker.
            subprocess.run(['taskkill','/PID',str(self.server_proc.pid),'/T','/F'],capture_output=True)
            self.server_proc.wait(timeout=20)
        self.output.close()
        epmd = next(Path(self.env['ERLANG_HOME']).glob('erts-*/bin/epmd.exe'), None)
        if epmd: subprocess.run([str(epmd),'-port',str(self.epmd),'-kill'],env=self.env,capture_output=True)


@contextlib.contextmanager
def second_host(dll, info):
    origin = f'http://127.0.0.1:{port()}'
    env = dict(info['env'], ASPNETCORE_URLS=origin, Spacebar__PublicOrigin=origin, Spacebar__SnowflakeNode='2')
    with tempfile.TemporaryFile(mode='w+') as log, subprocess.Popen(['dotnet',str(dll)], env=env,cwd=info['cwd'],stdout=log,stderr=log) as server:
        try:
            until = time.monotonic()+60
            while True:
                try:
                    with urllib.request.urlopen(origin+'/api/gateway', timeout=2): break
                except OSError:
                    if server.poll() is not None or time.monotonic() > until: raise RuntimeError('Second host did not start')
                    time.sleep(.15)
            yield origin
        except BaseException:
            log.seek(0); print(log.read()[-4000:], file=sys.stderr); raise
        finally:
            server.terminate(); server.wait(timeout=15)


def unix_publish(folder, frames):
    wire = bytearray()
    for obj in frames:
        raw = json.dumps(obj).encode()
        wire.extend(struct.pack('>I', len(raw)) + raw)
    if hasattr(socket,'AF_UNIX'):
        for file in folder.glob('*.sock'):
            with socket.socket(socket.AF_UNIX,socket.SOCK_STREAM) as s:
                s.connect(str(file)); s.sendall(wire)
    else:
        script = '''$ErrorActionPreference='Stop'; $bytes=[Convert]::FromBase64String($env:TEST_EVENT_FRAME)
foreach ($file in [IO.Directory]::EnumerateFileSystemEntries($env:TEST_EVENT_DIR,'*.sock')) {
  $s=[Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::Unix,[Net.Sockets.SocketType]::Stream,[Net.Sockets.ProtocolType]::Unspecified)
  try { $s.Connect([Net.Sockets.UnixDomainSocketEndPoint]::new($file)); $stream=[Net.Sockets.NetworkStream]::new($s); $stream.Write($bytes); $stream.Dispose() } finally { $s.Dispose() }
}'''
        subprocess.run(['pwsh','-NoProfile','-NonInteractive','-Command',script],check=True,
                       env=dict(os.environ,TEST_EVENT_FRAME=base64.b64encode(wire).decode('ascii'),TEST_EVENT_DIR=str(folder)))


def api(origin, path, token=None, body=None, method=None):
    headers = {'Content-Type':'application/json'}
    if token: headers['Authorization'] = token
    req = urllib.request.Request(origin+'/api/'+path,method=method or ('POST' if body is not None else 'GET'),headers=headers,
                                 data=json.dumps(body).encode() if body is not None else None)
    with urllib.request.urlopen(req,timeout=60) as res: return json.loads(res.read() or 'null')


def send(ws, op, d): ws.send(json.dumps({'op':op,'d':d}))


def identified(stack, origin, token, status='online'):
    ws = stack.enter_context(connect(origin.replace('http:','ws:')+'/gateway', close_timeout=2))
    assert json.loads(ws.recv(timeout=10))['op'] == 10
    send(ws,2,{'token':token,'presence':{'status':status,'activities':[]}})
    ready = json.loads(ws.recv(timeout=10)); assert ready['t'] == 'READY'
    if ready['d']['user']['username']=='rep-owner':
        assert ready['d']['user_settings_proto']=='CgIYBw=='  # PreloadedUserSettings.versions.data_version = 7
        assert ready['d']['user_settings_proto_json']['versions']['dataVersion']==7
    else: assert 'user_settings_proto' not in ready['d'] and 'user_settings_proto_json' not in ready['d']
    assert json.loads(ws.recv(timeout=10))['t'] == 'READY_SUPPLEMENTAL'
    return ws,ready['d']['session_id']


def take_until(ws, test, seconds=30):
    seen=[]; until=time.monotonic()+seconds
    while True:
        event=json.loads(ws.recv(timeout=max(.1,until-time.monotonic())))
        seen.append(event)
        if test(event): return seen
        if time.monotonic()>until: raise AssertionError('Expected dispatch not received')


def envelope(name,data,**keys):
    target=next(keys[k] for k in ('guild_id','channel_id','user_id','session_id') if keys.get(k))
    return {'id':target,'event':dict(event=name,data=data,**keys)}


def exercise(dll, mode, folder, rabbit):
    config = {'EVENT_TRANSMISSION':mode, 'EVENT_SOCKET_PATH':str(folder), 'Spacebar__SnowflakeNode':'1'}
    if rabbit: config['Spacebar__RabbitMQ__Host']=rabbit.uri
    publish = rabbit.publish if rabbit else lambda frames: unix_publish(folder,frames)
    info={}
    with instance(dll,config,info) as a, second_host(dll,info) as b, contextlib.ExitStack() as stack:
        def reg(name):
            body={'username':name,'password':'Test-only-password-712','email':name+'@example.invalid','consent':True,'date_of_birth':'1990-01-01'}
            token=api(a,'auth/register',body=body)['token']
            return token,api(a,'users/@me',token)['id']
        owner,uid=reg('rep-owner'); member,mid=reg('rep-member'); outsider,xid=reg('rep-outsider')
        other_device=api(b,'auth/login',body={'login':'rep-owner@example.invalid','password':'Test-only-password-712'})['token']
        guild=api(a,'guilds',owner,{'name':'rep-guild','channels':[{'type':0,'name':'public'},{'type':0,'name':'restricted'}, {'type':2,'name':'voice'}]})
        gid=guild['id']; rooms={c['name']:c['id'] for c in guild['channels']}
        # Fixture creation in the unique test DB; the two gateways use their real permission service.
        sql=f'''INSERT dbo.members(id,guild_id,nick,joined_at,pending,deaf,mute,bio,settings,flags)
          SELECT {int(mid)},guild_id,NULL,SYSUTCDATETIME(),0,0,0,'',settings,0 FROM dbo.members WHERE id={int(uid)} AND guild_id={int(gid)};
          INSERT dbo.member_roles([index],role_id) SELECT [index],guild_id FROM dbo.members WHERE id={int(mid)} AND guild_id={int(gid)};
          UPDATE dbo.roles SET permissions='1049600' WHERE id={int(gid)};
          UPDATE dbo.channels SET permission_overwrites='[{{"id":"{mid}","type":1,"deny":"1024","allow":"0"}}]' WHERE id={int(rooms['restricted'])};
          INSERT dbo.user_settings_protos(user_id,user_settings) VALUES({int(uid)},'{{"versions":{{"dataVersion":7}}}}');'''
        subprocess.run(['sqlcmd','-S',info['sql_instance'],'-d',info['db'],'-E','-C','-I','-b','-l','90'],input=sql+'\nGO\n',text=True,check=True)

        def sql_rows(query):
            out=subprocess.run(['sqlcmd','-S',info['sql_instance'],'-d',info['db'],'-E','-C','-I','-b','-l','90','-h','-1','-W','-Q','SET NOCOUNT ON; '+query],
                                capture_output=True,text=True,check=True).stdout
            return [line.strip() for line in out.splitlines() if line.strip()]

        # Cross-process "session_id"-addressed envelopes (device/barrier below) must resolve against
        # dbo.sessions.session_id - the stable auth/device id ReplicationRouter.Route actually queries
        # for a device-scoped route - not the gateway-level resume session_id READY now returns (a
        # fresh-per-connection in-memory token, matching upstream Identify.ts's genSessionId(); see
        # Gateway/GatewayResumeStore.cs). rep-owner has two rows (original device + other_device's
        # login), oldest first.
        owner_sessions=sql_rows(f"SELECT session_id FROM dbo.sessions WHERE user_id={int(uid)} ORDER BY created_at")
        assert len(owner_sessions)==2, owner_sessions
        owner_device,other_device_session=owner_sessions
        member_device=sql_rows(f"SELECT session_id FROM dbo.sessions WHERE user_id={int(mid)}")[0]
        outsider_device=sql_rows(f"SELECT session_id FROM dbo.sessions WHERE user_id={int(xid)}")[0]

        local,s1=identified(stack,a,owner); remote,s2=identified(stack,b,other_device,'invisible'); peer,sm=identified(stack,b,member); stranger,sx=identified(stack,b,outsider)
        assert s1!=s2
        send(peer,14,{'guild_id':gid,'members':[uid]}); take_until(peer,lambda e:e.get('t')=='PRESENCE_UPDATE')
        send(local,3,{'status':'idle','activities':[]}); take_until(peer,lambda e:e.get('t')=='PRESENCE_UPDATE' and e['d'].get('status')=='idle')
        api(a,'guilds/'+gid,owner,{'name':'distributed'},'PATCH')
        for ws in (local,remote,peer): take_until(ws,lambda e:e.get('t')=='GUILD_UPDATE' and e['d'].get('name')=='distributed')
        send(local,4,{'channel_id':rooms['voice'],'guild_id':gid,'self_mute':False,'self_deaf':False})
        take_until(local,lambda e:e.get('t')=='VOICE_SERVER_UPDATE')
        # session_id is the gateway-level resume token (fresh per connection, matching upstream
        # Identify.ts's genSessionId() called on every IDENTIFY - see Gateway/GatewayResumeStore.cs),
        # not a stable per-device value, so a same-credential reconnect legitimately gets a new one.
        # The actual point of this block is the assertion two lines down: the SAME device
        # reconnecting through a DIFFERENT replica host must not revoke the original connection's
        # still-active voice state (GatewayDeviceLocks is a cross-host SQL application lock keyed by
        # device, independent of any one connection's resume session_id).
        with contextlib.ExitStack() as clone:
            identified(clone,b,owner,'idle')
        send(local,43,{'guild_id':gid,'fields':['status']})
        occupied=take_until(local,lambda e:e.get('t')=='CHANNEL_INFO')[-1]['d']['channels']
        assert [c['id'] for c in occupied]==[rooms['voice']], 'other host revoked a still-active device'

        def tagged(tag, event, d, **keys): return envelope(event,dict(d,test_tag=tag),**keys)
        public=tagged('public','TYPING_START',{'channel_id':rooms['public'],'guild_id':gid},channel_id=rooms['public'],transaction_id='dedup-wire-test')
        private=tagged('private','TYPING_START',{'channel_id':rooms['restricted'],'guild_id':gid},guild_id=gid,channel_id=rooms['restricted'])
        guildwide=tagged('guild','GUILD_ROLE_UPDATE',{'guild_id':gid,'role':{'id':gid}},guild_id=gid)
        modonly=tagged('mod','GUILD_BAN_ADD',{'guild_id':gid,'user':{'id':xid}},guild_id=gid)
        direct=tagged('owner','USER_NOTE_UPDATE',{'id':xid,'note':'private'},user_id=uid)
        device=tagged('device','USER_NOTE_UPDATE',{'id':xid,'note':'private'},session_id=other_device_session)
        mismatch=dict(public,id=xid)
        group_private=tagged('never','SESSIONS_REPLACE',{},guild_id=gid)
        barrier=[tagged('barrier','USER_NOTE_UPDATE',{},session_id=s) for s in (owner_device,other_device_session,member_device,outsider_device)]
        wrong_direct=tagged('never','TYPING_START',{'channel_id':rooms['restricted'],'guild_id':gid},user_id=xid)
        publish([public,public,private,guildwide,modonly,direct,device,mismatch,group_private,wrong_direct,*barrier])
        for ws,expected in ((local,['public','private','guild','mod','owner']), (remote,['public','private','guild','mod','owner','device']), (peer,['public','guild']), (stranger,[])):
            seen=take_until(ws,lambda e:isinstance(e.get('d'),dict) and e['d'].get('test_tag')=='barrier')
            tags=[e['d']['test_tag'] for e in seen[:-1] if isinstance(e.get('d'),dict) and 'test_tag' in e['d']]
            assert tags==expected, (tags,expected)
            assert not any(e.get('t')=='VOICE_SERVER_UPDATE' for e in seen)
            assert not any(e.get('t')=='GUILD_UPDATE' and e['d'].get('name')=='distributed' for e in seen), 'echo or unauthorized replication'
        publish([envelope('SB_SESSION_CLOSE',212,session_id=other_device_session)])
        assert take_until(remote,lambda e:e['op']==7)[-1]['d']==212
        try: remote.recv(timeout=5); raise AssertionError('Device still connected')
        except ConnectionClosed: pass
        send(local,1,None); take_until(local,lambda e:e['op']==11)
        if rabbit:
            rabbit.stop(); rabbit.start()
            try:
                while True: peer.recv(timeout=8)
            except ConnectionClosed: pass
            # Wait for both per-host consumers to re-bind after transport recovery.
            until=time.monotonic()+30
            while True:
                try:
                    with contextlib.ExitStack() as verify:
                        ws,_=identified(verify,b,other_device)
                        api(a,'guilds/'+gid,owner,{'name':'recovered'},'PATCH')
                        take_until(ws,lambda e:e.get('t')=='GUILD_UPDATE' and e['d']['name']=='recovered',3)
                    break
                except (ConnectionClosed,TimeoutError):
                    if time.monotonic()>until: raise
        print('PASS', mode, 'two hosts, committed HTTP dispatch, presence, device ticket/control, upstream scoped routing, ACL, transaction dedup and isolation' + (', broker restart' if rabbit else ''))


if __name__=='__main__':
    dll=Path(sys.argv[1]).resolve(); mode=sys.argv[2]
    assert mode in ('unix','rabbitmq-single')
    with tempfile.TemporaryDirectory() as temp:
        root=Path(temp); rabbit=None
        try:
            if mode=='rabbitmq-single': rabbit=Rabbit(Path(sys.argv[3]).resolve(),root); rabbit.start()
            exercise(dll,mode,root,rabbit)
        finally:
            if rabbit: rabbit.stop()
