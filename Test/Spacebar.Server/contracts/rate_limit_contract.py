"""Rate-limit bucket contract.

Observes the login, register, message-send (channel) and guild-create (admin-action) buckets.
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host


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
        parsed = json.loads(raw) if raw else None
        return response.status, parsed


def run_contract(origin, datasource):
    checks = 0

    # Login bucket: 5 per 60s.
    for _ in range(5):
        status, _ = http(origin, "POST", "/auth/login", body={"login": "nobody", "password": "wrong"})
        assert status in (400, 401, 403, 404), status
    status, body = http(origin, "POST", "/auth/login", body={"login": "nobody", "password": "wrong"})
    assert status == 429, (status, body)
    assert body.get("retry_after") is not None
    assert body.get("global") is False
    checks += 1

    # Register bucket: 2 per 12h (success-charged). Capture tokens for later buckets.
    tokens = []
    for i in range(2):
        name = "RateUser" + str(i) + uuid4().hex[:6]
        status, body = http(origin, "POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
        })
        assert status in (200, 201), (status, body)
        tokens.append(body["token"])
    name = "RateUserX" + uuid4().hex[:6]
    status, body = http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org",
        "password": "SeCuRe99!" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
    })
    assert status == 429, (status, body)
    checks += 1

    token = tokens[0]

    # Message-send bucket: create guild+channel, send 11 messages.
    status, guild = http(origin, "POST", "/guilds", token, {"name": "RateGuild" + uuid4().hex[:6]})
    assert status in (200, 201), (status, guild)
    channel_status, channel = http(origin, "POST", "/guilds/" + guild["id"] + "/channels", token, {"name": "rate", "type": 0})
    assert channel_status in (200, 201), (channel_status, channel)
    cid = channel["id"]
    for _ in range(10):
        s, _ = http(origin, "POST", "/channels/" + cid + "/messages", token, {"content": "hi", "tts": False})
        assert s in (200, 201), s
    s, b = http(origin, "POST", "/channels/" + cid + "/messages", token, {"content": "hi", "tts": False})
    assert s == 429, (s, b)
    checks += 1

    # Admin-action (guild-create) bucket: 10 per hour. Already created 1 guild above.
    for _ in range(9):
        s, _ = http(origin, "POST", "/guilds", token, {"name": "G" + uuid4().hex[:6]})
        assert s in (200, 201), s
    s, b = http(origin, "POST", "/guilds", token, {"name": "G" + uuid4().hex[:6]})
    assert s == 429, (s, b)
    checks += 1

    print("rate_limit_contract: OK", checks, "checks")


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
