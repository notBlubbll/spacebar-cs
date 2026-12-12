"""Guild preview count contract (discord/discord-api-spec GuildPreviewResponse).

GET /guilds/{guild_id}/preview must report live counts, not the stored
guilds.member_count / guilds.presence_count counters:

  approximate_member_count   = rows in dbo.members for the guild
  approximate_presence_count = distinct members with a visible session whose
                               status is online/idle/dnd/testing (admin sessions and
                               invisible/offline sessions do not count)

The contract deliberately corrupts the stored counters first, so a pass proves the
response is recomputed from live rows (discord-oss Guild.countOnlineMembers).

Runs against a disposable SpacebarCheck<random> LocalDB host; never a real database.

    python Test/Spacebar.Server/contracts/spec_edge_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw else None)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Prev" + label + uuid4().hex[:8]
        token = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "Check!" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
        })["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, _ = register("Outsider")

    guild = call("POST", "/guilds", owner, {"name": "Preview-" + uuid4().hex[:8]}, expected=201)["id"]
    channel = call("POST", f"/guilds/{guild}/channels", owner, {"name": "general", "type": 0}, expected=201)["id"]
    invite = call("POST", f"/channels/{channel}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)["code"]
    call("POST", f"/invites/{invite}", member)

    # Stored counters are lies on purpose: only a live recompute can produce the right numbers.
    sql(datasource, f"UPDATE dbo.guilds SET member_count=999, presence_count=999 WHERE id={guild};")
    # owner: online; member: offline; member also has an ONLINE admin session, which must not count.
    # Keep the owner's real session (the contract's token depends on it) and just make it online.
    sql(datasource, f"""
        UPDATE dbo.sessions SET status=N'online' WHERE user_id={owner_id};
        UPDATE dbo.sessions SET status=N'offline' WHERE user_id={member_id};
        INSERT dbo.sessions(user_id,session_id,activities,client_info,status,client_status,is_admin_session)
            VALUES ({member_id},N'prev-member',N'[]',N'{{}}',N'offline',N'{{}}',0),
                   ({member_id},N'prev-member-admin',N'[]',N'{{}}',N'online',N'{{}}',1);""")

    preview = call("GET", f"/guilds/{guild}/preview", owner)
    assert preview["approximate_member_count"] == 2, preview
    assert preview["approximate_presence_count"] == 1, preview
    checks += 2
    assert preview["id"] == guild and preview["name"].startswith("Preview-"), preview
    checks += 1

    # A second visible member session flips the presence count without touching the stored counter.
    sql(datasource, f"UPDATE dbo.sessions SET status=N'idle' WHERE session_id=N'prev-member';")
    assert call("GET", f"/guilds/{guild}/preview", owner)["approximate_presence_count"] == 2
    checks += 1
    # 'invisible' is a hidden presence and does not count.
    sql(datasource, f"UPDATE dbo.sessions SET status=N'invisible' WHERE session_id=N'prev-member';")
    assert call("GET", f"/guilds/{guild}/preview", owner)["approximate_presence_count"] == 1
    checks += 1

    # Non-members: UNKNOWN_GUILD unless the guild is DISCOVERABLE.
    call("GET", f"/guilds/{guild}/preview", outsider, expected=404)
    sql(datasource, f"UPDATE dbo.guilds SET features=N'[' + NCHAR(34) + N'DISCOVERABLE' + NCHAR(34) + N']' WHERE id={guild};")
    discoverable = call("GET", f"/guilds/{guild}/preview", outsider)
    assert discoverable["approximate_member_count"] == 2, discoverable
    checks += 1

    print(f"PASS: {checks} guild preview checks (live member/presence counts, discoverable visibility)")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    with disposable_host(args.dll.resolve(strict=True), prefix="spacebar-preview-") as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    main()
