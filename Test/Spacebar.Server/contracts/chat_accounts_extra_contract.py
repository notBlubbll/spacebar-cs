"""Exercise discord-oss 5ca66ac3 chat/accounts routes on a new SpacebarCheck LocalDB instance."""
import argparse
import re
import subprocess
from collections import Counter
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, disposable_host, http, sql, sql_scalar


def check_routes(dll):
    # Strip the port's route parameter names/constraints; method and all literal segments must match.
    expected = '''GET /api/channels/{}/threads/archived/public
GET /api/channels/{}/threads/archived/private
GET /api/channels/{}/users/@me/threads/archived/private
GET /api/channels/{}/threads/active
GET /api/guilds/{}/threads/active
GET /api/channels/{}/thread-members/{}
PUT /api/channels/{}/thread-members/{}
POST /api/channels/{}/pins/ack
GET /api/users/@me/mentions
DELETE /api/users/@me/mentions/{}
GET /api/users/@me/message-requests/supplemental-data
POST /api/channels/{}/blocked-user-warning-dismissal
GET /api/users/@me/avatars
DELETE /api/users/@me/avatars/{}
PUT /api/users/@me/relationships/{}/ignore
DELETE /api/users/@me/relationships/{}/ignore
GET /api/users/@me/dms/{}
GET /api/users/{}/messages
POST /api/users/@me/channels/bulk-leave
PUT /api/channels/recipients/@me/batch-reject'''.splitlines()
    routes = subprocess.check_output(['dotnet', dll, '--list-routes'], text=True).splitlines()
    counts = Counter(re.sub(r'\{[^}]+\}', '{}', route.rstrip('/')) for route in routes)
    for route in expected:
        assert counts[route] == 1, (route, counts[route])
    print(f'PASS: {len(expected)} method/path pairs registered exactly once')


def check_contract(origin, ds):
    count = 0

    def call(method, path, token=None, body=None, status=200):
        nonlocal count
        actual, result = http(origin, method, path, token, body)
        assert actual == status, (method, path, actual, result)
        count += 1
        return result

    def register():
        name = 'Extra' + uuid4().hex[:10]
        token = call('POST', '/auth/register', body={'username': name, 'email': name + '@example.org',
                     'password': 'Check!9' + uuid4().hex, 'date_of_birth': '1990-01-01', 'consent': True})['token']
        return token, call('GET', '/auth/whoami', token)['id']

    a, aid = register()
    b, bid = register()
    c, cid = register()
    avatars = '/users/@me/avatars'
    assert call('GET', avatars, status=400)['code'] == 40001
    assert call('GET', avatars, a) == {'avatars': []}
    sql(ds, f"UPDATE dbo.users SET recent_avatars=(SELECT 'avatar-one' AS id,'abc' AS storage_hash FOR JSON PATH) WHERE id={aid}")
    assert call('GET', avatars, a)['avatars'] == [{'id': 'avatar-one', 'storage_hash': 'abc'}]
    call('DELETE', avatars + '/avatar-one', b, status=204)
    assert len(call('GET', avatars, a)['avatars']) == 1
    call('DELETE', avatars + '/avatar-one', a, status=204)
    assert call('GET', avatars, a)['avatars'] == []

    rel = '/users/@me/relationships'
    call('PUT', f'{rel}/{aid}/ignore', a, status=400)
    call('PUT', f'{rel}/{bid}/ignore', a, status=204)
    [row] = call('GET', rel, a)
    assert (row['type'], row['user_ignored']) == (0, True)
    assert call('GET', rel, b) == []
    call('DELETE', f'{rel}/{bid}/ignore', a, status=204)
    assert call('GET', rel, a) == []
    call('PUT', f'{rel}/{cid}', a, {'type': 2}, 204)
    call('PUT', f'{rel}/{cid}/ignore', a, status=204)
    call('DELETE', f'{rel}/{cid}/ignore', a, status=204)
    [blocked] = call('GET', rel, a)
    assert blocked['type'] == 2 and not blocked['user_ignored']
    # discord-oss src/api/routes/users/@me/channels.ts: group creation refuses a recipient
    # blocked by (or blocking) the creator: "nobody can start a group with someone who blocked
    # them or whom they blocked" -> CANNOT_MESSAGE_USER. 1:1 creation runs checkContactSpam,
    # group creation only runs the blocked-among check.
    refused_group = call('POST', '/users/@me/channels', a, {'recipients': [bid, cid]}, status=403)
    assert refused_group['code'] == 50007, refused_group
    call('DELETE', f'{rel}/{cid}', a, status=204)

    dm_with = '/users/@me/dms/' + bid
    assert call('GET', dm_with, a, status=404)['code'] == 10003
    assert call('GET', f'/users/{bid}/messages', a) == []
    dm = call('POST', '/users/@me/channels', a, {'recipients': [bid]})['id']
    fetched = call('GET', dm_with, a)
    assert fetched['id'] == dm and [u['id'] for u in fetched['recipients']] == [bid]
    assert fetched['flags'] == 0 and fetched['e2ee_enabled_at'] is None
    data = '/users/@me/message-requests/supplemental-data?channel_ids=' + dm
    assert call('GET', data, b) == [{'channel_id': dm, 'message_preview': None}]
    assert call('GET', data, c) == []
    msg = call('POST', f'/channels/{dm}/messages', a, {'content': 'hello'})
    [preview] = call('GET', data + '&channel_ids=1', b)
    assert preview['message_preview']['id'] == msg['id'] and preview['message_preview']['attachments'] == []
    [shared] = call('GET', f'/users/{aid}/messages?limit=1', b)
    assert shared['id'] == msg['id'] and shared['author']['id'] == aid
    # users/#user_id/messages.ts clamps ?limit (Math.min(Math.max(limit ? Number(limit) : 50, 1), maxPreloadCount)).
    clamped = call('GET', f'/users/{aid}/messages?limit=0', b)
    assert len(clamped) == 1 and clamped[0]['id'] == shared['id'], clamped
    group = call('POST', '/users/@me/channels', a, {'recipients': [bid, cid]})['id']
    call('POST', f'/channels/{dm}/blocked-user-warning-dismissal', b, status=404)
    call('POST', f'/channels/{group}/blocked-user-warning-dismissal', b, status=204)
    assert sql_scalar(ds, f'SET NOCOUNT ON; SELECT blocked_user_warning_dismissed FROM dbo.recipients WHERE channel_id={group} AND user_id={bid}') == '1'
    sql(ds, f'UPDATE dbo.recipients SET message_request_timestamp=SYSUTCDATETIME() WHERE channel_id={dm} AND user_id={bid}')
    call('PUT', '/channels/recipients/@me/batch-reject', b, {'channel_ids': [dm, group]}, 204)
    assert sql_scalar(ds, f'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.recipients WHERE channel_id={dm} AND user_id={bid} AND closed=1 AND message_request_timestamp IS NULL') == '1'
    assert dm in [ch['id'] for ch in call('GET', '/users/@me/channels', a)]
    assert [ch['id'] for ch in call('GET', '/users/@me/channels', b)] == [group]
    call('POST', '/users/@me/channels/bulk-leave', b, {'channel_ids': [group, dm]}, 204)
    assert call('GET', '/users/@me/channels', b) == []
    assert call('POST', f'/channels/{group}/blocked-user-warning-dismissal', b, status=404)['code'] == 10003

    gid = call('POST', '/guilds', a, {'name': 'Thread contract'}, 201)['id']
    call('PATCH', f'/guilds/{gid}', a, {'features': ['DISCOVERABLE']})
    call('PUT', f'/guilds/{gid}/members/@me', b)
    channel = call('POST', f'/guilds/{gid}/channels', a, {'name': 'parent', 'type': 0}, 201)['id']
    parent = '/channels/' + channel
    call('POST', parent + '/pins/ack', b, status=204)
    mentions = '/users/@me/mentions'
    messages = [call('POST', parent + '/messages', a, {'content': f'hello <@{bid}> {i}'})['id'] for i in range(2)]
    inbox = call('GET', mentions + '?limit=1', b)
    assert [m['id'] for m in inbox] == messages[-1:]
    assert [m['id'] for m in call('GET', mentions + '?before=' + messages[1], b)] == messages[:1]
    for _ in range(2):
        call('DELETE', mentions + '/' + messages[1], b, status=204)
    assert [m['id'] for m in call('GET', mentions + '?limit=1&guild_id=' + gid, b)] == messages[:1]
    call('DELETE', mentions + '/1', b, status=404)

    def thread(kind, name):
        # Fixture creation currently returns 200 in the native host, 201 at the upstream pin.
        return call('POST', parent + '/threads', a, {'type': kind, 'name': name})['id']

    public = [thread(11, f'public-{i}') for i in range(3)]
    private = [thread(12, f'private-{i}') for i in range(2)]
    member = f'/channels/{private[1]}/thread-members/'
    call('PUT', member + bid, a, status=204)
    assert call('GET', member + bid, a)['flags'] == 0
    assert call('GET', member + '@me?with_member=true', b)['member']['user']['id'] == bid
    for path in (parent + '/threads/active', f'/guilds/{gid}/threads/active'):
        assert {t['id'] for t in call('GET', path, b)['threads']} == set(public + private[1:])
    for i, tid in enumerate(public + private):
        sql(ds, f"UPDATE dbo.channels SET thread_metadata=JSON_MODIFY(JSON_MODIFY(thread_metadata,'$.archived',CAST(1 AS bit)),'$.archive_timestamp','2026-01-0{i+1}T00:00:00Z') WHERE id={tid}")
    page = call('GET', parent + '/threads/archived/public?limit=1', b)
    assert [t['id'] for t in page['threads']] == public[:0:-1] and page['has_more']
    next_page = call('GET', parent + '/threads/archived/public?before=2026-01-02T00:00:00Z', b)
    assert [t['id'] for t in next_page['threads']] == public[:1] and not next_page['has_more']
    assert call('GET', parent + '/threads/active', b)['threads'] == []
    call('GET', parent + '/threads/archived/private', b, status=403)
    assert [t['id'] for t in call('GET', parent + '/threads/archived/private', a)['threads']] == private[::-1]
    joined = parent + '/users/@me/threads/archived/private'
    assert [t['id'] for t in call('GET', joined, b)['threads']] == private[1:]
    assert call('GET', joined + '?before=' + private[1], b)['threads'] == []
    self_member = f'/channels/{public[0]}/thread-members/{bid}'
    call('PUT', self_member, b, status=204)
    assert call('GET', self_member, b)['flags'] == 1
    print(f'PASS: {count} HTTP checks with payload, isolation, pagination and persistence assertions')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dll', type=Path, default=PROJECT / 'bin/Debug/net11.0/Spacebar.Server.dll')
    dll = parser.parse_args().dll.absolute()
    check_routes(dll)
    with disposable_host(dll) as (origin, datasource):
        check_contract(origin, datasource)
