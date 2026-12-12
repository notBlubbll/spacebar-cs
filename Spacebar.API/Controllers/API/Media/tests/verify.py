"""Exercise real HTTP, SQL, gateway tickets and WebRTC audio against an isolated database.

Windows: dotnet build Server/Spacebar.Server; python Server/Spacebar.Server/Media/tests/verify.py
Requires LocalDB 2025, sqlcmd, OpenSSL and .NET 11. Voice checks also use aiortc, av, numpy and websockets;
--video-only runs just the two-peer media check with an aiortc video track.
"""
import base64
import argparse
import hashlib
import hmac
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid


def port(transport):
    with socket.socket(socket.AF_INET, transport) as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]


def sql(query, database='master'):
    result = subprocess.run(['sqlcmd', '-b', '-I', '-E', '-C', '-S', '(localdb)\\MSSQLLocalDB', '-d', database], input=query+'\nGO\n',capture_output=True,text=True)
    if result.returncode: raise RuntimeError(result.stdout + result.stderr)


def request(url, status=200, method='GET', data=None, headers=None):
    headers = dict(headers or {})
    if isinstance(data, dict):
        headers['Content-Type'] = 'application/json'
        data = json.dumps(data).encode()
    try:
        response = urllib.request.urlopen(urllib.request.Request(url, data, headers, method=method), timeout=10)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        body = response.read()
        assert response.status == status, (method, url.split('?')[0], response.status, body[:512])
        return body, response.headers


def project_root():
    """The Spacebar.API project directory, wherever this file sits in the reordered tree."""
    for parent in Path(__file__).resolve().parents:
        if (parent / 'Spacebar.API.csproj').is_file():
            return parent
    raise RuntimeError('Spacebar.API.csproj not found above ' + __file__)


def test(root, options):
    server = project_root()
    dll = Path(options.dll).absolute() if options.dll else server / 'bin' / 'Debug' / 'net11.0' / 'Spacebar.Server.dll'
    if not dll.is_file():
        raise RuntimeError(f'Host assembly not found: {dll}. Build the project first.')
    # Disposable database only: a unique SpacebarCheck* name, dropped in the finally block.
    db = 'SpacebarCheckMedia_' + uuid.uuid4().hex
    base = 'http://127.0.0.1:' + str(port(socket.SOCK_STREAM))
    key = base64.b64encode(os.urandom(32)).decode()
    env = dict(os.environ, ConnectionStrings__Spacebar=f'Server=(localdb)\\MSSQLLocalDB;Database={db};Integrated Security=true;Encrypt=false',
               Spacebar__PublicOrigin=base, STORAGE_LOCATION=str(root/'files'), Spacebar__Voice__Enabled='true', Spacebar__Limits__Rate__Enabled='false',
               WRTC_PUBLIC_IP='127.0.0.1', WRTC_PORT_MIN=str(port(socket.SOCK_DGRAM)), Logging__LogLevel__Default='Warning')
    # Generate the temporary signing key rather than importing any user's key.
    keypath = root/'account.key'
    if shutil.which('openssl'):
        subprocess.run(['openssl','ecparam','-name','secp521r1','-genkey','-noout','-out',str(keypath)], check=True)
    else:
        # Same P-521 key in PEM when the OpenSSL CLI is not on PATH (cryptography is already a
        # voice-contract dependency).
        from cryptography.hazmat.primitives import serialization
        from cryptography.hazmat.primitives.asymmetric import ec
        keypath.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    env['Spacebar__Auth__PrivateKeyPath'] = str(keypath)
    sql('CREATE DATABASE [' + db + ']')
    p = emulator = None
    try:
        if options.s3rver:
            s3port=port(socket.SOCK_STREAM)
            s3root=root/'s3'
            s3root.mkdir()
            emulator=subprocess.Popen(['node',options.s3rver,'-s','-d',str(s3root),'-a','127.0.0.1','-p',str(s3port),'--configure-bucket','spacebar-check'])
            env.update(STORAGE_PROVIDER='s3', STORAGE_BUCKET='spacebar-check',STORAGE_REGION='us-east-1',STORAGE_LOCATION='fixture/blobs/',STORAGE_ENDPOINT=f'http://127.0.0.1:{s3port}',STORAGE_FORCE_PATH_STYLE='true',AWS_ACCESS_KEY_ID='S3RVER',AWS_SECRET_ACCESS_KEY='S3RVER', AWS_EC2_METADATA_DISABLED='true')
        else: env['STORAGE_PROVIDER']='file'
        p = subprocess.Popen(['dotnet', str(dll), '--urls', base], cwd=root, env=env)
        for _ in range(120):
            if p.poll() is not None: raise RuntimeError(f'Host exited {p.returncode}')
            try:
                if request(base+'/cdn/ping')[0] == b'pong': break
            except OSError: time.sleep(.25)
        else: raise RuntimeError('Host did not listen')
        tokens=[]; ids=[]
        for user in ('alpha','beta'):
            token=json.loads(request(base+'/api/v9/auth/register',method='POST',data={'username':user,'email':user+'@example.org','consent':True,'date_of_birth':'1995-01-01'})[0])['token']
            tokens.append(token); ids.append(json.loads(request(base+'/api/v9/users/@me',headers={'Authorization':token})[0])['id'])
        auth={'Authorization':tokens[0]}
        dm=json.loads(request(base+'/api/v9/users/@me/channels',method='POST',headers=auth,data={'recipients':[ids[1]]})[0])['id']
        if not options.skip_voice:
            command=[sys.executable,str(Path(__file__).with_name('audio_call.py')),base.replace('http:','ws:'),dm]
            if options.video_only: command.append('--video')
            subprocess.run(command,input=json.dumps(tokens),text=True,check=True,timeout=120)
        if options.voice_only or options.video_only: return
        sql(f"DELETE dbo.config WHERE [key] IN ('security_requestSignature','security_cdnSignatureKey','security_cdnSignUrls','security_cdnSignatureIncludeIp','security_cdnSignatureIncludeUserAgent'); INSERT dbo.config ([key],[value]) VALUES ('security_requestSignature','\"{key}\"'),('security_cdnSignatureKey','\"{key}\"'),('security_cdnSignUrls','true'),('security_cdnSignatureIncludeIp','false'),('security_cdnSignatureIncludeUserAgent','false')",db)
        png, hdr = request(base+'/cdn/embed/avatars/0.png')
        assert hdr['Content-Type']=='image/png' and png.startswith(b'\x89PNG')
        def upload(url, filename, data, secret, expected=200):
            body = b'--media\r\nContent-Disposition: form-data; name="file"; filename="'+filename.encode()+b'"\r\n\r\n'+data+b'\r\n--media--\r\n'
            return request(base+url,expected,'POST',body,{'signature':secret,'Content-Type':'multipart/form-data; boundary=media'})[0]
        upload('/cdn/avatars/123','avatar.png',png,'wrong',403)
        icon = json.loads(upload('/cdn/avatars/123','avatar.png',png,key))
        assert icon['id']==hashlib.md5(png).hexdigest()
        # Upstream sendImage renders a requested format extension, so a PNG avatar read as .webp is a real WebP variant.
        iconRead=request(icon['url']+'.webp')
        assert iconRead[1]['Content-Type']=='image/webp' and iconRead[0][:4]==b'RIFF' and iconRead[0][8:12]==b'WEBP', (icon['url'], iconRead[1]['Content-Type'], iconRead[0][:16])
        assert request(icon['url'])[1]['Content-Type']=='image/png'
        assert request(icon['url'],206,headers={'Range':'bytes=0-7'})[0]==png[:8]
        obj=json.loads(upload('/cdn/attachments/123/456','hello world.html',b'<html>media</html>',key))
        assert obj['filename']=='hello_world.html'
        request(obj['url'],404,headers={'signature':'wrong'})
        request(obj['url'],404)
        ms=int(time.time()*1000)
        issued, expires=format(ms-1000,'x'),format(ms+60000,'x')
        digest=hmac.new(key.encode(),(obj['url'][len(base):]+issued+expires).encode(),hashlib.sha256).hexdigest()
        body,hdr=request(obj['url']+f'?is={issued}&ex={expires}&hm={digest}')
        assert body==b'<html>media</html>' and hdr['Content-Type']=='application/octet-stream' and hdr['Cache-Control'].startswith('public') and 'immutable' in hdr['Cache-Control']
        request(obj['url'],200,'DELETE',headers={'signature':key})
        request(obj['url'],404,headers={'signature':key})
        print('Passed: avatar bytes/hash/range, protected writes, signed attachment GET and DELETE',flush=True)
        reserve=base+f'/api/v9/channels/{dm}/attachments'
        request(reserve,400,'POST',{'files':[{'id':'0','filename':'a.txt','file_size':5}]})
        f={'id':'0','filename':'a.txt','file_size':5}
        request(reserve,400,'POST',{'files':[f,f]},auth)
        att=json.loads(request(reserve,200,'POST',{'files':[f]},auth)[0])['attachments'][0]
        request(att['upload_url'],413,'PUT',b'longer')
        request(att['upload_url'],200,'PUT',b'hello'); request(att['upload_url'],200,'PUT',b'hello'); request(att['upload_url'],409,'PUT',b'world')
        cloned=json.loads(request(att['upload_url']+'/clone_to_message/77777',method='POST',headers={'signature':key})[0])
        assert request(base+'/cdn/'+cloned['new_path'],headers={'signature':key})[0]==b'hello'
        # Publish real message attachments via the chat pipeline before asking for signed URLs.
        published=[]
        for index in range(2):
            message=json.loads(request(base+f'/api/v9/channels/{dm}/messages',method='POST',headers=auth,data={'content':'media fixture','attachments':[{'id':'0','filename':'a.txt','uploaded_filename':att['upload_filename']}]})[0])
            published.append(message['attachments'][0])
        listing=base+f'/_spacebar/api/v1/channels/{dm}/attachments'
        page=json.loads(request(listing+'?limit=1&after=9223372036854775807',headers=auth)[0]); assert page['total']==2 and page['items'][0]['attachment']['id']==published[1]['id']
        first=json.loads(request(listing+'?sort_order=asc&limit=1',headers=auth)[0]); assert first['items'][0]['attachment']['id']==published[0]['id']
        nextpage=json.loads(request(listing+'?after='+published[1]['id'],headers=auth)[0]); assert len(nextpage['items'])==1
        request(listing+'?limit=101',422,headers=auth)
        refresh=base+'/api/v9/attachments/refresh-urls'
        signed=json.loads(request(refresh,method='POST',headers=auth,data={'attachment_urls':[a['url'].split('?')[0] for a in published]})[0])['refreshed_urls']; assert len(signed)==2
        assert all(request(u)[0]==b'hello' and 'hm=' in u for u in signed)
        outsider=json.loads(request(base+'/api/v9/auth/register',method='POST',data={'username':'stranger','email':'stranger@example.org','consent':True,'date_of_birth':'1995-01-01'})[0])['token']
        request(listing,403,headers={'Authorization':outsider})
        request(refresh,404,'POST',{'attachment_urls':[signed[0]]},{'Authorization':outsider})
        request(refresh,400,'POST',{'attachment_urls':['https://invalid.example/attachments/1/2/a.txt']},auth)
        sql(f'UPDATE dbo.messages SET flags=flags|64 WHERE id={message["id"]}',db)
        request(refresh,404,'POST',{'attachment_urls':[signed[1]]},auth)
        assert json.loads(request(listing,headers=auth)[0])['total']==1
        assert json.loads(request(base+'/api/v9/stage-instances',headers=auth)[0])==[]
        guild=json.loads(request(base+'/api/v9/guilds',201,'POST',{'name':'Stage fixture'},auth)[0])['id']
        # GUILD_STAGE_VOICE creation is gated on the COMMUNITY feature (upstream guilds/#guild_id/channels.ts).
        sql(f"UPDATE dbo.guilds SET features='[\"COMMUNITY\"]' WHERE id={guild}",db)
        stage=json.loads(request(base+f'/api/v9/guilds/{guild}/channels',201,'POST',{'name':'stage','type':13},auth)[0])['id']
        patch=base+f'/api/v9/guilds/{guild}/voice-states/@me'
        payload={'channel_id':stage,'self_mute':False,'self_deaf':False,'suppress':True}
        request(patch,404,'PATCH',payload,auth)
        sql(f"INSERT dbo.voice_states(id,user_id,guild_id,channel_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) VALUES(77,{ids[0]},{guild},{stage},'test',0,0,0,0,0,0)",db)
        request(patch,204,'PATCH',payload,auth)
        sql("IF NOT EXISTS(SELECT 1 FROM dbo.voice_states WHERE id=77 AND suppress=1) THROW 51000,'Stage state not persisted',1; DELETE dbo.voice_states WHERE id=77;",db)
        print('Passed: attachment index/count, ascending/descending pagination, scoped URL refresh, ephemeral exclusion, stage voice PATCH',flush=True)
        request(reserve+'/'+att['upload_filename'],200,'DELETE',headers=auth)
        request(att['upload_url'],404,'PUT',b'hello')
        assert json.loads(request(base+'/api/v9/voice/regions',headers=auth)[0])[0]['optimal']
        print('Passed: authenticated reservation, bounded PUT, retry, clone, deletion, regions',flush=True)
    finally:
        if p and p.poll() is None: p.terminate(); p.wait(timeout=10)
        if emulator and emulator.poll() is None: emulator.terminate(); emulator.wait(timeout=10)
        sql(f'ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]')


if __name__ == '__main__':
    parser=argparse.ArgumentParser()
    group=parser.add_mutually_exclusive_group()
    group.add_argument('--skip-voice',action='store_true')
    group.add_argument('--voice-only',action='store_true')
    group.add_argument('--video-only',action='store_true',help='run only the aiortc two-peer media check, with a video track')
    parser.add_argument('--s3rver',metavar='PATH',help='Path to s3rver 3.7.1 bin/s3rver.js; exercise the S3 backend against a temporary local bucket')
    parser.add_argument('--dll',metavar='PATH',help='Built Spacebar.Server.dll (default: the project bin/Debug output)')
    with tempfile.TemporaryDirectory(prefix='spacebar-media-',ignore_cleanup_errors=True) as directory:
        test(Path(directory),parser.parse_args())
