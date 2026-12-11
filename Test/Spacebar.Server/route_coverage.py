"""Compare native route registrations with the pinned upstream OpenAPI (not behavioral coverage).

Three references are supported:

    (default)        the checked-in Spacebar OpenAPI document
    --mounted        the mounted Spacebar/meowcord TS route capture
    --discord-oss    the discord-oss (real-Discord-compatible) route inventory

A fixture passed explicitly with --mounted is not forced to the default Spacebar pin;
--discord-oss accepts any revision recorded in its fixture.
"""

import argparse
from collections import Counter
import json
from pathlib import Path
import re
import subprocess
import sys
from urllib.parse import unquote


PROJECT = Path(__file__).resolve().parents[2] / "Spacebar.API"
HTTP_METHODS = {"GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD"}
HERE = Path(__file__).resolve().parent
DEFAULT_MOUNTED = HERE / "fixtures" / "upstream-routes.json"
DEFAULT_DISCORD_OSS = HERE / "fixtures" / "discord-oss-routes.json"
DEFAULT_DISCORD_API = HERE / "fixtures" / "discord-api-spec-routes.json"
DEFAULT_OLDCORD = HERE / "fixtures" / "oldcord-routes.json"
SPACEBAR_MOUNTED_REVISION = "fb69198aa297df1a01f4a6a50ff2d10e62523b85"

# Native registrations that intentionally stand in for a parameterized upstream route.
# Keyed by (METHOD, canonical path) of the upstream pair. Keep this tiny and reasoned --
# it is an exception, never a family-wide ignore. Remove an entry once the exact route
# exists natively.
KNOWN_COVERED = {
    ("POST", "/api/auth/mfa/{}"): "native registers the concrete MFA types; a catch-all route is being added by another worker",
    # The webhook token map registers /messages/{message_id}; the handler resolves the
    # @original magic id on the real-webhook path (WebhookMessages.cs).
    ("GET", "/api/webhooks/{}/{}/messages/@original"): "served by the {messageId} webhook message route",
    ("PATCH", "/api/webhooks/{}/{}/messages/@original"): "served by the {messageId} webhook message route",
    ("DELETE", "/api/webhooks/{}/{}/messages/@original"): "served by the {messageId} webhook message route",
}


def canonical(path):
    # Parameter names, ASP.NET binding constraints and API version segments are not part
    # of the wire shape. Mirrors scripts/route_diff.py canonical().
    path = unquote(path)
    path = re.sub(r"\{[^{}]+\}", "{}", path)
    path = re.sub(r"(?<=/):[^/]+", "{}", path)
    path = re.sub(r"^/api/v\d+(?=/|$)", "/api", path)
    path = re.sub(r"/+", "/", path)
    return path.rstrip("/") or "/"


def load_inventory(path):
    data = json.loads(Path(path).read_bytes())
    routes = {}
    for entry in data.get("routes", []):
        method, path = entry.split(" ", 1)
        if method.upper() in HTTP_METHODS:
            routes[(method.upper(), canonical(path))] = path
    return data, routes


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, help="Published Spacebar.Server.dll; otherwise use the project's existing Debug build")
    parser.add_argument("--strict", action="store_true", help="Fail if any documented upstream method/path has no native registration")
    reference = parser.add_mutually_exclusive_group()
    reference.add_argument("--mounted", nargs="?", const=DEFAULT_MOUNTED, type=Path,
                           help="Compare to mounted TS routes; default to the checked-in live capture, or pass a new --routes-only inventory")
    reference.add_argument("--discord-oss", nargs="?", const=DEFAULT_DISCORD_OSS, type=Path,
                           help="Compare to the discord-oss route inventory; defaults to the checked-in fixture")
    reference.add_argument("--discord-api", nargs="?", const=DEFAULT_DISCORD_API, type=Path,
                           help="Compare to the official discord/discord-api-spec route inventory; defaults to the checked-in fixture")
    reference.add_argument("--oldcord", nargs="?", const=DEFAULT_OLDCORD, type=Path,
                           help="Compare to the oldcord 2015-2018 route inventory; defaults to the checked-in fixture")
    args = parser.parse_args()

    if args.discord_api is not None:
        fixture, raw_expected = load_inventory(args.discord_api)
        expected = {(method, canonical("/api" + path)): "/api" + path
                    for (method, path) in raw_expected}
        source = "discord-api-spec"
        revision = fixture.get("revision")
    elif args.discord_oss is not None:
        fixture, expected = load_inventory(args.discord_oss)
        source = "discord-oss"
        revision = fixture.get("revision")
    elif args.oldcord is not None:
        fixture, expected = load_inventory(args.oldcord)
        source = "oldcord"
        revision = fixture.get("revision")
    elif args.mounted is not None:
        fixture, expected = load_inventory(args.mounted)
        revision = fixture.get("revision")
        if args.mounted == DEFAULT_MOUNTED and revision != SPACEBAR_MOUNTED_REVISION:
            raise ValueError("Wrong upstream revision for mounted reference")
        source = "mounted upstream"
    else:
        spec = json.loads((PROJECT / "Resources/Assets/openapi.json").read_bytes())
        expected = {(method.upper(), canonical(path)): path for path, item in spec["paths"].items()
                    for method in item if method.upper() in HTTP_METHODS}
        source = "documented upstream"
        revision = None

    command = (["dotnet", str(args.dll)] if args.dll else
               ["dotnet", "run", "--project", str(PROJECT), "--no-build", "--no-launch-profile", "--"])
    listing = subprocess.run([*command, "--list-routes"], check=True, text=True, capture_output=True)
    native = set()
    signatures = Counter()
    for line in listing.stdout.splitlines():
        method, separator, path = line.partition(" ")
        if separator and method in HTTP_METHODS and path.startswith("/"):
            native.add((method, canonical(path)))
            signatures[method, re.sub(r"\{[a-zA-Z_][\w]*", "{param", path.rstrip("/") or "/")] += 1
    if not native:
        raise RuntimeError("The native host returned no route registrations")

    missing = sorted(expected.keys() - native)
    known = [(pair, KNOWN_COVERED[pair]) for pair in missing if pair in KNOWN_COVERED]
    missing = [pair for pair in missing if pair not in KNOWN_COVERED]

    print(f"{len(expected) - len(missing)}/{len(expected)} {source} method/path pairs have a native registration.")
    if known:
        for (method, path), reason in known:
            print(f"known-covered {method:6} {expected[method, path]}  ({reason})")
    duplicates = [(method, path) for (method, path), count in signatures.items() if count > 1]
    for method, path in duplicates:
        print(f"duplicate {method:6} {path}")
    for method, path in missing:
        print(f"missing  {method:6} {expected[method, path]}")
    return int(bool(duplicates) or (args.strict and bool(missing)))


if __name__ == "__main__":
    sys.exit(main())
