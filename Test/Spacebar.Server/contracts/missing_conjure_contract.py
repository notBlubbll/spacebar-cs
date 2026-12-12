"""Conjure / AI / ads / apex / gravity / orbs-arcade / tutorial / survey missing-route contract.

Boots a disposable SpacebarCheck<random> LocalDB instance, registers a user and exercises every
route in the canary-client batch:

  conjure.json (35 routes)

For each route it asserts an authenticated request is not 404 and an unauthenticated request is
400/401. Handlers with local behavior are checked for their shape and persisted state; the
provider-backed AI, advertising and Conjure-ticket surfaces are shape-only and marked
unverified: because this host has no model, ad, attribution or Conjure backend.

Run from the repo root after building:
  python Test/Spacebar.Server/contracts/missing_conjure_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import hashlib
from pathlib import Path

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host, sql

# The exact hub patterns in the batch, in file order.
BATCH = [
    "/api/ads/creatives/{id}/preview/delivery-state",
    "/api/ads/creatives/preview/delivery-state",
    "/api/ads/ios-attributions/sign-payload",
    "/api/ai/fix-grammar",
    "/api/ai/summarize-thread/{id}",
    "/api/ai/text-transform",
    "/api/ai/title",
    "/api/ai/translate",
    "/api/apex/experiments/metadata",
    "/api/conjure/applications/{id}/channels",
    "/api/conjure/project-limit",
    "/api/conjure/projects",
    "/api/conjure/projects/{id}",
    "/api/conjure/projects/{id}/preview-dm",
    "/api/conjure/projects/{id}/publish",
    "/api/conjure/projects/{id}/publish-preview",
    "/api/conjure/projects/{id}/remix-ticket",
    "/api/conjure/projects/{id}/unpublish",
    "/api/conjure/projects/{id}/ws-ticket",
    "/api/conjure/users/@me/projects",
    "/api/conjuring/projects/{id}/ack/{id2}",
    "/api/gravity-content",
    "/api/gravity-custom-channel-scores",
    "/api/gravity-custom-guild-score",
    "/api/gravity-recommended-guilds",
    "/api/gravity-topic-guilds",
    "/api/orbs-arcade/games/{id}/enrollment",
    "/api/orbs-arcade/games/{id}/reset",
    "/api/orbs-arcade/games/{id}/rewards/claim",
    "/api/orbs-arcade/games/@me",
    "/api/surveys/{id}/session",
    "/api/surveys/{id}/session/submit",
    "/api/tutorial/indicators",
    "/api/tutorial/indicators/{id}",
    "/api/tutorial/indicators/suppress",
]

# Routes whose answer is a local fixture because no provider exists on this host.
PROVIDER_BACKED = {
    "/api/ads/creatives/{id}/preview/delivery-state",
    "/api/ads/creatives/preview/delivery-state",
    "/api/ads/ios-attributions/sign-payload",
    "/api/ai/fix-grammar",
    "/api/ai/summarize-thread/{id}",
    "/api/ai/text-transform",
    "/api/ai/title",
    "/api/ai/translate",
    "/api/conjure/projects/{id}/preview-dm",
    "/api/conjure/projects/{id}/publish-preview",
    "/api/conjure/projects/{id}/remix-ticket",
    "/api/conjure/projects/{id}/ws-ticket",
}


def run_contract(origin, datasource):
    checks = 0
    token, user_id, _ = register(origin, "Conjure")

    def check(condition, detail):
        nonlocal checks
        assert condition, detail
        checks += 1

    def request_path(path):
        # http() already prefixes /api/v9; the batch patterns carry the /api segment.
        return path[4:] if path.startswith("/api/") else path

    def call(method, path, body=None, expected=200, authenticated=True):
        nonlocal checks
        status, result = http(origin, method, request_path(path), token if authenticated else None, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def keys(result, *names):
        check(isinstance(result, dict), result)
        check(set(names) <= set(result), (names, result))

    # Seed a store pack/item so the arcade reward reuses the real store/collectible rows.
    game_id = "990001"
    sql(datasource, """
        IF NOT EXISTS (SELECT 1 FROM dbo.store_packs WHERE id = 990001)
            INSERT INTO dbo.store_packs (id, name, summary, position) VALUES (990001, N'Contract Arcade', N'', 0);
        IF NOT EXISTS (SELECT 1 FROM dbo.store_items WHERE id = 990002)
            INSERT INTO dbo.store_items (id, pack_id, type, name, summary, label, data, position)
            VALUES (990002, 990001, 0, N'Contract Reward', N'', N'', N'{}', 0);
        """)

    project = call("POST", "/api/conjure/projects", {"name": "Contract project", "description": "created by the contract"})
    project_id = project["id"]
    check(project["published"] is False and project["owner_id"] == user_id, project)

    # (method, concrete path, body, shape assertion, batch pattern)
    def case(pattern, method, path, body, shape):
        result = call(method, path, body) if body is not None else call(method, path)
        shape(result)
        # The same route with no Authorization must be rejected by the auth gate.
        status, rejected = http(origin, method, request_path(path), None, body)
        check(status in (400, 401), (pattern, status, rejected))
        return result

    case("/api/ads/creatives/{id}/preview/delivery-state", "GET", "/api/ads/creatives/1/preview/delivery-state", None,
         lambda r: keys(r, "creative_id", "delivery_state", "eligible", "reasons", "preview"))
    case("/api/ads/creatives/preview/delivery-state", "GET", "/api/ads/creatives/preview/delivery-state", None,
         lambda r: keys(r, "delivery_state", "eligible", "reasons", "preview"))
    signed = case("/api/ads/ios-attributions/sign-payload", "POST", "/api/ads/ios-attributions/sign-payload",
                  {"payload": "hello"}, lambda r: keys(r, "payload", "signature", "algorithm", "timestamp", "nonce"))
    check(signed["signature"] == hashlib.sha256(b"hello").hexdigest(), signed)

    fixed = case("/api/ai/fix-grammar", "POST", "/api/ai/fix-grammar", {"text": "hello world"},
                 lambda r: keys(r, "text"))
    check(fixed["text"] == "Hello world.", fixed)
    case("/api/ai/summarize-thread/{id}", "GET", "/api/ai/summarize-thread/1", None,
         lambda r: keys(r, "summary", "message_count", "topics"))
    transformed = case("/api/ai/text-transform", "POST", "/api/ai/text-transform",
                       {"text": "hello world", "operation": "uppercase"}, lambda r: keys(r, "text", "operation"))
    check(transformed["text"] == "HELLO WORLD" and transformed["operation"] == "uppercase", transformed)
    titled = case("/api/ai/title", "POST", "/api/ai/title", {"text": "First sentence. Second sentence."},
                  lambda r: keys(r, "title"))
    check(titled["title"] == "First sentence", titled)
    translated = case("/api/ai/translate", "POST", "/api/ai/translate", {"text": "hello", "target_language": "fr"},
                      lambda r: keys(r, "text", "source_language", "target_language", "translated"))
    check(translated["text"] == "hello" and translated["target_language"] == "fr" and translated["translated"] is False, translated)
    bad_ai = call("POST", "/api/ai/fix-grammar", {}, expected=400)
    check(bad_ai["code"] == 50035, bad_ai)

    apex = case("/api/apex/experiments/metadata", "GET", "/api/apex/experiments/metadata", None,
                lambda r: keys(r, "assignments"))
    check(user_id in apex["assignments"]["1"], apex)

    case("/api/conjure/applications/{id}/channels", "GET", "/api/conjure/applications/1/channels", None,
         lambda r: check(r == [], r))
    limit = case("/api/conjure/project-limit", "GET", "/api/conjure/project-limit", None,
                 lambda r: keys(r, "limit", "used", "remaining"))
    check(limit["limit"] >= 1 and limit["used"] >= 1 and limit["remaining"] >= 0, limit)
    listed = case("/api/conjure/projects", "GET", "/api/conjure/projects", None, lambda r: check(isinstance(r, list), r))
    check(project_id in {item["id"] for item in listed}, listed)
    fetched = case("/api/conjure/projects/{id}", "GET", f"/api/conjure/projects/{project_id}", None,
                   lambda r: keys(r, "id", "name", "published"))
    check(fetched["id"] == project_id, fetched)
    case("/api/conjure/projects/{id}/preview-dm", "POST", f"/api/conjure/projects/{project_id}/preview-dm", {},
         lambda r: keys(r, "project_id", "channel_id", "message", "preview_url"))
    published = case("/api/conjure/projects/{id}/publish", "POST", f"/api/conjure/projects/{project_id}/publish", {},
                     lambda r: keys(r, "id", "published", "published_at"))
    check(published["published"] is True and published["published_at"], published)
    preview = case("/api/conjure/projects/{id}/publish-preview", "POST",
                   f"/api/conjure/projects/{project_id}/publish-preview", {},
                   lambda r: keys(r, "project", "valid", "warnings", "errors"))
    check(preview["project"]["id"] == project_id, preview)
    remix = case("/api/conjure/projects/{id}/remix-ticket", "POST", f"/api/conjure/projects/{project_id}/remix-ticket", {},
                 lambda r: keys(r, "ticket", "kind", "project_id", "expires_at"))
    check(bool(remix["ticket"]) and remix["project_id"] == project_id, remix)
    unpublished = case("/api/conjure/projects/{id}/unpublish", "POST", f"/api/conjure/projects/{project_id}/unpublish", {},
                       lambda r: keys(r, "id", "published"))
    check(unpublished["published"] is False, unpublished)
    ws = case("/api/conjure/projects/{id}/ws-ticket", "POST", f"/api/conjure/projects/{project_id}/ws-ticket", {},
              lambda r: keys(r, "ticket", "kind", "project_id", "expires_at"))
    check(bool(ws["ticket"]), ws)
    mine = case("/api/conjure/users/@me/projects", "GET", "/api/conjure/users/@me/projects", None,
                lambda r: check(isinstance(r, list), r))
    check(project_id in {item["id"] for item in mine}, mine)
    acked = case("/api/conjuring/projects/{id}/ack/{id2}", "POST", f"/api/conjuring/projects/{project_id}/ack/1", {},
                 lambda r: keys(r, "project_id", "ack_id", "acknowledged_at"))
    check(acked["project_id"] == project_id and acked["ack_id"] == "1", acked)

    case("/api/gravity-content", "POST", "/api/gravity-content", {},
         lambda r: keys(r, "items", "has_more", "cursor"))
    case("/api/gravity-custom-channel-scores", "GET", "/api/gravity-custom-channel-scores", None,
         lambda r: keys(r, "scores"))
    case("/api/gravity-custom-guild-score", "PUT", "/api/gravity-custom-guild-score", {},
         lambda r: keys(r, "score", "rank"))
    case("/api/gravity-recommended-guilds", "GET", "/api/gravity-recommended-guilds", None,
         lambda r: check(r == [], r))
    case("/api/gravity-topic-guilds", "POST", "/api/gravity-topic-guilds", {}, lambda r: check(r == [], r))

    enrolled = case("/api/orbs-arcade/games/{id}/enrollment", "POST", f"/api/orbs-arcade/games/{game_id}/enrollment", {},
                    lambda r: keys(r, "game_id", "enrolled", "enrolled_at", "score", "high_score", "claimed"))
    check(enrolled["enrolled"] is True and enrolled["game_id"] == game_id, enrolled)
    reset = case("/api/orbs-arcade/games/{id}/reset", "POST", f"/api/orbs-arcade/games/{game_id}/reset", {},
                 lambda r: keys(r, "game_id", "score", "high_score"))
    check(reset["score"] == 0, reset)
    reward = case("/api/orbs-arcade/games/{id}/rewards/claim", "POST", f"/api/orbs-arcade/games/{game_id}/rewards/claim", {},
                  lambda r: keys(r, "claimed", "reward", "state"))
    check(reward["claimed"] is True and reward["reward"]["sku_id"] == "990002", reward)
    again = call("POST", f"/api/orbs-arcade/games/{game_id}/rewards/claim", {})
    check(again["claimed"] is False, again)
    me = case("/api/orbs-arcade/games/@me", "GET", "/api/orbs-arcade/games/@me", None,
              lambda r: keys(r, "games", "collectibles", "active_game_id"))
    check(game_id in {game["id"] for game in me["games"]}, me)
    check("990002" in {item["sku_id"] for item in me["collectibles"]}, me)

    session = case("/api/surveys/{id}/session", "GET", "/api/surveys/1/session", None,
                   lambda r: keys(r, "session_id", "survey_id", "user_id", "status", "responses"))
    check(session["survey_id"] == "1" and session["status"] == "open", session)
    submitted = case("/api/surveys/{id}/session/submit", "POST", "/api/surveys/1/session/submit",
                     {"responses": [{"question_id": "q1", "answer": "yes"}]},
                     lambda r: keys(r, "session_id", "status", "submitted_at", "responses"))
    check(submitted["status"] == "submitted" and len(submitted["responses"]) == 1, submitted)
    reread = call("GET", "/api/surveys/1/session")
    check(reread["status"] == "submitted" and reread["session_id"] == session["session_id"], reread)

    indicators = case("/api/tutorial/indicators", "GET", "/api/tutorial/indicators", None,
                      lambda r: keys(r, "indicators"))
    check(indicators["indicators"] == [], indicators)
    indicator = case("/api/tutorial/indicators/{id}", "PUT", "/api/tutorial/indicators/tip-1", {"seen": True},
                     lambda r: keys(r, "indicator_id", "seen", "dismissed", "suppressed", "updated_at"))
    check(indicator["indicator_id"] == "tip-1" and indicator["seen"] is True, indicator)
    suppressed = case("/api/tutorial/indicators/suppress", "POST", "/api/tutorial/indicators/suppress",
                      {"indicator_id": "tip-1"}, lambda r: keys(r, "indicators"))
    check(any(item["indicator_id"] == "tip-1" and item["suppressed"] for item in suppressed["indicators"]), suppressed)
    persisted = call("GET", "/api/tutorial/indicators/tip-1")
    check(persisted["suppressed"] is True and persisted["seen"] is True, persisted)

    check(len(BATCH) == 35, len(BATCH))
    provider = len(PROVIDER_BACKED)
    print(f"PASS: {checks} checks over {len(BATCH)} routes "
          f"({provider} provider-backed shape-only, 0 dead routes)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path,
                        default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        run_contract(*host)
