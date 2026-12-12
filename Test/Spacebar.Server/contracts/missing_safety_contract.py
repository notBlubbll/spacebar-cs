"""Canary-client reporting/safety/checkpoint/debug/mod-report batch contract.

Boots a disposable SpacebarCheck<random> LocalDB instance and a fresh host, registers a user
(temporarily made an instance operator for the debug routes), creates a guild/channel/message
and walks every route in missing-batches/safety.json:
  - an authenticated request must not be a route-miss 404,
  - an unauthenticated request must be the shared 400/401 auth answer,
  - every handler this tree implements must return its expected shape.

Methods follow Test/Spacebar.Server/fixtures/missing-routes-evidence.json: checkpoint is
GET/POST/DELETE, debug-log uploads are POST, safety-hub request-review is PUT, and the
reporting/report routes are POST with GET menus.

Run from the repo root after building:
  python Test/Spacebar.Server/contracts/missing_safety_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import json
import subprocess
from pathlib import Path
from uuid import uuid4

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host, sql

# Required keys for the handlers under test. A 204 route has no entry.
REQUIRED = {
    "/captcha/decider": {"required", "captcha_required", "service", "sitekey", "challenge", "can_verify", "decider"},
    "/checkpoint": {"required", "state", "step", "steps", "token", "updated_at", "completed_at"},
    "/checkpoint/complete": {"required", "state", "step", "steps", "token", "updated_at", "completed_at"},
    "/checkpoint/reset": {"required", "state", "step", "steps", "token", "updated_at", "completed_at"},
    "/debug-logs/{id}/{id2}": {"id", "kind", "success_count", "stored", "bytes"},
    "/debug-logs/multi/{id}": {"id", "success_count", "store_success", "id_match", "all_success"},
    "/debug/applied-boosts/ends-at": {"applied_boosts", "ends_at", "updated"},
    "/debug/temporal/infra-proof-of-concept": {"ok", "temporal", "workflow", "checked_at"},
    "/initiate-prompts": {"prompts", "channel_prompts", "accepted", "next_prompt_at"},
    "/private/bug-reports": {"id", "status"},
    "/private/clip-feedback": {"id", "status"},
    "/report/options": {"report_types", "options", "report_to_mod", "can_report_to_mod", "dsa_enabled"},
    "/reporting/review": {"token", "report_id", "type", "status", "second_look", "reviewed_at"},
    "/reporting/unauthenticated/{id}": {"report_id", "id"},
    "/reporting/unauthenticated/{id}/code": {"sent", "name", "email", "expires_at"},
    "/reporting/unauthenticated/{id}/verify": {"verified", "name", "email", "token"},
    "/reporting/unauthenticated/capabilities": {"dsa_eligible", "unauthenticated_reporting", "email_verification_required", "capabilities", "report_types", "experiment"},
    "/reporting/unauthenticated/experiment": {"name", "enabled", "variant", "assignment", "treatments"},
    "/reporting/unauthenticated/menu/{id}": {"nodes", "root_node_id", "version", "variant"},
    "/reports": {"report_id", "id"},
    "/reports/channels/{id}/messages/{id2}": {"report_id", "id"},
    "/safety-flows/resend/email/reverification/pincode": {"sent", "email", "expires_at"},
    "/safety-flows/task": {"task", "status", "steps", "updated_at"},
    "/safety-hub/suspended/check-verification": {"verified", "suspended", "age_restricted", "disabled", "can_request_verification", "can_request_review", "methods", "checked_at"},
    "/safety-hub/suspended/request-verification": {"status", "method", "request_id", "methods", "can_check", "requested_at"},
}

# 204 routes: authenticated request must succeed, body is empty.
NO_CONTENT = {"/safety-hub/suspended/request-review/{id}"}

ROUTES = [
    "/captcha/decider",
    "/checkpoint",
    "/checkpoint/complete",
    "/checkpoint/reset",
    "/debug-logs/{id}/{id2}",
    "/debug-logs/multi/{id}",
    "/debug/applied-boosts/ends-at",
    "/debug/temporal/infra-proof-of-concept",
    "/initiate-prompts",
    "/private/bug-reports",
    "/private/clip-feedback",
    "/report/options",
    "/reporting/review",
    "/reporting/unauthenticated/{id}",
    "/reporting/unauthenticated/{id}/code",
    "/reporting/unauthenticated/{id}/verify",
    "/reporting/unauthenticated/capabilities",
    "/reporting/unauthenticated/experiment",
    "/reporting/unauthenticated/menu/{id}",
    "/reports",
    "/reports/channels/{id}/messages/{id2}",
    "/safety-flows/resend/email/reverification/pincode",
    "/safety-flows/task",
    "/safety-hub/suspended/check-verification",
    "/safety-hub/suspended/request-review/{id}",
    "/safety-hub/suspended/request-verification",
]


def sql_scalar(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-y", "8000"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    assert result.returncode == 0, (result.stdout, result.stderr, query)
    return result.stdout.strip()


def contract(origin, datasource):
    checks = 0
    token, user_id, email = register(origin, "MissingSafety")
    # The debug routes are staff surfaces; OPERATOR is bit 0 of users.rights.
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {user_id};")

    status, guild = http(origin, "POST", "/guilds", token, {"name": "Safety-" + uuid4().hex[:6]})
    assert status == 201, (status, guild)
    gid = guild["id"]
    status, channel = http(origin, "POST", f"/guilds/{gid}/channels", token, {"name": "general", "type": 0})
    assert status == 201, (status, channel)
    channel_id = channel["id"]
    # The reported message must be authored by someone else: reporting yourself is a 400.
    author, _author_id, _ = register(origin, "MissingSafetyAuthor")
    status, invite = http(origin, "POST", f"/channels/{channel_id}/invites", token, {"max_age": 0, "max_uses": 0})
    assert status == 201, (status, invite)
    status, _ = http(origin, "POST", "/invites/" + invite["code"], author)
    assert status == 200, status
    status, message = http(origin, "POST", f"/channels/{channel_id}/messages", author, {"content": "reported content"})
    assert status == 200, (status, message)
    message_id = message["id"]

    status, menu = http(origin, "GET", "/reporting/menu/message", token)
    assert status == 200, (status, menu)
    reason_id = menu["nodes"][str(menu["root_node_id"])]["children"][0][1]
    submission = {
        "name": "message", "version": menu["version"], "variant": menu["variant"], "language": "en",
        "breadcrumbs": [menu["root_node_id"], reason_id],
        "message_id": message_id, "channel_id": channel_id,
    }

    violation_id = 900000000000000000 + int(uuid4().hex[:6], 16)
    sql(datasource, f"""
        INSERT dbo.user_violations (id, user_id, classification_type, description, actions, flagged_content, expires_at)
        VALUES ({violation_id}, {user_id}, 3030, N'Contract violation', N'[]', N'[]', DATEADD(day, 30, SYSUTCDATETIME()));
        """)

    verification_code = None
    cases = [
        ("/captcha/decider", "POST", "/captcha/decider", {}),
        ("/checkpoint", "GET", "/checkpoint", None),
        ("/checkpoint/complete", "POST", "/checkpoint/complete", {"traits": {"aura": "fixture"}}),
        ("/checkpoint/reset", "DELETE", "/checkpoint/reset", None),
        ("/debug-logs/{id}/{id2}", "POST", f"/debug-logs/{user_id}/discord_app_logs", {"lines": ["fixture"]}),
        ("/debug-logs/multi/{id}", "POST", f"/debug-logs/multi/{user_id}", {}),
        ("/debug/applied-boosts/ends-at", "GET", "/debug/applied-boosts/ends-at", None),
        ("/debug/temporal/infra-proof-of-concept", "GET", "/debug/temporal/infra-proof-of-concept", None),
        ("/initiate-prompts", "POST", "/initiate-prompts", {"channel_id": channel_id}),
        ("/private/bug-reports", "POST", "/private/bug-reports", {"title": "Contract bug", "description": "fixture"}),
        ("/private/clip-feedback", "POST", "/private/clip-feedback", {"clip_id": "1", "feedback": "fixture"}),
        ("/report/options", "GET", "/report/options", None),
        ("/reporting/review", "POST", "/reporting/review", {"token": "opaque-token"}),
        ("/reporting/unauthenticated/{id}", "POST", "/reporting/unauthenticated/message", submission),
        ("/reporting/unauthenticated/{id}/code", "POST", "/reporting/unauthenticated/message/code", {"name": "message", "email": email}),
        ("/reporting/unauthenticated/{id}/verify", "POST", "/reporting/unauthenticated/message/verify", {"name": "message", "email": email, "code": "000000"}),
        ("/reporting/unauthenticated/capabilities", "GET", "/reporting/unauthenticated/capabilities", None),
        ("/reporting/unauthenticated/experiment", "GET", "/reporting/unauthenticated/experiment", None),
        ("/reporting/unauthenticated/menu/{id}", "GET", "/reporting/unauthenticated/menu/message", None),
        ("/reports", "POST", "/reports", submission),
        ("/reports/channels/{id}/messages/{id2}", "POST", f"/reports/channels/{channel_id}/messages/{message_id}", submission),
        ("/safety-flows/resend/email/reverification/pincode", "POST", "/safety-flows/resend/email/reverification/pincode", {}),
        ("/safety-flows/task", "GET", "/safety-flows/task", None),
        ("/safety-hub/suspended/check-verification", "POST", "/safety-hub/suspended/check-verification", {}),
        ("/safety-hub/suspended/request-review/{id}", "PUT", f"/safety-hub/suspended/request-review/{violation_id}",
         {"signal": 1, "user_input": "contract", "token": "suspended-token"}),
        ("/safety-hub/suspended/request-verification", "POST", "/safety-hub/suspended/request-verification",
         {"token": "suspended-token", "from_classification_id": str(violation_id), "method": 1}),
    ]
    assert [case[0] for case in cases] == ROUTES, "case list drifted from the batch"

    for key, method, path, body in cases:
        if key == "/reporting/unauthenticated/{id}/verify":
            # The pincode is stored in local user state; read it like an email would deliver it.
            verification_code = sql_scalar(datasource,
                f"SELECT JSON_VALUE(data,'$.report_verification_message.code') FROM dbo.users WHERE id = {user_id};")
            body = {**body, "code": verification_code}
        status, result = http(origin, method, path, token, body)
        assert status != 404, ("authenticated route-miss", path, status, result)
        assert status in (200, 201, 204), (method, path, status, result)
        if key in NO_CONTENT:
            assert status == 204, (path, status, result)
        elif key in REQUIRED:
            assert isinstance(result, dict), (path, result)
            missing = REQUIRED[key] - set(result)
            assert not missing, (path, "missing keys", missing, result)
        if key == "/checkpoint":
            assert result["state"] == "none", result
        if key == "/checkpoint/complete":
            assert result["state"] == "completed" and result["required"] is False, result
        if key == "/debug/temporal/infra-proof-of-concept":
            assert result["temporal"]["connected"] is False, result
        if key == "/reporting/unauthenticated/{id}":
            assert result["report_id"] == result["id"] and result["id"], result
        if key == "/reporting/unauthenticated/{id}/verify":
            assert result["verified"] is True, result
        if key == "/private/bug-reports":
            bug_id = result["id"]
        if key == "/reports/channels/{id}/messages/{id2}":
            assert result["report_id"] == result["id"], result

        unauth, _ = http(origin, method, path)
        assert unauth in (400, 401), ("unauthenticated", path, unauth)
        checks += 2

    # Checkpoint round-trip: a started state is persisted, then completed and reset.
    status, state = http(origin, "POST", "/checkpoint", token, {"state": "started", "step": "identity", "required": True})
    assert status == 200 and state["state"] == "started" and state["step"] == "identity" and state["required"] is True, state
    status, state = http(origin, "GET", "/checkpoint", token)
    assert status == 200 and state["state"] == "started", state
    status, _ = http(origin, "POST", "/checkpoint", token, {"state": "not-a-state"})
    assert status == 400, status
    checks += 3

    # A private bug report is readable back by its reporter.
    status, rows = http(origin, "GET", "/private/bug-reports", token)
    assert status == 200 and any(row["id"] == bug_id for row in rows), rows
    checks += 1

    # A non-operator cannot read the debug-log surface.
    status, _ = http(origin, "GET", f"/debug-logs/multi/{user_id}", author)
    assert status == 403, status
    checks += 1

    print(f"PASS: {checks} checks over {len(ROUTES)} routes "
          f"({sum(1 for key in REQUIRED if key not in NO_CONTENT)} implemented shapes, "
          f"{len(NO_CONTENT)} 204 handler, provider-dependent routes answered locally)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path,
                        default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        contract(*host)
