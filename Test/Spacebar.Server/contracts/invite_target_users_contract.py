"""Invite target-users contract (discord/discord-api-spec 6542300).

Exercises the official invite target-users surface end-to-end against a disposable
ZircordCheck LocalDB host:

  GET    /invites/{code}/target-users
  PUT    /invites/{code}/target-users
  POST   /invites/{code}/target-users/bulk-add
  POST   /invites/{code}/target-users/bulk-delete
  GET    /invites/{code}/target-users/job-status
  PUT    /invites/{code}/target-users/{user_id}
  DELETE /invites/{code}/target-users/{user_id}

Covers single CRUD (idempotent add/remove), bulk add/delete with the 1..1000 limit,
CSV replacement plus job-status transitions (UNSPECIFIED -> COMPLETED / FAILED),
the documented CSV error body, and the inviter / MANAGE_GUILD / VIEW_AUDIT_LOG gate.

Never points at a real database: disposable_host creates and tears down its own
ZircordCheck<random> instance and starts the already-built server DLL.

Usage (from the snapshot root, after a normal build):
  python Test/Spacebar.Server/contracts/invite_target_users_contract.py
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host


def http(origin, method, path, token=None, body=None, data=None, headers=None):
    payload = data if data is not None else (None if body is None else json.dumps(body).encode())
    request = Request(origin + "/api/v9" + path, data=payload, method=method,
                      headers={**({"Content-Type": "application/json"} if data is None and body is not None else {}),
                               **(headers or {}), **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, parsed, raw


def multipart(field, filename, content, content_type="text/csv"):
    boundary = "----targetusers" + uuid4().hex
    body = (f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{field}"; filename="{filename}"\r\n'
            f"Content-Type: {content_type}\r\n\r\n").encode() + content + f"\r\n--{boundary}--\r\n".encode()
    return body, {"Content-Type": f"multipart/form-data; boundary={boundary}"}


def run_contract(origin):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, data=None, headers=None):
        nonlocal checks
        status, result, raw = http(origin, method, path, token, body, data, headers)
        assert status == expected, (method, path, status, result if result is not None else raw[:400])
        checks += 1
        return result, raw

    def register(label):
        name = "TU" + label + uuid4().hex[:8]
        result, _ = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        who, _ = call("GET", "/auth/whoami", token)
        return token, who["id"]

    owner, owner_id = register("Owner")
    target_a, target_a_id = register("A")
    target_b, target_b_id = register("B")
    outsider, outsider_id = register("Outsider")
    assert owner_id and outsider_id

    guild, _ = call("POST", "/guilds", owner, {"name": "TargetGuild-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    channel, _ = call("POST", f"/guilds/{gid}/channels", owner, {"name": "general", "type": 0}, expected=201)
    invite, _ = call("POST", f"/channels/{channel['id']}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    code = invite["code"]
    root = f"/invites/{code}/target-users"

    def csv_lines():
        _, raw = call("GET", root, owner)
        return raw.decode().splitlines()

    try:
        # ---- unknown invite + initial state ----
        call("GET", "/invites/no-such-target-invite/target-users", owner, expected=404)
        job, _ = call("GET", root + "/job-status", owner)
        assert job == {"status": 0, "total_users": 0, "processed_users": 0,
                       "created_at": None, "completed_at": None, "error_message": None}, job
        assert csv_lines() == ["user_id"]

        # ---- documented gate: inviter or MANAGE_GUILD; reads also VIEW_AUDIT_LOG ----
        call("GET", root, outsider, expected=403)
        call("GET", root + "/job-status", outsider, expected=403)
        call("PUT", f"{root}/{target_a_id}", outsider, expected=403)
        call("DELETE", f"{root}/{target_a_id}", outsider, expected=403)
        call("POST", root + "/bulk-add", outsider, {"user_ids": [target_a_id]}, expected=403)
        call("POST", root + "/bulk-delete", outsider, {"user_ids": [target_a_id]}, expected=403)
        bad_body, bad_headers = multipart("target_users_file", "targets.csv", b"user_id\n" + target_a_id.encode())
        call("PUT", root, outsider, data=bad_body, headers=bad_headers, expected=403)

        # ---- single add/remove, idempotent ----
        call("PUT", f"{root}/{target_a_id}", owner, expected=204)
        assert csv_lines() == ["user_id", target_a_id]
        call("PUT", f"{root}/{target_a_id}", owner, expected=204)
        assert csv_lines() == ["user_id", target_a_id]
        call("PUT", f"{root}/999999999999999999", owner, expected=404)
        call("DELETE", f"{root}/{target_a_id}", owner, expected=204)
        assert csv_lines() == ["user_id"]
        call("DELETE", f"{root}/{target_a_id}", owner, expected=204)

        # ---- bulk add/delete and body limits ----
        call("POST", root + "/bulk-add", owner, {"user_ids": [target_a_id, target_b_id]}, expected=204)
        assert set(csv_lines()[1:]) == {target_a_id, target_b_id}
        call("POST", root + "/bulk-add", owner, {"user_ids": [target_a_id]}, expected=204)
        assert set(csv_lines()[1:]) == {target_a_id, target_b_id}
        call("POST", root + "/bulk-add", owner, {}, expected=400)
        call("POST", root + "/bulk-add", owner, {"user_ids": []}, expected=400)
        call("POST", root + "/bulk-add", owner, {"user_ids": [str(i) for i in range(1, 1002)]}, expected=400)
        call("POST", root + "/bulk-add", owner, {"user_ids": ["999999999999999999"]}, expected=400)
        call("POST", root + "/bulk-delete", owner, {"user_ids": [target_a_id]}, expected=204)
        assert csv_lines() == ["user_id", target_b_id]
        call("POST", root + "/bulk-delete", owner, {"user_ids": ["999999999999999999"]}, expected=204)

        # ---- CSV replacement + COMPLETED job ----
        csv = ("user_id\n" + target_a_id + "\n" + target_b_id + "\n").encode()
        body, headers = multipart("target_users_file", "targets.csv", csv)
        call("PUT", root, owner, data=body, headers=headers, expected=204)
        assert set(csv_lines()[1:]) == {target_a_id, target_b_id}
        job, _ = call("GET", root + "/job-status", owner)
        assert job["status"] == 2 and job["total_users"] == 2 and job["processed_users"] == 2, job
        assert job["created_at"] is not None and job["completed_at"] is not None and job["error_message"] is None, job

        # Headerless CSV with a duplicate: duplicates are ignored.
        body, headers = multipart("target_users_file", "targets.csv", (target_a_id + "\n" + target_a_id + "\n").encode())
        call("PUT", root, owner, data=body, headers=headers, expected=204)
        assert csv_lines() == ["user_id", target_a_id]

        # ---- failing CSV keeps the previous list and records a FAILED job ----
        body, headers = multipart("target_users_file", "targets.csv", ("user_id\n" + target_b_id + "\nnot-a-snowflake\n").encode())
        error, _ = call("PUT", root, owner, data=body, headers=headers, expected=400)
        assert error and any("invalid user ID format" in item for item in error["target_users_file"]), error
        assert csv_lines() == ["user_id", target_a_id]
        job, _ = call("GET", root + "/job-status", owner)
        assert job["status"] == 3 and job["error_message"], job

        body, headers = multipart("target_users_file", "targets.csv", ("user_id\n999999999999999999\n").encode())
        error, _ = call("PUT", root, owner, data=body, headers=headers, expected=400)
        assert error and any("must be a valid Discord snowflake" in item for item in error["target_users_file"]), error

        # Missing file / wrong content type.
        body, headers = multipart("wrong_field", "targets.csv", b"user_id\n")
        error, _ = call("PUT", root, owner, data=body, headers=headers, expected=400)
        assert error and error["target_users_file"], error
        call("PUT", root, owner, body={"user_id": target_a_id}, expected=400)

        print(f"PASS: {checks} invite target-users HTTP checks "
              "(single CRUD, bulk add/delete, CSV replace, job-status, permission gates)")
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    with disposable_host(args.dll, prefix="spacebar-targetusers-") as (origin, _datasource):
        run_contract(origin)


if __name__ == "__main__":
    main()
