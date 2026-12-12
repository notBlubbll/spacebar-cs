"""Join-request ("apply to join" / Membership Screening with manual approval) behavior
contract, run end-to-end against a new, disposable SQL Server LocalDB instance and a
freshly-started native host, the same way smoke.py drives its own instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb
instance named SpacebarCheck<random> is created, migrated and torn down by this script
alone, mirroring smoke.py's own lifecycle helpers. No sa password or connection string
is ever written to a source file; the one used here lives only in this process's env.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/join_requests_contract.py
"""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                       headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None)


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                    stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 60
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with urlopen(origin + "/readyz", timeout=2) as response:
                        if response.status == 200:
                            ready = True
                            break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            if not ready:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "JoinReq" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    applicant, applicant_id = register("Applicant")
    second, second_id = register("Second")
    outsider, outsider_id = register("Outsider")

    guild = call("POST", "/guilds", owner, {"name": "ApplyGuild-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    # PATCH /guilds/{id} only lets clients toggle COMMUNITY/DISCOVERABLE/INVITES_DISABLED (by
    # design -- see GuildEndpoints.EditGuild); MEMBER_VERIFICATION_* has no HTTP path to flip, so
    # this seeds it directly against the disposable datasource, the same technique smoke.py's
    # authenticated_workflows() and soundboard_contract.py already use for state with no HTTP path.
    # No embedded double quotes in the argv string (Windows/sqlcmd argument quoting mangles them):
    # build the JSON array in T-SQL via CHAR(34) instead of writing literal quote characters.
    sql(datasource, "UPDATE dbo.guilds SET features = N'[' + CHAR(34) + N'MEMBER_VERIFICATION_GATE_ENABLED' + CHAR(34) "
                    f"+ N',' + CHAR(34) + N'MEMBER_VERIFICATION_MANUAL_APPROVAL' + CHAR(34) + N']' WHERE id={gid};")
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "general-2", "type": 0}, expected=201)
    invite = call("POST", f"/channels/{channel['id']}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    code = invite["code"]

    # ---- member-verification form definition + join-request response validation ----
    # discord-oss GuildMemberVerificationFormField / GuildMemberVerificationModifySchema
    # (src/schemas/api/guilds/GuildManagement.ts:197-232) bound by
    # src/api/routes/guilds/#guild_id/member-verification.ts:42, and validateFormResponses
    # (src/api/util/utility/joinRequests.ts:95-126) for the PUT .../requests/@me answers.
    form_fields = [
        {"field_type": "TERMS", "label": "Rules", "required": True},
        {"field_type": "PARAGRAPH", "label": "Why", "required": True},
        {"field_type": "MULTIPLE_CHOICE", "label": "Pick", "required": True, "choices": ["a", "b"]},
        {"field_type": "TEXT_INPUT", "label": "Optional", "required": False},
    ]
    valid_responses = [
        {"field_type": "TERMS", "label": "Rules", "response": True},
        {"field_type": "PARAGRAPH", "label": "Why", "response": "  because  "},
        {"field_type": "MULTIPLE_CHOICE", "label": "Pick", "response": 1},
        {"field_type": "TEXT_INPUT", "label": "Optional", "response": "   "},
    ]
    form = call("PATCH", f"/guilds/{gid}/member-verification", owner,
                {"enabled": True, "description": "Apply here", "form_fields": form_fields})
    assert len(form["form_fields"]) == 4 and form["description"] == "Apply here", form
    assert call("GET", f"/guilds/{gid}/member-verification", applicant)["form_fields"][0]["field_type"] == "TERMS"

    # Definition schema: required properties, maxItems 5, item lengths and additionalProperties.
    missing_required = {k: v for k, v in form_fields[0].items() if k != "required"}
    call("PATCH", f"/guilds/{gid}/member-verification", owner, {"form_fields": [missing_required]}, expected=400)
    call("PATCH", f"/guilds/{gid}/member-verification", owner, {"form_fields": form_fields * 2}, expected=400)
    call("PATCH", f"/guilds/{gid}/member-verification", owner,
         {"form_fields": [{**form_fields[0], "choices": ["x" * 151]}]}, expected=400)
    call("PATCH", f"/guilds/{gid}/member-verification", owner,
         {"form_fields": [{**form_fields[0], "unexpected": True}]}, expected=400)

    plain_guild = call("POST", "/guilds", owner, {"name": "PlainGuild-" + uuid4().hex[:8]}, expected=201)
    plain_gid = plain_guild["id"]
    plain_channel = call("POST", f"/guilds/{plain_gid}/channels", owner, {"name": "general-2", "type": 0}, expected=201)
    plain_invite = call("POST", f"/channels/{plain_channel['id']}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)

    try:
        # Regression: a non-apply guild's invite accept is untouched -- immediate full membership,
        # no join_request in the response.
        plain_join = call("POST", "/invites/" + plain_invite["code"], second)
        assert plain_join.get("join_request") is None, plain_join
        call("GET", f"/guilds/{plain_gid}/members/{second_id}", owner)

        # Apply-gated guild: invite accept creates a STARTED join request, not membership.
        joined = call("POST", "/invites/" + code, applicant)
        assert joined.get("show_verification_form") is True and joined.get("new_member") is True, joined
        request = joined["join_request"]
        request_id = request["id"]
        assert request["application_status"] == "STARTED" and request["user_id"] == applicant_id and request["guild_id"] == gid
        call("GET", f"/guilds/{gid}/members/{applicant_id}", owner, expected=404)

        # Re-accepting the same invite before submitting is idempotent (same request, no duplicate row).
        rejoined = call("POST", "/invites/" + code, applicant)
        assert rejoined["join_request"]["id"] == request_id

        own = call("GET", f"/guilds/{gid}/requests/@me", applicant)
        assert own["id"] == request_id and own["application_status"] == "STARTED"
        assert call("GET", f"/guilds/{gid}/requests/@me/cooldown", applicant) == {"cooldown": 0}
        call("GET", f"/guilds/{gid}/requests/@me", outsider, expected=404)

        # Response validation happens before request-state checks. Missing required answers and an
        # over-long PARAGRAPH produce FieldError leaves keyed by the configured field index.
        invalid = call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": []}, expected=400)
        assert invalid["code"] == 50035 and invalid["message"] == "Invalid Form Body", invalid
        assert invalid["errors"]["form_fields.0.response"]["_errors"][0] == {"code": "BASE_TYPE_REQUIRED", "message": "This field is required"}, invalid
        assert invalid["errors"]["form_fields.1.response"]["_errors"][0]["code"] == "BASE_TYPE_REQUIRED"
        too_long = [dict(x) for x in valid_responses]
        too_long[1]["response"] = "x" * 1001
        invalid = call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": too_long}, expected=400)
        assert invalid["errors"]["form_fields.1.response"]["_errors"][0] == {"code": "BASE_TYPE_MAX_LENGTH", "message": "Must be 1000 or fewer in length."}, invalid
        bad_types = [dict(x) for x in valid_responses]
        bad_types[0]["response"] = "true"       # TERMS only accepts boolean true
        bad_types[2]["response"] = 2            # MULTIPLE_CHOICE is an in-range index
        invalid = call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": bad_types}, expected=400)
        assert invalid["errors"]["form_fields.0.response"]["_errors"][0]["code"] == "BASE_TYPE_REQUIRED"
        assert invalid["errors"]["form_fields.2.response"]["_errors"][0]["code"] == "BASE_TYPE_REQUIRED"

        # Submit the verification form: STARTED -> SUBMITTED, normalized [{...field, response}]
        # stored (strings trimmed, empty optional answers null).
        submitted = call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": valid_responses})
        assert submitted["application_status"] == "SUBMITTED", submitted
        assert [x["response"] for x in submitted["form_responses"]] == [True, "because", 1, None], submitted["form_responses"]
        assert submitted["form_responses"][0]["label"] == "Rules" and submitted["form_responses"][1]["field_type"] == "PARAGRAPH"

        # Moderator list surfaces it; a non-moderator cannot list.
        listed = call("GET", f"/guilds/{gid}/requests?status=SUBMITTED", owner)
        assert listed["total"] == 1 and listed["guild_join_requests"][0]["id"] == request_id
        assert listed["guild_join_requests"][0]["actioned_by_user"] is None
        outsider_requests = call("GET", f"/guilds/{gid}/requests", applicant, expected=404)
        assert outsider_requests["code"] == 10007, outsider_requests

        # Reject: request flips to REJECTED with a reason; applicant still not a member; re-submitting
        # a rejected application is refused until reset.
        rejected = call("PATCH", f"/guilds/{gid}/requests/{request_id}", owner, {"action": "REJECTED", "rejection_reason": "Not yet"})
        assert rejected["application_status"] == "REJECTED" and rejected["rejection_reason"] == "Not yet"
        call("GET", f"/guilds/{gid}/members/{applicant_id}", owner, expected=404)
        call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": valid_responses}, expected=403)

        # Reset (POST .../@me) brings a STARTED request back for an apply guild.
        reset = call("POST", f"/guilds/{gid}/requests/@me", applicant)
        assert reset["application_status"] == "STARTED" and reset["id"] == request_id

        # Submit again, then approve by the strict "id/" route: member is seated for real this time.
        call("PUT", f"/guilds/{gid}/requests/@me", applicant, {"form_fields": valid_responses})
        approved = call("PATCH", f"/guilds/{gid}/requests/id/{request_id}", owner, {"action": "APPROVED"})
        assert approved["application_status"] == "APPROVED" and approved["actioned_by_user"]["id"] == owner_id
        call("GET", f"/guilds/{gid}/members/{applicant_id}", owner, expected=200)
        mine = call("GET", "/users/@me/guilds", applicant)
        assert any(g["id"] == gid for g in mine)

        # Ack clears last_seen exactly once; self view reflects APPROVED.
        assert call("GET", f"/guilds/{gid}/requests/@me", applicant)["last_seen"] is None
        call("POST", f"/guilds/{gid}/requests/{request_id}/ack", applicant, expected=204)
        assert call("GET", f"/guilds/{gid}/requests/@me", applicant)["last_seen"] is not None
        call("POST", f"/guilds/{gid}/requests/@me/ack", applicant, expected=204)  # already seen: no-op, still 204

        # Per-user history (self and moderator views) excludes STARTED but includes the terminal row.
        self_history = call("GET", f"/guilds/{gid}/requests/users/@me", applicant)
        assert len(self_history) == 1 and self_history[0]["id"] == request_id
        mod_history = call("GET", f"/guilds/{gid}/requests/users/{applicant_id}", owner)
        assert len(mod_history) == 1 and mod_history[0]["actioned_by_user"]["id"] == owner_id
        outsider_history = call("GET", f"/guilds/{gid}/requests/users/{applicant_id}", outsider, expected=404)
        assert outsider_history["code"] == 10007, outsider_history

        # Global join-requests surface: owner (moderator) can read it, an outsider gets a 404
        # (not 403 -- existence is not leaked), the applicant can read their own via self scope.
        call("GET", f"/join-requests/{request_id}", outsider, expected=404)
        global_self = call("GET", f"/join-requests/{request_id}", applicant)
        assert global_self["application_status"] == "APPROVED"
        global_mod = call("GET", f"/join-requests/{request_id}", owner)
        assert global_mod["actioned_by_user"]["id"] == owner_id

        # Interview channel: created on first call, reused (no duplicate recipient) on the second.
        interview = call("POST", f"/join-requests/{request_id}/interview", owner)
        assert interview["type"] == 3 and {r["id"] for r in interview["recipients"]} == {applicant_id, owner_id}
        interview_again = call("POST", f"/join-requests/{request_id}/interview", owner)
        assert interview_again["id"] == interview["id"] and len(interview_again["recipients"]) == 2
        call("POST", f"/join-requests/{request_id}/interview", outsider, expected=403)

        # Bulk action: a second applicant submits, then a single guild-wide PATCH approves everyone
        # pending review.
        second_join = call("POST", "/invites/" + code, second)
        second_request_id = second_join["join_request"]["id"]
        call("PUT", f"/guilds/{gid}/requests/@me", second, {"form_fields": valid_responses})
        call("PATCH", f"/guilds/{gid}/requests", owner, {"action": "APPROVED"}, expected=204)
        call("GET", f"/guilds/{gid}/members/{second_id}", owner, expected=200)
        bulk_check = call("GET", f"/join-requests/{second_request_id}", owner)
        assert bulk_check["application_status"] == "APPROVED"

        # Withdraw: a third applicant starts a request, then withdraws before ever submitting.
        third, third_id = register("Third")
        third_join = call("POST", "/invites/" + code, third)
        third_request_id = third_join["join_request"]["id"]
        call("DELETE", f"/guilds/{gid}/requests/@me", third, expected=204)
        call("GET", f"/guilds/{gid}/requests/@me", third, expected=404)
        call("GET", f"/join-requests/{third_request_id}", owner, expected=404)

        # Bulk REJECTED: GuildJoinRequestBulkActionSchema is { action } only; the batch rejects
        # every SUBMITTED request and leaves no member behind.
        third_again = call("POST", "/invites/" + code, third)
        third_again_id = third_again["join_request"]["id"]
        call("PUT", f"/guilds/{gid}/requests/@me", third, {"form_fields": valid_responses})
        call("PATCH", f"/guilds/{gid}/requests", owner, {"action": "REJECTED", "rejection_reason": "nope"}, expected=400)
        call("PATCH", f"/guilds/{gid}/requests", owner, {"action": "REJECTED"}, expected=204)
        assert call("GET", f"/join-requests/{third_again_id}", owner)["application_status"] == "REJECTED"
        call("GET", f"/guilds/{gid}/members/{third_id}", owner, expected=404)

        # An omitted form_fields on the non-apply path falls back to the stored member-verification
        # fields (discord-oss requests/@me.ts form_responses: body.form_fields ?? ... ?? []).
        call("POST", "/invites/" + plain_invite["code"], second)
        # Built in T-SQL via CHAR(34): sqlcmd -Q mangles JSON double quotes on Windows.
        sql(datasource, "UPDATE dbo.guilds SET member_verification = N'{' + CHAR(34) + N'form_fields' + CHAR(34) + N':[{' "
                        "+ CHAR(34) + N'response' + CHAR(34) + N':' + CHAR(34) + N'stored' + CHAR(34) + N'}]}' "
                        f"WHERE id={plain_gid};")
        fallback = call("PUT", f"/guilds/{plain_gid}/requests/@me", second, {})
        assert fallback["form_responses"] == [{"response": "stored"}], fallback

        print(f"PASS: {checks} join-request HTTP checks (apply gating, submit/reset/reject/approve, "
              "moderator list/bulk, global lookup, interview channel, withdraw, non-apply regression)")
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)
        call("DELETE", f"/guilds/{plain_gid}", owner, expected=204)


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-joinreq-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            # LocalDB runs under a UAC-filtered token: the Administrators ACE inherited by a
            # Python-created temp directory is deny-only for it, so the MDF/LOG files cannot be
            # created there. Grant the interactive user explicit full control first.
            run("icacls", directory, "/grant", os.environ.get("USERNAME", "Administrator") + ":F")
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        # Otherwise the first guild this script creates auto-registers itself as the
                        # instance auto-join target (GuildEndpoints.CreateGuildFrom), silently making
                        # every user registered afterwards an instant member -- unrelated to this
                        # contract and not worth special-casing per assertion.
                        "Spacebar__guild__autoJoin__enabled": "false",
                        "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
