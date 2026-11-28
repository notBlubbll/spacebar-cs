"""Proves concurrent (not staggered) gateway IDENTIFY/READY hydration no longer deadlocks (SQL error 1205).

Bug report: Media's audio test had to identify sequentially because simultaneous IDENTIFY for 2+
clients produced a real SQL Server 1205 deadlock. Root cause (confirmed live via sys.dm_exec_requests /
sys.dm_os_waiting_tasks, see Gateway/Parity.md): GatewayState.Ready() fetched the caller's own member row
through the generic paginated Members() helper, whose IN(OPENJSON(...)) + ORDER BY + OFFSET/FETCH shape
does not reliably seek, so its OUTER APPLY touched every guild member's dbo.sessions row - not just the
caller's - while an explicit transaction held that same caller's own session row X-locked (from
UpdatePresence) for the whole hydration. N guild members IDENTIFYing at once formed an N-way wait cycle.

Fix: GatewayState.SelfMember is a plain WHERE m.guild_id=@g AND m.id=@u point lookup that can only ever
touch the caller's own rows, and UpdatePresence no longer shares an explicit transaction with the
read-only hydration (it commits immediately, before Ready() runs), matching how every other gateway
opcode already works. GatewayEndpoints.HydrateReady still bounds-retries SQL error 1205 as defense in
depth, from before any dispatch and after the one in-memory subscription already exists, so a retry can
neither lose nor duplicate a queued/dispatched event.

This test launches N real client threads that each open an independent WebSocket, then blocks all of
them on a threading.Barrier immediately before sending IDENTIFY, so the server receives N IDENTIFYs for
distinct users genuinely at the same instant (not staggered), racing over the same guild's rows. An
(N+1)th thread races an HTTP guild rename at the same instant, proving no lost/duplicate dispatch.

Run after building: python Gateway/tests/concurrent_identify.py bin/Debug/net11.0/Spacebar.Server.dll
"""
import json
import subprocess
import sys
import threading
import time
import urllib.request
from pathlib import Path

from websockets.sync.client import connect

from gateway_smoke import instance

CONCURRENT_CLIENTS = 8
ROUNDS = 3


def api(origin, path, token=None, body=None, method=None):
    headers = {'Content-Type': 'application/json'}
    if token: headers['Authorization'] = token
    req = urllib.request.Request(origin + '/api/' + path, method=method or ('POST' if body is not None else 'GET'),
                                  headers=headers, data=json.dumps(body).encode() if body is not None else None)
    with urllib.request.urlopen(req, timeout=15) as res:
        return json.loads(res.read() or 'null')


def register(origin, name):
    body = {'username': name, 'password': 'Test-only-password-915', 'email': name + '@example.invalid',
            'consent': True, 'date_of_birth': '1990-01-01'}
    token = api(origin, 'auth/register', body=body)['token']
    return token, api(origin, 'users/@me', token)['id']


def add_members_directly(sql_instance, db, guild, owner, members):
    # Mirrors GuildMembers.AddMember's own SQL so every extra member is a real row with the
    # default role, not a shortcut that would sidestep the exact queries IDENTIFY/READY run.
    # Idempotent: the server's own CreateGuild makes the first guild on a fresh instance the
    # configured auto-join target when none exists yet (Guilds/GuildEndpoints.cs), so registering
    # these users after our test guild already made every one of them a real member via the same
    # AddMember path - this is then a no-op, not a workaround for anything of our own.
    statements = [f'''
        IF NOT EXISTS (SELECT 1 FROM dbo.members WHERE id={int(uid)} AND guild_id={int(guild)})
        BEGIN
            INSERT dbo.members(id,guild_id,nick,joined_at,pending,deaf,mute,bio,settings,flags)
              SELECT {int(uid)},guild_id,NULL,SYSUTCDATETIME(),0,0,0,'',settings,0 FROM dbo.members WHERE id={int(owner)} AND guild_id={int(guild)};
            INSERT dbo.member_roles([index],role_id) SELECT [index],guild_id FROM dbo.members WHERE id={int(uid)} AND guild_id={int(guild)};
            UPDATE dbo.guilds SET member_count=member_count+1 WHERE id={int(guild)};
        END
    ''' for uid in members]
    subprocess.run(['sqlcmd', '-S', sql_instance, '-d', db, '-E', '-C', '-I', '-b', '-l', '90'],
                    input='\n'.join(statements) + '\nGO\n', text=True, check=True)


def send(ws, op, d): ws.send(json.dumps({'op': op, 'd': d}))


def identify_concurrently(origin, wsurl, tokens, barrier, patch_at, results, errors, index):
    try:
        with connect(wsurl + '/gateway', close_timeout=2, open_timeout=10) as ws:
            assert json.loads(ws.recv(timeout=10))['op'] == 10
            barrier.wait(timeout=30)  # every thread blocks here until all N+1 are ready to fire at once
            send(ws, 2, {'token': tokens[index], 'presence': {'status': 'online', 'activities': []}})
            ready = json.loads(ws.recv(timeout=25))
            assert ready['t'] == 'READY', ready
            assert json.loads(ws.recv(timeout=25))['t'] == 'READY_SUPPLEMENTAL'
            renames = 0
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                try:
                    event = json.loads(ws.recv(timeout=max(.1, deadline - time.monotonic())))
                except TimeoutError:
                    break
                if event.get('t') == 'GUILD_UPDATE' and event['d'].get('name') == patch_at:
                    renames += 1
            results[index] = (ready['d']['user']['id'], ready['d']['session_id'],
                               len(ready['d']['guilds'][0]['channels']) if ready['d']['guilds'] else 0, renames)
    except Exception as e:
        errors[index] = e


def race_rename(origin, owner_token, guild, new_name, barrier):
    barrier.wait(timeout=30)
    api(origin, 'guilds/' + guild, owner_token, {'name': new_name}, 'PATCH')


def run_round(origin, wsurl, tokens, owner_token, guild, round_no):
    new_name = f'concurrent-round-{round_no}'
    n = len(tokens)
    barrier = threading.Barrier(n + 1)
    results, errors = [None] * n, [None] * n
    threads = [threading.Thread(target=identify_concurrently, args=(origin, wsurl, tokens, barrier, new_name, results, errors, i))
               for i in range(n)]
    threads.append(threading.Thread(target=race_rename, args=(origin, owner_token, guild, new_name, barrier)))
    started_at = time.monotonic()
    for t in threads: t.start()
    for t in threads: t.join(timeout=40)
    elapsed = time.monotonic() - started_at
    alive = [t for t in threads if t.is_alive()]
    assert not alive, f'round {round_no}: {len(alive)} client(s) still blocked after {elapsed:.1f}s (deadlock/hang)'
    assert not any(errors), f'round {round_no} client errors: {errors}'
    assert all(results), f'round {round_no}: missing results {results}'
    ids = [r[0] for r in results]
    assert len(set(ids)) == n, f'round {round_no}: duplicate/missing user identities {ids}'
    sessions = [r[1] for r in results]
    assert len(set(sessions)) == n, f'round {round_no}: session_id collision {sessions}'
    assert all(r[2] > 0 for r in results), f'round {round_no}: a concurrent joiner saw no guild channels {results}'
    renames = [r[3] for r in results]
    assert all(r == 1 for r in renames), f'round {round_no}: GUILD_UPDATE delivered {renames} times per client (want exactly 1 each)'
    print(f'PASS round {round_no}: {n} genuinely simultaneous IDENTIFYs + 1 racing HTTP rename in {elapsed:.2f}s, '
          f'no 1205 deadlock, no lost/duplicate dispatch')


def main():
    dll = Path(sys.argv[1]).resolve()
    with instance(dll, details=(info := {})) as origin:
        wsurl = origin.replace('http:', 'ws:')
        owner_token, owner_id = register(origin, 'race-owner')
        guild = api(origin, 'guilds', owner_token,
                    {'name': 'race-guild', 'channels': [{'type': 0, 'name': 'general'}, {'type': 0, 'name': 'second'}]})
        gid = guild['id']
        others = [register(origin, f'race-member-{i}') for i in range(CONCURRENT_CLIENTS - 1)]
        tokens = [owner_token] + [t for t, _ in others]
        add_members_directly(info['sql_instance'], info['db'], gid, owner_id, [uid for _, uid in others])
        for round_no in range(1, ROUNDS + 1):
            run_round(origin, wsurl, tokens, owner_token, gid, round_no)
    print(f'PASS {ROUNDS} rounds x {CONCURRENT_CLIENTS} genuinely concurrent clients: no SQL 1205 deadlock under IDENTIFY/READY hydration')


if __name__ == '__main__':
    main()
