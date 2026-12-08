"""Run against a built Spacebar.Server.dll with Windows LocalDB, sqlcmd, OpenSSL and Python websockets.

The suite creates its own catalog and local signing key. It never uses configured accounts,
known database names, provider credentials, or public network endpoints.
"""
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid
from websockets.sync.client import connect


def sql(command):
    result = subprocess.run(["sqlcmd", "-S", r"(localdb)\MSSQLLocalDB", "-E", "-C", "-I", "-b", "-l", "30"], input=command+'\nGO\n', capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError((result.stdout+result.stderr).strip())


def exercise(origin, database):
    checks = 0

    def http(method, path, token=None, body=None, expect=200, headers=None):
        nonlocal checks
        payload = body if isinstance(body,bytes) else json.dumps(body, ensure_ascii=False).encode() if body is not None else None
        request = urllib.request.Request(origin + path, method=method, data=payload, headers={
            **({"Authorization": token} if token else {}), **({"Content-Type": "application/json"} if body is not None else {}), **(headers or {}),
        })
        try:
            response = urllib.request.urlopen(request, timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            # Do not include URLs containing webhook credentials, returned tokens or request bodies in failures.
            assert response.status == expect, f"request {checks+1} ({method}): expected {expect}, got {response.status}; Discord code {json.loads(data).get('code') if data.startswith(b'{') else None}"
            checks += 1
            return json.loads(data) if data and response.headers.get_content_type() == 'application/json' else data

    def register(name):
        return http("POST", "/api/auth/register", body={"username": name, "email": name+"@example.invalid", "password": uuid.uuid4().hex, "consent": True, "date_of_birth": "1990-01-01"})['token']

    owner = register("AppOwner")
    other = register("OtherOwner")
    assert http("GET", "/api/v6/applications", expect=400)['code'] == 40001
    for alias in ('/api/applications/detectable','/api/games/detectable'):
        assert http('GET',alias,expect=400)['code']==40001
    app = http("POST", "/api/v10/applications", owner, {"name": "NativeBot"})
    a = "/api/applications/" + app['id']
    assert any(x['id'] == app['id'] for x in http("GET", "/api/v8/applications", owner))
    assert http("GET", a, other, expect=400)['code']==20012
    assert http("PATCH", a, owner, {"description":"Böt description", "tags":["test"], "bot_public":False})['tags'] == ['test']
    http("PATCH", a, owner, {"interactions_endpoint_url":"http://127.0.0.1/unused"}, expect=400)
    assert http("PATCH", a, owner, {"interactions_endpoint_url":"https://example.invalid/metadata"})['interactions_endpoint_url'].endswith('/metadata')
    bot = http("POST", a+"/bot", owner)['token']
    assert http("GET", "/api/oauth2/applications/@me", "Bot "+bot)['id'] == app['id']
    http("POST", a+"/bot", owner, expect=400)
    owner_id=app['owner']['id']
    assert owner_id.isascii() and owner_id.isdecimal()
    secret=os.urandom(20)
    sql(f"USE [{database}]; UPDATE dbo.users SET mfa_enabled=1,totp_secret='{base64.b32encode(secret).decode()}' WHERE id={owner_id}")
    assert http('POST',a+'/bot/reset',owner,expect=400)['code']==60008
    digest=hmac.new(secret,(int(time.time())//30).to_bytes(8,'big'),hashlib.sha1).digest()
    offset=digest[-1]&15
    code=str((int.from_bytes(digest[offset:offset+4],'big') & 0x7fffffff)%1000000).zfill(6)
    rotated = http("POST", a+"/bot/reset", owner, {'code':code})['token']
    sql(f"USE [{database}]; UPDATE dbo.users SET mfa_enabled=0,totp_secret=NULL WHERE id={owner_id}")
    http("GET", "/api/applications/@me", "Bot "+bot, expect=400)
    bot = "Bot "+rotated
    assert http("PATCH", a+"/bot", owner, {"username":"RenamedBot"})['bot']['username'] == 'RenamedBot'
    assert http("GET", "/api/oauth2/userinfo", owner)['email'].lower() == 'appowner@example.invalid'
    for path in ['/api/oauth2/tokens', a+'/entitlements', a+'/skus', '/api/oauth2/applications/'+app['id']+'/allowlist']:
        assert http('GET',path,owner)==[]
    commands = a+"/commands"
    http("POST", commands, other, {"name":"unauthorized"}, expect=400)
    cmd = http("POST", commands, bot, {"name":"hello", "description":"hi", "name_localizations":{"en-US":"howdy"}, "dm_permission":False})
    assert cmd['name_localized'] == 'howdy' and not cmd['dm_permission'] and isinstance(cmd['version'], str)
    assert http("POST", commands, owner, {"name":"hello", "description":"hello"})['id'] == cmd['id']
    assert http("PATCH", commands+"/"+cmd['id'], owner, {"name":"renamed"})['name'] == 'renamed'
    http("PUT", commands, bot, [{"name":"new"}, {"name":" "}], expect=400)
    assert [c['name'] for c in http("GET", commands, owner)] == ['renamed']
    assert len(http("PUT", commands, bot, [{"name":"new"}])) == 1
    http("GET", commands+"/"+cmd['id'], owner, expect=404)
    print('Application, bot token rotation and atomic command checks passed.', flush=True)

    image = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jfmQAAAAASUVORK5CYII='
    e = http("POST", a+"/emojis", owner, {"name":"app_icon", "image":image}, expect=201)
    ep = a+"/emojis/"+e['id']
    assert http("GET", "/cdn/emojis/"+e['id']+".png") == base64.b64decode(image.split(',')[1])
    assert http("GET", a+"/emojis", bot)['items'][0]['id'] == e['id']
    http("GET", ep, other, expect=400)
    assert http("PATCH", ep, owner, {"name":"changed"})['name'] == 'changed'
    http("DELETE", ep, bot, expect=204)
    http("GET", ep, owner, expect=404)
    guild = http("POST", "/api/guilds", owner, {"name":"App tests"}, expect=201)
    g = '/api/guilds/'+guild['id']
    channel = http("GET", g+"/channels", owner)[0]['id']
    authorize = '/api/oauth2/authorize?client_id='+app['id']+'&scope=bot'
    auth = {"authorize":True, "guild_id":guild['id'], "permissions":"2048"}
    http("GET", authorize, other, expect=400)
    http("POST", authorize, owner, {**auth, "authorize":False}, expect=403)
    http("POST", authorize+'&redirect_uri=https://example.invalid/', owner, auth, expect=501)
    assert http("GET", authorize, owner)['bot']['id'] == app['id']
    assert http("POST", authorize, owner, auth)['location'] == '/oauth2/authorized'
    http("POST", authorize, owner, auth, expect=400)
    gc = a+'/guilds/'+guild['id']+'/commands'
    local = http("POST", gc, bot, {"name":"local", "options":[{"name":"count","description":"How many?","type":4,"required":True}]})
    assert local['guild_id'] == guild['id']
    assert {c['name'] for c in http("GET", g+'/application-command-index', owner)['application_commands']} == {'new','local'}
    http("GET", g+'/application-command-index', other, expect=403)
    print('Emoji CDN and OAuth installation checks passed.', flush=True)

    def event(ws, name, predicate=lambda ev:True):
        deadline=time.monotonic()+15
        while time.monotonic()<deadline:
            msg=json.loads(ws.recv(timeout=max(.1,deadline-time.monotonic())))
            if msg.get('t')==name and predicate(msg['d']): return msg['d']
        raise TimeoutError(name)

    wsurl=origin.replace('http:', 'ws:')+'/gateway?v=9&encoding=json'
    with connect(wsurl,compression=None) as appws, connect(wsurl,compression=None) as userws:
        for ws,token in [(appws,bot),(userws,owner)]:
            assert json.loads(ws.recv(timeout=15))['op']==10
            ws.send(json.dumps({'op':2,'d':{'token':token, 'intents':0,'properties':{'os':'test','browser':'test','device':'test'}}}))
            event(ws,'READY_SUPPLEMENTAL')
        invocation={'type':2,'application_id':app['id'],'channel_id':channel,'guild_id':guild['id'],'nonce':'100',
            'data':{'id':local['id'],'type':1,'name':'local','version':local['version'],'options':[{'name':'count','type':4,'value':3}]}}
        http('POST','/api/interactions',other,invocation,expect=403)
        http('POST','/api/interactions',owner,{**invocation,'data':{**invocation['data'],'name':'different'}},expect=400)
        http('POST','/api/interactions',owner,{**invocation,'data':{**invocation['data'],'options':[]}},expect=400)

        def invoke(payload):
            http('POST','/api/interactions',owner,payload,expect=204)
            delivery=event(appws,'INTERACTION_CREATE')
            note=event(userws,'INTERACTION_CREATE',lambda data:data.get('nonce')==payload['nonce'])
            assert note['id']==delivery['id'] and 'token' not in note
            return '/api/interactions/'+delivery['id']+'/'+delivery['token']+'/callback',delivery

        callback,delivery=invoke(invocation)
        assert delivery['data']['options'][0]['value']==3 and delivery['application_id']==app['id']
        http('POST','/api/interactions/'+delivery['id']+'/wrong/callback',body={'type':4,'data':{'content':'rejected'}},expect=404)
        reply={'type':4,'data':{'content':'choose','components':[{'type':1,'components':[{'type':2,'custom_id':'choose','style':1,'label':'Choose'}]}]}}
        http('POST',callback,body=reply,expect=204)
        message=event(userws,'MESSAGE_CREATE',lambda m:m.get('content')=='choose')
        http('POST',callback,body=reply,expect=404)
        assert message['author']['id']==app['id'] and message['type']==20
        component={**invocation,'type':3,'message_id':message['id'],'nonce':'101','data':{'component_type':2,'custom_id':'choose'}}
        http('POST','/api/interactions',owner,{**component,'data':{'component_type':2,'custom_id':'not-on-message'}},expect=400)
        callback,_=invoke(component)
        http('POST',callback,body={'type':7,'data':{'content':'chosen','components':[]}},expect=204)
        assert event(userws,'MESSAGE_UPDATE',lambda m:m.get('id')==message['id'])['content']=='chosen'
        callback,_=invoke({**invocation,'nonce':'102'})
        http('POST',callback,body={'type':5,'data':{'flags':64}},expect=204)
        hidden=event(userws,'MESSAGE_CREATE',lambda m:m.get('flags')==192)
        http('GET','/api/channels/'+channel+'/messages/'+hidden['id'],owner,expect=404)
        callback,last=invoke({**invocation,'nonce':'103'})
        assert event(userws,'INTERACTION_FAILURE',lambda m:m.get('id')==last['id'])['reason_code']==2
        http('POST',callback,body=reply,expect=404)
    print('Gateway dispatch, component consistency, callback replay, ephemeral reply and timeout checks passed.',flush=True)

    chooks = '/api/channels/'+channel+'/webhooks'
    hook = http('POST', chooks, owner, {'name':'LocalHook','avatar':image})
    h = '/api/webhooks/'+hook['id']; tokenhook = h+'/'+hook['token']
    http('POST', chooks, other, {'name':'OtherHook'}, expect=403)
    assert http('GET', chooks, owner)[0]['id'] == hook['id']
    assert http('GET', g+'/webhooks', owner)[0]['id'] == hook['id']
    http('GET', h, other, expect=404)
    assert http('GET', h+'/invalid', expect=400)['code']==50027
    assert http('GET', tokenhook)['name'] == 'LocalHook'
    http('PATCH', tokenhook, body={'channel_id':channel}, expect=400)
    assert http('PATCH', h, owner, {'name':'ChangedHook'})['name'] == 'ChangedHook'
    http('POST', tokenhook+'?wait=true', body={'content':'denied', 'avatar_url':'http://127.0.0.1/unused'}, expect=501)
    sql(f"USE [{database}]; DELETE FROM dbo.config WHERE [key] IN ('security_cdnSignUrls','security_cdnSignatureKey'); INSERT dbo.config([key],[value]) VALUES ('security_cdnSignUrls','true'),('security_cdnSignatureKey',N'\"{uuid.uuid4().hex}\"')")
    boundary=uuid.uuid4().hex
    upload=(f'--{boundary}\r\nContent-Disposition: form-data; name="payload_json"\r\n\r\n'+json.dumps({'content':'file', 'avatar_url':origin+'/cdn/avatars/'+hook['id']+'/'+hook['avatar']+'.png'})+
        f'\r\n--{boundary}\r\nContent-Disposition: form-data; name="files[0]"; filename="test.txt"\r\nContent-Type: text/plain\r\n\r\nattachment bytes\r\n--{boundary}--\r\n').encode()
    uploaded=http('POST',tokenhook+'?wait=true',body=upload,headers={'Content-Type':'multipart/form-data; boundary='+boundary})
    assert uploaded['author']['avatar']==hook['avatar']
    attachment=uploaded['attachments'][0]['url'].removeprefix(origin)
    assert 'hm=' in attachment
    http('GET',attachment.split('?')[0],expect=404)
    assert http('GET',attachment)==b'attachment bytes'
    http('DELETE',tokenhook+'/messages/'+uploaded['id'],expect=204)
    http('GET',attachment,expect=404)
    sql(f"USE [{database}]; DELETE FROM dbo.config WHERE [key] IN ('security_cdnSignUrls','security_cdnSignatureKey')")
    message = http('POST', tokenhook+'?wait=true', body={'content':'hello @everyone', 'allowed_mentions':{'parse':[]}})
    assert message['author']['id'] == hook['id'] and not message['mention_everyone']
    mp = tokenhook+'/messages/'+message['id']
    assert http('GET', mp)['content'] == 'hello @everyone'
    assert http('PATCH', mp, body={'content':'edited'})['edited_timestamp']
    second = http('POST', chooks, owner, {'name':'SecondHook'})
    http('GET','/api/webhooks/'+second['id']+'/'+second['token']+'/messages/'+message['id'], expect=404)
    http('DELETE', mp, expect=204)
    http('GET', mp, expect=404)
    http('POST', tokenhook, body={'content':'no wait'}, expect=204)
    github = http('POST', tokenhook+'/github', body={'repository':{'full_name':'example/project'},'action':'started'}, headers={'X-GitHub-Event':'watch'})
    assert 'star' in github['embeds'][0]['title']
    http('DELETE', tokenhook, expect=204)
    http('GET', tokenhook, expect=404)
    # Only these rows in the suite's disposable catalog enable opt-in auto-join.
    assert guild['id'].isascii() and guild['id'].isdecimal()
    sql(f"USE [{database}]; DELETE FROM dbo.config WHERE [key] IN ('guild_autoJoin_bots','guild_autoJoin_guilds'); INSERT dbo.config([key],[value]) VALUES ('guild_autoJoin_bots','true'),('guild_autoJoin_guilds',N'[\"{guild['id']}\"]')")
    opt = http('POST','/api/applications',owner,{'name':'OptInBot'})
    http('POST','/api/applications/'+opt['id']+'/bot',owner)
    assert http('GET',g+'/members/'+opt['id'],owner)['user']['id']==opt['id']
    http('DELETE',g+'/members/'+opt['id'],owner,expect=204)
    http('POST','/api/applications/'+opt['id']+'/bot/reset',owner)
    http('GET',g+'/members/'+opt['id'],owner,expect=404)
    sql(f"USE [{database}]; DELETE FROM dbo.config WHERE [key]='general_autoCreateBotUsers'; INSERT dbo.config([key],[value]) VALUES ('general_autoCreateBotUsers','true')")
    auto = http('POST','/api/applications',owner,{'name':'AutoBot'})
    assert auto['bot']['id']==auto['id'] and http('GET',g+'/members/'+auto['id'],owner)['user']['id']==auto['id']
    http('POST', a+'/delete', owner)
    http('GET', a, owner, expect=404)
    http('GET', '/api/applications/@me', bot, expect=400)
    print(f'{checks} native HTTP requests passed.', flush=True)


def main():
    dll = Path(sys.argv[1]).resolve(strict=True)
    database = 'SpacebarAppsTest_'+uuid.uuid4().hex
    sql(f'CREATE DATABASE [{database}]')
    try:
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            key = path/'jwt.key'
            subprocess.run(['openssl','ecparam','-name','secp521r1','-genkey','-noout','-out',str(key)], check=True)
            with socket.socket() as sock:
                sock.bind(('127.0.0.1',0)); port = sock.getsockname()[1]
            origin = f'http://127.0.0.1:{port}'
            runtime_keys = {'PATH','SYSTEMROOT','WINDIR','COMSPEC','TEMP','TMP','USERPROFILE','LOCALAPPDATA','APPDATA','PROGRAMDATA','PROGRAMFILES','PROGRAMFILES(X86)','PROGRAMW6432','DOTNET_ROOT','PROCESSOR_ARCHITECTURE','NUMBER_OF_PROCESSORS','COMPUTERNAME','USERNAME','USERDOMAIN'}
            env = {**{k:v for k,v in os.environ.items() if k.upper() in runtime_keys}, 'ASPNETCORE_URLS':origin, 'Spacebar__PublicOrigin':origin, 'STORAGE_PROVIDER':'file', 'STORAGE_LOCATION':str(path/'files'),
                'Spacebar__Auth__PrivateKeyPath':str(key), 'ConnectionStrings__Spacebar':f'Server=(localdb)\\MSSQLLocalDB;Initial Catalog={database};Integrated Security=true;TrustServerCertificate=true',
                'Logging__LogLevel__Default':'Warning', 'DOTNET_ENVIRONMENT':'Production'}
            with open(path/'host.log','w+') as log:
                server = subprocess.Popen(['dotnet',str(dll)], env=env, cwd=path, stdout=log, stderr=log)
                try:
                    deadline = time.monotonic()+90
                    while True:
                        if server.poll() is not None: raise RuntimeError('Server exited before accepting requests')
                        try:
                            with socket.create_connection(('127.0.0.1',port),timeout=1): break
                        except OSError:
                            if time.monotonic() > deadline: raise RuntimeError('Server failed to listen')
                            time.sleep(.1)
                    exercise(origin, database)
                except Exception:
                    log.seek(0)
                    for line in log:
                        if 'Exception:' in line or 'SqlException (' in line or 'was inferred' in line: print(line.strip()[:512],file=sys.stderr)
                    raise
                finally:
                    server.terminate(); server.wait(timeout=30)
    finally:
        sql(f'ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]')


if __name__ == '__main__':
    main()
