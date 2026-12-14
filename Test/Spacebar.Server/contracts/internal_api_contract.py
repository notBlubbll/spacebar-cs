"""Internal client API depth contract (discord-oss e9d908f3).

Covers the client-internal families that return fixed or configuration-driven bodies:
activities shelf, games (catalog/autocomplete/detectable/executables), content inventory,
family center, hub waitlist, telemetry sinks (beaker/science/track/metrics), experiments,
instance policies, the status page feeds, application directory and widget pickers.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port.

    python Test/Spacebar.Server/contracts/internal_api_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    extra = {"Content-Type": "application/json"}
    if token:
        extra["Authorization"] = token
    if headers:
        extra.update(headers)
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=extra)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, parsed, dict(response.headers)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, result, response_headers = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result, response_headers

    def register(label):
        name = "Internal" + label + uuid4().hex[:8]
        status, result, _ = http(origin, "POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        assert status == 200, (status, result)
        return result["token"]

    owner = register("Owner")
    _, whoami_headers = call("GET", "/auth/whoami", owner)
    owner_id = call("GET", "/auth/whoami", owner)[0]["id"]

    # ---- status feeds: incidents/unresolved, scheduled-maintenances/{active,upcoming} -----
    # Status ids are nvarchar; the four rows cover each slice the three feeds keep.
    sql(datasource, """
        INSERT dbo.status_incidents(id,name,impact,status,updates,component_ids,created_at,updated_at)
        VALUES (N'contract-open',N'Open outage',N'major',N'investigating',N'[]',N'[]',DATEADD(minute,-5,SYSUTCDATETIME()),SYSUTCDATETIME()),
               (N'contract-maint-active',N'Active maintenance',N'maintenance',N'in_progress',N'[]',N'[]',DATEADD(minute,-4,SYSUTCDATETIME()),SYSUTCDATETIME()),
               (N'contract-maint-upcoming',N'Upcoming maintenance',N'maintenance',N'scheduled',N'[]',N'[]',DATEADD(minute,-3,SYSUTCDATETIME()),SYSUTCDATETIME()),
               (N'contract-resolved',N'Old outage',N'minor',N'resolved',N'[]',N'[]',DATEADD(day,-2,SYSUTCDATETIME()),SYSUTCDATETIME());
        UPDATE dbo.status_incidents SET resolved_at=SYSUTCDATETIME() WHERE id=N'contract-resolved';
        UPDATE dbo.status_incidents SET component_ids=N'[' + CHAR(34) + N'api' + CHAR(34) + N']' WHERE id=N'contract-open';
    """)
    incident_keys = {"id", "name", "status", "impact", "created_at", "updated_at", "resolved_at",
                     "scheduled_for", "scheduled_until", "components", "incident_updates"}

    unresolved, _ = call("GET", "/incidents/unresolved.json")
    assert set(unresolved) == {"page", "incidents"}, unresolved
    # statusPage.ts page.url is general.frontPage; it is absent when the instance has no front page.
    assert {"id", "name", "updated_at"} <= set(unresolved["page"]) <= {"id", "name", "url", "updated_at"}, unresolved["page"]
    assert "url" not in unresolved["page"], unresolved["page"]
    open_ids = {item["id"] for item in unresolved["incidents"]}
    assert open_ids == {"contract-open"}, open_ids
    assert set(unresolved["incidents"][0]) == incident_keys, unresolved["incidents"][0]
    assert unresolved["incidents"][0]["components"][0]["id"] == "api", unresolved["incidents"][0]

    active, _ = call("GET", "/scheduled-maintenances/active.json")
    assert set(active) == {"page", "scheduled_maintenances"}, active
    assert {item["id"] for item in active["scheduled_maintenances"]} == {"contract-maint-active"}, active

    # The stub this replaced returned {"page":{},"scheduled_maintenances":{}}.
    upcoming, _ = call("GET", "/scheduled-maintenances/upcoming.json")
    assert set(upcoming) == {"page", "scheduled_maintenances"}, upcoming
    assert isinstance(upcoming["scheduled_maintenances"], list), upcoming
    assert {item["id"] for item in upcoming["scheduled_maintenances"]} == {"contract-maint-upcoming"}, upcoming
    assert set(upcoming["scheduled_maintenances"][0]) == incident_keys, upcoming["scheduled_maintenances"][0]

    summary, summary_headers = call("GET", "/status/summary.json")
    assert {"page", "status", "components", "incidents", "scheduled_maintenances", "history"} <= set(summary), summary
    assert summary["status"]["indicator"] in {"none", "minor", "major", "critical", "maintenance"}, summary["status"]
    assert summary_headers.get("Cache-Control") == "public, max-age=30", summary_headers

    metrics_bad, _ = call("GET", "/status/metrics.json?period=year", expected=400)
    assert metrics_bad["message"] == "period must be day, week or month", metrics_bad
    # A plain HTTPError keeps the HTTP status as the body code and appends the request line.
    assert metrics_bad["code"] == 400 and metrics_bad["request"].startswith("GET /api/v9/status/metrics.json"), metrics_bad
    metrics, metrics_headers = call("GET", "/status/metrics.json?period=day")
    assert set(metrics) == {"period", "interval_ms", "average_ms", "points"}, metrics
    assert metrics["period"] == "day" and metrics_headers.get("Cache-Control") == "public, max-age=60", metrics

    bad_page, _ = call("GET", "/status/incidents.json?page=-1", expected=400)
    assert bad_page["code"] == 400 and bad_page["request"].startswith("GET /api/v9/status/incidents.json"), bad_page
    call("GET", "/status/incidents.json?page=401", expected=400)
    history, _ = call("GET", "/status/incidents.json?page=0")
    assert {"page", "from", "to", "has_newer", "has_older", "incidents"} == set(history), history
    assert history["page"] == 0 and history["has_newer"] is False, history

    # status.ts builds the Atom feed from `${req.protocol}://${req.get("host")}`, not the configured
    # PublicOrigin (the host is started with a deliberately different one in main()).
    with urlopen(origin + "/status/history.atom") as response:
        atom = response.read().decode()
        atom_headers = dict(response.headers)
    checks += 1
    assert atom_headers.get("Content-Type", "").startswith("application/atom+xml"), atom_headers
    assert f"<id>{origin}/status</id>" in atom, atom
    assert f'<link href="{origin}/status"/>' in atom, atom
    assert f'<link rel="self" href="{origin}/status/history.atom"/>' in atom, atom
    assert f"{origin}/status/history#contract-open" in atom, atom

    # ---- games: detectable catalog is local unless discordGames is enabled ----------------
    unauth, _ = call("GET", "/games/detectable", expected=400)
    assert unauth["code"] == 40001, unauth
    catalog, catalog_headers = call("GET", "/games/detectable", owner)
    assert isinstance(catalog, list) and catalog, catalog
    ids = [game["id"] for game in catalog]
    assert "900000000000000001" in ids and "900000000000000002" in ids, ids
    assert "public" in catalog_headers.get("Cache-Control", ""), catalog_headers

    custom_id = 910000000000000321
    custom_name = "InternalGame" + uuid4().hex[:8]
    sql(datasource, f"INSERT dbo.custom_games(id,name,icon_hash) VALUES ({custom_id},N'{custom_name}',N'abc123');")
    catalog, _ = call("GET", "/games/detectable", owner)
    custom = next(game for game in catalog if game["id"] == str(custom_id))
    assert custom["name"] == custom_name, custom
    assert custom["executables"] == [] and custom["themes"] == [] and custom["third_party_skus"] == [], custom
    assert custom["icon_hash"] == "abc123" and custom["overlay"] is False and custom["hook"] is False, custom

    autocomplete, _ = call("GET", "/games/autocomplete?q=" + custom_name, owner)
    assert [game["id"] for game in autocomplete] == [str(custom_id)], autocomplete
    by_ids, _ = call("GET", f"/games?game_ids={custom_id},900000000000000001", owner)
    assert [game["id"] for game in by_ids] == [str(custom_id), "900000000000000001"], by_ids

    exclusions, _ = call("GET", "/games/detectable/exclusions", owner)
    assert exclusions == {"executables": [], "patterns": []}, exclusions
    bad_os, _ = call("GET", "/games/detectable/executables?os=plan9", expected=400)
    assert bad_os["code"] == 50035 and bad_os["message"] == "os must be darwin, win32 or linux", bad_os
    executables, executable_headers = call("GET", "/games/detectable/executables?os=win32")
    assert isinstance(executables, list), executables
    assert executable_headers.get("Cache-Control") == "public, max-age=3600", executable_headers
    etag = executable_headers.get("ETag")
    assert etag, executable_headers
    call("GET", "/games/detectable/executables?os=win32", headers={"If-None-Match": etag}, expected=304)

    announcements, _ = call("GET", f"/games/{custom_id}/announcements", owner)
    assert announcements == {"messages": [], "channel_id": None, "guild_id": None}, announcements

    # ---- telemetry sinks ----------------------------------------------------------------
    for path in ("/science", "/track"):
        call("POST", path, body={}, expected=204)
    for path in ("/beaker", "/metrics", "/metrics/v2"):
        gated, _ = call("POST", path, body={}, expected=400)
        assert gated["code"] == 40001, (path, gated)
        call("POST", path, owner, {}, expected=204)

    # ---- experiments --------------------------------------------------------------------
    seeded = "123456789012345678.seeded"
    anon, _ = call("GET", "/experiments", headers={"X-Fingerprint": seeded})
    assert anon == {"fingerprint": seeded, "assignments": [], "guild_experiments": []}, anon
    signed_in, _ = call("GET", "/experiments", owner)
    assert "fingerprint" not in signed_in and signed_in["guild_experiments"] == [], signed_in
    assert isinstance(signed_in["assignments"], list), signed_in

    # ---- policies -----------------------------------------------------------------------
    general, _ = call("GET", "/policies/instance")
    assert {"instanceName", "instanceId", "frontPage"} <= set(general), general

    limits, _ = call("GET", "/policies/instance/limits")
    assert {"rate", "user", "guild", "message", "channel"} <= set(limits), list(limits)

    domains, _ = call("GET", "/policies/instance/domains")
    assert {"admin", "api", "apiEndpoint", "cdn", "defaultApiVersion", "gateway"} == set(domains), domains

    public_config, _ = call("GET", "/policies/instance/config")
    assert "limits_user_maxGuilds" in public_config and "limits" not in public_config, public_config
    assert public_config["register_dateOfBirth_required"] is False, public_config
    operator_config, _ = call("GET", "/policies/instance/config", owner)
    assert operator_config is None, operator_config
    # config.ts: an OPERATOR session gets the whole general configuration instead of the public subset.
    operator = register("Operator")
    operator_id = call("GET", "/auth/whoami", operator)[0]["id"]
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {operator_id};")
    operator_config, _ = call("GET", "/policies/instance/config", operator)
    assert operator_config["instanceName"] and operator_config["instanceId"], operator_config
    assert "limits_user_maxGuilds" not in operator_config, operator_config
    stats, _ = call("GET", "/policies/stats", owner)
    assert set(stats["counts"]) == {"user", "guild", "message", "members"}, stats

    # ---- application directory + widget pickers ------------------------------------------
    categories, _ = call("GET", "/application-directory-static/categories", owner)
    assert [category["id"] for category in categories] == list(range(1, 9)), categories
    call("GET", "/application-directory-static/categories", expected=400)
    search, _ = call("GET", "/application-directory-static/search?page_size=5", owner)
    assert {"results", "counts_by_category", "result_count", "num_pages", "type", "load_id"} == set(search), search
    assert search["type"] == 1 and search["results"] == [], search
    call("GET", "/application-directory-static/search?query=" + "x" * 101, owner, expected=400)
    similar, _ = call("GET", "/application-directory-static/applications/1/similar", owner)
    assert similar["applications"] == [] and similar["num_pages"] == 0 and similar["load_id"], similar

    developer, _ = call("GET", "/widget-configs/developer", owner)
    assert developer == {"applications": [], "configs": {}}, developer
    featured, _ = call("GET", "/widget-configs/featured", owner)
    assert featured == {"applications": [], "configs": {}}, featured
    call("GET", "/widget-configs/developer", expected=400)

    # ---- fixed client fixtures ----------------------------------------------------------
    inventory, _ = call("GET", "/content-inventory/users/@me", owner)
    assert inventory["request_id"].isdigit() and isinstance(inventory["entries_hash"], int), inventory
    assert inventory["entries"] == [] and inventory["unranked_game_entries"] == [] and inventory["expired_at"] is None
    assert inventory["refresh_stale_inbox_after_ms"] is None and inventory["refresh_token"] is None
    assert inventory["wait_ms_until_next_fetch"] == 1800000, inventory
    outbox, _ = call("GET", f"/content-inventory/users/{owner_id}/outbox", owner)
    assert outbox == {"entries": []}, outbox
    family, _ = call("GET", "/family-center/@me", owner)
    assert family == {"teen_audit_log": None, "linked_users": [], "users": []}, family
    waitlist, _ = call("POST", "/hub-waitlist/signup", owner, {"email": "student@example.edu", "school": "Example"})
    assert waitlist == {"email": "student@example.edu", "school": "Example", "user_id": owner_id, "email_domain": "example.edu"}, waitlist
    # HubWaitlistSignupSchema: email maxLength 254, school maxLength 100, both required strings.
    for field, value, code in (("email", "a" * 245 + "@example.org", "BASE_TYPE_MAX_LENGTH"),
                               ("school", "x" * 101, "BASE_TYPE_MAX_LENGTH")):
        body = {"email": "student@example.edu", "school": "Example", field: value}
        refused, _ = call("POST", "/hub-waitlist/signup", owner, body, expected=400)
        assert refused["code"] == 50035 and refused["errors"][field]["_errors"][0]["code"] == code, refused
        assert refused["request"].startswith("POST /api/v9/hub-waitlist/signup"), refused
    missing, _ = call("POST", "/hub-waitlist/signup", owner, {"school": "Example"}, expected=400)
    # Ajv reports a missing root property at the object's instance path, so the field key is "".
    assert missing["errors"][""]["_errors"][0]["code"] == "required", missing
    shelf, _ = call("GET", "/activities/shelf", owner)
    assert {"activities", "applications", "assets"} == set(shelf), shelf

    print(f"PASS: {checks} internal-api checks")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    parser.add_argument("--origin", help="Loopback origin of an already-running disposable host")
    parser.add_argument("--disposable-host", action="store_true", help="Confirm a supplied --origin host/database is new and disposable")
    parser.add_argument("--datasource", help=r"SQL Server LocalDB datasource, e.g. (localdb)\SpacebarCheckXXXXXXXXXXXX")
    args = parser.parse_args()
    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        if not args.datasource:
            parser.error("--datasource is required with --origin")
        run_contract(args.origin.rstrip("/"), args.datasource)
    else:
        # The detectable catalog must stay local: never contact Discord during the contract.
        with disposable_host(args.dll, extra_env={"Spacebar__externalRequests__discordGames": "false",
                                                  "Spacebar__PublicOrigin": "https://configured.invalid"}) as (origin, datasource):
            run_contract(origin, datasource)


if __name__ == "__main__":
    main()
