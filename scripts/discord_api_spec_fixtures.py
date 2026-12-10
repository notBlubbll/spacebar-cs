#!/usr/bin/env python3
"""Regenerate the discord/discord-api-spec route and security fixtures.

The fixtures are pinned to a revision so route_coverage.py --discord-api and
spec_route_auth_contract.py compare against an exact document. Bump --revision and rerun when
upstream changes; the script prints the new counts.

Usage (from repo root):
  python scripts/discord_api_spec_fixtures.py
  python scripts/discord_api_spec_fixtures.py --spec C:/tmp/openapi.json --revision <sha>
"""

import argparse
import json
from pathlib import Path
from urllib.request import urlopen

REVISION = "654230017d4f5ee3e6a59a769ffc40cf61001e3f"
URL = "https://raw.githubusercontent.com/discord/discord-api-spec/{revision}/specs/openapi.json"
ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "Test" / "Spacebar.Server" / "fixtures"
METHODS = ("get", "post", "put", "patch", "delete")


def load(spec_path, revision):
    if spec_path:
        return json.loads(Path(spec_path).read_bytes())
    with urlopen(URL.format(revision=revision), timeout=60) as response:
        return json.loads(response.read())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--spec", type=Path, help="local openapi.json instead of downloading the pin")
    parser.add_argument("--revision", default=REVISION)
    args = parser.parse_args()
    spec = load(args.spec, args.revision)

    routes, secured = [], []
    for path, item in spec["paths"].items():
        for method, operation in item.items():
            if method not in METHODS:
                continue
            entry = {"method": method.upper(), "path": path,
                     "security": operation.get("security", spec.get("security", []))}
            routes.append(entry["method"] + " " + path)
            secured.append(entry)
    routes.sort()
    secured.sort(key=lambda entry: entry["method"] + " " + entry["path"])

    common = {"revision": args.revision, "source": "discord/discord-api-spec", "spec": "specs/openapi.json"}
    (FIXTURES / "discord-api-spec-routes.json").write_text(
        json.dumps({**common, "routes": routes}, indent=2) + "\n", encoding="utf-8")
    (FIXTURES / "discord-api-spec-security.json").write_text(
        json.dumps({**common,
                    "note": "security is the operation-level security array from the pinned OpenAPI document; "
                            "an empty object {} means authentication is optional.",
                    "routes": secured}, indent=2) + "\n", encoding="utf-8")
    print(f"{len(routes)} method/path pairs written to {FIXTURES}")


if __name__ == "__main__":
    main()
