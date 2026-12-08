"""Exercise the native community HTTP handlers on a fresh SQL Server LocalDB database.

Usage (Windows, Python 3): python verify_community.py PATH_TO_BUILT_SERVER_DLL
Requires dotnet, openssl, sqlcmd, MSSQLLocalDB, and Python websockets. Never uses a configured application database.
"""
import base64
import concurrent.futures
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import sys
import tempfile
import threading
import urllib.error
import urllib.request
import uuid


def exercise(base, sql, storage):
    def call(method, path, token=None, body=None, expected=200, content_type='application/json', headers=None):
        payload = body if isinstance(body, bytes) or body is None else json.dumps(body).encode()
        h = {'Content-Type': content_type, **(headers or {})}
        if token:
            h['Authorization'] = token
        request = urllib.request.Request(base + '/api/v9' + path, data=payload, method=method, headers=h)
        try:
            response = urllib.request.urlopen(request, timeout=30)
        except urllib.error.HTTPError as e:
            response = e
        with response:
            data = response.read()
            status = response.status
        if expected is None:
            return status
        assert status == expected, (method, path, status, expected, data[:1000])
        return json.loads(data) if data else None

    def register(name):
        return call('POST', '/auth/register', body={'username': name, 'email': name + '@test.invalid',
                    'date_of_birth': '1995-01-01', 'consent': True})['token']

    assert call('GET', '/discovery/categories', expected=400)['code'] == 40001
    owner, first, second = [register(name) for name in ('communityOwner', 'communityFirst', 'communitySecond')]
    g = call('POST', '/guilds', owner, {'name': 'Community test', 'channels': [
        {'id': 'c', 'type': 0, 'name': 'welcome'}], 'system_channel_id': 'c'}, 201)
    guild, channel = g['id'], g['channels'][0]['id']
    root = '/guilds/' + guild
    ci = '/channels/' + channel + '/invites'
    inv = call('POST', ci, owner, {'max_uses': 1}, 201)
    path = '/invites/' + inv['code']
    assert call('GET', path)['guild']['id'] == guild
    with concurrent.futures.ThreadPoolExecutor() as pool:
        outcomes = list(pool.map(lambda token: call('POST', path, token, {}, expected=None), [first, second]))
    assert sorted(outcomes) == [200, 404], outcomes
    member = [first, second][outcomes.index(200)]
    outsider = [first, second][outcomes.index(404)]
    user = call('GET', '/auth/whoami', member)['id']
    assert sql('SELECT COUNT(*) FROM dbo.members WHERE guild_id=' + guild) == '2'
    assert sql(f'SELECT COUNT(*) FROM dbo.messages WHERE guild_id={guild} AND author_id={user} AND type=7') == '1'
    call('GET', root + '/invites', owner)
    call('GET', path, expected=404)
    call('GET', root + '/bans', outsider, expected=403)
    call('GET', root + '/audit-logs', member, expected=403)
    rule_input = {'name':'block','enabled':True,'event_type':1,'trigger_type':1,
                  'trigger_metadata':{'keyword_filter':['blocked'],'allow_list':[],'regex_patterns':[]},
                  'actions':[{'type':1,'metadata':{}}]}
    call('POST', root + '/auto-moderation/rules', member, rule_input, 403)
    print('PASS public invite, single-use race, transactional membership/welcome, permissions')

    sql(f'''UPDATE dbo.guilds SET features=N'["DISCOVERABLE","VANITY_URL"]' WHERE id={guild};
            INSERT dbo.categories(name,localizations,is_primary) VALUES (N'Games',N'{{"fr":"Jeux"}}',1)''')
    assert call('GET', '/discovery/categories?locale=fr&primary_only=true', owner)[0]['name'] == 'Jeux'
    assert guild in [g['id'] for g in call('GET', '/discoverable-guilds', outsider)['guilds']]
    assert guild not in [g['id'] for g in call('GET', '/discoverable-guilds', member)['guilds']]
    assert call('PATCH', root + '/vanity-url', owner, {'code': 'comm-unity'})['code'] == 'community'
    assert call('GET', '/invites/community')['inviter'] is None
    print('PASS localized categories, discovery membership filtering, vanity lookup')

    rulepath = root + '/auto-moderation/rules'
    rule = call('POST', rulepath, owner, rule_input)
    rulepath += '/' + rule['id']
    call('PATCH', rulepath, owner, {**rule_input,'exempt_channels':[channel], 'name':'revised'})
    assert call('GET', rulepath, owner)['exempt_channels'] == [channel]
    call('PATCH', rulepath, owner, {**rule_input,'exempt_channels':['1']}, 400)
    call('DELETE', rulepath, owner, expected=204)
    print('PASS auto-moderation create/update/delete, scope validation')

    png = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jKZkAAAAASUVORK5CYII=')
    png64 = 'data:image/png;base64,' + base64.b64encode(png).decode()
    emojis = root + '/emojis'
    call('POST', emojis, member, {'name':'no','image':png64}, 403)
    e = call('POST', emojis, owner, {'name':'my-icon','image':png64}, 201)
    assert e['name'] == 'myicon' and (storage/'emojis'/e['id']).read_bytes() == png
    assert call('GET', '/emojis/'+e['id']+'/source', member)['guild']['id'] == guild
    assert call('PATCH', emojis+'/'+e['id'], owner, {'roles':[guild]})['roles'] == [guild]
    call('DELETE', emojis+'/'+e['id'], owner, expected=204)
    assert not (storage/'emojis'/e['id']).exists()
    boundary = uuid.uuid4().hex
    head = '--' + boundary + '\r\nContent-Disposition: form-data; name='
    form = ((head+'"name"\r\n\r\nstamp\r\n'+head+'"tags"\r\n\r\nsmile\r\n'+head+'"file"; filename="st.png"\r\nContent-Type: image/png\r\n\r\n').encode()
            + png + ('\r\n--'+boundary+'--\r\n').encode())
    stickers = root + '/stickers'
    s = call('POST', stickers, owner, form, content_type='multipart/form-data; boundary='+boundary)
    assert s['format_type'] == 1 and (storage/'stickers'/s['id']).read_bytes() == png
    assert call('GET', '/stickers/'+s['id']+'/guild', owner)['id'] == guild
    call('PATCH', stickers+'/'+s['id'], owner, {'name':'changed','tags':'smile'})
    call('DELETE', stickers+'/'+s['id'], owner, expected=204)
    assert call('GET','/stickers/'+s['id'],owner) is None
    print('PASS emoji/sticker metadata, decoded media bytes, source, role update and removal')

    banpath = root + '/bans/' + user
    call('PUT', banpath, owner, {'reason':'community test'}, 204)
    call('PUT', banpath, owner, {}, 204)
    assert call('GET', banpath, owner)['reason'] == 'community test'
    assert sql(f'SELECT COUNT(*) FROM dbo.members WHERE guild_id={guild} AND id={user}') == '0'
    call('POST', '/invites/community', member, {}, 403)
    page = call('GET', root + '/audit-logs?action_type=22&target_id='+user, owner)
    assert len(page['audit_log_entries']) == 1 and page['audit_log_entries'][0]['target_id'] == user
    call('DELETE', banpath, owner, expected=204)
    call('POST', '/invites/community', member, {})
    assert call('GET', root+'/prune?days=7', owner)['pruned'] == 1
    assert call('POST', root+'/prune', owner, {'days':7})['purged'] == 1
    print('PASS bans, idempotency, audit target lookup, ban enforcement, unban and prune')
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    from ThreadsVerify import verify_threads
    verify_threads(call, sql, base, owner, member, outsider, guild, channel, storage)


def main():
    dll = Path(sys.argv[1]).resolve(strict=True)
    instance = r'(localdb)\MSSQLLocalDB'
    database = 'CommunityCheck_' + uuid.uuid4().hex
    project = Path(__file__).resolve().parents[2]

    def query(db, text):
        with tempfile.TemporaryDirectory(prefix='community-sql-') as directory:
            script = Path(directory)/'batch.sql'
            script.write_text('SET NOCOUNT ON; '+text+';\nGO\n',encoding='utf-8')
            cmd = ['sqlcmd','-S',instance,'-d',db,'-E','-C','-b','-W','-l','90','-h','-1','-i',str(script)]
            return subprocess.check_output(cmd, encoding='utf-8', errors='replace').strip()

    subprocess.run(['sqllocaldb','start','MSSQLLocalDB'],check=True)
    query('master', 'CREATE DATABASE ['+database+']')
    try:
        with tempfile.TemporaryDirectory(prefix='community-check-') as work:
            storage = Path(work)/'files'
            env = {**os.environ, 'ConnectionStrings__Spacebar':f'Server={instance};Database={database};Integrated Security=true;TrustServerCertificate=true',
                   'STORAGE_LOCATION':str(storage),'ASPNETCORE_URLS':'http://127.0.0.1:0', 'ASPNETCORE_CONTENTROOT':str(project),
                   'Spacebar__Auth__PrivateKeyPath':str(Path(work)/'signing.pem')}
            subprocess.run(['openssl','ecparam','-name','secp521r1','-genkey','-noout','-out',env['Spacebar__Auth__PrivateKeyPath']],check=True)
            proc = subprocess.Popen(['dotnet',str(dll)],cwd=work,env=env,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True,encoding='utf-8',errors='replace')
            ready = queue.Queue()
            log = []
            def listen():
                for line in proc.stdout:
                    log.append(line)
                    if m := re.search(r'Now listening on: (http://127\.0\.0\.1:\d+)',line): ready.put(m[1])
                ready.put(None)
            threading.Thread(target=listen,daemon=True).start()
            try:
                base = ready.get(timeout=90)
                if not base: raise RuntimeError('Server stopped before binding')
                exercise(base, lambda text: query(database,text),storage)
            except Exception:
                print(''.join(log[-60:]), file=sys.stderr)
                raise
            finally:
                proc.terminate()
                proc.wait(timeout=30)
    finally:
        query('master',f'ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]')


if __name__ == '__main__':
    main()
