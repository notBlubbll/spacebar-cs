"""Compare the pinned TS handlers to the native HTTP + SQL + Gateway paths in an isolated LocalDB.

python verify.py <published Spacebar.Server.dll> <built spacebarchat/server@fb69198a directory>
The reference requires Node only while running this comparison. See Gateway/tests/gateway_smoke.py for prerequisites.
"""
import base64
import concurrent.futures
import gzip
import json
from pathlib import Path
import subprocess
import sys
import urllib.request
from urllib.error import HTTPError

from websockets.sync.client import connect

here = Path(__file__).resolve().parent
sys.path.insert(0, str(here.parents[1] / 'Gateway' / 'tests'))
from gateway_smoke import instance


def compare(expected, actual, path='response'):
    if isinstance(expected, dict) and isinstance(actual, dict):
        assert expected.keys() == actual.keys(), (path, expected.keys() ^ actual.keys())
        for key, value in expected.items():
            compare(value, actual[key], f'{path}.{key}')
    elif isinstance(expected, list) and isinstance(actual, list):
        assert len(expected) == len(actual), path
        for i, value in enumerate(expected):
            compare(value, actual[i], f'{path}[{i}]')
    else:
        assert expected == actual, (path, str(expected)[:180], str(actual)[:180])


def verify(origin, cases, details):
    def api(method, path, token=None, body=None, status=200, headers=None):
        h = {'Content-Type': 'application/json', **(headers or {})}
        if token:
            h['Authorization'] = token
        data = body if isinstance(body, bytes) or body is None else json.dumps(body).encode()
        req = urllib.request.Request(origin + '/api/' + path, data=data, headers=h, method=method.upper())
        try:
            reply = urllib.request.urlopen(req, timeout=25)
        except HTTPError as e:
            reply = e
        with reply:
            raw = reply.read()
            assert reply.status == status, (method, path, reply.status, raw[:400])
            return json.loads(raw) if raw else None

    def register(name):
        return api('POST', 'auth/register', body={'username': name, 'email': name + '@example.invalid',
                   'consent': True, 'date_of_birth': '1990-01-01'})['token']

    def wait_for(ws, event):
        while True:
            item = json.loads(ws.recv(timeout=8))
            if item.get('t') == event:
                return item['d']

    def identify(ws, token):
        assert json.loads(ws.recv(timeout=8))['op'] == 10
        ws.send(json.dumps({'op': 2, 'd': {'token': token, 'capabilities': 0}}))
        ready = wait_for(ws, 'READY')
        wait_for(ws, 'READY_SUPPLEMENTAL')
        return ready

    def sql(query):
        subprocess.run(['sqlcmd', '-b', '-S', details['sql_instance'], '-d', details['db'], '-E', '-C'],
                       input=query + '\nGO\n', text=True, check=True)

    prefix = 'users/@me/settings-proto/'
    owner, stranger = register('settings-owner'), register('settings-stranger')
    uid = int(api('GET', 'users/@me', owner)['id'])
    assert uid > 2**53
    url = origin.replace('http:', 'ws:') + '/gateway?v=9&encoding=json'
    with connect(url) as ws, connect(url) as other:
        assert 'user_settings_proto' not in identify(ws, owner)
        assert 'user_settings_proto' not in identify(other, stranger)
        for i, case in enumerate(cases):
            path = f'v{6 + i % 5}/{prefix}{case["type"]}' + ('/json' if case['json'] else '')
            if case['atomic']:
                path += '?atomic=true'
            result = api(case['method'], path, owner, case['body'] if case['method'] == 'patch' else None)
            compare(case['result'], result, f'case[{i}] {path}')
            if case['event']:
                compare(case['event'], wait_for(ws, 'USER_SETTINGS_PROTO_UPDATE'), f'event[{i}]')
        # The sentinel must be the first proto update on this user's socket.
        assert api('GET', prefix + '1/json', stranger)['settings'] == {'versions': {}}
        sentinel = api('PATCH', prefix + '1/json', stranger, {'settings': {'status': {'status': 'idle'}}})
        compare(sentinel['settings'], wait_for(other, 'USER_SETTINGS_PROTO_UPDATE')['json_settings']['proto'])

    with connect(url) as ws:
        ready = identify(ws, owner)
        compare(api('GET', prefix + '1', owner)['settings'], ready['user_settings_proto'])
        compare(api('GET', prefix + '1/json', owner)['settings'], ready['user_settings_proto_json'])

    for kind in ('1', '2'):
        for suffix in ('', '/json'):
            path = prefix + kind + suffix
            for method in ('GET', 'PATCH'):
                error = api(method, path, 'invalid-token', b'{' if method == 'PATCH' else None, 400)
                assert error['code'] == 40001
    api('GET', f'users/{uid}/settings-proto/1', stranger, status=404)
    assert api('GET', prefix + '3', owner)['settings'] == ''
    assert api('PATCH', prefix + '3', owner, {'settings': ''}) == {'settings': '', 'out_of_date': False}
    before = api('GET', prefix + '1', owner)
    for bad in ({'futureSetting': True}, {'privacy': {'restrictedGuildIds': ['18446744073709551616']}},
                {'voiceAndVideo': {'blur': {}, 'presetOption': 0}}, {'localization': {'locale': 123}}):
        api('PATCH', prefix + '1/json', owner, {'settings': bad}, 400)
    for bad in ('@!', base64.b64encode(b'\x0a\x04\x01').decode()):
        api('PATCH', prefix + '1', owner, {'settings': bad}, 400)
    api('PATCH', prefix + '1/json', owner, gzip.compress(b' ' * (10 * 1024 * 1024 + 1)), 413,
        {'Content-Encoding': 'gzip'})
    assert api('GET', prefix + '1', owner) == before
    # Existing raw TS frecency DB representation, independent columns and locked partial updates.
    legacy = {'versions': {'clientVersion': 0, 'serverVersion': 0, 'dataVersion': 92}, 'favoriteGifs': {
        'gifs': {'a': {'format': 2, 'src': '', 'width': 0, 'height': 0, 'order': 0}}, 'hideTooltip': False}}
    sql(f"UPDATE dbo.user_settings_protos SET frecency_settings=N'{json.dumps(legacy)}' WHERE user_id={uid}")
    imported = api('GET', prefix + '2/json', owner)['settings']
    compare({'versions': {'dataVersion': 92}, 'favoriteGifs': {'gifs': {'a': {'format': 'GIF_TYPE_VIDEO'}}}}, imported)
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        def update(i):
            return api('PATCH', prefix + '2/json?atomic=true', owner, {'settings': {'emojiFrecency': {'emojis': {str(i): {'score': i + 1}}}}})
        replies = list(pool.map(update, range(8)))
    merged = api('GET', prefix + '2/json', owner)['settings']
    assert sorted(r['settings']['versions']['dataVersion'] for r in replies) == list(range(93, 101))
    assert len(merged['emojiFrecency']['emojis']) == 8 and merged['versions']['dataVersion'] == 100
    assert api('GET', prefix + '1', owner) == before
    sql(f"UPDATE dbo.user_settings_protos SET frecency_settings=N'{{}}' WHERE user_id={uid}")
    raw = api('PATCH', prefix + '2/json', owner, {'required_data_version': -1,
              'settings': {'favoriteStickers': {'stickerIds': [2**64 - 1]}}})
    compare({'settings': {'versions': {'dataVersion': 1}, 'favoriteStickers': {'stickerIds': [str(2**64 - 1)]}}, 'out_of_date': False}, raw)
    print(f'PASS {len(cases)} pinned handler responses and {sum(bool(c["event"]) for c in cases)} wire + JSON events; '
          'READY, both users, v6-v10, malformed inputs, gzip limit, TS-format SQL row, 8 concurrent PATCHes.')


if __name__ == '__main__':
    dll, pinned = map(Path, sys.argv[1:])
    cases = json.loads(subprocess.check_output(['node', str(here / 'reference.cjs'), str(pinned.resolve())]))
    details = {}
    with instance(dll.resolve(), details=details) as origin:
        verify(origin, cases, details)
